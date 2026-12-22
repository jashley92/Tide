using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Distribution;
using Tide.Application.Org;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Api;

/// <summary>Posts a webhook's JSON body; the status code, or why it failed.</summary>
public interface IWebhookPoster
{
    Task<(int? Status, string? Error)> PostAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default);
}

/// <summary>A webhook as the API page lists it: never its secret. <paramref name="Ceiling"/> is the one it's held to
/// now: its own, or the team edition's where that's since been set lower.</summary>
public sealed record WebhookRow(Guid Id, string Url, IReadOnlyList<string> Events, bool Enabled, DateTimeOffset? LastAtUtc, int? LastStatus, string? LastError,
    TlpLevel Ceiling, bool SkipAboveCeiling, bool CeilingCarriedOver, WebhookFormat Format, IReadOnlyList<Guid> Teams);

/// <summary>How a webhook posts: the highest TLP whose content it carries (never RED, never above the team edition's),
/// whether an event above that is posted without its content or not at all, its body's format, and the owning teams
/// whose actions it's sent (none: every team).</summary>
public sealed record WebhookSetup(TlpLevel Ceiling = TlpLevel.Green, bool SkipAboveCeiling = false, WebhookFormat Format = WebhookFormat.Json,
    IReadOnlyCollection<Guid>? Teams = null);

/// <summary>A run of the webhook job: the posts the receivers took (a 2xx), and for each hook whose post failed, its
/// address and why.</summary>
public sealed record WebhookRun(int Sent, IReadOnlyList<string> Failed);

/// <summary>A webhook just added: the only time its signing secret is shown.</summary>
public sealed record AddedWebhook(Guid Id, string Secret);

/// <summary>
/// Webhooks (EP-75): TIDE posts to an administrator's address when an action is raised, when one becomes overdue, and
/// when a brief is sent. Each post is signed: <c>X-Tide-Signature: sha256=</c> the HMAC-SHA256, with the hook's secret,
/// of the <c>X-Tide-Timestamp</c> value, a dot, and the body. The background job sends what happened since the last
/// run, once it's at least <see cref="SettleDelay"/> old; a failed post is tried again on the next, and the page shows the last result. An action is held at its article's
/// TLP, as the team edition holds it: one raised from an article above the team edition's ceiling is never posted, and
/// each action posted carries its article's marking. Each hook also has its own ceiling (<see cref="Webhook.MaxTlp"/>,
/// GREEN for a new one), as its receiver may be wider than the team edition's list: an event above it is posted without
/// its title or subject (which team, which number, where to look), or not at all, as the hook is set.
/// </summary>
public sealed class WebhookService(IAppDbContextFactory dbs, ICurrentUser user, ISecretProtector secrets, IWebhookPoster poster, OrgClock clock,
    IOptions<AppOptions> app, TimeProvider time, Settings.DistributionSettings editions, ILogger<WebhookService> log)
{
    /// <summary>The Data Protection purpose a webhook's signing secret is kept under.</summary>
    public const string SecretPurpose = "Tide.Webhooks.Secret.v1";

    public const string ActionRaised = "action.raised";
    public const string ActionOverdue = "action.overdue";
    public const string BriefSent = "brief.sent";
    public static readonly IReadOnlyList<string> Events = [ActionRaised, ActionOverdue, BriefSent];
    public const int MaxPerRun = 100;

    /// <summary>How old an action raised or a brief sent must be before a run posts it.</summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one run may spend posting, shared among the hooks. A post may take up to 15 seconds (the poster's timeout)
    /// and a hook may send <see cref="MaxPerRun"/> a run, so a receiver that answers just in time would hold a run for some
    /// 25 minutes a hook: past the job's 15-minute hang limit (<see cref="Operations.JobMonitor.Webhooks"/>), shown as hung,
    /// with every other hook waiting behind it. Five minutes leaves that limit plenty of room for the queries and a last
    /// post begun just before the budget ran out; what's left goes in the next run, a minute later.
    /// </summary>
    public static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<WebhookRow>> ListAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        var (_, team) = await editions.ReadAsync(ct);
        await using var db = await dbs.CreateAsync(ct);
        return (await db.Webhooks.AsNoTracking().OrderBy(w => w.Url).ToListAsync(ct))
            .Select(w => new WebhookRow(w.Id, w.Url, EventsOf(w.Events), w.Enabled, w.LastAtUtc, w.LastStatus, w.LastError,
                w.MaxTlp.Lower(team), w.SkipAboveCeiling, w.CeilingCarriedOver, w.Format, TeamsOf(w.Teams) ?? []))
            .ToList();
    }

    /// <summary>Adds a webhook, set as <paramref name="setup"/> says (by default: GREEN, an event above it posted
    /// without its content, TIDE's JSON, every team).</summary>
    public async Task<AddedWebhook> AddAsync(string url, IReadOnlyCollection<string> events, WebhookSetup? setup = null, CancellationToken ct = default)
    {
        RequireAdmin();
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || u.ToString().Length > 2000)
            throw new ArgumentException("A webhook needs an https address: what it's sent can include action titles.");
        var chosen = Events.Where(events.Contains).ToList();
        if (chosen.Count == 0) throw new ArgumentException("Choose at least one event.");
        setup ??= new WebhookSetup();
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var db = await dbs.CreateAsync(ct);
        var hook = new Webhook { Url = u.ToString(), Events = string.Join(' ', chosen), Secret = secrets.Protect(SecretPurpose, secret), SentUpToUtc = time.GetUtcNow() };
        await ApplyAsync(db, hook, setup, ct);
        db.Webhooks.Add(hook);
        await db.SaveChangesAsync(ct);
        return new AddedWebhook(hook.Id, secret);
    }

    /// <summary>Changes how a webhook posts. Saved by an administrator, a ceiling carried over on upgrade counts as reviewed.
    /// A page passes the setup it showed as <paramref name="loaded"/>: then only a setting changed on it is saved, so
    /// another administrator's change to the rest stands, and one changed here that someone else has changed since is
    /// refused (<see cref="Articles.StaleEditException"/>) rather than put back.</summary>
    public async Task UpdateAsync(Guid id, WebhookSetup setup, WebhookSetup? loaded = null, CancellationToken ct = default)
    {
        RequireAdmin();
        await dbs.SerializedAsync(async db =>
        {
            var hook = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == id, ct) ?? throw new KeyNotFoundException("That webhook no longer exists.");
            if (loaded is not null)
            {
                // The ceiling as the page showed it: held to the team edition's.
                var (_, team) = await editions.ReadAsync(ct);
                var stale = false;
                setup = new WebhookSetup(
                    StaleMerge.Pick(setup.Ceiling, loaded.Ceiling, hook.MaxTlp.Lower(team), ref stale),
                    StaleMerge.Pick(setup.SkipAboveCeiling, loaded.SkipAboveCeiling, hook.SkipAboveCeiling, ref stale),
                    StaleMerge.Pick(setup.Format, loaded.Format, hook.Format, ref stale),
                    TeamsOf(StaleMerge.Pick(TeamsKey(setup.Teams), TeamsKey(loaded.Teams), TeamsKey(TeamsOf(hook.Teams)), ref stale)));
                if (stale) throw new Articles.StaleEditException("Someone else changed this webhook since this page loaded it, so yours wasn't saved. It's shown as they left it: make your change again.");
            }
            await ApplyAsync(db, hook, setup, ct);
            hook.CeilingCarriedOver = false;
        }, ct);
    }

    // A team filter as one value to compare: the same teams in any order are the same filter.
    private static string TeamsKey(IEnumerable<Guid>? teams) => string.Join(' ', (teams ?? []).Distinct().Order());

    /// <summary>The highest ceiling a webhook may be set to now: the team edition's, and never RED (named recipients only).</summary>
    public async Task<TlpLevel> HighestCeilingAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        return Highest((await editions.ReadAsync(ct)).Team);
    }

    private static TlpLevel Highest(TlpLevel team) => team.Lower(TlpLevel.AmberStrict);

    // The setup checked, then set on the hook. The ceiling is never RED (named recipients only) and never above the team
    // edition's: a receiver gets no more than that edition's readers do.
    private async Task ApplyAsync(IAppDbContext db, Webhook hook, WebhookSetup setup, CancellationToken ct)
    {
        var ceiling = Tlp.Checked(setup.Ceiling);
        if (ceiling == TlpLevel.Red) throw new ArgumentException("A webhook can't carry TLP:RED: RED is for named recipients only.");
        var (_, team) = await editions.ReadAsync(ct);
        if (ceiling.Above(team))
            throw new ArgumentException($"A webhook can't carry more than the team edition does ({Tlp.Label(team)}). Choose that or lower.");
        if (!Enum.IsDefined(setup.Format)) throw new ArgumentException("That isn't a webhook format.");
        var teams = (setup.Teams ?? []).Distinct().ToList();
        if (teams.Count > Webhook.MaxTeams) throw new ArgumentException($"A webhook can be filtered to at most {Webhook.MaxTeams} teams.");
        if (teams.Count > 0 && await db.Teams.CountAsync(t => teams.Contains(t.Id), ct) != teams.Count)
            throw new ArgumentException("A team chosen for the webhook no longer exists. Reload the page and choose again.");
        (hook.MaxTlp, hook.SkipAboveCeiling, hook.Format) = (ceiling, setup.SkipAboveCeiling, setup.Format);
        hook.Teams = teams.Count == 0 ? null : string.Join(' ', teams);
    }

    public async Task SetEnabledAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var hook = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == id, ct) ?? throw new KeyNotFoundException("That webhook no longer exists.");
        // Already as asked (a colleague switched it first, and this page was stale): nothing changes. Turned on again, an
        // on hook would skip the backlog its receiver hasn't taken yet.
        if (hook.Enabled == enabled) return;
        hook.Enabled = enabled;
        // Switched back on, it starts from now: what happened while it was off isn't sent in a burst.
        if (enabled)
        {
            hook.SentUpToUtc = time.GetUtcNow();
            hook.OverdueSentFor = clock.Today.AddDays(-1);
            (hook.MomentCursor, hook.OverdueCursor) = (null, null);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(Guid id, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var hook = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == id, ct) ?? throw new KeyNotFoundException("That webhook no longer exists.");
        db.Webhooks.Remove(hook);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Sends a "ping" to the hook now, to check the address and the signature; the result is shown on the page.</summary>
    public async Task<(int? Status, string? Error)> TestAsync(Guid id, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var hook = await db.Webhooks.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct) ?? throw new KeyNotFoundException("That webhook no longer exists.");
        const string Ping = "A test from TIDE.";
        var result = await PostAsync(hook, "ping", $"ping:{Guid.NewGuid()}", new Notice(new { message = Ping }, Ping, Link(""), null), ct);
        Record(hook, result);
        await SaveAsync(db, hook, null, ct);
        return result;
    }

    /// <summary>Whether any webhook is switched on: the background job is on only then.</summary>
    public async Task<bool> AnyEnabledAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        return await db.Webhooks.AnyAsync(w => w.Enabled, ct);
    }

    /// <summary>
    /// The background job: for each enabled hook, posts what happened since its last run (actions raised, briefs sent)
    /// and, once a day, the actions that became overdue. A hook stops at its first failure and tries again next run.
    /// The run keeps to <see cref="RunBudget"/>, each hook in turn getting an even share of what's left, so a slow receiver
    /// can't hold up the others: a hook whose share is spent stops before its next post, wherever it is, and the next run
    /// goes on from the post after the last that went (<see cref="Webhook.MomentCursor"/>, <see cref="Webhook.OverdueCursor"/>).
    /// Returns how many posts the receivers took (a 2xx), and the hooks whose post failed: the job records such a run as a
    /// failure, so a receiver that keeps refusing shows on Diagnostics rather than as a run that sent.
    /// </summary>
    public async Task<WebhookRun> DeliverDueAsync(CancellationToken ct = default)
    {
        // The budget is timed on the monotonic clock, so a step in the wall clock (an NTP correction) can't stretch a run.
        var runStarted = time.GetTimestamp();
        var now = time.GetUtcNow();
        var today = clock.Today;
        await using var db = await dbs.CreateAsync(ct);
        // The hook that posted longest ago goes first, so one cut short by the hooks before it (a share is only checked
        // before a post, so a slow one can overrun by a post) is first in line next run.
        var hooks = (await db.Webhooks.AsNoTracking().Where(w => w.Enabled).ToListAsync(ct)).OrderBy(w => w.LastAtUtc).ThenBy(w => w.Id).ToList();
        if (hooks.Count == 0) return new WebhookRun(0, []);
        // No receiver gets more than the team edition's readers: an action raised from an article above that edition's
        // ceiling is left out, as the brief leaves the article out with its actions. Left out of the query, it's passed by
        // the watermark like anything already sent. Each hook is then held to its own ceiling (below).
        var (_, teamCeiling) = await editions.ReadAsync(ct);
        // Brief sends are a few a day: read once for every hook, from the oldest watermark of those that post them.
        var sends = await SendsAsync(db, hooks, ct);
        var posted = 0;
        var failed = new List<string>();
        for (var h = 0; h < hooks.Count; h++)
        {
            var hook = hooks[h];
            var read = (hook.SentUpToUtc, hook.OverdueSentFor);
            // This hook's share: an even part of what's left of the budget, so time one hook didn't need goes to the rest.
            var started = time.GetElapsedTime(runStarted);
            var deadline = started + (RunBudget - started) / (hooks.Count - h);
            var outOfTime = false;
            bool Spent() => outOfTime = outOfTime || time.GetElapsedTime(runStarted) >= deadline;
            var after = hook.SentUpToUtc;
            var events = EventsOf(hook.Events);
            // The hook's own ceiling, held to the team edition's should that have been lowered since. Above it, an event
            // goes without its content, or, for a hook set so, is left out of the query (and passed by the watermark) as
            // one above the team edition's is. Its team filter, if any, chooses the actions it's sent.
            var ceiling = hook.MaxTlp.Lower(teamCeiling);
            var sent = hook.SkipAboveCeiling ? ceiling : teamCeiling;
            var teams = TeamsOf(hook.Teams);
            IQueryable<ActionRow> Chosen(IQueryable<ActionRow> rows)
            {
                rows = rows.Where(a => Tlp.Within(a.Tlp, sent));
                return teams is null ? rows : rows.Where(a => a.TeamId != null && teams.Contains(a.TeamId.Value));
            }
            async Task<bool> Post(string name, string id, Notice data)
            {
                var result = await PostAsync(hook, name, id, data, ct);
                Record(hook, result);
                if (result.Status is not (>= 200 and < 300)) return false;
                posted++;
                return true;
            }

            // Only what's at least SettleDelay old: a save stamped just before the run may not have committed when it reads,
            // and the watermark would pass it. A brief's send is stamped before it goes to the relay and marked Sent once it
            // has, so the watermark also stops short of one still going (unless it's plainly stuck: SendOutcome.InFlight)
            // and it's posted when it's Sent.
            var upTo = now - SettleDelay;
            if (events.Contains(BriefSent))
            {
                var stuck = now - SendOutcome.InFlight;
                var going = sends.Where(s => s.Status == SendStatus.Sending && s.SentAtUtc > after && s.SentAtUtc > stuck).Select(s => s.SentAtUtc).ToList();
                if (going.Count > 0 && going.Min().AddTicks(-1) < upTo) upTo = going.Min().AddTicks(-1);
            }

            // What's due is read only up to "complete", before which everything stamped is read. The actions are read oldest
            // first in the database, at most MaxPerRun and then the rest stamped at the same moment as the last (the
            // watermark can't tell those apart), so a backlog isn't loaded whole; complete is then that last moment. A brief
            // send after it waits for a later run, as an action after it does.
            var complete = upTo;
            var due = new List<(string Event, string Id, Notice Data, DateTimeOffset At, string Place)>();
            if (events.Contains(ActionRaised))
            {
                var raised = Chosen(Rows(db.Actions).Where(a => a.CreatedAtUtc > after && a.CreatedAtUtc <= upTo));
                var oldest = await raised.OrderBy(a => a.CreatedAtUtc).ThenBy(a => a.Number).Take(MaxPerRun).ToListAsync(ct);
                if (oldest.Count == MaxPerRun)
                {
                    var (at, last) = (oldest[^1].CreatedAtUtc, oldest[^1].Number);
                    complete = at;
                    oldest.AddRange(await raised.Where(a => a.CreatedAtUtc == at && a.Number > last).OrderBy(a => a.Number).ToListAsync(ct));
                }
                due.AddRange(oldest.Select(a => (ActionRaised, $"{ActionRaised}:{a.Id}", Action(ActionRaised, a, ceiling), a.CreatedAtUtc, ActionPlace(a.Number))));
            }
            if (events.Contains(BriefSent))
            {
                // One marked Sent after complete (the relay took a few seconds) waits: the watermark passes its time, so the
                // next run posts it as marked, and only then. Posted now too, it would go twice.
                var briefs = sends.Where(s => s.Marking.Within(sent));
                due.AddRange(briefs.Where(s => s.Status == SendStatus.Sent && s.SentAtUtc > after && s.SentAtUtc <= complete
                        && (s.OutcomeAtUtc == null || s.OutcomeAtUtc <= complete))
                    .Select(s => (BriefSent, $"{BriefSent}:{s.Id}", Sent(s, ceiling), s.SentAtUtc, SendPlace(s.Id))));
                due.AddRange(MarkedSent(briefs, after, complete, ceiling));
            }

            // Oldest first, and those stamped at one moment in a fixed order (actions by number, then sends), so a backlog
            // drains over the runs. The watermark passes a moment once all of it went; inside one, the moment cursor says how
            // far a run got (the watermark can't tell events at one moment apart), so the next goes on from the event after
            // it: none skipped, none sent twice. At most MaxPerRun a run, finishing the moment it's in, and never past the
            // hook's share of the budget. Everything stamped up to complete is here, so once all of it is sent the watermark
            // moves to complete.
            var cursor = Cursor(hook.MomentCursor);
            var ordered = due.Where(d => cursor is not (var ticks, var place) || d.At.UtcTicks != ticks || string.CompareOrdinal(d.Place, place) > 0)
                .OrderBy(d => d.At).ThenBy(d => d.Place, StringComparer.Ordinal).ToList();
            var take = Math.Min(MaxPerRun, ordered.Count);
            while (take < ordered.Count && ordered[take].At == ordered[take - 1].At) take++;
            var ok = true;
            for (var i = 0; i < take && ok; i++)
            {
                if (Spent()) break;
                ok = await Post(ordered[i].Event, ordered[i].Id, ordered[i].Data);
                if (!ok) break;
                if (i + 1 == ordered.Count || ordered[i + 1].At != ordered[i].At) (hook.SentUpToUtc, hook.MomentCursor) = (ordered[i].At, null);
                else hook.MomentCursor = $"{ordered[i].At.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{ordered[i].Place}";
            }
            if (ok && !outOfTime && take == ordered.Count && complete > hook.SentUpToUtc) (hook.SentUpToUtc, hook.MomentCursor) = (complete, null);

            // Then the newly overdue, a day at a time and by number within one, so a backlog of those drains too. An action
            // is newly overdue on its due date, or, when it was already past that date, on the day it was last changed
            // (reopened, its due date moved back, raised with a past one): of the days before today not yet sent. Other
            // changes (assigned, moved between open statuses, escalated) don't post it again. A day's done once all of it went; inside one,
            // the overdue cursor says how far a run got, and the next goes on from the action after it. At most MaxPerRun a
            // run, and never past the hook's share of the budget.
            if (ok && events.Contains(ActionOverdue) && hook.OverdueSentFor != today.AddDays(-1) && !Spent())
            {
                var overdueFrom = hook.OverdueSentFor?.AddDays(1) ?? today.AddDays(-1);
                var (changedFrom, changedBefore) = (clock.StartOfDay(overdueFrom), clock.StartOfDay(today));
                var within = OverdueCursorOf(hook.OverdueCursor);
                var days = (await Chosen(Rows(db.Actions.WhereOpen())
                    .Where(a => a.DueDate < today && (a.DueDate >= overdueFrom || (a.AfreshAtUtc >= changedFrom && a.AfreshAtUtc < changedBefore))))
                    .ToListAsync(ct))
                    .Select(a => (Day: a.DueDate >= overdueFrom ? a.DueDate!.Value : clock.DayOf(a.AfreshAtUtc), Action: a))
                    .Where(d => within is not (var day, var number) || d.Day != day || d.Action.Number > number)
                    .OrderBy(d => d.Day).ThenBy(d => d.Action.Number).GroupBy(d => d.Day, d => d.Action).ToList();
                var left = MaxPerRun;
                var stopped = false;
                foreach (var day in days)
                {
                    foreach (var a in day)
                    {
                        if (left == 0 || Spent()) { stopped = true; break; }
                        if (!(ok = await Post(ActionOverdue, OverdueId(a), Action(ActionOverdue, a, ceiling)))) break;
                        left--;
                        hook.OverdueCursor = $"{Day(day.Key)}|{a.Number.ToString(CultureInfo.InvariantCulture)}";
                    }
                    if (!ok || stopped) break;
                    (hook.OverdueSentFor, hook.OverdueCursor) = (day.Key, null);
                }
                if (ok && !stopped) (hook.OverdueSentFor, hook.OverdueCursor) = (today.AddDays(-1), null);
            }
            await SaveAsync(db, hook, read, ct);
            if (!ok)
            {
                failed.Add($"{Operations.SecretMask.HostOnly(hook.Url)}: {hook.LastError}");   // shown on Diagnostics and logged; the address is a secret
                Operations.TideMeters.WebhookFailures.Add(1);
            }
            if (outOfTime)
                log.LogInformation("Webhook {WebhookId} used its share of the run's {Budget} time budget; the rest is sent from where it stopped in the next run.",
                    hook.Id, RunBudget);
        }
        return new WebhookRun(posted, failed);
    }

    /// <summary>Just what a post of an action carries, and what it's chosen and ordered by: never the article's text. Set by name, not
    /// by a constructor, so a query can still filter and order by them.</summary>
    private sealed class ActionRow
    {
        public Guid Id { get; init; }
        public int Number { get; init; }
        public string Title { get; init; } = "";
        public Priority Priority { get; init; }
        public ActionStatus Status { get; init; }
        public string? Team { get; init; }
        public Guid? TeamId { get; init; }
        public DateOnly? DueDate { get; init; }
        public TlpLevel? Tlp { get; init; }
        public DateTimeOffset CreatedAtUtc { get; init; }

        /// <summary>When it last became due afresh (its due date set or moved, or reopened), or raised when it never has.</summary>
        public DateTimeOffset AfreshAtUtc { get; init; }
    }

    private static IQueryable<ActionRow> Rows(IQueryable<ActionItem> actions) => actions.Select(a => new ActionRow
    {
        Id = a.Id, Number = a.Number, Title = a.Title, Priority = a.Priority, Status = a.Status, Team = a.Team == null ? null : a.Team.Name, TeamId = a.TeamId,
        DueDate = a.DueDate, Tlp = a.Article == null ? null : a.Article.Tlp, CreatedAtUtc = a.CreatedAtUtc,
        AfreshAtUtc = a.DueAfreshAtUtc ?? a.CreatedAtUtc,
    });

    // The sends a hook that posts brief.sent may post or wait for: sent or still going after its watermark, or marked Sent
    // after it. Read from the oldest such watermark; each hook picks its own from them.
    // One a TLP slip covers is left out, and passed by the watermark: its marking was wrong, so its subject (a flash's
    // carries the headline) can't be judged against a hook's ceiling.
    // Only the columns a post carries: never the brief's HTML.
    private static async Task<List<BriefSend>> SendsAsync(IAppDbContext db, List<Webhook> hooks, CancellationToken ct)
    {
        var posting = hooks.Where(h => EventsOf(h.Events).Contains(BriefSent)).ToList();
        if (posting.Count == 0) return [];
        var after = posting.Min(h => h.SentUpToUtc);
        return await db.BriefSends.AsNoTracking()
            .Where(s => !s.IsTest && (s.Status == SendStatus.Sent || s.Status == SendStatus.Sending) && (s.SentAtUtc > after || s.OutcomeAtUtc > after))
            .Where(DistributionService.NotSlipped(db))
            .OrderBy(s => s.SentAtUtc)
            .Select(s => new BriefSend
            {
                Id = s.Id, BriefDate = s.BriefDate, Edition = s.Edition, Subject = s.Subject, Marking = s.Marking, Status = s.Status,
                SentAtUtc = s.SentAtUtc, OutcomeAtUtc = s.OutcomeAtUtc, FlashArticleId = s.FlashArticleId,
            })
            .ToListAsync(ct);
    }

    // A send marked Sent after the watermark passed its time: settled once someone asked a recipient (it may have gone),
    // or its outcome saved after the in-flight time. It's posted as of when it was marked (its OutcomeAtUtc). Should one
    // already have been posted (a run that stopped between its time and its marking), the repeat keeps its id, so a
    // receiver drops it.
    private IEnumerable<(string, string, Notice, DateTimeOffset, string)> MarkedSent(IEnumerable<BriefSend> sends, DateTimeOffset after, DateTimeOffset upTo, TlpLevel ceiling) =>
        sends.Where(s => s.OutcomeAtUtc > after && s.OutcomeAtUtc <= upTo && s.Status == SendStatus.Sent && s.SentAtUtc <= after)
            .Select(s => (BriefSent, $"{BriefSent}:{s.Id}", Sent(s, ceiling), s.OutcomeAtUtc!.Value, SendPlace(s.Id)));

    // An event's place among those stamped at one moment, compared ordinally: actions first, by number, then sends.
    private static string ActionPlace(int number) => "A" + number.ToString("D10", CultureInfo.InvariantCulture);

    private static string SendPlace(Guid id) => "B" + id.ToString("N");

    // A moment cursor read back: the moment's ticks and the place of the last event posted in it. One that doesn't read
    // is no cursor: the moment is sent from its start (repeats under the same ids, never a skip).
    private static (long Ticks, string Place)? Cursor(string? text) =>
        text?.Split('|') is [var ticks, var place] && IsPlace(place) && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var t)
            ? (t, place) : null;

    // Only a place as ActionPlace or SendPlace writes it: any other text could sort past the moment's events and skip them.
    private static bool IsPlace(string place) => place switch
    {
        ['A', .. var digits] => digits.Length == 10 && digits.All(char.IsAsciiDigit),
        ['B', .. var id] => id.Length == 32 && id.All(char.IsAsciiHexDigitLower),
        _ => false,
    };

    private static (DateOnly Day, int Number)? OverdueCursorOf(string? text) =>
        text?.Split('|') is [var day, var number]
        && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
        && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? (d, n) : null;

    /// <summary>The signature a receiver checks: HMAC-SHA256 of "<paramref name="timestamp"/>.<paramref name="body"/>" with the secret.</summary>
    public static string Sign(string secret, string timestamp, string body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body)));

    // The id is the same each time an event is posted again (after a failure), so a receiver can drop a repeat.
    // The signature is sent in every format, though a Teams or Slack receiver doesn't check it.
    private async Task<(int? Status, string? Error)> PostAsync(Webhook hook, string name, string id, Notice notice, CancellationToken ct)
    {
        if (secrets.Unprotect(SecretPurpose, hook.Secret) is not { } secret) return (null, "The signing secret can't be read (the server's keys changed). Add the webhook again.");
        var at = time.GetUtcNow();
        var body = WebhookBodies.Of(hook.Format, id, name, at, notice);
        var timestamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var headers = new Dictionary<string, string>
        {
            ["X-Tide-Event"] = name,
            ["X-Tide-Event-Id"] = id,
            ["X-Tide-Timestamp"] = timestamp,
            ["X-Tide-Signature"] = Sign(secret, timestamp, body),
        };
        try { return await poster.PostAsync(hook.Url, body, headers, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return (null, ex.Message); }
    }

    // Written past the audit trail, as a token's call count is: a delivery isn't a change to the webhook, and a row a
    // minute would bury the real ones. A hook removed meanwhile is simply not updated. A delivery moves the watermarks
    // only while they're still what the run <paramref name="read"/>: a hook switched off and on during the run restarted
    // them from then (SetEnabledAsync), and the run's older ones would bring back the burst that skips. Its last result
    // is recorded either way.
    private static async Task SaveAsync(IAppDbContext db, Webhook hook, (DateTimeOffset SentUpTo, DateOnly? OverdueFor)? read, CancellationToken ct)
    {
        if (read is { } r && await db.Webhooks.Where(w => w.Id == hook.Id && w.SentUpToUtc == r.SentUpTo && w.OverdueSentFor == r.OverdueFor)
                .ExecuteUpdateAsync(u => u.SetProperty(w => w.LastAtUtc, hook.LastAtUtc).SetProperty(w => w.LastStatus, hook.LastStatus)
                    .SetProperty(w => w.LastError, hook.LastError).SetProperty(w => w.SentUpToUtc, hook.SentUpToUtc)
                    .SetProperty(w => w.OverdueSentFor, hook.OverdueSentFor).SetProperty(w => w.MomentCursor, hook.MomentCursor)
                    .SetProperty(w => w.OverdueCursor, hook.OverdueCursor), ct) > 0)
            return;
        await db.Webhooks.Where(w => w.Id == hook.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(w => w.LastAtUtc, hook.LastAtUtc).SetProperty(w => w.LastStatus, hook.LastStatus).SetProperty(w => w.LastError, hook.LastError), ct);
    }

    private static string OverdueId(ActionRow a) =>
        $"{ActionOverdue}:{a.Id}:{(a.DueDate is { } due ? Day(due) : null)}";

    private void Record(Webhook hook, (int? Status, string? Error) result)
    {
        hook.LastAtUtc = time.GetUtcNow();
        hook.LastStatus = result.Status;
        var error = result.Status is >= 200 and < 300 ? null : result.Error ?? $"The address answered {result.Status}.";
        hook.LastError = error is { Length: > 500 } ? error[..500] : error;
    }

    // marking: the TLP of the article the action was raised from (null when none), as the reminder emails mark their lists.
    // Above the hook's ceiling, it goes without its title and priority: which team, which number, and where to look.
    private Notice Action(string name, ActionRow a, TlpLevel ceiling)
    {
        var (label, url, marking) = ($"A-{a.Number}", Link($"actions/{a.Number}"), a.Tlp is { } tlp ? Tlp.Label(tlp) : null);
        var what = name == ActionOverdue ? $"{label}{For(a.Team)} is overdue" : $"{label} raised{For(a.Team)}";
        var data = new Dictionary<string, object?>
        {
            ["number"] = a.Number, ["label"] = label, ["status"] = a.Status.ToString(), ["team"] = a.Team, ["dueDate"] = a.DueDate,
            ["url"] = url, ["marking"] = marking,
        };
        return Content(data, what, a.Tlp, ceiling, url, marking, a.Title, ("title", a.Title), ("priority", a.Priority.ToString()));
    }

    private static string For(string? team) => team is null ? "" : $" for {team}";

    // A brief sent, above the hook's ceiling: the day and the edition, without the subject.
    // flash: a flash of one article (ADR 0032), named by articleId (null for a brief) and linked to the article, as its email is.
    private Notice Sent(BriefSend s, TlpLevel ceiling)
    {
        var (day, marking, edition) = (Day(s.BriefDate), Tlp.Label(s.Marking), BriefRenderer.EditionName(s.Edition).ToLowerInvariant());
        var url = Link(s.FlashArticleId is { } article ? $"articles/{article}" : $"briefs/{day}");
        var what = s.IsFlash ? $"A flash in the {edition} was sent on {day}" : $"The {edition} of the {day} brief was sent";
        var data = new Dictionary<string, object?>
        {
            ["briefDate"] = s.BriefDate, ["edition"] = s.Edition.ToString(), ["marking"] = marking, ["sentAtUtc"] = s.SentAtUtc, ["url"] = url,
            ["flash"] = s.IsFlash, ["articleId"] = s.FlashArticleId,
        };
        return Content(data, what, s.Marking, ceiling, url, marking, s.Subject, ("subject", s.Subject));
    }

    // The one place content joins a post: within the ceiling, the content fields and "what: headline"; above it, neither,
    // and the summary says which and where to look ("A-123 raised for Network, marked AMBER: open TIDE").
    private static Notice Content(Dictionary<string, object?> data, string what, TlpLevel? item, TlpLevel ceiling, string url, string? marking,
        string headline, params (string Name, object Value)[] content)
    {
        var hide = item.Above(ceiling);
        if (!hide) foreach (var (name, value) in content) data[name] = value;
        data["redacted"] = hide;
        return new Notice(data, hide ? $"{what}, marked {Tlp.ShortLabel(item!.Value)}: open TIDE" : $"{what}: {headline}", url, marking);
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private string Link(string path) => app.Value.BaseUrl.TrimEnd('/') + "/" + path;

    private static IReadOnlyList<string> EventsOf(string events) => Events.Where(e => events.Split(' ').Contains(e)).ToList();

    // A hook's team filter: null for every team. Only ApplyAsync writes it, always valid ids.
    private static List<Guid>? TeamsOf(string? teams) => teams?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToList();

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator manages API access.");
    }
}
