using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Indicators;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Domain.Observables;

namespace Tide.Application.Search;

/// <summary>An action as the lookups read it: who has it, when it's due, how its hunts went, and the article it's from.</summary>
internal sealed record ActionRow(Guid Id, int Number, string Title, ActionStatus Status, Priority Priority, string TeamName,
    string? AssigneeName, DateOnly? DueDate, bool AnyHits, bool AnyNoHits, bool AnyHunt, string? Description, string? OutcomeNote, string? TicketRef,
    string? TicketUrl, Guid? ArticleId, ActionKind Kind, bool TeamExternal)
{
    public ActionHit Hit(string? snippet) => new(Id, Number, Title, Status, Priority, TeamName, AssigneeName, DueDate,
        AnyHits ? HuntResult.Hits : AnyNoHits ? HuntResult.NoHits : AnyHunt ? HuntResult.NotRun : null, snippet, Kind, ArticleId,
        TeamExternal, TicketRef, TicketUrl);
}

/// <summary>The indicator a lookup is for: its type, its value as stored, and the types it's stored under.</summary>
internal sealed record LookedUp(IndicatorType Type, string Value, List<IndicatorType> Family);

/// <summary>
/// The queries Search's lookups, the editor's Related panel (<see cref="RelatedService"/>) and a lookup's export share:
/// what a search looks up and the articles it lists as its own, the actions raised from a set of articles, and the
/// briefs those articles were on.
/// </summary>
internal static class Lookups
{
    // The longest value an indicator is stored with (AppDbContext). It also keeps a value's LIKE pattern, at most twice as
    // long once escaped, within the 4,000 characters SQL Server takes.
    private const int MaxValueLength = 2000;

    /// <summary>The indicator <paramref name="term"/> (one search term, whole, defanged or not) is looked up as, or null when
    /// it's no indicator a lookup is made for, or longer than any is stored.</summary>
    public static LookedUp? IndicatorOf(string term)
    {
        var live = IocObservable.Refang(term);
        var type = IocObservable.DetectType(live);
        if (type is IndicatorType.Other or IndicatorType.CommandLine) return null;
        var value = IocObservable.Normalize(type, live);
        return value.Length > MaxValueLength ? null : new LookedUp(type, value, FamilyOf(type));
    }

    // The types an indicator detected as this one may be stored under.
    private static List<IndicatorType> FamilyOf(IndicatorType detected) => [.. IocObservable.FamilyTypes(detected), .. AlsoTypedAs(detected)];

    // A term is never detected as a Host or a Process, though an analyst types indicators so: dc01.corp.local reads as a
    // domain and mimikatz.exe as a file name, so those are looked for under either type.
    private static IndicatorType[] AlsoTypedAs(IndicatorType detected) => detected switch
    {
        IndicatorType.Domain => [IndicatorType.Host],
        IndicatorType.FileName => [IndicatorType.Process],
        _ => [],
    };

    /// <summary>
    /// The article indicators that are <paramref name="looked"/> itself (not another on its host): found by their indexed
    /// <see cref="ArticleIndicator.ValueKey"/>, and a row not yet keyed (<see cref="IndicatorKeyFill"/>) by its value, as
    /// before the key was kept.
    /// </summary>
    public static IQueryable<ArticleIndicator> Carrying(IAppDbContext db, LookedUp looked) => Carrying(db.ArticleIndicators, looked);

    /// <summary>The article indicators looked up as <paramref name="detected"/> whose <see cref="ArticleIndicator.ValueKey"/>
    /// is this, for a lookup known by its value's hash alone: a row not yet keyed isn't found.</summary>
    public static IQueryable<ArticleIndicator> Carrying(IAppDbContext db, IndicatorType detected, string valueKey)
    {
        var family = FamilyOf(detected);
        return db.ArticleIndicators.AsNoTracking().Where(i => family.Contains(i.Type) && i.ValueKey == valueKey);
    }

    /// <summary>The action indicators that are <paramref name="looked"/> itself, found as an article's are.</summary>
    public static IQueryable<ActionIndicator> ActionsCarrying(IAppDbContext db, LookedUp looked) => Carrying(db.ActionIndicators, looked);

    private static IQueryable<T> Carrying<T>(IQueryable<T> rows, LookedUp looked) where T : class, IKeyedIndicator
    {
        var (key, exact) = (IndicatorKey.ValueOf(looked.Value), SearchText.Literal(looked.Value));
        return rows.AsNoTracking().Where(i => looked.Family.Contains(i.Type)
            && (i.ValueKey == key || (i.ValueKey == null && EF.Functions.Like(i.Value, exact, SearchText.Escape))));
    }

    /// <summary>
    /// The article indicators of <paramref name="types"/> whose host may be <paramref name="host"/> or under it: those whose
    /// indexed <see cref="ArticleIndicator.HostRev"/> is it or starts with it and a dot (a range of the index), and a row
    /// not yet keyed whose value holds it anywhere. The caller checks each one's host itself (nothing is under an address).
    /// </summary>
    public static IQueryable<ArticleIndicator> OnHost(IAppDbContext db, string host, IndicatorType[] types)
    {
        var near = SearchText.Contains(host);
        var ofType = db.ArticleIndicators.AsNoTracking().Where(i => types.Contains(i.Type));
        if (IndicatorKey.HostRevOf(host) is not { } rev)
            return ofType.Where(i => i.ValueKey == null && EF.Functions.Like(i.Value, near, SearchText.Escape));
        var under = rev + ".";
        return ofType.Where(i => i.HostRev == rev || i.HostRev!.StartsWith(under)
            || (i.ValueKey == null && EF.Functions.Like(i.Value, near, SearchText.Escape)));
    }

    /// <summary>The articles about <paramref name="cveId"/>.</summary>
    public static IQueryable<Guid> About(IAppDbContext db, string cveId) =>
        db.ArticleCves.AsNoTracking().Where(c => c.CveId == cveId).Select(c => c.ArticleId).Distinct();

    /// <summary>
    /// The articles a search for <paramref name="query"/> lists as its lookup's own, all of them: those carrying the
    /// indicator itself, or about the CVE. Null when the search makes no lookup (more than one word, or no indicator).
    /// </summary>
    public static IQueryable<Guid>? ArticlesOf(IAppDbContext db, string? query)
    {
        if (SearchText.OnlyTerm(query) is not { } term) return null;
        if (IocExtractor.NormalizeCve(term) is { } cveId) return About(db, cveId);
        return IndicatorOf(term) is { } looked ? Carrying(db, looked).Select(i => i.ArticleId).Distinct() : null;
    }

    public static Task<List<ActionRow>> ActionRows(IAppDbContext db, IQueryable<ActionItem> q, CancellationToken ct) =>
        q.Select(a => new ActionRow(a.Id, a.Number, a.Title, a.Status, a.Priority, a.Team!.Name, a.AssigneeName, a.DueDate,
                db.HuntQueries.Any(h => h.ActionId == a.Id && h.Result == HuntResult.Hits),
                db.HuntQueries.Any(h => h.ActionId == a.Id && h.Result == HuntResult.NoHits),
                db.HuntQueries.Any(h => h.ActionId == a.Id),
                a.Description, a.OutcomeNote, a.TicketRef, a.TicketUrl, a.ArticleId, a.Kind, a.Team!.IsExternal))
            .ToListAsync(ct);

    /// <summary>
    /// The actions raised from <paramref name="articleIds"/>, and those named by <paramref name="actionIds"/> (the ones
    /// carrying a looked-up indicator themselves), newest first: the first <paramref name="take"/>, and how many in all.
    /// </summary>
    public static async Task<HitList<ActionHit>> ActionsOnAsync(IAppDbContext db, List<Guid> articleIds, List<Guid> actionIds, int take, CancellationToken ct)
    {
        if (articleIds.Count == 0 && actionIds.Count == 0) return HitList<ActionHit>.None;
        var q = db.Actions.AsNoTracking().Where(a => (a.ArticleId != null && articleIds.Contains(a.ArticleId.Value)) || actionIds.Contains(a.Id));
        var rows = await ActionRows(db, q.OrderByDescending(a => a.Number).Take(take + 1), ct);
        var total = rows.Count > take ? await q.CountAsync(ct) : rows.Count;
        return new HitList<ActionHit>(rows.Take(take).Select(r => r.Hit(null)).ToList(), total);
    }

    /// <summary>The briefs each article is on, oldest first, each with whether it was presented (or sent).</summary>
    public static async Task<Dictionary<Guid, IReadOnlyList<LookupBrief>>> BriefsAsync(IAppDbContext db, List<Guid> articleIds, CancellationToken ct) =>
        (await db.BriefItems.AsNoTracking().Where(i => articleIds.Contains(i.ArticleId))
            .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => new { i.ArticleId, b.BriefDate, b.Status }).ToListAsync(ct))
        .GroupBy(d => d.ArticleId).ToDictionary(g => g.Key, g => (IReadOnlyList<LookupBrief>)g
            .GroupBy(d => d.BriefDate).OrderBy(day => day.Key)
            .Select(day => new LookupBrief(day.Key, day.Any(d => d.Status is BriefStatus.Presented or BriefStatus.Sent))).ToList());

    /// <summary>The days of the briefs each article was on, oldest first.</summary>
    public static async Task<Dictionary<Guid, IReadOnlyList<DateOnly>>> BriefDatesAsync(IAppDbContext db, List<Guid> articleIds, CancellationToken ct) =>
        (await db.BriefItems.AsNoTracking().Where(i => articleIds.Contains(i.ArticleId))
            .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => new { i.ArticleId, b.BriefDate }).ToListAsync(ct))
        .GroupBy(d => d.ArticleId).ToDictionary(g => g.Key, g => (IReadOnlyList<DateOnly>)g.Select(d => d.BriefDate).Distinct().Order().ToList());
}
