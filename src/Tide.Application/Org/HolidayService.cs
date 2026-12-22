using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Org;

/// <summary>What an import or a copy did: the holidays added, and why the others weren't.</summary>
public sealed record HolidayImport(IReadOnlyList<Holiday> Added, IReadOnlyList<string> Skipped);

/// <summary>
/// The organization's holidays (EP-82): days off besides weekends, kept by an administrator on Organization settings.
/// Each change is saved, audited, and put in force on the org clock at once (<see cref="OrgClock.UseHolidays"/>), so
/// the rota, deadlines, reminders and metrics follow it. A holiday on a weekend is refused: it's a day off already.
/// </summary>
public sealed class HolidayService(IAppDbContextFactory dbs, ICurrentUser user, OrgClock clock)
{
    // Reads and puts in force one at a time, so two changes at once can't leave the older list in force.
    private static readonly SemaphoreSlim Loading = new(1, 1);

    /// <summary>The most reasons listed for what an import skipped.</summary>
    public const int MaxSkippedShown = 30;

    /// <summary>The largest calendar file read (a year of a country's holidays is a few kilobytes).</summary>
    public const int MaxCalendarBytes = 1024 * 1024;

    /// <summary>The most days one import or copy adds; more is surely the wrong file.</summary>
    public const int MaxPerImport = 100;

    /// <summary>The years holidays are kept for; the page, a calendar import, a copy and a bundle all hold to them.</summary>
    public const int FirstYear = 2000, LastYear = 2100;

    /// <summary>Whether <paramref name="date"/> falls in a year holidays are kept for.</summary>
    public static bool InKeptYears(DateOnly date) => date.Year is >= FirstYear and <= LastYear;

    /// <summary>The holidays, earliest first.</summary>
    public async Task<IReadOnlyList<Holiday>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        return (await db.Holidays.AsNoTracking().ToListAsync(ct)).OrderBy(h => h.Date).ToList();
    }

    /// <summary>Adds a holiday. Throws <see cref="ArgumentException"/> saying why when it can't be.</summary>
    public async Task<Holiday> AddAsync(DateOnly date, string? name, CancellationToken ct = default)
    {
        RequireAdmin();
        var clean = Name(name);
        if (!InKeptYears(date)) throw new ArgumentException($"{date.Year} isn't a year TIDE keeps holidays for: give a date from {FirstYear} to {LastYear}.");
        if (WorkingDays.IsWeekend(date)) throw new ArgumentException($"{Day(date)} is a weekend, so it's a day off already.");
        await using var db = await dbs.CreateAsync(ct);
        if (await db.Holidays.AsNoTracking().FirstOrDefaultAsync(h => h.Date == date, ct) is { } there)
            throw new ArgumentException($"{Day(date)} is already a holiday ({there.Name}).");
        if (await db.Briefs.AnyAsync(b => b.BriefDate == date, ct))
            throw new ArgumentException($"{Day(date)} has a brief already. Move its articles to another day's brief first, or leave it a working day.");
        var holiday = new Holiday { Date = date, Name = clean };
        db.Holidays.Add(holiday);
        await db.SaveChangesAsync(ct);
        await LoadAsync(db, clock, ct);
        return holiday;
    }

    /// <summary>Removes the holiday on <paramref name="date"/>; nothing when there's none.</summary>
    public async Task RemoveAsync(DateOnly date, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        if (await db.Holidays.FirstOrDefaultAsync(h => h.Date == date, ct) is not { } holiday) return;
        db.Holidays.Remove(holiday);
        await db.SaveChangesAsync(ct);
        await LoadAsync(db, clock, ct);
    }

    /// <summary>
    /// Adds the all-day events of a calendar file (.ics, as Outlook and most governments publish holidays). An event
    /// that lasts several days adds each; one with a time of day (a meeting), cancelled, already a holiday, on a weekend,
    /// or repeating (an RRULE: its dates aren't listed) is skipped and said so.
    /// </summary>
    public async Task<HolidayImport> ImportAsync(byte[] calendar, CancellationToken ct = default)
    {
        RequireAdmin();
        if (calendar.Length > MaxCalendarBytes) throw new ArgumentException(TooBig);
        var text = Encoding.UTF8.GetString(Unfold(calendar));
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("That isn't a calendar (.ics) file.");
        var (days, skipped) = ReadCalendar(text, clock.Zone);
        return await AddAllAsync(days, skipped, ct);
    }

    /// <summary>
    /// Adds the holidays of a list (.csv): a date and a name a row, as a spreadsheet saves them ("2027-01-01,New Year's
    /// Day"). A first row naming its columns ("Date,Name", in either order, "Holiday" for the name) is read as their
    /// heading, else the date is first. A date is written 2027-01-01, 1 Jan 2027 or January 1, 2027, never 01/02/2027,
    /// which could be either month; a row whose date can't be read is skipped and said so, as one already a holiday
    /// or on a weekend is. A row with no name is called Holiday.
    /// </summary>
    public async Task<HolidayImport> ImportCsvAsync(byte[] file, CancellationToken ct = default)
    {
        RequireAdmin();
        if (file.Length > MaxCalendarBytes) throw new ArgumentException(TooBig);
        var records = new List<(int Row, List<string> Cells)>();
        var text = Metrics.MetricCsv.Text(file) ?? throw new ArgumentException(Metrics.MetricCsv.NotText);
        if (Metrics.MetricCsv.Split(text, records) is { } problem) throw new ArgumentException(problem);
        records.RemoveAll(r => r.Cells.All(string.IsNullOrWhiteSpace));
        if (records.Count == 0) throw new ArgumentException("The file is empty.");
        var (dateAt, nameAt) = (0, 1);
        var head = records[0].Cells.Select(c => c.Trim().ToLowerInvariant()).ToList();
        if (ReadDate(records[0].Cells[0]) is null && head.Contains("date"))
        {
            dateAt = head.IndexOf("date");
            nameAt = head.FindIndex(h => h is "name" or "holiday" or "description" or "title");
            records.RemoveAt(0);
            if (records.Count == 0) throw new ArgumentException("The file has a heading but no holidays under it.");
        }
        var days = new List<(DateOnly, string)>();
        var skipped = new List<string>();
        foreach (var (row, cells) in records)
        {
            var written = cells.ElementAtOrDefault(dateAt)?.Trim() ?? "";
            var name = nameAt >= 0 ? cells.ElementAtOrDefault(nameAt)?.Trim() : null;
            if (ReadDate(written) is { } date) days.Add((date, string.IsNullOrWhiteSpace(name) ? "Holiday" : name));
            else skipped.Add($"Row {row}: \"{written}\" isn't a date such as 2027-01-01 or 1 Jan 2027.");
        }
        if (days.Count == 0) throw new ArgumentException($"No row has a date TIDE can read. {skipped[0]}");
        return await AddAllAsync(days, skipped, ct);
    }

    // The ways a list's dates are written that can't be read two ways: never 01/02/2027.
    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "d MMM yyyy", "d MMMM yyyy", "MMM d, yyyy", "MMMM d, yyyy", "MMM d yyyy", "MMMM d yyyy", "ddd, d MMM yyyy", "dddd, MMMM d, yyyy"];

    /// <summary>A list's date, or null when it isn't one of <see cref="DateFormats"/>.</summary>
    internal static DateOnly? ReadDate(string? text) =>
        DateOnly.TryParseExact((text ?? "").Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d) ? d : null;

    /// <summary>
    /// Copies <paramref name="fromYear"/>'s holidays to the same dates of the next year, for an administrator to check:
    /// a holiday that moves (the 4th Thursday of November) needs its date changed.
    /// </summary>
    public async Task<HolidayImport> CopyYearAsync(int fromYear, CancellationToken ct = default)
    {
        RequireAdmin();
        List<Holiday> from;
        await using (var db = await dbs.CreateAsync(ct))
            from = await db.Holidays.AsNoTracking().Where(h => h.Date >= new DateOnly(fromYear, 1, 1) && h.Date <= new DateOnly(fromYear, 12, 31)).ToListAsync(ct);
        if (from.Count == 0) throw new ArgumentException($"There are no holidays in {fromYear} to copy.");
        var days = new List<(DateOnly, string)>();
        var skipped = new List<string>();
        foreach (var h in from.OrderBy(h => h.Date))
        {
            if (h.Date.Month == 2 && h.Date.Day == 29) { skipped.Add($"{h.Name}: February 29 isn't in {fromYear + 1}."); continue; }
            days.Add((h.Date.AddYears(1), h.Name));
        }
        return await AddAllAsync(days, skipped, ct);
    }

    /// <summary>
    /// Whether <paramref name="year"/>'s holidays are in, of those kept (<paramref name="holidays"/>): it has one after
    /// January, as a calendar of the year before often ends on January 1. January's are enough when no year has any other.
    /// </summary>
    public static bool FilledIn(IReadOnlyCollection<DateOnly> holidays, int year) =>
        holidays.Any(d => d.Year == year && (d.Month > 1 || holidays.All(h => h.Month == 1)));

    /// <summary>Whether to remind an administrator that next year's holidays aren't in (<see cref="FilledIn"/>): in December, once any were kept.</summary>
    public async Task<bool> NextYearMissingAsync(CancellationToken ct = default)
    {
        var today = clock.Today;
        if (today.Month != 12) return false;
        await using var db = await dbs.CreateAsync(ct);
        var kept = await db.Holidays.AsNoTracking().Select(h => h.Date).ToListAsync(ct);
        return kept.Count > 0 && !FilledIn(kept, today.Year + 1);
    }

    /// <summary>What an import over <see cref="MaxCalendarBytes"/> is told.</summary>
    public const string TooBig = "That file is over 1 MB; a holiday calendar is a few kilobytes.";

    /// <summary>Reads the holidays into <paramref name="clock"/> (at start-up, and after each change).</summary>
    public static async Task LoadAsync(IAppDbContext db, OrgClock clock, CancellationToken ct = default)
    {
        await Loading.WaitAsync(ct);
        try { clock.UseHolidays(await db.Holidays.AsNoTracking().ToDictionaryAsync(h => h.Date, h => h.Name, ct)); }
        finally { Loading.Release(); }
    }

    // Adds each new day once; what's skipped says why. The clock is loaded again whatever was added.
    private async Task<HolidayImport> AddAllAsync(IReadOnlyList<(DateOnly Date, string Name)> days, List<string> skipped, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var have = (await db.Holidays.AsNoTracking().ToListAsync(ct)).ToDictionary(h => h.Date, h => h.Name);
        var dates = days.Select(d => d.Date).ToList();
        var briefed = (await db.Briefs.AsNoTracking().Where(b => dates.Contains(b.BriefDate)).Select(b => b.BriefDate).ToListAsync(ct)).ToHashSet();
        var added = new List<Holiday>();
        foreach (var (date, name) in days.OrderBy(d => d.Date))
        {
            if (!InKeptYears(date)) { skipped.Add($"{Day(date)} ({name}): {date.Year} isn't a year TIDE keeps holidays for."); continue; }
            if (have.TryGetValue(date, out var there)) { skipped.Add($"{Day(date)}: already a holiday ({there})."); continue; }
            if (WorkingDays.IsWeekend(date)) { skipped.Add($"{Day(date)} ({name}): a weekend."); continue; }
            if (briefed.Contains(date)) { skipped.Add($"{Day(date)} ({name}): it has a brief already."); continue; }
            if (added.Count == MaxPerImport) { skipped.Add($"Only {MaxPerImport} days are added at once; the rest weren't."); break; }
            var holiday = new Holiday { Date = date, Name = Trimmed(name) };
            db.Holidays.Add(holiday);
            have[date] = holiday.Name;
            added.Add(holiday);
        }
        if (added.Count > 0) await db.SaveChangesAsync(ct);
        await LoadAsync(db, clock, ct);
        if (skipped.Count > MaxSkippedShown) skipped = [.. skipped.Take(MaxSkippedShown), $"…and {skipped.Count - MaxSkippedShown} more."];
        return new HolidayImport(added, skipped);
    }

    // RFC 5545 folds long lines at 75 octets, which can fall inside a multi-byte UTF-8 letter, so a line break (CRLF,
    // LF or CR) and the space or tab after it are dropped from the bytes before they are decoded.
    internal static byte[] Unfold(byte[] calendar)
    {
        var bytes = new List<byte>(calendar.Length);
        for (var i = 0; i < calendar.Length; i++)
        {
            var end = calendar[i] == '\r' && i + 1 < calendar.Length && calendar[i + 1] == '\n' ? i + 1
                : calendar[i] is (byte)'\r' or (byte)'\n' ? i : -1;
            if (end >= 0 && end + 1 < calendar.Length && calendar[end + 1] is (byte)' ' or (byte)'\t') i = end + 1;
            else bytes.Add(calendar[i]);
        }
        return [.. bytes];
    }

    // The all-day events of an iCalendar text (RFC 5545): lines are unfolded, each VEVENT's properties gathered, and then
    // its DTSTART, DTEND and SUMMARY read. Some feeds write a whole day as times, from midnight to midnight (in the
    // organization's zone when they're UTC times, "...T230000Z"); any other timed event is skipped. An end is exclusive,
    // as the format has it. Any line ending is read (CRLF, LF or CR alone).
    internal static (List<(DateOnly Date, string Name)> Days, List<string> Skipped) ReadCalendar(string text, TimeZoneInfo? zone = null)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", "").Replace("\n\t", "").Split('\n');
        var days = new List<(DateOnly, string)>();
        var skipped = new List<string>();
        Dictionary<string, string>? props = null;
        foreach (var line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase)) props = new(StringComparer.Ordinal);
            else if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase) && props is not null)
            {
                ReadEvent(props, days, skipped, zone);
                props = null;
            }
            else if (props is not null && ValueStart(line) is > 0 and var colon)
                props.TryAdd(line[..colon].Split(';')[0].ToUpperInvariant(), line[(colon + 1)..].Trim());
        }
        return (days, skipped);
    }

    // Where a property's value starts: the first colon outside a quoted parameter (TZID="Europe/Paris:x" has one inside).
    private static int ValueStart(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) return i;
        }
        return -1;
    }

    // One event's days, or why it was skipped.
    private static void ReadEvent(Dictionary<string, string> props, List<(DateOnly, string)> days, List<string> skipped, TimeZoneInfo? zone)
    {
        var name = props.TryGetValue("SUMMARY", out var summary) && Unescape(summary) is { Length: > 0 } clean ? clean : "Holiday";
        if (!props.TryGetValue("DTSTART", out var startText) || CalendarTime(startText, zone) is not { } from)
        {
            skipped.Add($"{name}: no start date.");
            return;
        }
        var start = DateOnly.FromDateTime(from);
        // The last whole day: the one before an end at midnight, or the end's own day when it's 23:59, as some feeds write it.
        var last = props.TryGetValue("DTEND", out var endText) && CalendarTime(endText, zone) is { } end && end > from
            ? DateOnly.FromDateTime(end.AddMinutes(1 - 24 * 60)) : start;
        if (from.TimeOfDay != TimeSpan.Zero || last < start)
        {
            skipped.Add($"{Day(start)} ({name}): not an all-day event.");
            return;
        }
        if (props.TryGetValue("STATUS", out var status) && status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
        {
            skipped.Add($"{Day(start)} ({name}): it was cancelled.");
            return;
        }
        if (props.ContainsKey("RRULE") || props.ContainsKey("RDATE"))
        {
            skipped.Add($"{name}: it repeats, and a repeating event's dates aren't listed. Add them by hand.");
            return;
        }
        if (!InKeptYears(start))
        {
            skipped.Add($"{name}: {start.Year} isn't a year TIDE keeps holidays for.");
            return;
        }
        if (last.DayNumber - start.DayNumber > 31)
        {
            skipped.Add($"{name}: longer than a month.");
            return;
        }
        for (var d = start; d <= last; d = d.AddDays(1)) days.Add((d, name));
    }

    // A DATE (20261126) as its midnight, or a DATE-TIME: a UTC one (20261125T230000Z) as the time it is in the organization's zone.
    private static DateTime? CalendarTime(string value, TimeZoneInfo? zone)
    {
        if (zone is not null && value.Length == 16 && value.EndsWith('Z')
            && DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
            return TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        return DateTime.TryParseExact(value.TrimEnd('Z'), ["yyyyMMdd", "yyyyMMdd'T'HHmmss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    private static string Unescape(string v) =>
        v.Replace("\\n", " ", StringComparison.OrdinalIgnoreCase).Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\").Trim();

    private static string Name(string? name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0) throw new ArgumentException("Give the holiday a name, such as Thanksgiving.");
        if (clean.Length > Holiday.MaxName) throw new ArgumentException($"A holiday's name is at most {Holiday.MaxName} characters.");
        return clean;
    }

    // Not cutting a surrogate pair in two, which would save a replacement character.
    private static string Trimmed(string name)
    {
        if (name.Length <= Holiday.MaxName) return name;
        var cut = char.IsHighSurrogate(name[Holiday.MaxName - 1]) ? Holiday.MaxName - 1 : Holiday.MaxName;
        return name[..cut].TrimEnd();
    }

    private static string Day(DateOnly d) => d.ToString("ddd MMM d, yyyy", CultureInfo.InvariantCulture);

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change the holidays.");
    }
}
