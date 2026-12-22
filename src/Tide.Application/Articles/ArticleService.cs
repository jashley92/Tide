using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Application.Files;
using Tide.Application.Indicators;
using Tide.Application.Mitre;
using Tide.Application.Org;
using Tide.Application.Search;
using Tide.Application.Security;
using Tide.Domain.Common;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Domain.Observables;

namespace Tide.Application.Articles;

/// <summary>
/// A row on the article list. <paramref name="MatchedTechniques"/> are the article's techniques an ATT&amp;CK filter
/// listed it for (<see cref="ArticleFilter.MatchingTechniques"/>): none without one.
/// </summary>
public sealed record ArticleSummary(
    Guid Id, string Title, string? SourceName, TlpLevel Tlp, Classification Classification, Priority? Priority,
    ArticleStatus Status, string AuthorName, DateTimeOffset CreatedAtUtc, DateTimeOffset? ModifiedAtUtc, int Screenshots,
    IReadOnlyList<DateOnly> BriefDates, IReadOnlyList<string> MatchedTechniques);

/// <summary>What deleting an article would do: why it can't be (it's part of the record), or null and the days of the
/// briefs it would come off, oldest first.</summary>
public sealed record ArticleDeletion(string? Kept, IReadOnlyList<DateOnly> Briefs);

/// <summary>Someone who has written articles, as the list's By … filter offers them: their id, name and how many.</summary>
public sealed record ArticleAuthor(string Id, string Name, int Articles);

/// <summary>A page of the article list, and how many articles match in all.</summary>
public sealed record ArticlePage(IReadOnlyList<ArticleSummary> Rows, int Total);

/// <summary>What the article list sorts by; ties go newest first.</summary>
public enum ArticleSort { Written, Title, Status, Tlp }

/// <summary>Thrown when a save was made from a copy someone else has since changed.</summary>
public sealed class StaleEditException(string message) : Exception(message);

/// <summary>Writing and reading articles: the analyst's write-ups that briefs are built from.</summary>
public sealed class ArticleService(IAppDbContextFactory dbs, ICurrentUser user, ScreenshotService screenshots, OrgClock clock,
    Settings.DistributionSettings distribution, IOptionsMonitor<Intake.IntakeOptions> intake)
{
    public const int MaxTitle = 300;
    public const int MaxBluf = 600;
    public const int MaxBullet = 2000;
    public const int MaxLongText = 8000;

    /// <summary>The most a paste box takes: text searched for indicators, lines turned into bullets, an assistant's answer.
    /// As long as the longest query TIDE writes (HuntQuery.MaxText): a vendor's IOC appendix of thousands of lines fits.
    /// Program.cs sizes what the browser may send in one message for it.</summary>
    public const int MaxPaste = 200_000;

    public async Task<IReadOnlyList<ArticleSummary>> ListAsync(string? search = null, ArticleStatus? status = null,
        int take = 200, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await SummariesAsync(db, Matching(db, search, status).OrderByDescending(a => a.CreatedAtUtc).Take(take), ct);
    }

    /// <summary>
    /// The first CVE, else the first indicator, on the newest of the <paramref name="newest"/> articles at or under
    /// <paramref name="ceiling"/> that has one; null when none has. One query; nothing above the ceiling is read.
    /// </summary>
    public async Task<string?> FirstLookupAsync(TlpLevel ceiling, int newest, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var values = await Matching(db, null, null).Where(a => Tlp.Within(a.Tlp, ceiling)).OrderByDescending(a => a.CreatedAtUtc).Take(newest)
            // First as the article lists them (its editor's order), so the same one is picked every time.
            .Select(a => a.Cves.OrderBy(c => c.CveId).Select(c => c.CveId).FirstOrDefault()
                         ?? a.Indicators.OrderBy(i => i.Type).ThenBy(i => i.Value).Select(i => i.Value).FirstOrDefault())
            .ToListAsync(ct);
        return values.FirstOrDefault(v => v is not null);
    }

    /// <summary>
    /// The first <paramref name="take"/> articles matching <paramref name="search"/> and <paramref name="status"/> in
    /// <paramref name="sort"/>'s order, and how many match in all.
    /// </summary>
    public Task<ArticlePage> PageAsync(string? search, ArticleStatus? status, ArticleSort sort, bool descending, int take,
        CancellationToken ct = default) =>
        PageAsync(new ArticleFilter { Search = search, Status = status }, sort, descending, take, ct: ct);

    /// <summary>
    /// <paramref name="take"/> articles matching <paramref name="filter"/> in <paramref name="sort"/>'s order, after the
    /// first <paramref name="skip"/>, and how many match in all: a page of the article list.
    /// </summary>
    public async Task<ArticlePage> PageAsync(ArticleFilter filter, ArticleSort sort, bool descending, int take, int skip = 0,
        CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var q = Narrowed(db, Matching(db, filter.Search, filter.Status), filter);
        var total = await q.CountAsync(ct);
        // Titles ignoring case, as SQL Server's collation compares them and the other lists sort: SQLite's own order is
        // case-sensitive, which put every lower-case title after the last capital one. ToLower runs in the database (lower(),
        // LOWER()), never in .NET, so the server's culture doesn't apply (on SQLite, accents sort as NameOrder.Compare puts
        // them); EF doesn't translate ToLowerInvariant.
#pragma warning disable CA1304, CA1311
        IOrderedQueryable<Article> ordered = (sort, descending) switch
        {
            (ArticleSort.Title, false) => q.OrderBy(a => a.Title.ToLower()),
            (ArticleSort.Title, true) => q.OrderByDescending(a => a.Title.ToLower()),
            (ArticleSort.Status, false) => q.OrderBy(a => a.Status),
            (ArticleSort.Status, true) => q.OrderByDescending(a => a.Status),
            (ArticleSort.Tlp, false) => q.OrderBy(a => a.Tlp),
            (ArticleSort.Tlp, true) => q.OrderByDescending(a => a.Tlp),
            (_, false) => q.OrderBy(a => a.CreatedAtUtc),
            _ => q.OrderByDescending(a => a.CreatedAtUtc),
        };
#pragma warning restore CA1304, CA1311
        if (sort != ArticleSort.Written) ordered = ordered.ThenByDescending(a => a.CreatedAtUtc);
        return new ArticlePage(await SummariesAsync(db, ordered.ThenBy(a => a.Id).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, MaxPage)), ct, filter), total);
    }

    /// <summary>The most one page of the article list holds.</summary>
    public const int MaxPage = 1000;

    /// <summary>
    /// Everyone who has written an article, by name, with how many: the list's By … choices. A person whose name has
    /// changed is listed once, by the name on most of their articles.
    /// </summary>
    public async Task<IReadOnlyList<ArticleAuthor>> AuthorsAsync(CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var names = await db.Articles.AsNoTracking().GroupBy(a => new { a.AuthorId, a.AuthorName })
            .Select(g => new { g.Key.AuthorId, g.Key.AuthorName, Count = g.Count() }).ToListAsync(ct);
        return names.GroupBy(n => n.AuthorId)
            .Select(g => new ArticleAuthor(g.Key, g.OrderByDescending(n => n.Count).ThenBy(n => n.AuthorName, StringComparer.Ordinal).First().AuthorName, g.Sum(n => n.Count)))
            .OrderBy(a => a.Name, Comparer<string>.Create(NameOrder.Compare)).ToList();
    }

    /// <summary>
    /// The articles that are <paramref name="userId"/>'s, for Mine: whose an article is, in one place. That's who is
    /// writing it now (ADR 0031), so a draft handed to a colleague is theirs to finish and leaves its author's Mine. The
    /// migration gave every older article its author as writer; a row with no writer still reads as its author's
    /// (<see cref="Article.CurrentWriterId"/>, which the database can't read). By … still credits the author.
    /// </summary>
    private static IQueryable<Article> Whose(IQueryable<Article> q, string userId) => q.Where(a => (a.WriterId ?? a.AuthorId) == userId);

    // The filters past the words and status, each as the trends report counts it (TrendsService.ReportAsync).
    private IQueryable<Article> Narrowed(IAppDbContext db, IQueryable<Article> q, ArticleFilter f)
    {
        // Mine is the signed-in person's, read here rather than from the page; By … is one person's by id, and an id
        // nobody has lists nothing.
        if (f.Author == ArticleFilter.Me) q = Whose(q, user.UserId);
        else if (f.Author is { } author) q = q.Where(a => a.AuthorId == author);
        if (f.From is not null || f.To is not null)
        {
            // Counted on its first brief's day, else (never briefed, not a draft) the local day it was written.
            var from = f.From ?? DateOnly.MinValue;
            var to = f.To ?? DateOnly.MaxValue;
            var start = f.From is { } d1 ? clock.StartOfDay(d1) : DateTimeOffset.MinValue;
            var end = f.To is { } d2 && d2 < DateOnly.MaxValue ? clock.StartOfDay(d2.AddDays(1)) : DateTimeOffset.MaxValue;
            // Each test starts from the article's brief items (indexed by article) and reads the brief's date from there.
            // Starting from Briefs instead made SQLite scan every brief for every article: seconds, not milliseconds.
            // A flash counts as a brief does (ADR 0032); each half is tested on its own, from its own index by article.
            var briefed = ArticleDates.BriefedDays(db);
            var flashed = ArticleDates.FlashedDays(db);
            q = q.Where(a =>
                ((briefed.Any(x => x.ArticleId == a.Id && x.Day >= from && x.Day <= to) || flashed.Any(x => x.ArticleId == a.Id && x.Day >= from && x.Day <= to))
                 && !briefed.Any(x => x.ArticleId == a.Id && x.Day < from) && !flashed.Any(x => x.ArticleId == a.Id && x.Day < from))
                || (!briefed.Any(x => x.ArticleId == a.Id) && !flashed.Any(x => x.ArticleId == a.Id) && a.Status != ArticleStatus.Draft
                    && a.CreatedAtUtc >= start && a.CreatedAtUtc < end));
        }
        q = f.Assessment switch
        {
            ArticleAssessment.Threat => q.Where(a => a.Classification == Classification.Threat),
            ArticleAssessment.Informational => q.Where(a => a.Classification == Classification.Informational),
            ArticleAssessment.P1P2 => q.Where(a => a.Priority == Priority.P1 || a.Priority == Priority.P2),
            ArticleAssessment.Flashed => q.Where(a => ArticleDates.SentFlashes(db).Any(s => s.FlashArticleId == a.Id)),
            _ => q,
        };
        // The filter's keys are lower-case; a key an older bundle import stored with capitals still matches (SQLite compares
        // exactly). ToLower is what EF translates to SQL here.
#pragma warning disable CA1304, CA1311, CA1862
        if (f.Tag == ArticleFilter.None) q = q.Where(a => !a.Tags.Any());
        else if (f.Tag is { } tag) q = q.Where(a => a.Tags.Any(t => t.Tag!.Key.ToLower() == tag));
        if (f.Category is { } category) q = q.Where(a => a.Tags.Any(t => t.Tag!.Category!.Key.ToLower() == category));
#pragma warning restore CA1304, CA1311, CA1862

        if (f.Technique == ArticleFilter.None)
        {
            q = q.Where(a => !a.Techniques.Any());
            if (f.Tactic is not null) q = q.Where(_ => false);
        }
        else if (f.Technique is not null || f.Tactic is not null)
        {
            // One technique on the article does both: it's the technique (or one of its sub-techniques) and under the tactic.
            IQueryable<ArticleTechnique> links = db.ArticleTechniques.AsNoTracking();
            if (f.Technique is { } id)
            {
                var subs = id + ".";
                links = f.WithSubtechniques ? links.Where(t => t.TechniqueId == id || t.TechniqueId.StartsWith(subs)) : links.Where(t => t.TechniqueId == id);
            }
            if (f.Tactic is { } tactic)
            {
                var inTactic = AttackCatalog.All.Where(t => t.Tactics.Contains(tactic)).Select(t => t.Id).ToList();
                links = links.Where(t => inTactic.Contains(t.TechniqueId));
            }
            q = q.Where(a => links.Any(t => t.ArticleId == a.Id));
        }
        return q;
    }

    internal static IQueryable<Article> Matching(IAppDbContext db, string? search, ArticleStatus? status)
    {
        var q = db.Articles.AsNoTracking();
        if (status is { } s) q = q.Where(a => a.Status == s);
        // Every word, anywhere in the title, bottom line, source, CVEs or indicators, ignoring case (LIKE, not instr).
        foreach (var word in (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = SearchText.Contains(word);
            q = q.Where(a => EF.Functions.Like(a.Title, p, SearchText.Escape) || EF.Functions.Like(a.Bluf, p, SearchText.Escape)
                             || EF.Functions.Like(a.SourceName!, p, SearchText.Escape)
                             || a.Cves.Any(c => EF.Functions.Like(c.CveId, p, SearchText.Escape))
                             || a.Indicators.Any(i => EF.Functions.Like(i.Value, p, SearchText.Escape)));
        }
        return q;
    }

    // With an ATT&CK filter, each row's techniques come in one read for the page, and the filter picks the ones it matched.
    private static async Task<IReadOnlyList<ArticleSummary>> SummariesAsync(IAppDbContext db, IQueryable<Article> q, CancellationToken ct,
        ArticleFilter? filter = null)
    {
        var rows = await q
            .Select(a => new
            {
                a.Id, a.Title, a.SourceName, a.Tlp, a.Classification, a.Priority, a.Status, a.AuthorName, a.CreatedAtUtc,
                a.ModifiedAtUtc, Shots = a.Screenshots.Count,
            })
            .ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var byArticle = await Lookups.BriefDatesAsync(db, ids, ct);
        var techniques = filter?.MatchesTechniques == true
            ? (await db.ArticleTechniques.AsNoTracking().Where(t => ids.Contains(t.ArticleId)).Select(t => new { t.ArticleId, t.TechniqueId }).ToListAsync(ct))
                .ToLookup(t => t.ArticleId, t => t.TechniqueId)
            : null;
        return rows.Select(r => new ArticleSummary(r.Id, r.Title, r.SourceName, r.Tlp, r.Classification, r.Priority, r.Status,
            r.AuthorName, r.CreatedAtUtc, r.ModifiedAtUtc, r.Shots, byArticle.GetValueOrDefault(r.Id) ?? [],
            techniques is null ? [] : filter!.MatchingTechniques(techniques[r.Id]))).ToList();
    }

    /// <summary>The article with everything on it, or null.</summary>
    public async Task<Article?> GetAsync(Guid id, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await WithEverything(db.Articles.AsNoTracking()).FirstOrDefaultAsync(a => a.Id == id, ct);
    }

    /// <summary>
    /// The publisher's excerpt of the triage item this article was promoted from, if any: shown beside the bottom line as
    /// a reference to rewrite, never copied into it unasked.
    /// </summary>
    public async Task<string?> SourceExcerptAsync(Guid id, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var source = await db.Articles.AsNoTracking().Where(a => a.Id == id).Select(a => a.SourceUrl).FirstOrDefaultAsync(ct);
        return await ExcerptAsync(db, id, source, ct);
    }

    /// <summary>
    /// The publisher's excerpt on the triage items <paramref name="articleId"/> was promoted from, if any. Several items
    /// can point at one article (attached reports, a group promoted as one): the one at <paramref name="sourceUrl"/> first.
    /// </summary>
    internal static Task<string?> ExcerptAsync(IAppDbContext db, Guid articleId, string? sourceUrl, CancellationToken ct) =>
        ExcerptItems(db, articleId, sourceUrl).Select(i => i.Excerpt).FirstOrDefaultAsync(ct);

    /// <summary>The triage items with an excerpt that <paramref name="articleId"/> was promoted from, the one at
    /// <paramref name="sourceUrl"/> first: the first is the one <see cref="ExcerptAsync"/> gives.</summary>
    internal static IQueryable<FeedItem> ExcerptItems(IAppDbContext db, Guid articleId, string? sourceUrl) =>
        db.FeedItems.AsNoTracking().Where(i => i.ArticleId == articleId && i.Excerpt != null && i.Excerpt != "")
            .OrderByDescending(i => i.Url == sourceUrl);

    /// <summary>
    /// The confidence the article's sources suggest (<see cref="ConfidenceTable.Suggest"/>): the feeds it was promoted or
    /// attached from, each counted once, by the best reliability grade among them, read through the administrator's table.
    /// Null when it came from no feed (written by hand, or its reports added only as links). A suggestion only: nothing
    /// is saved, and the editor offers it only while no confidence is set.
    /// </summary>
    public async Task<ConfidenceSuggestion?> SuggestConfidenceAsync(Guid id, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var grades = await db.FeedItems.AsNoTracking().Where(i => i.ArticleId == id && i.Status == FeedItemStatus.Promoted)
            .Select(i => new { i.SourceId, i.Source!.Reliability }).Distinct().ToListAsync(ct);
        return ConfidenceTable.Read(intake.CurrentValue.ConfidenceByGrade).Suggest(grades.Select(g => g.Reliability).ToList());
    }

    /// <summary>The other reports of what an article covers, added from triage, oldest first.</summary>
    public async Task<IReadOnlyList<ArticleLink>> LinksAsync(Guid id, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return (await db.ArticleLinks.AsNoTracking().Where(l => l.ArticleId == id).ToListAsync(ct)).OrderBy(l => l.AddedAtUtc).ToList();
    }

    /// <summary>
    /// Adds a report by hand (the editor's "Add a report link"): an http(s) address, and optionally who published it. It's
    /// listed by its address. The article's own link, or one already listed, is refused.
    /// </summary>
    public async Task<ArticleLink> AddLinkAsync(Guid articleId, string? url, string? sourceName, CancellationToken ct = default)
    {
        RequireWrite();
        var clean = (url ?? "").Trim();
        if (clean.Length == 0) throw new ArgumentException("Give the report's address.");
        if (clean.Length > 2000 || !Uri.TryCreate(clean, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("A report link has to be a web address starting with http:// or https://.");
        await using var db = await dbs.CreateAsync(ct);
        var article = await db.Articles.AsNoTracking().Where(a => a.Id == articleId).Select(a => new { a.SourceUrl }).FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("That article no longer exists.");
        var canonical = UrlCanonicalizer.Canonicalize(clean) ?? clean;
        var known = (await db.ArticleLinks.AsNoTracking().Where(l => l.ArticleId == articleId).Select(l => l.Url).ToListAsync(ct))
            .Append(article.SourceUrl).Select(u => UrlCanonicalizer.Canonicalize(u) ?? u);
        if (known.Contains(canonical)) throw new ArgumentException("That report is already on the article.");
        var link = new ArticleLink
        {
            ArticleId = articleId, Url = clean, Title = Content.Words.Ellipsis(clean, ArticleLink.MaxTitle),
            SourceName = CleanOrNull(sourceName, 200), AddedAtUtc = DateTimeOffset.UtcNow, AddedByName = user.DisplayName,
        };
        db.ArticleLinks.Add(link);
        await db.SaveChangesAsync(ct);
        return link;
    }

    public async Task RemoveLinkAsync(Guid linkId, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        if (await db.ArticleLinks.FirstOrDefaultAsync(l => l.Id == linkId, ct) is not { } link) return;
        db.ArticleLinks.Remove(link);
        // A report attached from Triage goes back to the inbox with its link, as a deleted draft's do, rather than staying
        // claimed by an article that no longer lists it (and so never attachable again).
        if ((link.UrlHash ?? UrlCanonicalizer.HashOf(link.Url)) is { } hash)
            foreach (var item in await db.FeedItems.Where(i => i.ArticleId == link.ArticleId && i.UrlHash == hash
                         && i.Status == FeedItemStatus.Promoted).ToListAsync(ct))
            {
                item.Status = FeedItemStatus.New;
                item.ArticleId = null;
                item.StatusByName = null;
                item.StatusAtUtc = DateTimeOffset.UtcNow;   // put back now: in New, not aged into Older (IntakeService)
            }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The days of the briefs an article is on, oldest first.</summary>
    public async Task<IReadOnlyList<DateOnly>> BriefDatesAsync(Guid id, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await BriefDates(db, id).ToListAsync(ct);
    }

    private static IQueryable<DateOnly> BriefDates(IAppDbContext db, Guid id) =>
        ArticleDates.BriefedDays(db).Where(d => d.ArticleId == id).Select(d => d.Day).OrderBy(d => d);

    internal static IQueryable<Article> WithEverything(IQueryable<Article> q) => q
        .Include(a => a.Bullets)
        .Include(a => a.Screenshots).ThenInclude(s => s.File)
        .Include(a => a.Tags).ThenInclude(t => t.Tag).ThenInclude(t => t!.Category)
        .Include(a => a.Techniques)
        .Include(a => a.Indicators)
        .Include(a => a.Cves)
        .AsSplitQuery();

    /// <summary>Starts an article. Returns its id.</summary>
    public async Task<Guid> CreateAsync(string title, string? sourceName = null, string? sourceUrl = null,
        TlpLevel tlp = TlpLevel.Clear, CancellationToken ct = default)
    {
        RequireWrite();
        var cleanTitle = Clean(title, MaxTitle);
        if (cleanTitle.Length == 0) throw new ArgumentException("An article needs a title.");
        var article = new Article
        {
            Title = cleanTitle,
            SourceName = CleanOrNull(sourceName, 200),
            SourceUrl = CheckUrl(sourceUrl),
            Tlp = Tlp.Checked(tlp),
            AuthorId = user.UserId,
            AuthorName = user.DisplayName,
            WriterId = user.UserId,
            WriterName = user.DisplayName,
            WriterSinceUtc = DateTimeOffset.UtcNow,
        };
        await using var db = await dbs.CreateAsync(ct);
        db.Articles.Add(article);
        await db.SaveChangesAsync(ct);
        return article.Id;
    }

    /// <summary>
    /// Saves the editor's whole form. Refused (<see cref="StaleEditException"/>) when the article changed since the form
    /// was loaded. Returns the new edit version.
    /// </summary>
    public async Task<Guid> SaveAsync(ArticleForm form, CancellationToken ct = default) => (await SaveAsync(form, null, ct)).EditVersion!.Value;

    // The one save: who may, the edit version, then, for an autosave, whatever it holds off for (hold, read against the
    // article as saved, before anything changes), and the form copied on.
    private async Task<AutosaveResult> SaveAsync(ArticleForm form, Func<IAppDbContext, Article, Task<AutosaveHold>>? hold, CancellationToken ct)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var a = await WithEverything(db.Articles).FirstOrDefaultAsync(x => x.Id == form.Id, ct)
                ?? throw new KeyNotFoundException("That article no longer exists.");
        if (a.EditVersion != form.EditVersion)
            throw new StaleEditException(SavedMeanwhile);
        if (hold is not null && await hold(db, a) is var held and not AutosaveHold.None) return new AutosaveResult(null, held);

        a.Title = Clean(form.Title, MaxTitle);
        if (a.Title.Length == 0) throw new ArgumentException("An article needs a title.");
        a.SourceName = CleanOrNull(form.SourceName, 200);
        a.SourceUrl = CheckUrl(form.SourceUrl);
        a.PublishedAtUtc = form.PublishedAtUtc;
        a.Tlp = Tlp.Checked(form.Tlp);
        if (!Enum.IsDefined(form.Classification) || (form.Priority is { } p && !Enum.IsDefined(p)))
            throw new ArgumentException("Choose a classification and a priority from the lists.");
        a.Classification = form.Classification;
        a.Priority = form.Classification == Classification.Threat ? form.Priority : null;
        a.Bluf = Clean(form.Bluf, MaxBluf);
        a.WhyItMatters = CleanOrNull(form.WhyItMatters, MaxLongText, multiline: true);
        a.WhyItMattersTlp = Tlp.Checked(form.WhyItMattersTlp);
        a.Confidence = Confidences.Checked(form.Confidence);
        a.ConfidenceBasis = CleanOrNull(form.ConfidenceBasis, Confidences.MaxBasis);
        a.ConfidenceBasisTlp = Tlp.Checked(form.ConfidenceBasisTlp);
        a.RecommendedActions = CleanOrNull(form.RecommendedActions, MaxLongText, multiline: true);
        // Not Actors: the free-text "Threat actors" box was retired for the adversary picker. What it held is kept as the
        // earlier note (AdversaryService), never written from the form.
        a.Sectors = CleanOrNull(form.Sectors, 500);

        SaveBullets(db, a, form.Bullets);
        SaveScreenshotDetails(a, form.Screenshots);
        await SaveTagsAsync(db, a, form.TagIds, ct);
        SaveTechniques(db, a, form.TechniqueIds);
        SaveIndicators(db, a, form.Indicators);
        SaveCves(db, a, form.Cves);

        // A "Keep it" on "Why it matters" that this save's text or marking ended is cleared, so the record says what is kept.
        a.ForgetLapsedKeep();

        // A Ready article that lost something it needs goes back to Draft.
        if (a.Status == ArticleStatus.Ready && ArticleChecks.For(a).Any(c => c.Blocking)) a.Status = ArticleStatus.Draft;

        // A form that saves as the article already is (an empty bullet added, say) writes nothing, and keeps the edit
        // version, so no one else's open copy is made stale for nothing.
        if (!db.ChangeTracker.HasChanges()) return new AutosaveResult(a.EditVersion, AutosaveHold.None);
        a.EditVersion = Guid.NewGuid();
        await SaveCheckedAsync(db, ct);
        return new AutosaveResult(a.EditVersion, AutosaveHold.None);
    }

    /// <summary>
    /// Saves only an article's scorecard tags and ATT&amp;CK techniques (present mode's tag panel), through the editor's own
    /// <see cref="SaveAsync"/>: the article as saved, with these two swapped in. So the same rules hold as on the article
    /// page: analysts only, refused (<see cref="StaleEditException"/>) when the article changed since
    /// <paramref name="editVersion"/>, a technique change puts an approval out of date as an editor's would, and the save
    /// is audited and heard like any other. Returns the new edit version.
    /// </summary>
    public async Task<Guid> SaveTagsAsync(Guid id, Guid editVersion, IEnumerable<Guid> tagIds, IEnumerable<string> techniqueIds,
        CancellationToken ct = default)
    {
        RequireWrite();
        var a = await GetAsync(id, ct) ?? throw new KeyNotFoundException("That article no longer exists.");
        var form = ArticleForm.From(a);
        form.EditVersion = editVersion;
        form.TagIds = tagIds.ToHashSet();
        form.TechniqueIds = techniqueIds.ToList();
        return await SaveAsync(form, ct);
    }

    /// <summary>
    /// The article editor's save after a pause in typing: <see cref="SaveAsync"/> itself, so the same permission check,
    /// edit-version check (a colleague's save meanwhile is refused as stale, never overwritten) and audit apply, with its
    /// audit rows marked as automatic (<see cref="AuditVia"/>). It saves nothing, and says why, when the form changes a
    /// marking or puts a part into the company-wide edition (<see cref="NeedsExplicitSave"/>): that waits for Save, all of
    /// the form with it. Nor does it save an article on a sent brief, whose corrections stay deliberate.
    /// </summary>
    public async Task<AutosaveResult> AutosaveAsync(ArticleForm form, CancellationToken ct = default)
    {
        using (AuditVia.Autosave())
            return await SaveAsync(form, async (db, saved) =>
            {
                if (await db.Briefs.AnyAsync(b => b.Status == BriefStatus.Sent && b.Items.Any(i => i.ArticleId == form.Id), ct)) return AutosaveHold.SentBrief;
                var (companyCeiling, _) = await distribution.ReadAsync(ct);
                return NeedsExplicitSave(ArticleForm.From(saved).ToPreview(), form.ToPreview(), companyCeiling) ? AutosaveHold.Markings : AutosaveHold.None;
            }, ct);
    }

    /// <summary>
    /// Whether going from <paramref name="before"/> to <paramref name="after"/> (each as the form saves it) must wait for
    /// an explicit Save: a marking changed (the article's, "Why it matters"'s, the "based on" line's, a bullet's, a
    /// screenshot's), or a part
    /// would reach the company-wide edition (under <paramref name="companyCeiling"/>) that didn't before. With the markings
    /// unchanged, the article, its bullets and its screenshots reach it as before (a new bullet or screenshot is a new
    /// marking), so what's left is text written for the first time where it goes to everyone: a bottom line, recommended
    /// actions, or "Why it matters" or the "based on" line at or under the ceiling. The confidence itself counts at the
    /// article's marking, like the bottom line, but it's a choice from a list rather than text written for everyone, so it
    /// doesn't wait. Narrowing (a part taken out) and editing what already goes
    /// out don't wait. Indicators carry no marking of their own and never go to the company-wide edition.
    /// </summary>
    internal static bool NeedsExplicitSave(Article before, Article after, TlpLevel companyCeiling)
    {
        if (before.Tlp != after.Tlp || before.WhyItMattersTlp != after.WhyItMattersTlp || before.ConfidenceBasisTlp != after.ConfidenceBasisTlp) return true;
        // A saved bullet keeps its marking, wherever it has moved and whatever else was taken out or added. A new bullet may
        // only take the marking of one taken out (much as retyping that bullet would); any other is a new marking.
        var saved = before.Bullets.Where(b => b.Id != Guid.Empty).DistinctBy(b => b.Id).ToDictionary(b => b.Id);
        if (after.Bullets.Any(b => saved.TryGetValue(b.Id, out var was) && was.Tlp != b.Tlp)) return true;
        var still = after.Bullets.Select(b => b.Id).Where(saved.ContainsKey).ToHashSet();
        var left = before.Bullets.Where(b => !still.Contains(b.Id)).GroupBy(b => b.Tlp).ToDictionary(g => g.Key, g => g.Count());
        foreach (var b in after.Bullets.Where(b => !saved.ContainsKey(b.Id)))
            if (left.TryGetValue(b.Tlp, out var n) && n > 0) left[b.Tlp] = n - 1;
            else return true;
        if (after.Screenshots.Any(s => before.Screenshots.FirstOrDefault(x => x.Id == s.Id) is not { } was || was.Tlp != s.Tlp)) return true;

        if (Tlp.Above(after.Tlp, companyCeiling)) return false;
        static bool New(string? now, string? was) => !string.IsNullOrWhiteSpace(now) && string.IsNullOrWhiteSpace(was);
        return New(after.Bluf, before.Bluf) || New(after.RecommendedActions, before.RecommendedActions)
               || (New(after.WhyItMatters, before.WhyItMatters) && after.Effective(after.WhyItMattersTlp).Within(companyCeiling))
               || (New(after.ConfidenceBasis, before.ConfidenceBasis) && after.Effective(after.ConfidenceBasisTlp).Within(companyCeiling));
    }

    /// <summary>
    /// Marks an article's "Why it matters" TLP:AMBER, from the running order of <paramref name="briefId"/>: the one-click
    /// fix for <see cref="ArticleChecks.WhyReachesCompany"/>, so the company-wide edition leaves the paragraph out. Checked
    /// as <see cref="OnOpenBriefAsync"/> says. It only ever raises that one marking: where the paragraph already counts as
    /// AMBER or stricter (its own marking, or the article's), nothing is saved and it returns false. The save is the
    /// article's own, so it is audited and heard like any other, and moves the edit version.
    /// </summary>
    public async Task<bool> MarkWhyItMattersAmberAsync(Guid id, Guid editVersion, Guid briefId, CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        var a = await OnOpenBriefAsync(db, id, editVersion, briefId, ct);
        if (a.Effective(a.WhyItMattersTlp).AtLeast(TlpLevel.Amber)) return false;

        a.WhyItMattersTlp = TlpLevel.Amber;
        a.ForgetLapsedKeep();
        a.EditVersion = Guid.NewGuid();
        await SaveCheckedAsync(db, ct);
        return true;
    }

    /// <summary>
    /// Sets an article's confidence from the running order of <paramref name="briefId"/>: the one-click picker for
    /// <see cref="ArticleChecks.NoConfidence"/>. Checked as <see cref="OnOpenBriefAsync"/> says, so a colleague's save in
    /// between is refused, not written over. It only fills a confidence that isn't set: one set meanwhile is left as it is
    /// and it returns false. The save is the article's own, so it is audited and heard like any other, and moves the edit
    /// version.
    /// </summary>
    public async Task<bool> SetConfidenceAsync(Guid id, Guid editVersion, Guid briefId, Confidence confidence, CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        var a = await OnOpenBriefAsync(db, id, editVersion, briefId, ct);   // the caller's permission first
        if (a.Confidence is not null) return false;

        a.Confidence = Confidences.Checked(confidence);
        a.EditVersion = Guid.NewGuid();
        await SaveCheckedAsync(db, ct);
        return true;
    }

    /// <summary>
    /// "Keep it": the other answer to <see cref="ArticleChecks.WhyReachesCompany"/>, from the running order of
    /// <paramref name="briefId"/>. Records that the person looked at the article's "Why it matters" going to the
    /// company-wide edition and meant it to (<see cref="Article.KeepWhyItMatters"/>): who, when, the marking and a
    /// fingerprint of it and the text. It changes no marking and no edition, so the paragraph goes exactly where it went
    /// before; the warning stays answered until the text or its marking changes. Checked as <see cref="OnOpenBriefAsync"/>
    /// says. It leaves the edit version alone, since nothing written changed, so an editor open on the article can still
    /// save. Returns the marking kept, or null when there is no "Why it matters" to keep. Already kept as it is, nothing
    /// more is saved. The save is audited and heard like any other.
    /// </summary>
    public async Task<TlpLevel?> KeepWhyItMattersAsync(Guid id, Guid editVersion, Guid briefId, CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        var a = await OnOpenBriefAsync(db, id, editVersion, briefId, ct);
        if (string.IsNullOrWhiteSpace(a.WhyItMatters)) return null;
        if (a.WhyItMattersKept) return a.WhyItMattersKeptTlp;

        var kept = a.KeepWhyItMatters(user.UserId, user.DisplayName, clock.Now.ToUniversalTime());
        await SaveCheckedAsync(db, ct);
        return kept;
    }

    /// <summary>
    /// The article, tracked, for a one-click answer to a warning on the running order of <paramref name="briefId"/>.
    /// Analysts only, as any edit; refused (<see cref="StaleEditException"/>) when the article changed since
    /// <paramref name="editVersion"/>, the copy the page showed; refused when the article isn't on that brief, or the brief
    /// has been sent (what went out is changed by a correction).
    /// </summary>
    private async Task<Article> OnOpenBriefAsync(IAppDbContext db, Guid id, Guid editVersion, Guid briefId, CancellationToken ct)
    {
        RequireWrite();
        var a = await db.Articles.FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new KeyNotFoundException("That article no longer exists.");
        if (a.EditVersion != editVersion) throw new StaleEditException(SavedMeanwhile);
        var brief = await db.Briefs.AsNoTracking().Where(b => b.Id == briefId && b.Items.Any(i => i.ArticleId == id))
            .Select(b => (BriefStatus?)b.Status).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("That article is no longer on this brief.");
        if (brief == BriefStatus.Sent)
            throw new InvalidOperationException("This brief has been sent. Send a correction to change what went out.");
        return a;
    }

    // A save of an article checked against the copy it was loaded from: a colleague's save in between is refused.
    private static async Task SaveCheckedAsync(IAppDbContext db, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            throw new StaleEditException(SavedMeanwhile);
        }
    }

    private const string SavedMeanwhile = "Someone else saved this article while you were editing. Reload it to see their changes.";

    /// <summary>
    /// Marks an article Ready (refused while a blocking check fails) or back to Draft. Returns its version before and after,
    /// so an editor takes on the new one only if the version it holds was the one changed: otherwise a colleague's save
    /// came in between, and the editor's text isn't theirs.
    /// </summary>
    public async Task<(Guid Was, Guid Now)> SetStatusAsync(Guid id, ArticleStatus status, CancellationToken ct = default)
    {
        RequireWrite();
        if (!Enum.IsDefined(status)) throw new ArgumentException("That isn't an article status.");
        await using var db = await dbs.CreateAsync(ct);
        var a = await WithEverything(db.Articles).FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new KeyNotFoundException("That article no longer exists.");
        // A meeting end or a send marked it Presented, perhaps while an editor still showed it open: that stands.
        if (a.Status == ArticleStatus.Presented && status != ArticleStatus.Presented)
            throw new InvalidOperationException("This article has been presented, so it can't go back to draft or ready.");
        if (status == ArticleStatus.Ready && ArticleChecks.NotReady(ArticleChecks.For(a)) is { } notReady)
            throw new InvalidOperationException(notReady);
        var was = a.EditVersion;
        a.Status = status;
        a.EditVersion = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            throw new StaleEditException("Someone else saved this article just now. Reload it and try again.");
        }
        return (was, a.EditVersion);
    }

    /// <summary>Why an article can't be deleted (it's part of the record), or null when it can, or is gone.</summary>
    public async Task<string?> KeptAsync(Guid id, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        return await KeptAsync(db, id, ct);
    }

    /// <summary>What deleting an article would do, as Delete is pressed.</summary>
    public async Task<ArticleDeletion> DeletionAsync(Guid id, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        return await DeletionAsync(db, id, ct);
    }

    private static async Task<ArticleDeletion> DeletionAsync(IAppDbContext db, Guid id, CancellationToken ct) =>
        await KeptAsync(db, id, ct) is { } kept ? new(kept, []) : new(null, await BriefDates(db, id).ToListAsync(ct));

    // A send under way, or that may have gone, counts as sent. A deleted action counts: an administrator may restore it,
    // and its foreign key holds the article.
    private static async Task<string?> KeptAsync(IAppDbContext db, Guid id, CancellationToken ct)
    {
        var went = db.BriefSends.Where(s => !s.IsTest && s.Status != SendStatus.Failed);
        var a = await db.Articles.IgnoreQueryFilters([ActionItem.DeletedFilter]).AsNoTracking().Where(x => x.Id == id).Select(x => new
        {
            x.Status,
            Briefed = db.BriefItems.Any(i => i.ArticleId == x.Id && (went.Any(s => s.BriefId == i.BriefId)
                || db.Briefs.Any(b => b.Id == i.BriefId && (b.Status == BriefStatus.Presented || b.Status == BriefStatus.Sent)))),
            Discussed = db.BriefItems.Any(i => i.ArticleId == x.Id && i.Discussed),
            Flashed = went.Any(s => s.FlashArticleId == x.Id),
            Noted = db.MeetingNotes.Any(n => n.ArticleId == x.Id),
            Raised = db.Actions.Any(t => t.ArticleId == x.Id),
        }).FirstOrDefaultAsync(ct);
        return a is null ? null
            : a.Status == ArticleStatus.Presented ? "It was presented, so it's kept."
            : a.Briefed ? "It was on a brief that was presented or sent, so it's kept."
            : a.Discussed ? "It was discussed at a meeting, so it's kept."
            : a.Flashed ? "It was sent as a flash, so it's kept."
            : a.Noted ? "It has meeting notes, so it's kept."
            : a.Raised ? "Actions were raised from it, so it's kept."
            : null;
    }

    /// <summary>
    /// Deletes a draft or ready article that isn't part of the record (<see cref="ArticleDeletion.Kept"/>), taking it off
    /// the briefs it's on. <paramref name="offBriefs"/>: the days of those the person was told of; one it has been put on
    /// since refuses the delete.
    /// </summary>
    public async Task DeleteAsync(Guid id, IReadOnlyCollection<DateOnly>? offBriefs = null, CancellationToken ct = default)
    {
        RequireWrite();
        List<Guid> fileIds;
        // A flash has no foreign key to its article: one freezing now is waited for and then keeps the article, or finds it gone.
        await DistributionService.Flashing.WaitAsync(ct);
        try
        {
            // The checks and the delete in one serializable transaction: a brief taking it, a tick, a note, a send or an
            // action saved meanwhile is either seen here, or waits and finds the article gone.
            fileIds = await dbs.SerializedAsync<List<Guid>>(async db =>
            {
                var a = await db.Articles.Include(x => x.Screenshots).FirstOrDefaultAsync(x => x.Id == id, ct);
                if (a is null) return [];
                await RefuseDeleteAsync(db, id, offBriefs, ct);
                foreach (var brief in await db.Briefs.Include(b => b.Items).Where(b => b.Items.Any(i => i.ArticleId == id)).ToListAsync(ct))
                    BriefService.TakeOff(db, brief, brief.Items.First(i => i.ArticleId == id));
                // A triage item promoted into this article goes back to the inbox, rather than staying "promoted" with no article.
                foreach (var item in await db.FeedItems.Where(i => i.ArticleId == id).ToListAsync(ct))
                {
                    item.Status = FeedItemStatus.New;
                    item.ArticleId = null;
                    item.StatusByName = null;
                    item.StatusAtUtc = DateTimeOffset.UtcNow;   // as RemoveLinkAsync
                }
                db.Articles.Remove(a);
                return a.Screenshots.Select(x => x.FileId).ToList();
            }, ct);
        }
        finally { DistributionService.Flashing.Release(); }
        await screenshots.DeleteFilesAsync(fileIds, ct);
    }

    // Throws when the article is kept for the record, or is on a brief the person wasn't told it would come off.
    private static async Task RefuseDeleteAsync(IAppDbContext db, Guid id, IReadOnlyCollection<DateOnly>? offBriefs, CancellationToken ct)
    {
        var deletion = await DeletionAsync(db, id, ct);
        if (deletion.Kept is { } kept) throw new InvalidOperationException(kept);
        var untold = deletion.Briefs.Except(offBriefs ?? []).Select(Words.MonthDay).ToList();
        if (untold.Count > 0) throw new InvalidOperationException($"It's on the brief for {Words.List(untold)}, so it wasn't deleted. Try again to take it off that too.");
    }

    /// <summary>Indicators and CVEs found in <paramref name="text"/> that the article doesn't already carry.</summary>
    public static IocExtractor.Found Suggest(string? text, ArticleForm form) => Suggest(text, form.Indicators, form.Cves);

    /// <summary>Indicators and CVEs found in <paramref name="text"/> that aren't among <paramref name="have"/> and
    /// <paramref name="haveCves"/> (an article's, or an action's on its Hunt queries card).</summary>
    public static IocExtractor.Found Suggest(string? text, IEnumerable<IndicatorForm> have, IEnumerable<string> haveCves)
    {
        // Refused whole rather than searched in part, so "nothing new found" never stands for text that wasn't read.
        if (text?.Length > MaxPaste) throw new ArgumentException($"Paste up to {MaxPaste:N0} characters at a time, then the rest.");
        var found = IocExtractor.Extract(text);
        var had = have.Select(i => $"{(int)i.Type}|{i.Value}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hadCves = haveCves.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new IocExtractor.Found(
            found.Indicators.Where(i => !had.Contains($"{(int)i.Type}|{i.Value}")).ToList(),
            found.Cves.Where(c => !hadCves.Contains(c)).ToList());
    }

    /// <summary>
    /// Adds indicators to an article without touching the rest of it, in the caller's save (from an action's Hunt queries
    /// card, whose history line goes with it): normalised and folded as a save does, those it already carries skipped, and
    /// refused past <see cref="IocExtractor.MaxIndicators"/>. The article's edit version moves, so an editor open on the
    /// older copy can't save its own indicators over these. Returns how many were new. It takes writing articles;
    /// <paramref name="refusal"/> is what someone who can't is told. <paramref name="a"/> is tracked by <paramref name="db"/>,
    /// with its indicators.
    /// </summary>
    public int AddIndicators(IAppDbContext db, Article a, IEnumerable<IndicatorForm> indicators, string refusal = WriteRefusal)
    {
        if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException(refusal);
        var added = NewIndicators(indicators, a.Indicators.Select(i => (i.Type, i.Value)), "An article");
        if (added.Count == 0) return 0;
        foreach (var f in added)
            db.ArticleIndicators.Add(new ArticleIndicator { ArticleId = a.Id, Type = f.Type, Value = f.Value, Note = f.Note });
        a.EditVersion = Guid.NewGuid();
        return added.Count;
    }

    /// <summary>
    /// The rule for adding indicators to what already carries <paramref name="have"/> (an article, or an action with no
    /// article): <paramref name="indicators"/> normalised and folded as a save does (<see cref="WantedIndicators"/>), those
    /// already there skipped, and refused past <see cref="IocExtractor.MaxIndicators"/> in all, the refusal naming
    /// <paramref name="carrier"/> ("An article"). The new ones; none is never refused.
    /// </summary>
    internal static List<IndicatorForm> NewIndicators(IEnumerable<IndicatorForm> indicators, IEnumerable<(IndicatorType Type, string Value)> have, string carrier)
    {
        var wanted = WantedIndicators(indicators);
        var had = 0;
        foreach (var (type, value) in have)
        {
            wanted.Remove($"{(int)type}|{value}");
            had++;
        }
        if (wanted.Count == 0) return [];
        if (had + wanted.Count > IocExtractor.MaxIndicators)
            throw new ArgumentException($"{carrier} can carry at most {IocExtractor.MaxIndicators} indicators.");
        return [.. wanted.Values];
    }

    /// <summary>The bullets a save keeps, in order: trimmed, with the blank ones dropped.</summary>
    internal static List<(BulletForm Form, string Text, TlpLevel Tlp)> KeptBullets(IEnumerable<BulletForm> bullets) =>
        bullets.Select(b => (Form: b, Text: (b.Text ?? "").Trim(), Tlp: Tlp.Checked(b.Tlp))).Where(b => b.Text.Length > 0).ToList();

    // Each bullet the form knows (BulletForm.Id) updates that saved bullet, wherever it has moved to; the rest take the
    // saved bullets no longer on the form, in order, then new ones. Unchanged bullets aren't rewritten. The form learns the
    // id of each bullet it saved, so its next save, and the autosave check, still know which bullet is which.
    private static void SaveBullets(IAppDbContext db, Article a, List<BulletForm> bullets)
    {
        var kept = KeptBullets(bullets);
        if (kept.Count > Article.MaxBullets) throw new ArgumentException($"An article can have at most {Article.MaxBullets} bullets.");
        if (kept.Any(b => b.Text.Length > MaxBullet)) throw new ArgumentException($"A bullet can be at most {MaxBullet} characters.");
        var existing = a.Bullets.OrderBy(b => b.SortOrder).ToList();
        var known = existing.Where(e => kept.Any(k => k.Form.Id == e.Id)).ToHashSet();
        var spare = new Queue<ArticleBullet>(existing.Where(e => !known.Contains(e)));
        for (var i = 0; i < kept.Count; i++)
        {
            var b = known.FirstOrDefault(e => e.Id == kept[i].Form.Id) is { } mine && known.Remove(mine) ? mine
                : spare.TryDequeue(out var reused) ? reused : null;
            if (b is null)
            {
                b = new ArticleBullet { ArticleId = a.Id, SortOrder = i, Text = kept[i].Text, Tlp = kept[i].Tlp };
                a.Bullets.Add(b);
                db.ArticleBullets.Add(b);
            }
            if (b.Text != kept[i].Text) b.Text = kept[i].Text;
            if (b.Tlp != kept[i].Tlp) b.Tlp = kept[i].Tlp;
            if (b.SortOrder != i) b.SortOrder = i;
            kept[i].Form.Id = b.Id;
        }
        foreach (var gone in spare)
        {
            a.Bullets.Remove(gone);
            db.ArticleBullets.Remove(gone);
        }
    }

    private static void SaveScreenshotDetails(Article a, List<ScreenshotForm> shots)
    {
        var order = shots.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        foreach (var s in a.Screenshots)
        {
            if (shots.FirstOrDefault(f => f.Id == s.Id) is not { } f) continue;
            s.Caption = CleanOrNull(f.Caption, 500);
            s.Tlp = Tlp.Checked(f.Tlp);
            s.SortOrder = order[s.Id];
        }
    }

    private static async Task SaveTagsAsync(IAppDbContext db, Article a, HashSet<Guid> tagIds, CancellationToken ct)
    {
        var wanted = tagIds.ToHashSet();
        var current = a.Tags.Select(t => t.TagId).ToHashSet();
        // A retired tag already on the article stays; a new one must be live.
        var adding = wanted.Except(current).ToList();
        if (adding.Count > 0)
        {
            var live = await db.ScorecardTags.Where(t => adding.Contains(t.Id) && !t.IsRetired && !t.Category!.IsRetired)
                .Select(t => t.Id).ToListAsync(ct);
            if (live.Count != adding.Count) throw new ArgumentException("A chosen scorecard tag has been retired. Pick another.");
        }
        foreach (var gone in a.Tags.Where(t => !wanted.Contains(t.TagId)).ToList())
        {
            a.Tags.Remove(gone);
            db.ArticleTags.Remove(gone);
        }
        foreach (var id in adding) db.ArticleTags.Add(new ArticleTag { ArticleId = a.Id, TagId = id });
    }

    private static void SaveTechniques(IAppDbContext db, Article a, List<string> techniqueIds)
    {
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in techniqueIds)
        {
            // One the article already carries is kept even if an ATT&CK upgrade has since retired it, so the article can
            // still be saved; the editor marks it. Only a newly added id has to be in the catalogue.
            if (AttackCatalog.Find(raw) is null && a.Techniques.FirstOrDefault(t => string.Equals(t.TechniqueId, raw.Trim(), StringComparison.OrdinalIgnoreCase)) is { } kept)
            {
                wanted.Add(kept.TechniqueId);
                continue;
            }
            var t = AttackCatalog.Find(raw) ?? throw new ArgumentException(AttackCatalog.Retired(raw) is { } gone
                ? AttackCatalog.RetiredText(gone) + (gone.ReplacedBy is null ? "" : " Add that one instead.")
                : $"'{raw}' isn't an ATT&CK technique in the catalog.");
            wanted.Add(t.Id);
        }
        foreach (var gone in a.Techniques.Where(t => !wanted.Contains(t.TechniqueId)).ToList())
        {
            a.Techniques.Remove(gone);
            db.ArticleTechniques.Remove(gone);
        }
        foreach (var id in wanted.Where(w => !a.Techniques.Any(t => string.Equals(t.TechniqueId, w, StringComparison.OrdinalIgnoreCase))))
            db.ArticleTechniques.Add(new ArticleTechnique { ArticleId = a.Id, TechniqueId = id });
    }

    /// <summary>
    /// The indicators a save keeps, by type and value: each normalised (refanged, canonical), the blank ones dropped and
    /// a repeat (in any case) folded into the first. <paramref name="strict"/> refuses an over-long value or note, as a
    /// save does; otherwise they're kept as they are, for a preview.
    /// </summary>
    internal static Dictionary<string, IndicatorForm> WantedIndicators(IEnumerable<IndicatorForm> indicators, bool strict = true)
    {
        var wanted = new Dictionary<string, IndicatorForm>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in indicators)
        {
            var value = IocObservable.Normalize(i.Type, i.Value);
            if (value.Length == 0) continue;
            if (strict && value.Length > 2000) throw new ArgumentException("An indicator can be at most 2,000 characters.");
            wanted.TryAdd($"{(int)i.Type}|{value}", new IndicatorForm
            {
                Type = i.Type, Value = value, Note = strict ? CleanOrNull(i.Note, 300) : TidyOrNull(i.Note),
            });
        }
        return wanted;
    }

    private static void SaveIndicators(IAppDbContext db, Article a, List<IndicatorForm> indicators)
    {
        var wanted = WantedIndicators(indicators);
        if (wanted.Count > IocExtractor.MaxIndicators)
            throw new ArgumentException($"An article can carry at most {IocExtractor.MaxIndicators} indicators.");
        foreach (var existing in a.Indicators.ToList())
        {
            if (wanted.Remove($"{(int)existing.Type}|{existing.Value}", out var f))
            {
                if (existing.Note != f.Note) existing.Note = f.Note;
                // The match ignores case; the row takes the canonical spelling, so one stored any other way (before the
                // spelling was fixed, or by hand) heals on its next save and the hunts and exports built from it agree.
                if (existing.Value != f.Value) existing.Value = f.Value;
                continue;
            }
            a.Indicators.Remove(existing);
            db.ArticleIndicators.Remove(existing);
        }
        foreach (var f in wanted.Values)
            db.ArticleIndicators.Add(new ArticleIndicator { ArticleId = a.Id, Type = f.Type, Value = f.Value, Note = f.Note });
    }

    private static void SaveCves(IAppDbContext db, Article a, List<string> cves)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in cves)
            wanted.Add(IocExtractor.NormalizeCve(raw) ?? throw new ArgumentException($"'{raw}' isn't a CVE id (CVE-YYYY-NNNN)."));
        foreach (var gone in a.Cves.Where(c => !wanted.Contains(c.CveId)).ToList())
        {
            a.Cves.Remove(gone);
            db.ArticleCves.Remove(gone);
        }
        foreach (var id in wanted.Where(w => a.Cves.All(c => c.CveId != w)))
            db.ArticleCves.Add(new ArticleCve { ArticleId = a.Id, CveId = id });
    }

    /// <summary>A citation link: http or https only, or nothing.</summary>
    internal static string? CheckUrl(string? url, string what = "The source link")
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return null;
        return UrlProblem(u, what) is { } problem ? throw new ArgumentException(problem) : u;
    }

    /// <summary>The link <see cref="CheckUrl"/> would keep, or null where it would refuse it: for a preview.</summary>
    internal static string? SafeUrl(string? url)
    {
        var u = (url ?? "").Trim();
        return u.Length == 0 || UrlProblem(u, "") is not null ? null : u;
    }

    private static string? UrlProblem(string u, string what)
    {
        if (u.Length > 2000) return "The link is too long.";
        if (!Uri.TryCreate(u, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            return $"{what} must be a web address (http or https).";
        return null;
    }

    internal static string Clean(string? text, int max, bool multiline = false)
    {
        var t = Tidy(text, multiline);
        if (t.Length > max) throw new ArgumentException($"That's longer than the {max:N0} characters allowed.");
        return t;
    }

    internal static string? CleanOrNull(string? text, int max, bool multiline = false) =>
        Clean(text, max, multiline) is { Length: > 0 } t ? t : null;

    /// <summary>What <see cref="Clean"/> stores, without its length limit: trimmed, and on one line unless
    /// <paramref name="multiline"/>.</summary>
    internal static string Tidy(string? text, bool multiline = false)
    {
        var t = (text ?? "").Trim();
        return multiline ? t : Content.MarkdownService.OneLine(t);
    }

    internal static string? TidyOrNull(string? text, bool multiline = false) => Tidy(text, multiline) is { Length: > 0 } t ? t : null;

    private void RequireRead()
    {
        if (!user.Has(Permission.ReadTeamEdition)) throw new ForbiddenException("You don't have access to articles.");
    }

    private const string WriteRefusal = "Only analysts can write articles.";

    private void RequireWrite()
    {
        if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException(WriteRefusal);
    }
}

/// <summary>Why an autosave saved nothing: none (it saved), a marking or the company-wide edition changed, or the
/// article is on a sent brief. Each waits for an explicit Save.</summary>
public enum AutosaveHold { None, Markings, SentBrief }

/// <summary>What an autosave did: the new edit version when it saved, or why it held off.</summary>
public sealed record AutosaveResult(Guid? EditVersion, AutosaveHold Hold);
