using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Org;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Briefs;

/// <summary>A row on the brief list.</summary>
public sealed record BriefSummary(Guid Id, DateOnly BriefDate, string PresentedBy, BriefStatus Status, int Articles,
    int Threats, DateTimeOffset? PresentedAtUtc, DateTimeOffset? DistributedAtUtc = null, DateTimeOffset? SharePointPostedAtUtc = null,
    bool SharePointRequired = false, bool Emailed = false, DateTimeOffset? NotSentAtUtc = null, string? NotSentByName = null,
    string? NotSentReason = null);

/// <summary>What reopening a brief's meeting (<see cref="BriefService.ReopenAsync"/>) does: <see cref="Carried"/>
/// articles the meeting carried come back from the brief for <see cref="CarriedTo"/>. <see cref="Blocked"/> is why it
/// can't be reopened, or null when it can.</summary>
public sealed record Reopening(int Carried, DateOnly? CarriedTo, string? Blocked = null);

/// <summary>An article that could go on a brief: recent, and not on it yet. <see cref="LastBriefed"/> is the latest
/// other brief it's on, if any (on a past day that can be a later one). <see cref="WriterId"/> is who is writing it now
/// (ADR 0031: the author until it's handed on), <see cref="EditedAtUtc"/> when it was last saved, or made.</summary>
public sealed record BriefCandidate(Guid Id, string Title, Classification Classification, Priority? Priority, TlpLevel Tlp,
    ArticleStatus Status, string AuthorName, DateTimeOffset CreatedAtUtc, DateOnly? LastBriefed, string AuthorId = "",
    string WriterId = "", string WriterName = "", DateTimeOffset? EditedAtUtc = null, DateTimeOffset? WriterSinceUtc = null,
    string? HandoffNote = null)
{
    /// <summary>Whether it's still to be briefed: Draft or Ready, as an article carried over from an earlier brief's "not
    /// discussed" stays. "Add article (N ready, M drafts)" counts these; a presented one is shown only on request.</summary>
    public bool Available => Status is ArticleStatus.Draft or ArticleStatus.Ready;

    /// <summary>Already in the running order of the brief it's offered for: Today's <i>Drafts in progress</i> lists these
    /// too, marked, so the presenter sees every unfinished draft in one place.</summary>
    public bool OnBrief { get; init; }

    /// <summary>An article on the brief, as a candidate: what the drafts card lists for one in the running order.</summary>
    public static BriefCandidate OnTheBrief(Article a) =>
        new(a.Id, a.Title, a.Classification, a.Priority, a.Tlp, a.Status, a.AuthorName, a.CreatedAtUtc, null, a.AuthorId,
            a.CurrentWriterId, a.CurrentWriterName, a.ModifiedAtUtc ?? a.CreatedAtUtc, a.WriterSinceUtc, a.HandoffNote) { OnBrief = true };
}

/// <summary>An article on a brief, in its place in the running order: what the article page's stepper walks.</summary>
public sealed record BriefStop(Guid ArticleId, string Title);

/// <summary>Building the daily brief: which articles, in what order, who presents it, and the meeting itself.</summary>
public sealed class BriefService(IAppDbContextFactory dbs, ICurrentUser user, OrgClock clock, Rotation.IPresenterLookup? presenters = null,
    IMeetingsInProgress? meetings = null)
{
    /// <summary>Why Back to ready is refused while the brief's meeting runs in present mode.</summary>
    public const string MeetingLive = "This brief's meeting is running in present mode. End the meeting first.";

    private readonly IMeetingsInProgress _meetings = meetings ?? NoMeetingsInProgress.Instance;

    /// <summary>How far back an article is offered for a brief.</summary>
    public const int CandidateDays = 14;

    /// <summary>The longest the team's opening note can be.</summary>
    public const int TeamNoteMax = 4000;

    /// <summary>The longest <see cref="Brief.PresentedByName"/> kept.</summary>
    public const int PresentedByMax = 512;

    /// <summary>Who presented <paramref name="brief"/>, as its pages and editions say: whoever held the live meeting's
    /// presenter's seat, else (presented without a live meeting, or not yet) the presenter it was given.</summary>
    public static string PresentedBy(Brief brief) => brief.PresentedByName ?? brief.AnalystName;

    /// <summary>Whether <paramref name="brief"/>'s meeting has been held: recorded as held or ended, or the brief presented
    /// or sent. Back to ready (<see cref="ReopenAsync"/>) makes it not held again.</summary>
    public static bool MeetingHeld(Brief brief) =>
        brief.MeetingHeldAtUtc is not null || brief.PresentedAtUtc is not null || brief.Status is BriefStatus.Presented or BriefStatus.Sent;

    /// <summary>Whether a page shows who attended <paramref name="brief"/>'s meeting: while it's <paramref name="live"/>,
    /// once it's been held (<see cref="MeetingHeld"/>), or on a <paramref name="past"/> day (a meeting that ran and was never
    /// ended, as after a restart, still had who it had). Not before: an older version let a meeting start before its day
    /// and refused to end it, leaving people recorded at one that hadn't happened.</summary>
    public static bool AttendanceShown(Brief brief, bool past, bool live) => live || past || MeetingHeld(brief);

    /// <summary>What a past day's brief says when it names someone other than the rotation's <paramref name="rotaName"/>:
    /// who presented it once that's recorded (<see cref="PresentedBy"/>), else only whom it names.</summary>
    public static string OffTheRota(string? rotaName, Brief brief) =>
        $"The brief rotation has {rotaName} for this day, but "
        + (MeetingHeld(brief) ? $"{PresentedBy(brief)} presented it." : $"the brief names {brief.AnalystName} to present it.");

    // "Pat", "Pat and Sam", "Pat, Sam and Robin".
    private static string Names(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>The newest <paramref name="take"/> briefs, or every one (the archive: a row a day stays small).</summary>
    public async Task<IReadOnlyList<BriefSummary>> ListAsync(int? take = 60, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var q = db.Briefs.AsNoTracking().OrderByDescending(b => b.BriefDate);
        // The presenter shown is BriefService.PresentedBy, written out so the query can run it.
        return await (take is { } n ? q.Take(n) : q)
            .Select(b => new BriefSummary(b.Id, b.BriefDate, b.PresentedByName ?? b.AnalystName, b.Status, b.Items.Count,
                b.Items.Count(i => i.Article!.Classification == Classification.Threat), b.PresentedAtUtc, b.DistributedAtUtc, b.SharePointPostedAtUtc, b.SharePointRequired,
                db.BriefSends.Any(s => s.BriefId == b.Id && !s.IsTest && s.Status == SendStatus.Sent),
                b.NotSentAtUtc, b.NotSentByName, b.NotSentReason))
            .ToListAsync(ct);
    }

    /// <summary>The brief for <paramref name="date"/> with its articles and everything on them, or null. A Visitor gets it
    /// only from a seat in its live meeting (<see cref="MeetingAccess"/>).</summary>
    public async Task<Brief?> GetAsync(DateOnly date, CancellationToken ct = default)
    {
        var visitor = MeetingAccess.SeatedOn(user, _meetings, date);
        if (!visitor) RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await Load(db.Briefs.AsNoTracking()).FirstOrDefaultAsync(b => b.BriefDate == date, ct);
        // The day's brief is the meeting's: one put in its place since isn't the Visitor's to read.
        return visitor && brief is not null && !MeetingAccess.SeatedFor(user, _meetings, brief.Id)
            ? throw new ForbiddenException("You don't have access to briefs.") : brief;
    }

    internal static IQueryable<Brief> Load(IQueryable<Brief> q) => q
        .Include(b => b.Items).ThenInclude(i => i.Article).ThenInclude(a => a!.Bullets)
        .Include(b => b.Items).ThenInclude(i => i.Article).ThenInclude(a => a!.Screenshots).ThenInclude(s => s.File)
        .Include(b => b.Items).ThenInclude(i => i.Article).ThenInclude(a => a!.Tags).ThenInclude(t => t.Tag).ThenInclude(t => t!.Category)
        .Include(b => b.Items).ThenInclude(i => i.Article).ThenInclude(a => a!.Techniques)
        .Include(b => b.Items).ThenInclude(i => i.Article).ThenInclude(a => a!.Indicators)
        .Include(b => b.Items).ThenInclude(i => i.Article).ThenInclude(a => a!.Cves)
        .AsSplitQuery();

    /// <summary>The articles on the brief for <paramref name="date"/>, in its running order (none when there's no brief).</summary>
    public async Task<IReadOnlyList<BriefStop>> RunningOrderAsync(DateOnly date, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await db.Briefs.AsNoTracking().Where(b => b.BriefDate == date).SelectMany(b => b.Items).OrderBy(i => i.SortOrder)
            .Select(i => new BriefStop(i.ArticleId, i.Article!.Title)).ToListAsync(ct);
    }

    /// <summary>The brief for <paramref name="date"/>, started if there's none: presented by whoever the brief rotation names for that day, or the
    /// current analyst when the rotation names nobody. A past day's brief, written after the fact, is presented by the
    /// analyst starting it: whoever writes it up is the one who held that meeting far more often than the rota says.</summary>
    public async Task<Brief> GetOrStartAsync(DateOnly date, CancellationToken ct = default)
    {
        if (await GetAsync(date, ct) is { } existing) return existing;
        RequireWrite();
        if (clock.Days.DayOffReason(date) is { } why) throw new ArgumentException($"{why}, and briefs are held on working days.");
        await using (var db = await dbs.CreateAsync(ct))
        {
            var presenter = presenters is null || IsPast(date) ? null : await presenters.PresenterAsync(date, ct);
            db.Briefs.Add(new Brief
            {
                BriefDate = date, AnalystId = presenter?.Id ?? user.UserId, AnalystName = presenter?.Name ?? user.DisplayName,
                TeamNote = await PreviousTeamNoteAsync(db, date, ct),
            });
            // Two analysts opening today's brief at once: the date is unique, so the second save fails and reads the first.
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { /* read below: someone else's, or the error again if there's none */ }
        }
        return await GetAsync(date, ct) ?? throw new InvalidOperationException("The brief couldn't be started.");
    }

    /// <summary>Recent articles not on this brief, newest first; ready ones before drafts. A draft that has been on a brief
    /// (carried over from one, say) is offered however old it is.</summary>
    public async Task<IReadOnlyList<BriefCandidate>> CandidatesAsync(Guid briefId, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var since = clock.Now.ToUniversalTime().AddDays(-CandidateDays);
        // The briefs each article was on are read in the same query, per row: a second query taking every candidate's id
        // as a parameter grew with the Ready backlog, and past 2,100 of them SQL Server refuses it.
        var rows = await db.Articles.AsNoTracking()
            .Where(a => !db.BriefItems.Any(i => i.BriefId == briefId && i.ArticleId == a.Id))
            .Where(a => a.CreatedAtUtc >= since || a.Status == ArticleStatus.Ready
                        || (a.Status == ArticleStatus.Draft && db.BriefItems.Any(i => i.ArticleId == a.Id)))
            .Select(a => new
            {
                Row = new BriefCandidate(a.Id, a.Title, a.Classification, a.Priority, a.Tlp, a.Status, a.AuthorName,
                    a.CreatedAtUtc, null, a.AuthorId, a.WriterId ?? a.AuthorId, a.WriterName ?? a.AuthorName,
                    a.ModifiedAtUtc ?? a.CreatedAtUtc, a.WriterSinceUtc, a.HandoffNote),
                // Both start from the article's own brief items (indexed by article), not from the briefs.
                LastBriefed = db.BriefItems.Where(i => i.ArticleId == a.Id)
                    .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => (DateOnly?)b.BriefDate).Max(),
                // An article that went out on a brief sent without a meeting was briefed, though one sent before that
                // finished its articles (DistributionService) is still marked Draft or Ready: it isn't offered as still to be briefed.
                Went = db.BriefItems.Where(i => i.ArticleId == a.Id)
                    .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => b)
                    .Any(b => b.Status == BriefStatus.Sent && b.MeetingHeldAtUtc == null && b.PresentedAtUtc == null),
            })
            .ToListAsync(ct);
        return rows.Select(x => x.Row with
            {
                LastBriefed = x.LastBriefed,
                Status = x.Went && x.Row.Available ? ArticleStatus.Presented : x.Row.Status,
            })
            // The id last, so articles written at the same moment keep one order however the database returns them.
            .OrderBy(r => r.Status == ArticleStatus.Ready ? 0 : 1).ThenByDescending(r => r.CreatedAtUtc).ThenBy(r => r.Id).ToList();
    }

    /// <summary>Adds an article to the end of the running order, or at position <paramref name="at"/> (from 0) when
    /// given.</summary>
    public Task AddArticleAsync(Guid briefId, Guid articleId, int? at = null, CancellationToken ct = default) =>
        InsertAsync(briefId, new BriefItem { ArticleId = articleId }, at, ct);

    /// <summary>Undoes <see cref="RemoveItemAsync"/>: puts the article back at <paramref name="at"/> as it came off, with
    /// its discussed tick, the brief it was carried from and, while the meeting is still ended, what it was before the
    /// meeting marked it presented, so reopening the meeting still puts it back.</summary>
    public Task PutBackAsync(Guid briefId, BriefItem removed, int at, CancellationToken ct = default) =>
        InsertAsync(briefId, new BriefItem
        {
            ArticleId = removed.ArticleId, Discussed = removed.Discussed,
            CarriedFromBriefId = removed.CarriedFromBriefId, StatusBeforeMeeting = removed.StatusBeforeMeeting,
        }, at, ct);

    private async Task InsertAsync(Guid briefId, BriefItem item, int? at, CancellationToken ct)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await Editable(db, briefId, ct);
        var articleId = item.ArticleId;
        if (brief.Items.Any(i => i.ArticleId == articleId)) return;
        if (!await db.Articles.AnyAsync(a => a.Id == articleId, ct)) throw new KeyNotFoundException("That article no longer exists.");
        var ordered = brief.Items.OrderBy(i => i.SortOrder).ToList();
        item.BriefId = brief.Id;
        // Reopened since it came off: that meeting's marking is undone, so there's nothing for a later reopen to put back.
        if (brief.PresentedAtUtc is null) item.StatusBeforeMeeting = null;
        ordered.Insert(Math.Clamp(at ?? ordered.Count, 0, ordered.Count), item);
        Number(ordered);
        db.BriefItems.Add(item);
        Touch(brief);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // Deleted (a draft) between the check above and this save: the article's foreign key refused the item.
            await using var now = await dbs.CreateAsync(ct);
            if (!await now.Articles.AnyAsync(a => a.Id == articleId, ct)) throw new KeyNotFoundException("That article no longer exists.", ex);
            // A colleague added the same article at the same moment: it's on the brief, as asked.
            if (await now.BriefItems.AnyAsync(i => i.BriefId == briefId && i.ArticleId == articleId, ct)) return;
            throw;
        }
    }

    /// <summary>Takes an item off the brief (the article is kept), returning it as it was for <see cref="PutBackAsync"/>,
    /// or null when it was gone already.</summary>
    public async Task<BriefItem?> RemoveItemAsync(Guid briefId, Guid itemId, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await Editable(db, briefId, ct);
        if (brief.Items.FirstOrDefault(i => i.Id == itemId) is not { } item) return null;
        TakeOff(db, brief, item);
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>Takes an item off a brief read with its items, in the caller's save: the running order closes up.</summary>
    internal static void TakeOff(IAppDbContext db, Brief brief, BriefItem item)
    {
        db.BriefItems.Remove(item);
        brief.Items.Remove(item);
        Number(brief.Items.OrderBy(i => i.SortOrder));
        Touch(brief);
    }

    /// <summary>Moves an article up (negative) or down (positive) the running order.</summary>
    public async Task MoveItemAsync(Guid briefId, Guid itemId, int by, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await Editable(db, briefId, ct);
        var ordered = brief.Items.OrderBy(i => i.SortOrder).ToList();
        var at = ordered.FindIndex(i => i.Id == itemId);
        // At an end already (or not on the brief): nothing moves, and the brief isn't touched.
        if (at < 0 || Math.Clamp(at + by, 0, ordered.Count - 1) == at) return;
        AdminLists.Move(ordered, at, by, (item, n) => item.SortOrder = n);
        Touch(brief);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Puts the articles in the order given (the ids of this brief's items).</summary>
    public async Task ReorderAsync(Guid briefId, IReadOnlyList<Guid> itemIds, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await Editable(db, briefId, ct);
        var rank = itemIds.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        Number(brief.Items.OrderBy(i => rank.GetValueOrDefault(i.Id, int.MaxValue)).ThenBy(i => i.SortOrder));
        Touch(brief);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Saves the presenter and the title slide line with its marking. A page passes the details its form started from as
    /// <paramref name="loaded"/>: then what it didn't change keeps what's saved now, and what it changed is refused
    /// (<see cref="StaleEditException"/>) when someone else changed it too since. Null saves them all as given.
    /// </summary>
    public async Task SetDetailsAsync(Guid briefId, string analystId, string analystName, string? intro, TlpLevel introTlp = TlpLevel.Clear,
        BriefDetails? loaded = null, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await db.Briefs.FirstOrDefaultAsync(b => b.Id == briefId, ct) ?? throw new KeyNotFoundException("That brief no longer exists.");
        // The presenter and title slide line went out with the send, as the running order did; the page hides the form too.
        if (brief.Status == BriefStatus.Sent) throw new InvalidOperationException("This brief has been sent; its details are fixed.");
        if (await SendPendingAsync(db, briefId, ct)) throw new InvalidOperationException(DetailsHeldForSend);
        var now = BriefDetails.Of(brief);
        var details = new BriefDetails(analystId.Trim(), ArticleService.CleanOrNull(intro, 2000, multiline: true), Tlp.Checked(introTlp));
        if (loaded is not null)
        {
            var stale = false;
            details = details.Merge(loaded, now, ref stale);
            if (stale) throw new StaleEditException(DetailsSavedMeanwhile);
        }
        // A presenter left as it is keeps the name it was saved with, and whoever ran the meeting. One chosen replaces both:
        // the meeting may have been started by mistake. One still live writes who presented it as it ends.
        if (loaded is null || details.AnalystId != now.AnalystId)
            (brief.AnalystId, brief.AnalystName, brief.PresentedByName) = (details.AnalystId, ArticleService.Clean(analystName, 200), null);
        (brief.Intro, brief.IntroTlp) = (details.Intro, details.IntroTlp);
        Touch(brief);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Saves the team's opening note (Markdown; blank clears it), and marks it reviewed for this brief: saved unchanged,
    /// it's kept as still current. Refused once the brief is sent, as its other content is: the note went out in the team
    /// email as it was then. With <paramref name="editVersion"/> (the brief's <see cref="Brief.EditVersion"/> when the note
    /// was opened to edit), it's refused (<see cref="StaleEditException"/>) if the brief has been saved since, so a
    /// colleague's note isn't overwritten unseen; null skips the check.
    /// </summary>
    public async Task SetTeamNoteAsync(Guid briefId, string? note, Guid? editVersion = null, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await db.Briefs.FirstOrDefaultAsync(b => b.Id == briefId, ct) ?? throw new KeyNotFoundException("That brief no longer exists.");
        if (brief.Status == BriefStatus.Sent) throw new InvalidOperationException("This brief has been sent; its title slide line is fixed.");
        if (await SendPendingAsync(db, briefId, ct)) throw new InvalidOperationException(DetailsHeldForSend);
        if (editVersion is { } v && v != brief.EditVersion) throw new StaleEditException(NoteSavedMeanwhile);
        var text = ArticleService.CleanOrNull(note, TeamNoteMax, multiline: true);
        if (text == brief.TeamNote && brief.TeamNoteReviewedAtUtc is not null) return;
        brief.TeamNote = text;
        brief.TeamNoteReviewedAtUtc = clock.Now.ToUniversalTime();   // who saved it is in the brief's audit trail
        Touch(brief);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) when (editVersion is not null) { throw new StaleEditException(NoteSavedMeanwhile); }
    }

    // The send's outcome finishes the brief with these as they are then, so they stay as the email had them; a send
    // freezing after the check moves the brief's edit version, so the save fails.
    private const string DetailsHeldForSend =
        "An edition of this brief is being sent, or whether it went isn't known yet, so its details can't change. Check the send log first.";

    private const string DetailsSavedMeanwhile =
        "Someone else changed this brief's presenter or title slide line since you opened it. Reload to see theirs, then save yours again.";

    private const string NoteSavedMeanwhile = "Someone else saved this brief since you opened the note. Reload to see theirs, then save yours again.";

    /// <summary>
    /// Whether <paramref name="brief"/>'s opening note is the previous brief's, carried forward and not yet looked at for
    /// this one (neither changed nor kept as still current), while there's still a meeting to read it at.
    /// </summary>
    public static bool TeamNoteCarriedOver(Brief brief) =>
        !string.IsNullOrWhiteSpace(brief.TeamNote) && brief.TeamNoteReviewedAtUtc is null
        && brief.Status is BriefStatus.Draft or BriefStatus.Ready && brief.PresentedAtUtc is null && brief.MeetingHeldAtUtc is null;

    // The team note a brief for date starts with: the latest earlier brief's, so standing items roll forward. A note
    // cleared on that brief stays cleared, rather than an older one coming back. It's flagged until it's reviewed
    // (TeamNoteCarriedOver).
    private static Task<string?> PreviousTeamNoteAsync(IAppDbContext db, DateOnly date, CancellationToken ct) =>
        db.Briefs.AsNoTracking().Where(b => b.BriefDate < date).OrderByDescending(b => b.BriefDate)
            .Select(b => b.TeamNote).FirstOrDefaultAsync(ct);

    /// <summary>Marks the brief Ready for the meeting (refused while an article on it isn't ready).</summary>
    public async Task MarkReadyAsync(Guid briefId, bool ready, CancellationToken ct = default)
    {
        RequireWrite();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await Load(db.Briefs).FirstOrDefaultAsync(b => b.Id == briefId, ct) ?? throw new KeyNotFoundException("That brief no longer exists.");
        if (brief.Status is BriefStatus.Presented or BriefStatus.Sent) return;
        if (ready)
        {
            if (brief.Items.Count == 0) throw new InvalidOperationException("Add an article first.");
            var gaps = brief.Items.Select(i => i.Article!).Where(a => ArticleChecks.For(a).Any(c => c.Blocking)).Select(a => a.Title).ToList();
            if (gaps.Count > 0) throw new InvalidOperationException("Not ready yet: " + string.Join("; ", gaps.Take(3)) + (gaps.Count > 3 ? "…" : ""));
        }
        brief.Status = ready ? BriefStatus.Ready : BriefStatus.Draft;
        Touch(brief);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Ticks an article off (or back on) during the meeting.</summary>
    public async Task SetDiscussedAsync(Guid itemId, bool discussed, CancellationToken ct = default)
    {
        RequirePresent();
        await using var db = await dbs.CreateAsync(ct);
        if (await db.BriefItems.FirstOrDefaultAsync(i => i.Id == itemId, ct) is not { } item) return;
        item.Discussed = discussed;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Keeps who has presented the brief's live meeting so far on the brief, as it starts and each time it changes hands:
    /// a meeting is in memory only, so one dropped once everyone left, or lost to a restart, and then ended from the brief
    /// page still names who ran it rather than the presenter it was given. The meeting's end writes it again, as the final
    /// word. Nothing when the meeting isn't live, or the brief has been sent (its record is what went out). The edit
    /// version is left alone: a colleague editing the brief meanwhile isn't refused for it.
    /// </summary>
    public async Task RecordPresentersAsync(Guid briefId, CancellationToken ct = default)
    {
        RequirePresent();
        if (_meetings.PresentersOf(briefId) is not { Count: > 0 } presenters) return;
        var name = ArticleService.Clean(Names(presenters), PresentedByMax);
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbs.CreateAsync(ct);
            if (await db.Briefs.FirstOrDefaultAsync(b => b.Id == briefId, ct) is not { } brief || brief.Status == BriefStatus.Sent
                || brief.PresentedByName == name) return;
            brief.PresentedByName = name;
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException) when (attempt < 3) { /* a colleague saved the brief at that moment: read again */ }
        }
    }

    /// <summary>
    /// Records that the meeting happened: the brief and its articles are Presented. Two times are kept: when the meeting
    /// was held (<paramref name="heldAtUtc"/>; by default now, or the usual meeting time on a past day's brief) and when
    /// this was recorded (the clock). The meeting can't be held before its day or in the future.
    /// <para>Articles in <paramref name="carry"/> that weren't discussed go on the next business day's brief instead of
    /// being marked presented; the result is that day, or null when nothing was carried.</para>
    /// </summary>
    public async Task<DateOnly?> MarkPresentedAsync(Guid briefId, DateTimeOffset? heldAtUtc = null, IReadOnlyCollection<Guid>? carry = null,
        CancellationToken ct = default)
    {
        RequirePresent();
        if (carry is { Count: > 0 }) RequireWrite();
        // The meeting's end and the carry are one save: a colleague editing, starting or sending the next brief at the same
        // moment fails it whole, and it's tried again on what's there now, so the meeting never ends with its carry lost.
        for (var attempt = 1; ; attempt++)
        {
            try { return await MarkPresentedOnceAsync(briefId, heldAtUtc, carry, ct); }
            catch (DbUpdateException) when (attempt < 3) { /* read again and redo */ }
        }
    }

    private async Task<DateOnly?> MarkPresentedOnceAsync(Guid briefId, DateTimeOffset? heldAtUtc, IReadOnlyCollection<Guid>? carry, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var brief = await db.Briefs.Include(b => b.Items).ThenInclude(i => i.Article).FirstOrDefaultAsync(b => b.Id == briefId, ct)
                    ?? throw new KeyNotFoundException("That brief no longer exists.");
        if (brief.Status == BriefStatus.Sent) return null;
        var carried = brief.Items.Where(i => !i.Discussed && carry?.Contains(i.ArticleId) == true).OrderBy(i => i.SortOrder).Select(i => i.ArticleId).ToList();
        var next = clock.Days.Next(brief.BriefDate);
        var later = carried.Count == 0 ? null : await db.Briefs.Include(b => b.Items).FirstOrDefaultAsync(b => b.BriefDate == next, ct);
        // A next brief whose meeting has been held won't present what's carried to it, so it's refused as a sent one is.
        if (later?.Status is BriefStatus.Sent or BriefStatus.Presented)
            throw new InvalidOperationException($"The brief for {next:ddd MMM d} has been {(later.Status == BriefStatus.Sent ? "sent" : "presented")}, so nothing can be carried to it.");
        if (later is not null && await SendPendingAsync(db, later.Id, ct))
            throw new InvalidOperationException($"An edition of the brief for {next:ddd MMM d} is being sent, or whether it went isn't known yet, so nothing can be carried to it.");

        brief.Status = BriefStatus.Presented;
        var now = clock.Now.ToUniversalTime();
        var held = heldAtUtc?.ToUniversalTime() ?? (IsPast(brief.BriefDate) ? clock.MeetingStart(brief.BriefDate).ToUniversalTime() : now);
        if (MeetingDay.Before(clock, brief.BriefDate, held)) throw new ArgumentException(MeetingDay.TooEarly);
        if (held > now.AddMinutes(5)) throw new ArgumentException("The meeting can't be in the future.");
        // Ended already (from present mode, as the brief page's End was clicked): an article that end carried to a later
        // brief is that brief's to present, so it keeps its status.
        HashSet<Guid> onLater = brief.PresentedAtUtc is null ? [] : await LaterBriefedAsync(db, brief, ct);
        brief.MeetingHeldAtUtc ??= held;
        brief.PresentedAtUtc ??= now;
        // Ended from its live meeting: whoever presented it there, which may not be the presenter it was given.
        if (_meetings.PresentersOf(briefId) is { Count: > 0 } presentedBy) brief.PresentedByName = ArticleService.Clean(Names(presentedBy), PresentedByMax);
        // An article carried to the next brief wasn't presented; it keeps its status for that meeting. What each article
        // was before this meeting marked it is kept on its item, so reopening the meeting can put it back.
        foreach (var item in brief.Items.Where(i => !carried.Contains(i.ArticleId) && !onLater.Contains(i.ArticleId)))
        {
            if (item.Article!.Status == ArticleStatus.Presented) continue;
            item.StatusBeforeMeeting ??= item.Article.Status;
            item.Article.Status = ArticleStatus.Presented;
        }
        Touch(brief);
        if (carried.Count > 0) await CarryAsync(db, brief.Id, later, next, carried, ct);
        await db.SaveChangesAsync(ct);
        return carried.Count == 0 ? null : next;
    }

    // Puts the carried articles at the end of the next brief's running order, starting that brief if there's none yet, as
    // GetOrStartAsync would; saved with the meeting's end.
    private async Task CarryAsync(IAppDbContext db, Guid from, Brief? later, DateOnly next, IReadOnlyList<Guid> carried, CancellationToken ct)
    {
        if (later is null)
        {
            var presenter = presenters is null || IsPast(next) ? null : await presenters.PresenterAsync(next, ct);
            later = new Brief
            {
                BriefDate = next, AnalystId = presenter?.Id ?? user.UserId, AnalystName = presenter?.Name ?? user.DisplayName,
                TeamNote = await PreviousTeamNoteAsync(db, next, ct),
            };
            db.Briefs.Add(later);
        }
        var ordered = later.Items.OrderBy(i => i.SortOrder).ToList();
        foreach (var id in carried.Where(id => later.Items.All(i => i.ArticleId != id)))
        {
            var item = new BriefItem { BriefId = later.Id, ArticleId = id, CarriedFromBriefId = from };
            ordered.Add(item);
            later.Items.Add(item);
        }
        Number(ordered);
        Touch(later);
    }

    /// <summary>
    /// What reopening the brief's meeting would do (<see cref="ReopenAsync"/>), or why it can't be: the confirmation
    /// says how many articles come back, and from which day.
    /// </summary>
    public async Task<Reopening> ReopeningAsync(Guid briefId, CancellationToken ct = default)
    {
        RequirePresent();
        await using var db = await dbs.CreateAsync(ct);
        var brief = await db.Briefs.AsNoTracking().FirstOrDefaultAsync(b => b.Id == briefId, ct) ?? throw new KeyNotFoundException("That brief no longer exists.");
        var later = await CarriedOnAsync(db, briefId, ct);
        return Plan(brief, later, await SendPendingAsync(db, briefId, ct), await SendingOfAsync(db, later, ct), _meetings.IsLive(briefId));
    }

    /// <summary>
    /// Reopens the brief's meeting: a Presented brief goes back to Ready, so it can be presented again. The meeting's
    /// times are cleared (the audit trail keeps them); each article the meeting marked presented goes back to what it
    /// was (one presented before, on an earlier brief, is left alone); and the articles it carried come off the next
    /// brief and are this one's again. Something a colleague put on that brief by hand stays, as do that brief and its
    /// note. Refused once the brief is sent or finished as not sent, and once the brief the articles were carried to
    /// has been presented or sent, or has an edition being sent. The meeting's attendees, notes and discussed ticks are kept for when it resumes.
    /// </summary>
    public async Task<Reopening> ReopenAsync(Guid briefId, CancellationToken ct = default)
    {
        RequirePresent();
        // One save, as the meeting's end is: a colleague editing the next brief at the same moment fails it whole, and
        // it's tried again on what's there now.
        for (var attempt = 1; ; attempt++)
        {
            try { return await ReopenOnceAsync(briefId, ct); }
            catch (DbUpdateConcurrencyException) when (attempt < 3) { /* read again and redo */ }
        }
    }

    private async Task<Reopening> ReopenOnceAsync(Guid briefId, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var brief = await db.Briefs.Include(b => b.Items).ThenInclude(i => i.Article).FirstOrDefaultAsync(b => b.Id == briefId, ct)
                    ?? throw new KeyNotFoundException("That brief no longer exists.");
        var later = await CarriedOnAsync(db, briefId, ct);
        var plan = Plan(brief, later, await SendPendingAsync(db, briefId, ct), await SendingOfAsync(db, later, ct), _meetings.IsLive(briefId));
        if (plan.Blocked is { } why) throw new InvalidOperationException(why);
        if (plan.Carried > 0) RequireWrite();

        // An article presented on a later brief since (put on that one by hand) stays presented.
        var ids = brief.Items.Select(i => i.ArticleId).ToList();
        var elsewhere = (await db.BriefItems.AsNoTracking()
            .Where(i => ids.Contains(i.ArticleId) && i.BriefId != briefId)
            .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => new { i.ArticleId, b.BriefDate, b.Status })
            .Where(x => x.BriefDate > brief.BriefDate && (x.Status == BriefStatus.Presented || x.Status == BriefStatus.Sent))
            .Select(x => x.ArticleId).ToListAsync(ct)).ToHashSet();
        foreach (var item in brief.Items.Where(i => i.StatusBeforeMeeting is not null))
        {
            if (item.Article is { Status: ArticleStatus.Presented } a && !elsewhere.Contains(a.Id)) a.Status = item.StatusBeforeMeeting!.Value;
            item.StatusBeforeMeeting = null;
        }
        foreach (var next in later)
        {
            foreach (var item in next.Items.Where(i => i.CarriedFromBriefId == briefId).ToList())
            {
                next.Items.Remove(item);
                db.BriefItems.Remove(item);
            }
            Number(next.Items.OrderBy(i => i.SortOrder));
            Touch(next);
        }
        brief.Status = BriefStatus.Ready;
        brief.MeetingHeldAtUtc = null;
        brief.PresentedAtUtc = null;
        brief.PresentedByName = null;
        Touch(brief);
        await db.SaveChangesAsync(ct);
        return plan;
    }

    // The briefs holding articles this brief's meeting carried to them, earliest first, with their items.
    private static Task<List<Brief>> CarriedOnAsync(IAppDbContext db, Guid briefId, CancellationToken ct) =>
        db.Briefs.Include(b => b.Items).Where(b => b.Items.Any(i => i.CarriedFromBriefId == briefId))
            .OrderBy(b => b.BriefDate).ToListAsync(ct);

    // Whether a real send of the brief is with the relay, or went without its outcome being known: when it lands (or is
    // settled as gone) it finishes the brief, so a meeting reopened meanwhile would be finished as if none was held (and
    // one finished as not sent meanwhile, as if it never went). A send freezing after this read moves the brief's edit
    // version, so the reopen's (or the finish's) save fails and reads it again.
    internal static Task<bool> SendPendingAsync(IAppDbContext db, Guid briefId, CancellationToken ct) =>
        db.BriefSends.AnyAsync(s => s.BriefId == briefId && !s.IsTest && (s.Status == SendStatus.Sending || s.Status == SendStatus.Unknown), ct);

    // The first of the briefs the meeting carried to that has a send pending (as SendPendingAsync): taking the carried
    // articles off it now would leave them missing from the brief that emailed them.
    private static async Task<Brief?> SendingOfAsync(IAppDbContext db, IReadOnlyList<Brief> later, CancellationToken ct)
    {
        if (later.Count == 0) return null;
        var ids = later.Select(b => (Guid?)b.Id).ToList();
        var pending = await db.BriefSends.Where(s => ids.Contains(s.BriefId) && !s.IsTest && (s.Status == SendStatus.Sending || s.Status == SendStatus.Unknown))
            .Select(s => s.BriefId).Distinct().ToListAsync(ct);
        return later.FirstOrDefault(b => pending.Contains(b.Id));
    }

    // What reopening would bring back, or why it can't be done.
    private static Reopening Plan(Brief brief, IReadOnlyList<Brief> later, bool sendPending, Brief? laterSending, bool live)
    {
        var carried = later.Sum(b => b.Items.Count(i => i.CarriedFromBriefId == brief.Id));
        var to = later.Select(b => (DateOnly?)b.BriefDate).FirstOrDefault();
        var moved = later.FirstOrDefault(b => b.Status is BriefStatus.Presented or BriefStatus.Sent);
        var blocked = brief.Status switch
        {
            BriefStatus.Sent when brief.NotSentAtUtc is not null => "This brief was finished as not sent, so its meeting can't be reopened.",
            BriefStatus.Sent => "This brief has been sent, so its meeting can't be reopened.",
            not BriefStatus.Presented => "The meeting hasn't been ended, so there's nothing to reopen.",
            _ when live => MeetingLive,
            _ when sendPending =>
                "An edition of this brief is being sent, or whether it went isn't known yet, so the meeting can't be reopened. Check the send log first.",
            _ when moved is not null =>
                $"The brief for {moved.BriefDate.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture)} has been "
                + $"{(moved.Status == BriefStatus.Sent ? "sent" : "presented")}, so the articles carried to it can't come back and the meeting can't be reopened.",
            _ when laterSending is not null =>
                $"An edition of the brief for {laterSending.BriefDate.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture)} is being sent, "
                + "or whether it went isn't known yet, so the articles carried to it can't come back and the meeting can't be reopened. Check the send log first.",
            _ => null,
        };
        return new Reopening(carried, to, blocked);
    }

    // The brief's articles that are also on a later brief not yet sent.
    internal static async Task<HashSet<Guid>> LaterBriefedAsync(IAppDbContext db, Brief brief, CancellationToken ct)
    {
        var ids = brief.Items.Select(i => i.ArticleId).ToList();
        return (await db.BriefItems.AsNoTracking().Where(i => ids.Contains(i.ArticleId) && i.BriefId != brief.Id)
            .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => new { i.ArticleId, b.BriefDate, b.Status })
            .Where(x => x.BriefDate > brief.BriefDate && x.Status != BriefStatus.Sent)
            .Select(x => x.ArticleId).ToListAsync(ct)).ToHashSet();
    }

    /// <summary>What each article on the brief still needs, by article id; with the company-wide edition's ceiling, the
    /// checks that depend on it too.</summary>
    public static IReadOnlyDictionary<Guid, IReadOnlyList<ArticleCheck>> Readiness(Brief brief, TlpLevel? companyCeiling = null) =>
        brief.Items.Where(i => i.Article is not null).ToDictionary(i => i.ArticleId, i => ArticleChecks.For(i.Article!, companyCeiling));

    /// <summary>The brief date "today" means, in the organization's time zone.</summary>
    public DateOnly CurrentDate => clock.CurrentBriefDate;

    /// <summary>A day before today: its brief is being written after the fact.</summary>
    public bool IsPast(DateOnly date) => date < clock.Today;

    /// <summary>The actions raised from the brief's articles, as the team edition lists them.</summary>
    public async Task<ILookup<Guid, EditionAction>> EditionActionsAsync(Brief brief, CancellationToken ct = default)
    {
        if (!MeetingAccess.SeatedFor(user, _meetings, brief.Id)) RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return await BriefEditions.ActionsAsync(db, brief, ct);
    }

    /// <summary>The articles the brief's meeting carried to a later brief, each with that brief's day, for its recap.</summary>
    public async Task<IReadOnlyList<(Guid ArticleId, DateOnly To)>> CarriedAsync(Guid briefId, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        return (await db.BriefItems.AsNoTracking().Where(i => i.CarriedFromBriefId == briefId)
                .Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => new { i.ArticleId, b.BriefDate }).ToListAsync(ct))
            .Select(x => (x.ArticleId, x.BriefDate)).ToList();
    }

    private static async Task<Brief> Editable(IAppDbContext db, Guid briefId, CancellationToken ct)
    {
        var brief = await db.Briefs.Include(b => b.Items).FirstOrDefaultAsync(b => b.Id == briefId, ct)
                    ?? throw new KeyNotFoundException("That brief no longer exists.");
        if (brief.Status == BriefStatus.Sent) throw new InvalidOperationException("This brief has been sent; its articles are fixed.");
        // The send's outcome finishes the brief with the running order as it is then, so it stays as the email froze it.
        if (await SendPendingAsync(db, briefId, ct)) throw new InvalidOperationException(ArticlesHeldForSend);
        return brief;
    }

    internal const string ArticlesHeldForSend =
        "An edition of this brief is being sent, or whether it went isn't known yet, so its articles can't change. Check the send log first.";

    // The running order as given, numbered from 0.
    private static void Number(IEnumerable<BriefItem> ordered)
    {
        var i = 0;
        foreach (var item in ordered.ToList()) item.SortOrder = i++;
    }

    private static void Touch(Brief brief) => brief.EditVersion = Guid.NewGuid();

    private void RequireRead()
    {
        if (!user.Has(Permission.ReadTeamEdition)) throw new ForbiddenException("You don't have access to briefs.");
    }

    private void RequireWrite()
    {
        if (!user.Has(Permission.WriteArticles)) throw new ForbiddenException("Only analysts can build briefs.");
    }

    private void RequirePresent()
    {
        if (!user.Has(Permission.PresentBriefs)) throw new ForbiddenException("Only analysts can run the meeting.");
    }
}
