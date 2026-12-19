using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Content;
using Tide.Application.Org;
using Tide.Application.Security;
using Tide.Application.Trends;
using Tide.Domain.Enums;

namespace Tide.Application.Assist;

/// <summary>What AI quality's figures are summed by: what the drafts were for, who answered, and the prompt's version.</summary>
public sealed record AiQualityKey(AiDraftKind Kind, string Provider, string Model, int PromptVersion);

/// <summary>
/// One group of drafts, summed. The check counts (epic 18.2) are summed over the <see cref="Checked"/> drafts that kept
/// them, and are null when none did: a kind with nothing of the sort to check, or drafts made before they were kept. A
/// group can mix the two, so the counts describe the checked drafts only, not all <see cref="Drafts"/>.
/// </summary>
public sealed record AiQualityFigures(int Drafts, int Offered, int Accepted, int Rejected, int Checked, int? Bullets, int? UnsupportedBullets, int? Dropped,
    int? UnknownNumbers)
{
    public static readonly AiQualityFigures None = new(0, 0, 0, 0, 0, null, null, null, null);

    /// <summary>Whether some drafts were made before check results were kept, so the counts cover only part of the group.</summary>
    public bool PartlyChecked => Checked > 0 && Checked < Drafts;

    /// <summary>The share of the suggestions decided on that were accepted, in percent; null when none was decided on.</summary>
    public double? AcceptanceRate => Percent(Accepted, Accepted + Rejected);

    /// <summary>The share of bullets flagged by the quote check, in percent; null with no bullets.</summary>
    public double? UnsupportedShare => Bullets is > 0 ? Percent(UnsupportedBullets ?? 0, Bullets.Value) : null;

    internal static AiQualityFigures Of(IReadOnlyCollection<AiQualityService.Counts> drafts) => drafts.Count == 0 ? None : new(drafts.Count,
        drafts.Sum(d => d.Offered), drafts.Sum(d => d.Accepted), drafts.Sum(d => d.Rejected),
        drafts.Count(d => d.Bullets is not null || d.Dropped is not null || d.UnknownNumbers is not null), Sum(drafts, d => d.Bullets),
        Sum(drafts, d => d.UnsupportedBullets), Sum(drafts, d => d.Dropped), Sum(drafts, d => d.UnknownNumbers));

    private static int? Sum(IReadOnlyCollection<AiQualityService.Counts> drafts, Func<AiQualityService.Counts, int?> of) =>
        drafts.Any(d => of(d) is not null) ? drafts.Sum(d => of(d) ?? 0) : null;

    /// <summary><paramref name="part"/> of <paramref name="whole"/> in percent, to one place; null of nothing. The evaluation uses it too.</summary>
    internal static double? Percent(int part, int whole) => whole == 0 ? null : Math.Round(100.0 * part / whole, 1);
}

/// <summary>A group's figures over the whole window, and month by month.</summary>
public sealed record AiQualityRow(AiQualityKey Key, AiQualityFigures Total, IReadOnlyList<(Period Month, AiQualityFigures Figures)> ByMonth);

/// <summary>AI quality over the last <see cref="Days"/> days (<see cref="From"/> to <see cref="To"/>, today included): each
/// group, and every draft together, in total and by month.</summary>
public sealed record AiQualityReport(int Days, DateOnly From, DateOnly To, IReadOnlyList<Period> Months, IReadOnlyList<AiQualityRow> Rows,
    AiQualityFigures Total, IReadOnlyList<(Period Month, AiQualityFigures Figures)> ByMonth);

/// <summary>
/// AI quality (Administration, epic 18.1, ADR 0004): whether the AI helps, from what <c>AiDrafts</c> already records and
/// nothing else. The drafts of a window are summed per kind, provider, model and prompt version: how many were made, the
/// suggestions offered, accepted and rejected, and beside the acceptance rate what the checks caught (bullets flagged by
/// the quote check, items dropped, numbers not found), so a bland suggestion's easy acceptance isn't read alone.
/// Administrators only. Only the drafts' counts are read, never their suggestions.
/// </summary>
public sealed class AiQualityService(IAppDbContextFactory dbs, ICurrentUser user, OrgClock clock)
{
    /// <summary>The figures as CSV (?days= for the window).</summary>
    public const string CsvHref = "admin/ai-quality/export.csv";

    /// <summary>The windows offered, in days ending today: the reports' own (<see cref="TeamScorecardService.Windows"/>).</summary>
    public static IReadOnlyList<int> Windows => TeamScorecardService.Windows;

    public const int DefaultDays = TeamScorecardService.DefaultDays;

    /// <summary><paramref name="days"/> when it's one of the <see cref="Windows"/>, else the default.</summary>
    public static int WindowOrDefault(int? days) => TeamScorecardService.WindowOrDefault(days);

    /// <summary>One draft's counts, as read, and the month it was made in (in the organization's time zone).</summary>
    internal sealed record Counts(AiDraftKind Kind, string Provider, string Model, int PromptVersion, Period Month,
        int Offered, int Accepted, int Rejected, int? Bullets, int? UnsupportedBullets, int? Dropped, int? UnknownNumbers);

    /// <summary>The drafts made in the last <paramref name="days"/> days (one of <see cref="Windows"/>), today included.</summary>
    public async Task<AiQualityReport> BuildAsync(int? days = null, CancellationToken ct = default)
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can see AI quality.");
        var window = WindowOrDefault(days);
        var to = clock.Today;
        var from = Actions.ActionQueries.LastDaysFrom(to, window);
        var since = clock.StartOfDay(from);
        await using var db = await dbs.CreateAsync(ct);
        // The counts only: never a draft's suggestions or what it was based on.
        var drafts = (await db.AiDrafts.AsNoTracking().Where(d => d.CreatedAtUtc >= since)
                .Select(d => new { d.Kind, d.Provider, d.Model, d.PromptVersion, d.CreatedAtUtc, d.Offered, d.Accepted, d.Rejected,
                    d.Bullets, d.UnsupportedBullets, d.Dropped, d.UnknownNumbers })
                .ToListAsync(ct))
            .Select(d => new Counts(d.Kind, d.Provider, d.Model, d.PromptVersion, Period.Of(PeriodKind.Month, clock.DayOf(d.CreatedAtUtc)),
                d.Offered, d.Accepted, d.Rejected, d.Bullets, d.UnsupportedBullets, d.Dropped, d.UnknownNumbers))
            .ToList();

        var months = new List<Period>();
        for (var m = Period.Of(PeriodKind.Month, from); m.Start <= to; m = m.Next) months.Add(m);
        // Every month of the window, as the other reports count them; a month with no drafts counts zero.
        IReadOnlyList<(Period, AiQualityFigures)> Monthly(IEnumerable<Counts> some)
        {
            var byMonth = some.ToLookup(d => d.Month);
            return months.Select(m => (m, AiQualityFigures.Of(byMonth[m].ToList()))).ToList();
        }

        var rows = drafts.GroupBy(d => new AiQualityKey(d.Kind, d.Provider, d.Model, d.PromptVersion))
            .OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Provider, StringComparer.Ordinal).ThenBy(g => g.Key.Model, StringComparer.Ordinal)
            .ThenByDescending(g => g.Key.PromptVersion)
            .Select(g => new AiQualityRow(g.Key, AiQualityFigures.Of(g.ToList()), Monthly(g)))
            .ToList();
        return new AiQualityReport(window, from, to, months, rows, AiQualityFigures.Of(drafts), Monthly(drafts));
    }

    /// <summary>The report as CSV: a row per month for each group, every month of the window, so a spreadsheet can chart it.</summary>
    public static string ToCsv(AiQualityReport report)
    {
        var sb = new StringBuilder("month,kind,provider,model,prompt_version,drafts,offered,accepted,rejected,acceptance_percent,checked_drafts,bullets,"
            + "unsupported_bullets,unsupported_percent,dropped,unknown_numbers\n");
        foreach (var row in report.Rows)
            foreach (var (month, f) in row.ByMonth)
                sb.Append(month.Key).Append(',').Append(row.Key.Kind).Append(',').Append(Csv.Cell(row.Key.Provider)).Append(',')
                    .Append(Csv.Cell(row.Key.Model)).Append(',').Append(row.Key.PromptVersion.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .AppendJoin(',', new double?[] { f.Drafts, f.Offered, f.Accepted, f.Rejected, f.AcceptanceRate, f.Checked, f.Bullets, f.UnsupportedBullets,
                        f.UnsupportedShare, f.Dropped, f.UnknownNumbers }.Select(n => Words.Num(n)))
                    .Append('\n');
        return sb.ToString();
    }

    /// <summary>What a kind of draft is called on the page.</summary>
    public static string Name(AiDraftKind kind) => kind switch
    {
        AiDraftKind.Article => "Article",
        AiDraftKind.ReportAssessment => "Report assessment",
        AiDraftKind.TitleLine => "Title slide line",
        _ => kind.ToString(),
    };
}
