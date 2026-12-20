using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Org;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Actions;

/// <summary>Where an action stands against its due date.</summary>
public enum SlaState
{
    /// <summary>No due date.</summary>
    NoDue = 0,
    OnTrack = 1,

    /// <summary>Due today or the next business day.</summary>
    DueSoon = 2,
    Overdue = 3,

    /// <summary>Closed on or before its due date.</summary>
    Met = 4,

    /// <summary>Closed after its due date.</summary>
    Missed = 5,
}

/// <summary>How soon an action needs doing: the "Mine" list's group headings, in their order.</summary>
public enum ActionUrgency
{
    Overdue = 0,
    DueToday = 1,

    /// <summary>Due after today, by the end of the current business week.</summary>
    ThisWeek = 2,

    /// <summary>Due after this business week, or no due date.</summary>
    Later = 3,

    /// <summary>Blocked, whatever its due date.</summary>
    Blocked = 4,
}

/// <summary>
/// How long each kind of action gets, in business days. A kind's target, when set, wins over the priority's; an internal
/// team's own target for the priority (<see cref="Team.SlaDaysFor"/>) stands in for the organization's, but not for a
/// kind's, which says how urgent that work is wherever it lands. With none, an action has no default due date.
/// </summary>
public sealed record SlaTargets(IReadOnlyDictionary<Priority, int> ByPriority, IReadOnlyDictionary<ActionKind, int> ByKind)
{
    /// <summary>Business days for an action of this priority and kind on <paramref name="team"/>, or null for no target.</summary>
    public int? DaysFor(Priority priority, ActionKind kind, Team? team = null) =>
        ByKind.TryGetValue(kind, out var k) && k > 0 ? k
        : team is { HasOwnDefaults: true } && team.SlaDaysFor(priority) is int own and > 0 ? own
        : ByPriority.TryGetValue(priority, out var p) && p > 0 ? p
        : null;
}

/// <summary>
/// The SLA rules, kept pure so they're tested on their own. Dates are the organization's working days: callers pass the
/// clock's (<see cref="OrgClock.Days"/>, with its holidays); left out, they're Monday to Friday.
/// </summary>
public static class ActionSla
{
    /// <summary>The longest target accepted, in business days (about a year).</summary>
    public const int MaxDays = 260;

    /// <summary>The due date for a new action: <paramref name="days"/> business days after <paramref name="from"/>.</summary>
    public static DateOnly? DueDate(DateOnly from, int? days, WorkingDays? workingDays = null)
    {
        if (days is not > 0) return null;
        var w = workingDays ?? WorkingDays.Weekdays;
        var d = from;
        for (var i = 0; i < days; i++) d = w.Next(d);
        return d;
    }

    /// <summary>Where an action stands on <paramref name="today"/>.</summary>
    public static SlaState StateOf(ActionStatus status, DateOnly? due, DateOnly? closed, DateOnly today, WorkingDays? workingDays = null)
    {
        if (due is not { } d) return SlaState.NoDue;
        if (ActionItem.IsClosedStatus(status))
            return status == ActionStatus.Done ? (closed is { } c && c > d ? SlaState.Missed : SlaState.Met) : SlaState.NoDue;
        if (d < today) return SlaState.Overdue;
        return d <= (workingDays ?? WorkingDays.Weekdays).Next(today) ? SlaState.DueSoon : SlaState.OnTrack;
    }

    public static SlaState StateOf(ActionItem a, DateOnly today, WorkingDays? workingDays = null) =>
        StateOf(a.Status, a.DueDate, a.ClosedDate, today, workingDays);

    /// <summary>
    /// The last business day of the current business week: this week's on a business day, the coming week's on a weekend
    /// (as the brief day is).
    /// </summary>
    public static DateOnly EndOfBusinessWeek(DateOnly today, WorkingDays? workingDays = null)
    {
        // That week's last working day: walk back from its Friday, so a holiday mid-week doesn't end the week early.
        var w = workingDays ?? WorkingDays.Weekdays;
        var first = w.Next(today, includeToday: true);
        var d = first.AddDays(DayOfWeek.Friday - first.DayOfWeek);
        while (d > first && !w.IsWorkingDay(d)) d = d.AddDays(-1);
        return d;
    }

    /// <summary>
    /// The last day an action due counts as due this week: the day before the next week's first business day, so a due
    /// date on the weekend or a holiday after <see cref="EndOfBusinessWeek"/> is this week's, as it must be done by then.
    /// </summary>
    public static DateOnly EndOfThisWeek(DateOnly today, WorkingDays? workingDays = null) =>
        (workingDays ?? WorkingDays.Weekdays).Next(EndOfBusinessWeek(today, workingDays)).AddDays(-1);

    /// <summary>How many days past <paramref name="due"/> <paramref name="today"/> is (calendar days, as people say "3 days
    /// late"); 0 when it isn't past, or either is unknown.</summary>
    public static int DaysLate(DateOnly? due, DateOnly? today) =>
        due is { } d && today is { } t && t > d ? t.DayNumber - d.DayNumber : 0;

    /// <summary>"3 days late", "1 day late", or null when it isn't.</summary>
    public static string? LateText(DateOnly? due, DateOnly today) => LateText(DaysLate(due, today));

    /// <summary>"3 days late" for so many calendar days late, or null for none.</summary>
    public static string? LateText(int daysLate) => daysLate switch
    {
        0 => null,
        1 => "1 day late",
        var n => $"{n} days late",
    };

    /// <summary>Which urgency group an action goes under on <paramref name="today"/>. Blocked wins over any due date.</summary>
    public static ActionUrgency UrgencyOf(ActionStatus status, DateOnly? due, DateOnly today, WorkingDays? workingDays = null)
    {
        if (status == ActionStatus.Blocked) return ActionUrgency.Blocked;
        if (due is not { } d || d > EndOfThisWeek(today, workingDays)) return ActionUrgency.Later;
        if (d < today) return ActionUrgency.Overdue;
        return d == today ? ActionUrgency.DueToday : ActionUrgency.ThisWeek;
    }

    public static string UrgencyName(ActionUrgency u) => u switch
    {
        ActionUrgency.Overdue => "Overdue",
        ActionUrgency.DueToday => "Due today",
        ActionUrgency.ThisWeek => "This week",
        ActionUrgency.Blocked => "Blocked",
        _ => "Later",
    };

    /// <summary>Business days from <paramref name="today"/> to <paramref name="due"/>: negative when overdue.</summary>
    public static int BusinessDaysUntil(DateOnly today, DateOnly due, WorkingDays? workingDays = null)
    {
        var w = workingDays ?? WorkingDays.Weekdays;
        var n = 0;
        if (due >= today)
            for (var d = today; d < due; d = d.AddDays(1)) { if (w.IsWorkingDay(d.AddDays(1))) n++; }
        else
            for (var d = due; d < today; d = d.AddDays(1)) { if (w.IsWorkingDay(d.AddDays(1))) n--; }
        return n;
    }
}

/// <summary>The default SLA targets (config section <c>Actions:Sla</c>); administrators can override them in the app.</summary>
public sealed class SlaOptions
{
    /// <summary>Business days per priority.</summary>
    public Dictionary<string, int> Priority { get; set; } = new() { ["P1"] = 1, ["P2"] = 3, ["P3"] = 10, ["P4"] = 20 };

    /// <summary>Business days per kind, overriding the priority's ("IocSweep": 1).</summary>
    public Dictionary<string, int> Kind { get; set; } = [];
}

/// <summary>The SLA targets in force: the administered value when one is saved, else the configured default.</summary>
public sealed class SlaSettings(IAppDbContextFactory dbs, ICurrentUser user, IOptions<SlaOptions> defaults)
{
    private const string Prefix = "Actions:Sla:";
    private const string PriorityPrefix = Prefix + "Priority:";
    internal const string KindPrefix = Prefix + "Kind:";

    /// <summary>The setting a priority's target is saved under: "Actions:Sla:Priority:P1".</summary>
    public static string PriorityKey(Priority p) => PriorityPrefix + p;

    /// <summary>The setting a kind's target is saved under: "Actions:Sla:Kind:Block".</summary>
    public static string KindKey(ActionKind k) => KindPrefix + k;

    public async Task<SlaTargets> GetAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        return Targets(await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(Prefix)).ToListAsync(ct));
    }

    // The targets in force from the saved rows, a target without one the server's default.
    private SlaTargets Targets(IEnumerable<AppSetting> rows)
    {
        var saved = rows.ToDictionary(s => s.Key, s => s.Value);
        var byPriority = new Dictionary<Priority, int>();
        foreach (var p in Enum.GetValues<Priority>())
        {
            var v = saved.TryGetValue(PriorityKey(p), out var s) ? Parse(s) : defaults.Value.Priority.GetValueOrDefault(p.ToString());
            if (v > 0) byPriority[p] = Math.Min(v, ActionSla.MaxDays);
        }
        var byKind = new Dictionary<ActionKind, int>();
        foreach (var k in Enum.GetValues<ActionKind>())
        {
            var v = saved.TryGetValue(KindKey(k), out var s) ? Parse(s) : DefaultFor(k);
            if (v > 0) byKind[k] = Math.Min(v, ActionSla.MaxDays);
        }
        return new SlaTargets(byPriority, byKind);
    }

    /// <summary>Saves the targets; zero or blank means none (for a kind: use the priority's). Returns the targets in force
    /// after the save. A page passes the targets it showed when it loaded as <paramref name="loaded"/>: then only a target
    /// changed on it is saved, so another administrator's change to another stands and one left alone still follows the
    /// server's default, and a target changed here that someone else has changed since is refused
    /// (<see cref="Articles.StaleEditException"/>) rather than put back.</summary>
    public async Task<SlaTargets> SaveAsync(IReadOnlyDictionary<Priority, int?> byPriority, IReadOnlyDictionary<ActionKind, int?> byKind,
        SlaTargets? loaded = null, CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change the SLA targets.");
        if (byPriority.Values.Concat(byKind.Values).Any(v => v is < 0 or > ActionSla.MaxDays))
            throw new ArgumentException($"A target is 0 to {ActionSla.MaxDays} business days.");
        // Each target by its key; zero or blank is no target, as the targets in force leave it out.
        var mine = new Dictionary<string, int?>();
        foreach (var (p, v) in byPriority) mine[PriorityKey(p)] = v is > 0 ? v : null;
        foreach (var (k, v) in byKind) mine[KindKey(k)] = v is > 0 ? v : null;
        var was = loaded is null ? null : Flat(loaded);
        if (was is not null)
            foreach (var key in mine.Keys.Where(key => mine[key] == was.GetValueOrDefault(key)).ToList()) mine.Remove(key);
        if (mine.Count == 0) return await GetAsync(ct);
        var stale = Stale();
        return await StaleSave.SerializedAsync(dbs, stale, async db =>
        {
            var rows = await db.Settings.Where(s => s.Key.StartsWith(Prefix)).ToListAsync(ct);
            if (was is not null)
            {
                var now = Flat(Targets(rows));
                if (mine.Any(m => StaleMerge.Conflicts(was.GetValueOrDefault(m.Key), m.Value, now.GetValueOrDefault(m.Key)))) throw stale;
            }
            foreach (var (key, days) in mine)
            {
                var row = rows.FirstOrDefault(r => r.Key == key);
                if (row is null)
                {
                    db.Settings.Add(row = new AppSetting { Key = key });
                    rows.Add(row);
                }
                row.Value = (days ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
                row.UpdatedAtUtc = DateTimeOffset.UtcNow;
                row.UpdatedBy = user.UserId;
            }
            return Targets(rows);
        }, ct);
    }

    // The targets as days by key, every priority and kind, null for none.
    private static Dictionary<string, int?> Flat(SlaTargets t)
    {
        var d = new Dictionary<string, int?>();
        foreach (var p in Enum.GetValues<Priority>()) d[PriorityKey(p)] = t.ByPriority.TryGetValue(p, out var v) ? v : null;
        foreach (var k in Enum.GetValues<ActionKind>()) d[KindKey(k)] = t.ByKind.TryGetValue(k, out var v) ? v : null;
        return d;
    }

    private static Articles.StaleEditException Stale() => new("Someone else changed an SLA target you changed here since you " +
        "opened this page, so nothing was saved. Reload to see their change, then make yours again.");

    // The server's value for a kind, by its name; Outreach's also under its name before the rename, so an appsettings file that
    // still says "VendorInquiry" keeps its target.
    private int DefaultFor(ActionKind k)
    {
        var kinds = defaults.Value.Kind;
        return kinds.TryGetValue(k.ToString(), out var days) ? days : kinds.FirstOrDefault(kv => ActionService.KindNamed(kv.Key) == k).Value;
    }

    private static int Parse(string s) => int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
}
