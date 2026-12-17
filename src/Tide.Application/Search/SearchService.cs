using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Indicators;
using Tide.Application.Intake;
using Tide.Application.Mitre;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Domain.Observables;

namespace Tide.Application.Search;

/// <summary>An article that matched.</summary>
public sealed record ArticleHit(
    Guid Id, string Title, string? SourceName, TlpLevel Tlp, Classification Classification, Priority? Priority,
    ArticleStatus Status, string AuthorName, DateTimeOffset CreatedAtUtc, IReadOnlyList<DateOnly> BriefDates, string? Snippet);

/// <summary>An action that matched, with how its hunts went (null when it has none), its kind and the article it's from.</summary>
public sealed record ActionHit(
    Guid Id, int Number, string Title, ActionStatus Status, Priority Priority, string TeamName, string? AssigneeName,
    DateOnly? DueDate, HuntResult? Hunted, string? Snippet, ActionKind Kind = ActionKind.Other, Guid? ArticleId = null,
    bool TeamExternal = false, string? TicketRef = null, string? TicketUrl = null)
{
    /// <summary>Who has it, in words (<see cref="Actions.HolderLabel"/>); <paramref name="nobody"/> on an internal team's nobody holds.</summary>
    public Actions.HolderLabel Holder(string nobody) => Actions.HolderLabel.Of(AssigneeName, AssigneeName, TeamExternal, TeamName, TicketRef, TicketUrl, nobody);

    public bool IsOpen => !ActionItem.IsClosedStatus(Status);

    /// <summary>A sweep or a hunt: an action that searches logs for indicators.</summary>
    public bool Hunts => Kind is ActionKind.IocSweep or ActionKind.ThreatHunt;
}

/// <summary>A story that matched.</summary>
public sealed record StoryHit(Guid Id, string Name, StoryStatus Status, int Articles, string? Snippet);

/// <summary>
/// Hits of one kind: one page of them, and how many there are in all. With <see cref="AtLeast"/>, <see cref="Total"/> is
/// only a floor: there are more than that, uncounted (the article hits stop counting at <see cref="SearchService.MaxTake"/>).
/// </summary>
public sealed record HitList<T>(IReadOnlyList<T> Items, int Total, bool AtLeast = false)
{
    public static readonly HitList<T> None = new([], 0);

    /// <summary>There are more than this page shows.</summary>
    public bool More => AtLeast || Total > Items.Count;

    /// <summary>There are more than the pages go to (<see cref="SearchService.MaxTake"/>).</summary>
    public bool Beyond => AtLeast || Total > SearchService.MaxTake;
}

/// <summary>
/// Which page of each kind of hit to show, from 1, <see cref="Size"/> hits a page (<see cref="SearchService.MaxHits"/>).
/// With <see cref="LookupOnce"/>, the articles a lookup lists are left out of the article hits (and their count), for a
/// page that shows both and lists each article once.
/// </summary>
public sealed record SearchPages(int Articles = 1, int Actions = 1, int Stories = 1, int Size = SearchService.MaxHits, bool LookupOnce = false)
{
    public static readonly SearchPages First = new();
}

/// <summary>A brief an article is on: its day, and whether it was presented (its meeting was ended, or it was sent).</summary>
public sealed record LookupBrief(DateOnly Day, bool Presented);

/// <summary>
/// An article a lookup found, as its one row shows it: its badges, when it was written, the briefs it's on (oldest
/// first), and the story it belongs to, if any.
/// </summary>
public sealed record LookupArticle(
    Guid Id, string Title, TlpLevel Tlp, Classification Classification, Priority? Priority, ArticleStatus Status,
    DateTimeOffset CreatedAtUtc, IReadOnlyList<LookupBrief> Briefs, SeenStory? Story = null);

/// <summary>
/// An article an indicator is on. <see cref="Related"/> is set when it's a different indicator on the same host (a
/// subdomain, a URL or email address on the domain), not the indicator itself.
/// </summary>
public sealed record Sighting(LookupArticle Article, IndicatorType Type, string Value, string? Note, bool Related)
{
    public Guid ArticleId => Article.Id;
}

/// <summary>Another indicator on an article a lookup found.</summary>
public sealed record SeenIndicator(IndicatorType Type, string Value);

/// <summary>The story an article a lookup found belongs to.</summary>
public sealed record SeenStory(Guid Id, string Name);

/// <summary>
/// What else is on the articles a lookup found (the ones carrying the indicator itself, or about the CVE): their other
/// indicators, CVEs, ATT&amp;CK techniques and stories, the most shared first, at most <see cref="SearchService.MaxSeenWith"/> of each.
/// </summary>
public sealed record SeenWith(
    IReadOnlyList<SeenIndicator> Indicators, IReadOnlyList<string> Cves, IReadOnlyList<string> Techniques, IReadOnlyList<SeenStory> Stories)
{
    public static readonly SeenWith None = new([], [], [], []);

    public bool Any => Indicators.Count + Cves.Count + Techniques.Count + Stories.Count > 0;
}

/// <summary>
/// A lookup's answer in a line: how many articles it's on, the last presented brief any of them was on
/// (<see cref="LastBriefed"/>), the latest brief one is on that hasn't been presented (<see cref="OnBrief"/>), the
/// actions raised (how many in all, and how many of those listed are open) and, for an indicator, how the hunts for it
/// went: hits if any found some, else no hits if any came back clean, else not run when a hunt is waiting or a sweep is
/// open, and null when nothing hunts for it. A CVE has no hunt result: a hunt searches for indicators.
/// <see cref="NewInTriage"/> is how many new items in Triage's inbox name it, for someone who triages; null for anyone
/// else, who can't see them. They're the ones in Triage's New tab, or when every one aged into Older
/// (<see cref="NewInTriageOlder"/>), those there.
/// </summary>
public sealed record LookupSummary(int Articles, DateOnly? LastBriefed, DateOnly? OnBrief, int Actions, int OpenActions, HuntResult? Hunted,
    int? NewInTriage = null, bool NewInTriageOlder = false)
{
    /// <summary>Nothing in TIDE has it: no article, no action, nothing new in Triage. Never said to someone who can't see
    /// Triage, which may have it.</summary>
    public bool Unseen => Articles == 0 && Actions == 0 && NewInTriage == 0;

    public static LookupSummary Of(IReadOnlyCollection<LookupArticle> articles, HitList<ActionHit> actions, bool hunted, int? newInTriage) =>
        Of(articles.Count, [.. articles.SelectMany(a => a.Briefs)], actions, hunted, newInTriage);

    /// <summary>The same, from how many articles there are and every brief they were on (more than are listed).</summary>
    public static LookupSummary Of(int articles, IReadOnlyCollection<LookupBrief> briefs, HitList<ActionHit> actions, bool hunted, int? newInTriage) => new(
        articles,
        Latest(briefs, presented: true),
        Latest(briefs, presented: false),
        actions.Total,
        actions.Items.Count(a => a.IsOpen),
        !hunted ? null
            : actions.Items.Any(a => a.Hunted == HuntResult.Hits) ? HuntResult.Hits
            : actions.Items.Any(a => a.Hunted == HuntResult.NoHits) ? HuntResult.NoHits
            : actions.Items.Any(a => a.Hunted is not null || (a.IsOpen && a.Hunts)) ? HuntResult.NotRun : null,
        newInTriage);

    private static DateOnly? Latest(IEnumerable<LookupBrief> briefs, bool presented) =>
        briefs.Where(b => b.Presented == presented).Select(b => (DateOnly?)b.Day).Max();
}

/// <summary>
/// Where an indicator has been seen, and the actions raised from those articles or carrying it themselves.
/// <see cref="Sweeping"/> are the open sweeps and hunts among them that search for the indicator itself: raised from an
/// article that carries it, or carrying it.
/// </summary>
public sealed record IndicatorLookup(
    IndicatorType Type, string Value, string? Host, HitList<Sighting> Sightings, HitList<ActionHit> Actions,
    IReadOnlyList<ActionHit> Sweeping, SeenWith SeenWith, LookupSummary Summary);

/// <summary>A new item in Triage's inbox that names a looked-up CVE: its id, title, source and when it was published
/// (or fetched, when the feed gave no date).</summary>
public sealed record TriageMention(Guid Id, string Title, string Source, DateTimeOffset At);

/// <summary>What's known about a CVE, the articles about it (newest first), and the actions raised from them.
/// <see cref="InTriage"/> are the newest new items in Triage's inbox naming it (at most <see cref="SearchService.MaxTriageShown"/>),
/// for someone who triages; <see cref="WeRun"/> the Our stack products its record's vendor and product name.</summary>
public sealed record CveLookup(
    string CveId, CveRecord? Record, HitList<LookupArticle> Articles, HitList<ActionHit> Actions, SeenWith SeenWith, LookupSummary Summary,
    IReadOnlyList<TriageMention> InTriage, IReadOnlyList<Stack.StackEntry> WeRun)
{
    /// <summary>The sweeps and hunts among the actions: they searched for the articles' indicators, not for the CVE.</summary>
    public IReadOnlyList<ActionHit> Sweeps => Actions.Items.Where(a => a.Hunts || a.Hunted is not null).ToList();
}

/// <summary>The answer to a search: an indicator or CVE lookup when the query is one, and the text hits. When nothing
/// matches, <see cref="InTriage"/> is how many new items in Triage's inbox Triage's own search box would find for the
/// words (up to <see cref="SearchService.MaxSightings"/>), for someone who triages: feed items aren't searched here until
/// they're promoted. Null otherwise. They're the ones in Triage's New tab, or when every one aged into Older
/// (<see cref="InTriageOlder"/>), those there.</summary>
public sealed record SearchResults(
    string Query, IReadOnlyList<string> Terms, IndicatorLookup? Indicator, CveLookup? Cve,
    HitList<ArticleHit> Articles, HitList<ActionHit> Actions, HitList<StoryHit> Stories, int? InTriage = null, bool InTriageOlder = false)
{
    public bool Empty => Indicator is null && Cve is null && Articles.Items.Count == 0 && Actions.Items.Count == 0 && Stories.Items.Count == 0;
}

/// <summary>
/// Search across articles (every part of one: bullets, indicators, CVEs, techniques, captions), actions and stories,
/// and indicator lookup: paste an IP, domain, URL, hash, email address or CVE and see every article it's on, the
/// indicators on the same host, and what was done about it. Open to the team (it shows every TLP, as the article pages
/// do); Readers have the published archive instead.
/// </summary>
public sealed class SearchService(IAppDbContextFactory dbs, ICurrentUser user, IOptionsMonitor<IntakeOptions>? intake = null, TimeProvider? time = null)
{
    public const int MaxHits = 50;
    public const int MaxSightings = 200;

    /// <summary>How far into one kind of hit the pages go; past it, the search wants narrowing.</summary>
    public const int MaxTake = 1000;

    /// <summary>The most new Triage items a CVE lookup lists; the summary line counts them all.</summary>
    public const int MaxTriageShown = 5;

    /// <summary>The most of each kind (indicators, CVEs, techniques, stories) a lookup's "Seen with" names.</summary>
    public const int MaxSeenWith = 12;

    // The newest articles "Seen with" reads, and the most rows of each kind it reads from them.
    private const int SeenWithArticles = 50, SeenWithRows = 2000;

    public Task<SearchResults> SearchAsync(string? query, CancellationToken ct = default) => SearchAsync(query, SearchPages.First, ct);

    public async Task<SearchResults> SearchAsync(string? query, SearchPages pages, CancellationToken ct = default)
    {
        if (!user.Has(Permission.ReadTeamEdition)) throw new ForbiddenException("Search is open to the team.");
        var q = (query ?? "").Trim();
        var terms = SearchText.Terms(q);
        if (terms.Count == 0) return new SearchResults(q, terms, null, null, HitList<ArticleHit>.None, HitList<ActionHit>.None, HitList<StoryHit>.None);

        await using var db = await dbs.CreateAsync(ct);
        IndicatorLookup? indicator = null;
        CveLookup? cve = null;
        if (terms.Count == 1)
        {
            // Triage's inbox is only for those who triage (who write articles); anyone else is told nothing of it.
            var triages = user.Has(Permission.WriteArticles);
            if (IocExtractor.NormalizeCve(terms[0]) is { } cveId) cve = await CveAsync(db, cveId, triages, ct);
            else indicator = await IndicatorAsync(db, terms[0], triages, ct);
        }
        // A lone digit is an action's number; as text it would match nearly everything, so only actions are looked in.
        var numberOnly = terms is [{ Length: 1 }];
        List<Guid> listed = !pages.LookupOnce ? []
            : (indicator?.Sightings.Items.Select(s => s.ArticleId) ?? cve?.Articles.Items.Select(a => a.Id) ?? []).Distinct().ToList();
        var results = new SearchResults(q, terms, indicator, cve,
            numberOnly ? HitList<ArticleHit>.None : await ArticlesAsync(db, terms, listed, Skip(pages.Articles, pages.Size), Size(pages.Size), ct),
            await ActionsAsync(db, terms, Skip(pages.Actions, pages.Size), Size(pages.Size), ct),
            numberOnly ? HitList<StoryHit>.None : await StoriesAsync(db, terms, Skip(pages.Stories, pages.Size), Size(pages.Size), ct));
        // Nothing here: the words may be on an item not yet promoted. Counted only then, and only for someone who triages.
        if (!results.Empty || numberOnly || !user.Has(Permission.WriteArticles)) return results;
        // The new items Triage's search box finds for the same words: the whole text in the title or the CVEs
        // (IntakeService.InboxPageAsync), so its link to Triage shows the same items.
        var p = SearchText.Contains(q);
        var (inTriage, older, _) = await InTriageAsync(db, i => EF.Functions.Like(i.Title, p, SearchText.Escape) || EF.Functions.Like(i.Cves!, p, SearchText.Escape), ct);
        return results with { InTriage = inTriage, InTriageOlder = older };
    }

    // How many new items in Triage's inbox (of a source still read) match, up to MaxSightings, as its tabs split them: those
    // in New, or when every one aged into Older (IntakeOptions.AgeDays), those in Older and true, so a link to Triage
    // opens the tab that has them. Aged are the matching items in Older, so a list can show the same tab's items.
    private async Task<(int Count, bool Older, HashSet<Guid> Aged)> InTriageAsync(IAppDbContext db, Expression<Func<FeedItem, bool>> match, CancellationToken ct)
    {
        var q = NewInTriage(db).Where(match);
        var cutoff = IntakeService.AgeCutoff((time ?? TimeProvider.System).GetUtcNow(), (intake?.CurrentValue ?? new IntakeOptions()).AgeDays);
        var aged = await IntakeService.AgedAmongAsync(db, q, cutoff, ct);
        var inNew = await q.CountAsync(ct) - aged.Count;
        return inNew > 0 || aged.Count == 0 ? (Math.Min(inNew, MaxSightings), false, aged) : (Math.Min(aged.Count, MaxSightings), true, aged);
    }

    // Triage's inbox: new items of a source still read.
    private static IQueryable<FeedItem> NewInTriage(IAppDbContext db) =>
        db.FeedItems.AsNoTracking().Where(i => i.Status == FeedItemStatus.New && !i.Source!.IsRetired);

    private static int Size(int size) => Math.Clamp(size, 1, MaxHits);

    // Up to this many articles whose search text isn't current are matched part by part by their ids; more, by the filter.
    private const int StaleById = 500;

    // The hits before a page: none for the first, and never past MaxTake (a page there shows the last that fits).
    private static int Skip(int page, int size) => Math.Clamp((page - 1) * Size(size), 0, Math.Max(0, MaxTake - Size(size)));

    // ---- Text search ----

    private static async Task<HitList<ArticleHit>> ArticlesAsync(IAppDbContext db, IReadOnlyList<string> terms, List<Guid> except, int skip, int take, CancellationToken ct)
    {
        IQueryable<Article> all = db.Articles.AsNoTracking();
        if (except.Count > 0) all = all.Where(a => !except.Contains(a.Id));
        // Two queries, joined: the articles whose search text is current, matched by one LIKE on it; and the few whose
        // text isn't (a save marked it, or it isn't built yet), matched part by part. Which are the few is read first, by
        // id: left to the plan, SQL Server can match the parts of every article before it filters to the few (it did on a
        // 4-core server). None, the usual case, leaves out the part-by-part query; very many (after an upgrade, until the
        // rebuild catches up) are matched by the filter itself. The few are still held to that filter: the rebuild job may
        // bring one up to date between the two reads, and it's then matched by its text alone, not counted twice.
        var indexed = all.Where(ArticleSearchIndex.Current);
        var stale = await all.Where(ArticleSearchIndex.Stale).Select(a => a.Id).OrderBy(id => id).Take(StaleById + 1).ToListAsync(ct);
        var scanned = stale.Count == 0 ? null
            : (stale.Count <= StaleById ? all.Where(a => stale.Contains(a.Id)) : all).Where(ArticleSearchIndex.Stale);
        var adversaryTags = db.ArticleAdversaries;
        foreach (var term in terms)
        {
            // A term that names ATT&CK techniques ("phishing", "T1566") also finds the articles tagged with them.
            var techniques = term.Length >= 4 ? AttackCatalog.Search(term, 30).Select(t => t.Id).ToArray() : [];
            Expression<Func<Article, bool>>? tagged = techniques.Length == 0 ? null : a => a.Techniques.Any(t => techniques.Contains(t.TechniqueId));
            // So do the adversary profiles it's tagged with, by any of their names (the threat actors it's about): the
            // profiles are a short list, matched first, and an article then by its tags' ids.
            var profiles = await db.Adversaries.AsNoTracking()
                .Where(AnyForm<Adversary>((x, p) => EF.Functions.Like(x.Name, p, SearchText.Escape) || EF.Functions.Like(x.Aliases!, p, SearchText.Escape), term))
                .Select(x => x.Id).ToListAsync(ct);
            Expression<Func<Article, bool>>? profiled = profiles.Count == 0 ? null : a => adversaryTags.Any(t => t.ArticleId == a.Id && profiles.Contains(t.AdversaryId));
            // A term holding the parts' separator could match across two parts in the text: matched part by part instead.
            indexed = indexed.Where(term.Contains(ArticleSearchRow.Separator) ? AnyForm(PartsMatch, term, tagged, profiled) : AnyForm(TextMatch, term, tagged, profiled));
            scanned = scanned?.Where(AnyForm(PartsMatch, term, tagged, profiled));
        }
        var q = scanned is null ? indexed : indexed.Concat(scanned);
        // Title matches first, among the newest MaxTake matches: the same ones whichever page is asked for (and in the same order: ties by id), so a later
        // page neither repeats nor skips what an earlier one ranked differently. Only ids and titles: cheap at this size.
        // The match is a scan of every article, so it runs once: one more than MaxTake says there are more than the pages
        // go to ("1,000+"), and up to MaxTake the rows read are the count, with no second scan to count them.
        var candidates = await q.OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Id).Take(MaxTake + 1)
            .Select(a => new { a.Id, a.Title }).ToListAsync(ct);
        var capped = candidates.Count > MaxTake;
        if (capped) candidates.RemoveAt(MaxTake);
        var total = candidates.Count;
        var forms = SearchText.AllForms(terms);
        var picked = candidates
            .OrderByDescending(c => forms.Any(f => c.Title.Contains(f, StringComparison.OrdinalIgnoreCase)))
            .Skip(skip).Take(take).Select(c => c.Id).ToList();
        var rows = await db.Articles.AsNoTracking().Where(a => picked.Contains(a.Id))
            .Include(a => a.Bullets).Include(a => a.Indicators).Include(a => a.Screenshots)
            .AsSplitQuery().ToListAsync(ct);
        var dates = await Lookups.BriefDatesAsync(db, picked, ct);
        var actors = await Adversaries.AdversaryService.ActorNamesAsync(db, rows.Select(a => (a.Id, a.Actors)).ToList(), ct);
        var byId = rows.ToDictionary(a => a.Id);
        // An indicator goes in as pages show it (defanged), so a snippet never carries a live link. An article deleted
        // since its match was found is left out.
        var hits = picked.Where(byId.ContainsKey).Select(id => byId[id]).Select(a => new ArticleHit(a.Id, a.Title, a.SourceName, a.Tlp, a.Classification,
            a.Priority, a.Status, a.AuthorName, a.CreatedAtUtc, dates.GetValueOrDefault(a.Id) ?? [],
            SearchText.Snippet(
                new[] { a.Bluf, a.WhyItMatters, a.RecommendedActions }
                    .Concat(a.Bullets.OrderBy(b => b.SortOrder).Select(b => b.Text))
                    .Concat(a.Indicators.SelectMany(i => new[] { IndicatorLabels.Shown(i.Type, i.Value), i.Note }))
                    .Concat(a.Screenshots.Select(s => s.Caption))
                    .Append(string.Join(", ", actors[a.Id])).Append(a.Sectors),
                forms, a.Bluf))).ToList();
        return new HitList<ArticleHit>(hits, total, capped);
    }

    private static async Task<HitList<ActionHit>> ActionsAsync(IAppDbContext db, IReadOnlyList<string> terms, int skip, int take, CancellationToken ct)
    {
        IQueryable<ActionItem> q = db.Actions.AsNoTracking();
        foreach (var term in terms)
        {
            if (term.Length == 1)
            {
                // A lone digit: that action alone, not every action with the digit somewhere in its words.
                var only = SearchText.ActionNumber(term);
                q = q.Where(a => a.Number == only);
                continue;
            }
            Expression<Func<ActionItem, bool>>? numbered = SearchText.ActionNumber(term) is { } n ? a => a.Number == n : null;
            q = q.Where(AnyForm<ActionItem>((a, p) =>
                EF.Functions.Like(a.Title, p, SearchText.Escape) || EF.Functions.Like(a.Description!, p, SearchText.Escape)
                || EF.Functions.Like(a.OutcomeNote!, p, SearchText.Escape) || EF.Functions.Like(a.TicketRef!, p, SearchText.Escape)
                || EF.Functions.Like(a.AssigneeName!, p, SearchText.Escape)
                || db.ActionComments.Any(c => c.ActionId == a.Id && EF.Functions.Like(c.Text, p, SearchText.Escape)), term, numbered));
        }
        var total = await q.CountAsync(ct);
        var rows = await Lookups.ActionRows(db, q.OrderBy(a => ActionItem.ClosedStatuses.Contains(a.Status)).ThenByDescending(a => a.Number).Skip(skip).Take(take), ct);
        var forms = SearchText.AllForms(terms);
        var comments = await CommentsAsync(db, rows.Select(r => r.Id).ToList(), ct);
        var hits = rows.Select(r => r.Hit(SearchText.Snippet(
            new[] { r.Description, r.OutcomeNote, r.TicketRef }.Concat(comments.GetValueOrDefault(r.Id) ?? []), forms, r.Description))).ToList();
        return new HitList<ActionHit>(hits, total);
    }

    private static async Task<HitList<StoryHit>> StoriesAsync(IAppDbContext db, IReadOnlyList<string> terms, int skip, int take, CancellationToken ct)
    {
        IQueryable<Story> q = db.Stories.AsNoTracking();
        foreach (var term in terms)
            q = q.Where(AnyForm<Story>((s, p) => EF.Functions.Like(s.Name, p, SearchText.Escape) || EF.Functions.Like(s.Summary!, p, SearchText.Escape), term));
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(s => s.Status).ThenByDescending(s => s.CreatedAtUtc).ThenBy(s => s.Id).Skip(skip).Take(take)
            .Select(s => new { s.Id, s.Name, s.Status, s.Summary, Articles = db.Articles.Count(a => a.StoryId == s.Id) })
            .ToListAsync(ct);
        var forms = SearchText.AllForms(terms);
        var hits = rows.Select(s => new StoryHit(s.Id, s.Name, s.Status, s.Articles, SearchText.Snippet([s.Summary], forms, s.Summary))).ToList();
        return new HitList<StoryHit>(hits, total);
    }

    // ---- Lookup ----

    private static async Task<IndicatorLookup?> IndicatorAsync(IAppDbContext db, string term, bool triages, CancellationToken ct)
    {
        if (Lookups.IndicatorOf(term) is not { } looked) return null;
        var (type, value, family) = looked;
        var matching = Lookups.Carrying(db, looked);
        // Every article carrying it, as a CVE's are: the first line counts them all, and the actions and briefs are of
        // them all. The list reads the rows of the newest MaxSightings only.
        var own = await matching.Select(i => new { i.Id, i.ArticleId }).ToListAsync(ct);
        var onIds = own.Select(i => i.ArticleId).Distinct().ToList();
        var listedIds = onIds.Count <= MaxSightings ? onIds : await db.Articles.AsNoTracking().Where(a => onIds.Contains(a.Id))
            .OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Id).Select(a => a.Id).Take(MaxSightings).ToListAsync(ct);
        var rows = await matching.Where(i => listedIds.Contains(i.ArticleId)).ToListAsync(ct);

        // The same host under another indicator: a subdomain, a URL or email address on the domain, the domain of a URL.
        var host = IndicatorKey.HostOf(type, value);
        var related = new List<ArticleIndicator>();
        if (host is not null)
        {
            var hostTypes = new[] { IndicatorType.Domain, IndicatorType.Url, IndicatorType.EmailAddress, IndicatorType.IpAddress };
            var seen = own.Select(i => i.Id).ToHashSet();
            related = (await Lookups.OnHost(db, host, hostTypes)
                    .OrderBy(i => i.Id).Take(MaxSightings * 3).ToListAsync(ct))
                .Where(i => !seen.Contains(i.Id) && IndicatorKey.HostOf(i.Type, i.Value) is { } h && SearchText.SameOrUnder(h, host))
                .ToList();
        }

        var all = rows.Select(r => (Row: r, Related: false)).Concat(related.Select(r => (Row: r, Related: true))).ToList();
        var shownIds = all.Select(x => x.Row.ArticleId).Distinct().ToList();
        var articles = (await LookupArticlesAsync(db, db.Articles.AsNoTracking().Where(a => shownIds.Contains(a.Id)), ct)).ToDictionary(a => a.Id);
        var sightings = all.Where(x => articles.ContainsKey(x.Row.ArticleId))
            .Select(x => (x, a: articles[x.Row.ArticleId]))
            .OrderBy(t => t.x.Related).ThenByDescending(t => t.a.CreatedAtUtc).ThenBy(t => t.x.Row.Value, StringComparer.OrdinalIgnoreCase)
            .Select(t => new Sighting(t.a, t.x.Row.Type, t.x.Row.Value, t.x.Row.Note, t.x.Related))
            .ToList();
        // The listed articles carrying the indicator itself, newest first: what "Seen with" reads.
        var on = sightings.Where(s => !s.Related).Select(s => s.Article).DistinctBy(a => a.Id).ToList();

        // An action can carry indicators of its own (one raised with no article): it's on this one too.
        var carrying = await Lookups.ActionsCarrying(db, looked)
            .Select(i => i.ActionId).Distinct().OrderBy(id => id).Take(MaxHits).ToListAsync(ct);
        var articleIds = onIds.Union(related.Select(r => r.ArticleId)).ToList();
        var actions = await Lookups.ActionsOnAsync(db, articleIds, carrying, MaxHits, ct);
        var onSet = onIds.ToHashSet();
        var sweeping = actions.Items
            .Where(a => a.IsOpen && a.Hunts && (carrying.Contains(a.Id) || a.ArticleId is { } id && onSet.Contains(id)))
            .ToList();
        // The first line counts what was done about the indicator itself, as Sweeping does: a sweep raised from an article
        // on a related host searched for that host, not this one. The list below it still names them all.
        var itself = onIds.Count == articleIds.Count ? actions : await Lookups.ActionsOnAsync(db, onIds, carrying, MaxHits, ct);
        IReadOnlyCollection<LookupBrief> briefs = onIds.Count > on.Count
            ? [.. (await Lookups.BriefsAsync(db, onIds, ct)).Values.SelectMany(b => b)]
            : [.. on.SelectMany(a => a.Briefs)];
        var seenWith = await SeenWithAsync(db, on, i => family.Contains(i.Type) && string.Equals(i.Value, value, StringComparison.OrdinalIgnoreCase), null, ct);
        return new IndicatorLookup(type, value, host,
            new HitList<Sighting>(sightings.Take(MaxSightings).ToList(), sightings.Count + own.Count - rows.Count),
            // Triage keeps no indicators of an item's own (it reads CVEs from a title and summary, not indicators), so for
            // someone who triages there are none there to count.
            actions, sweeping, seenWith, LookupSummary.Of(onIds.Count, briefs, itself, hunted: true, triages ? 0 : null));
    }

    private async Task<CveLookup> CveAsync(IAppDbContext db, string cveId, bool triages, CancellationToken ct)
    {
        var record = await db.CveRecords.AsNoTracking().FirstOrDefaultAsync(c => c.CveId == cveId, ct);
        var articleIds = await Lookups.About(db, cveId).ToListAsync(ct);
        List<LookupArticle> newest = articleIds.Count == 0 ? [] : await LookupArticlesAsync(db,
            db.Articles.AsNoTracking().Where(a => articleIds.Contains(a.Id)).OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Id).Take(MaxSightings), ct);
        var actions = await Lookups.ActionsOnAsync(db, articleIds, [], MaxHits, ct);
        // The first line counts every article about it, and when any was briefed, though the list shows the newest only.
        IReadOnlyCollection<LookupBrief> briefs = articleIds.Count > newest.Count
            ? [.. (await Lookups.BriefsAsync(db, articleIds, ct)).Values.SelectMany(b => b)]
            : [.. newest.SelectMany(a => a.Briefs)];
        var summary = LookupSummary.Of(articleIds.Count, briefs, actions, hunted: false, null);
        List<TriageMention> inTriage = [];
        if (triages)
        {
            // Triage's new items whose CVEs name it. Their CVEs are a comma-separated list: the id is matched whole,
            // between commas, so a longer id that starts with this one isn't counted.
            var p = SearchText.Contains("," + cveId + ",");
            Expression<Func<FeedItem, bool>> names = i => EF.Functions.Like("," + i.Cves + ",", p, SearchText.Escape);
            var (count, older, aged) = await InTriageAsync(db, names, ct);
            summary = summary with { NewInTriage = count, NewInTriageOlder = older };
            // The items of the tab the count is of: those still in New, or when every one aged, those in Older.
            if (count > 0)
                inTriage = await (older ? NewInTriage(db).Where(i => aged.Contains(i.Id)) : NewInTriage(db).Where(i => !aged.Contains(i.Id))).Where(names).OrderByDescending(i => i.PublishedAtUtc ?? i.FetchedAtUtc).ThenBy(i => i.Id)
                    .Take(MaxTriageShown).Select(i => new TriageMention(i.Id, i.Title, i.Source!.Name, i.PublishedAtUtc ?? i.FetchedAtUtc)).ToListAsync(ct);
        }
        return new CveLookup(cveId, record, new HitList<LookupArticle>(newest, articleIds.Count), actions,
            await SeenWithAsync(db, newest, null, cveId, ct), summary, inTriage, await WeRunAsync(db, record, ct));
    }

    // The Our stack products in use that the CVE record's vendor and product name, matched as Triage matches an item's
    // title (StackService.MatchAll): "microsoft windows_server_2022" names a product called "Windows". None without them.
    private static async Task<IReadOnlyList<Stack.StackEntry>> WeRunAsync(IAppDbContext db, CveRecord? record, CancellationToken ct) =>
        record is null || (record.Vendor is null && record.Product is null) ? []
            : Stack.StackService.MatchAll(await Stack.StackService.EntriesAsync(db, ct), $"{record.Vendor} {record.Product}", null);

    // The articles of <paramref name="q"/> as a lookup lists them, in its order.
    private static async Task<List<LookupArticle>> LookupArticlesAsync(IAppDbContext db, IQueryable<Article> q, CancellationToken ct)
    {
        var rows = await q.Select(a => new
        {
            a.Id, a.Title, a.Tlp, a.Classification, a.Priority, a.Status, a.CreatedAtUtc, a.StoryId,
            StoryName = db.Stories.Where(s => s.Id == a.StoryId).Select(s => s.Name).FirstOrDefault(),
        }).ToListAsync(ct);
        var dates = await Lookups.BriefsAsync(db, rows.Select(a => a.Id).ToList(), ct);
        return rows.Select(a => new LookupArticle(a.Id, a.Title, a.Tlp, a.Classification, a.Priority, a.Status, a.CreatedAtUtc,
            dates.GetValueOrDefault(a.Id) ?? [], a.StoryId is { } story && a.StoryName is { } name ? new SeenStory(story, name) : null)).ToList();
    }

    /// <summary>
    /// What else is on <paramref name="articles"/> (newest first; the newest <see cref="SeenWithArticles"/> are read): one
    /// query each for their indicators, CVEs and techniques, whatever their number. The value looked up is left out
    /// (<paramref name="lookedUp"/>, <paramref name="cveId"/>).
    /// </summary>
    private static async Task<SeenWith> SeenWithAsync(IAppDbContext db, IReadOnlyList<LookupArticle> articles,
        Func<SeenIndicator, bool>? lookedUp, string? cveId, CancellationToken ct)
    {
        var read = articles.Take(SeenWithArticles).ToList();
        if (read.Count == 0) return SeenWith.None;
        var ids = read.Select(a => a.Id).ToList();
        var indicators = (await db.ArticleIndicators.AsNoTracking().Where(i => ids.Contains(i.ArticleId))
                .OrderBy(i => i.ArticleId).ThenBy(i => i.Id).Select(i => new { i.Type, i.Value }).Take(SeenWithRows).ToListAsync(ct))
            .Select(i => new SeenIndicator(i.Type, i.Value.Trim()))
            .Where(i => i.Value.Length > 0 && lookedUp?.Invoke(i) != true);
        var cves = (await db.ArticleCves.AsNoTracking().Where(c => ids.Contains(c.ArticleId)).OrderBy(c => c.ArticleId).ThenBy(c => c.CveId).Select(c => c.CveId).Take(SeenWithRows).ToListAsync(ct))
            .Where(c => c != cveId);
        var techniques = await db.ArticleTechniques.AsNoTracking().Where(t => ids.Contains(t.ArticleId)).OrderBy(t => t.ArticleId).ThenBy(t => t.TechniqueId).Select(t => t.TechniqueId).Take(SeenWithRows).ToListAsync(ct);
        return new SeenWith(
            MostShared(indicators, i => (i.Type, i.Value.ToLowerInvariant()), i => i.Value),
            MostShared(cves, c => c, c => c),
            MostShared(techniques, t => t, t => t),
            MostShared(read.Select(a => a.Story).OfType<SeenStory>(), s => s.Id, s => s.Name));
    }

    // Each of <paramref name="items"/> once, those on the most articles first, then by name: the first MaxSeenWith.
    private static List<T> MostShared<T, TKey>(IEnumerable<T> items, Func<T, TKey> key, Func<T, string> name) => items
        .GroupBy(key).OrderByDescending(g => g.Count()).ThenBy(g => name(g.First()), StringComparer.OrdinalIgnoreCase)
        .Take(MaxSeenWith).Select(g => g.First()).ToList();

    // ---- Shared ----

    private static async Task<Dictionary<Guid, List<string>>> CommentsAsync(IAppDbContext db, List<Guid> actionIds, CancellationToken ct) =>
        (await db.ActionComments.AsNoTracking().Where(c => actionIds.Contains(c.ActionId)).OrderBy(c => c.AtUtc)
            .Select(c => new { c.ActionId, c.Text }).ToListAsync(ct))
        .GroupBy(c => c.ActionId).ToDictionary(g => g.Key, g => g.Select(c => c.Text).ToList());

    // Every part of an article a search reads, matched one by one: what its search text (ArticleSearchRow) holds.
    private static readonly Expression<Func<Article, string, bool>> PartsMatch = (a, p) =>
        EF.Functions.Like(a.Title, p, SearchText.Escape) || EF.Functions.Like(a.Bluf, p, SearchText.Escape)
        || EF.Functions.Like(a.WhyItMatters!, p, SearchText.Escape) || EF.Functions.Like(a.RecommendedActions!, p, SearchText.Escape)
        || EF.Functions.Like(a.Actors!, p, SearchText.Escape) || EF.Functions.Like(a.Sectors!, p, SearchText.Escape)
        || EF.Functions.Like(a.SourceName!, p, SearchText.Escape)
        || a.Bullets.Any(b => EF.Functions.Like(b.Text, p, SearchText.Escape))
        || a.Indicators.Any(i => EF.Functions.Like(i.Value, p, SearchText.Escape) || EF.Functions.Like(i.Note!, p, SearchText.Escape))
        || a.Cves.Any(c => EF.Functions.Like(c.CveId, p, SearchText.Escape))
        || a.Techniques.Any(t => EF.Functions.Like(t.TechniqueId, p, SearchText.Escape))
        || a.Screenshots.Any(s => EF.Functions.Like(s.Caption!, p, SearchText.Escape));

    // An article whose search text is current: one LIKE on it stands for every part's (the parts are apart in it by a
    // character no term holds, so a term can't match across two).
    private static readonly Expression<Func<Article, string, bool>> TextMatch = (a, p) => EF.Functions.Like(a.SearchRow!.Text, p, SearchText.Escape);

    /// <summary>
    /// <paramref name="match"/> (an entity and a LIKE pattern) for any of <paramref name="term"/>'s forms, or
    /// <paramref name="extra"/>. Each pattern goes in as a query parameter.
    /// </summary>
    private static Expression<Func<T, bool>> AnyForm<T>(Expression<Func<T, string, bool>> match, string term, params Expression<Func<T, bool>>?[] extras)
    {
        var entity = match.Parameters[0];
        Expression? body = null;
        foreach (var form in SearchText.Forms(term))
        {
            var pattern = Expression.Property(Expression.Constant(new Pattern(SearchText.Contains(form))), nameof(Pattern.Value));
            var one = new Swap(match.Parameters[1], pattern).Visit(match.Body);
            body = body is null ? one : Expression.OrElse(body, one);
        }
        foreach (var extra in extras.OfType<Expression<Func<T, bool>>>())
            body = Expression.OrElse(body!, new Swap(extra.Parameters[0], entity).Visit(extra.Body));
        return Expression.Lambda<Func<T, bool>>(body!, entity);
    }

    private sealed record Pattern(string Value);

    private sealed class Swap(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
