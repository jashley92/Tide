using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tide.Application.Abstractions;
using Tide.Application.Distribution;
using Tide.Application.Preferences;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Actions;

public sealed partial class ReminderService
{
    private const string EscalationMark = "escalation";

    /// <summary>Who an escalation's history line is by: the ladder, not whoever ran the scan.</summary>
    public const string EscalatedBy = "TIDE";

    // One action on the ladder this run: the due date it climbs for, the steps it runs, and what its emails did.
    private sealed class Climb(ActionItem action, DateOnly due, IReadOnlyList<EscalationStep> run)
    {
        public ActionItem Action { get; } = action;
        public DateOnly Due { get; } = due;
        public IReadOnlyList<EscalationStep> Run { get; } = run;
        public EscalationDoes Does { get; } = run.Aggregate(EscalationDoes.None, (d, s) => d | s.Does);
        public Team Team => Action.Team!;
        public IEnumerable<string> Keys => Run.Select(s => StepKey(Action.Id, Due, s));

        /// <summary>What its emails did, for its history line, each said once.</summary>
        public List<string> Said { get; } = [];
        public bool Reached { get; set; }
        public bool Failed { get; set; }

        public void Say(string text)
        {
            if (!Said.Contains(text)) Said.Add(text);
        }

        /// <summary>The marks of its emails that went in an earlier run that stopped before it climbed.</summary>
        public HashSet<string> Emailed { get; } = [];

        /// <summary>The marks saying this email (a reminder, or the contact's copy, to this address) went for its steps
        /// that send it.</summary>
        public List<string> EmailKeys(EscalationDoes does, string to) =>
            [.. Run.Where(s => s.Does.HasFlag(does)).Select(s => StepKey(Action.Id, Due, s) + "|" + (does == EscalationDoes.Remind ? "r" : "c") + ":" + Hash(to))];

        /// <summary>Whether that email already went for every step of this run that sends it.</summary>
        public bool HadEmail(EscalationDoes does, string to) => EmailKeys(does, to).All(Emailed.Contains);
    }

    // One email's mark, per action, due date, step and address: saved as soon as the email has gone, as the reminders mark
    // theirs, so a run stopped before the climbs are saved (the process killed, say) doesn't send it again.
    private const string EscalationEmailMark = "escalation-email";

    // Who an email of the ladder is about: those that already had it (an earlier run sent it, then stopped before they
    // climbed) are noted as reached, as they were, and left out of it; the rest are sent it.
    private static List<Climb> NotYetEmailed(List<Climb> climbs, EscalationDoes does, string to, string said)
    {
        foreach (var c in climbs.Where(c => c.HadEmail(does, to)))
        {
            c.Reached = true;
            c.Say(said);
        }
        return [.. climbs.Where(c => !c.HadEmail(does, to))];
    }

    // An email that went (or may have) is marked at once, before the next is sent. Sending first and marking after, as the
    // reminders do, means a process killed between the two could send that one email again; marking first would mean it
    // could be lost instead, never sent. A repeat is the lesser harm, and the window is one save wide.
    private static async Task MarkEmailAsync(IAppDbContext db, EmailSendResult result, IEnumerable<Climb> climbs, EscalationDoes does, string to)
    {
        if (result.MayHaveGone) await MarkAsync(db, EscalationEmailMark, [.. climbs.SelectMany(c => c.EmailKeys(does, to))]);
    }

    // Each open action in the ladder's scope that has reached a step runs it (EscalationLadder.Plan), once per due date:
    // a mark per action, due date and step, so moving the date starts it over. The emails go first, batched, each marked as
    // it goes (EscalationEmailMark), so a run killed before the end doesn't send them again: the next run finds the steps
    // still to do and sends only the emails that didn't go. Then every action's own changes (its priority, its flag), its
    // history line and its step marks are saved together. An action whose
    // every email failed waits for the next poll, as a reminder does. Steps that don't read (a hand-edited server value)
    // climb nothing, and the run says why. A scheduled run climbs only the teams the ladder is on for
    // (EscalationOptions.IsOnFor); Run now, those EscalationOptions.RunNowClimbs.
    private async Task<Scan> EscalateAsync(IReadOnlyList<Team> teams, bool scheduled, CancellationToken ct)
    {
        var o = Options.Escalation;
        IReadOnlyList<EscalationStep> steps;
        try { steps = EscalationLadder.Parse(o.Steps); }
        catch (ArgumentException ex)
        {
            logger?.LogWarning("The escalation ladder climbed nothing: its steps don't read. {Problem}", ex.Message);
            return new Scan(0, Problem: "its steps don't read: " + ex.Message);
        }
        if (steps.Count == 0) return 0;
        var today = clock.Today;
        await using var db = await dbs.CreateAsync(ct);
        var climbed = teams.Where(scheduled ? o.IsOnFor : EscalationOptions.RunNowClimbs).ToDictionary(t => t.Id);
        if (climbed.Count == 0) return 0;
        var climbs = await PlanClimbsAsync(db, steps, o.Scope, climbed, today, ct);
        if (climbs.Count == 0) return 0;

        // Where replies go, read once for every email that names it.
        var replies = await ReplyToAsync(db, [.. climbs.Where(NeedsReplyTo).Select(c => c.Action)], ct);
        var ceiling = await CeilingAsync(ct);
        var sent = 0;
        var finished = false;
        try
        {
            sent = await EscalationRemindAsync(db, [.. climbs.Where(c => c.Does.HasFlag(EscalationDoes.Remind))], replies, ceiling, today, ct);
            sent += await CopyContactsAsync(db, [.. climbs.Where(c => c.Does.HasFlag(EscalationDoes.CopyContact))], replies, ceiling, today, ct);
            finished = true;
        }
        finally
        {
            // A run stopped partway (shutdown, a send that threw) still keeps the climbs an email reached, as a reminder
            // keeps its marks, so the next run doesn't email them again; those not yet tried wait for it.
            await ClimbAllAsync([.. climbs.Where(c => c.Reached || (finished && !c.Failed))], today);
        }
        return sent;
    }

    private static bool NeedsReplyTo(Climb c) =>
        c.Does.HasFlag(EscalationDoes.CopyContact) || (c.Does.HasFlag(EscalationDoes.Remind) && c.Team.IsExternal);

    // Which actions have a step to run: the candidates' ids and due dates only, planned, and what's marked left out; then
    // just those read in full for their emails (no article but its marking). Only <paramref name="teams"/>' actions climb,
    // and each is given its team, with its members, from them.
    private async Task<List<Climb>> PlanClimbsAsync(IAppDbContext db, IReadOnlyList<EscalationStep> steps, EscalationScope scope,
        IReadOnlyDictionary<Guid, Team> teams, DateOnly today, CancellationToken ct)
    {
        var latest = ExternalCadence.LastDueInReach(today, Math.Max(0, -steps.Min(s => s.Offset)), clock.Days);
        var teamIds = teams.Keys.ToList();
        var q = db.Actions.AsNoTracking().WhereOpen().Where(a => a.DueDate != null && a.DueDate <= latest && teamIds.Contains(a.TeamId));
        q = scope switch
        {
            EscalationScope.PartsOnly => q.Where(a => a.ParentId != null),
            EscalationScope.ExternalOnly => q.Where(a => a.Team!.IsExternal),
            _ => q,
        };
        var planned = (await q.Select(a => new { a.Id, Due = a.DueDate!.Value }).ToListAsync(ct))
            .Select(a => (a.Id, a.Due, Run: EscalationLadder.Plan(steps, a.Due, today, clock.Days)))
            .Where(x => x.Run.Count > 0).ToList();
        var keys = planned.SelectMany(x => x.Run.Select(s => StepKey(x.Id, x.Due, s))).ToList();
        var marked = (await db.NotificationMarks.AsNoTracking().Where(m => m.Kind == EscalationMark && keys.Contains(m.Key))
            .Select(m => m.Key).ToListAsync(ct)).ToHashSet();
        var todo = planned.Select(x => (x.Id, x.Due, Run: (IReadOnlyList<EscalationStep>)[.. x.Run.Where(s => !marked.Contains(StepKey(x.Id, x.Due, s)))]))
            .Where(x => x.Run.Count > 0).ToDictionary(x => x.Id);
        if (todo.Count == 0) return [];

        var ids = todo.Keys.ToList();
        var actions = await db.Actions.AsNoTracking().Where(a => ids.Contains(a.Id))
            .Select(a => new ActionItem
            {
                Id = a.Id, Number = a.Number, Title = a.Title, Description = a.Description, Kind = a.Kind, Priority = a.Priority, TeamId = a.TeamId,
                AssigneeId = a.AssigneeId, AssigneeName = a.AssigneeName, DueDate = a.DueDate, Status = a.Status, TicketRef = a.TicketRef,
                TicketUrl = a.TicketUrl, ParentId = a.ParentId, CreatedBy = a.CreatedBy, HandedFromTeamId = a.HandedFromTeamId, NoReminders = a.NoReminders,
                Article = a.Article == null ? null : new Article { Tlp = a.Article.Tlp },
            })
            .ToListAsync(ct);
        foreach (var a in actions) a.Team = teams[a.TeamId];
        var climbs = actions.Select(a => new Climb(a, todo[a.Id].Due, todo[a.Id].Run)).ToList();

        // The emails an earlier run sent before it stopped, by the action and due date their keys start with (rarely any).
        var byPrefix = climbs.ToDictionary(c => MarkKey(c.Action.Id, c.Due));
        foreach (var chunk in byPrefix.Keys.Chunk(KeysPerQuery))
            foreach (var key in await db.NotificationMarks.AsNoTracking()
                         .Where(m => m.Kind == EscalationEmailMark && chunk.Contains(m.Key.Substring(0, MarkKeyLength))).Select(m => m.Key).ToListAsync(ct))
                if (byPrefix.TryGetValue(key[..MarkKeyLength], out var c)) c.Emailed.Add(key);
        return climbs;
    }

    // "{action}:{due}:{step}": once per action, due date and step.
    private static string StepKey(Guid action, DateOnly due, EscalationStep s) => $"{action:N}:{due:yyyy-MM-dd}:{s.Key}";

    // Notes one email's outcome on the actions it listed; 1 when it went (or may have). Email turned off isn't a failure
    // to retry; nor is one the relay may have taken (a timeout, a dropped connection), which its history line says to check.
    private static int Went(EmailSendResult result, IEnumerable<Climb> climbs, string said)
    {
        foreach (var c in climbs)
        {
            switch (result.Status)
            {
                case EmailSendStatus.Sent:
                    c.Reached = true;
                    c.Say(said);
                    break;
                case EmailSendStatus.Unknown:
                    c.Reached = true;
                    c.Say(said + ", though it may not have arrived (the relay didn't answer in time or dropped the connection): check before sending again");
                    break;
                case EmailSendStatus.Disabled:
                    c.Say("not emailed: email is off");
                    break;
                default:
                    c.Failed = true;
                    break;
            }
        }
        return result.MayHaveGone ? 1 : 0;
    }

    private static List<ActionItem> InOrder(IEnumerable<Climb> climbs) =>
        [.. climbs.Select(c => c.Action).OrderBy(a => a.DueDate).ThenBy(a => a.Number)];

    // --- remind -------------------------------------------------------------------------------------------------

    // The owning team is reminded as it is reminded already: an external team by its own reminder email (one per team,
    // unless its reminders or the action's are off); an internal one at each action's assignee, else its mailbox, else its
    // members, with the due-soon or overdue email, leaving out whoever opted out of that.
    private async Task<int> EscalationRemindAsync(IAppDbContext db, List<Climb> climbs, IReadOnlyDictionary<Guid, string?> replies, TlpLevel ceiling,
        DateOnly today, CancellationToken ct)
    {
        var sent = 0;
        var external = climbs.Where(c => c.Team.IsExternal && !c.Team.IsRetired && c.Team.RemindersOn && !string.IsNullOrWhiteSpace(c.Team.ContactEmail)).ToList();
        // The contacts' marks for today, read once: which the cadence already reminded about what.
        var remindedToday = await ContactMarksAsync(db, [.. external.Select(c => ContactKey(c.Action.Id, today, Hash(c.Team.ContactEmail!)))], ct);
        foreach (var team in climbs.Where(c => c.Team.IsExternal).GroupBy(c => c.Action.TeamId))
            sent += await RemindExternalAsync(db, [.. team], remindedToday, replies, ceiling, today, ct);
        var inside = climbs.Where(c => !c.Team.IsExternal).ToList();
        return inside.Count == 0 ? sent : sent + await RemindInternalAsync(db, inside, today, ct);
    }

    // The contact has one reminder about an action a day: one its cadence already sent today is skipped, saying so, and
    // the step is done all the same. A retired team is left out, as its cadence leaves it out (ExternalAsync).
    private async Task<int> RemindExternalAsync(IAppDbContext db, List<Climb> climbs, IReadOnlySet<string> remindedToday,
        IReadOnlyDictionary<Guid, string?> replies, TlpLevel ceiling, DateOnly today, CancellationToken ct)
    {
        var team = climbs[0].Team;
        var why = team.IsRetired ? $"not reminded: {team.Name} is retired"
            : !team.RemindersOn ? $"not reminded: {team.Name}'s reminders are off"
            : string.IsNullOrWhiteSpace(team.ContactEmail) ? $"not reminded: {team.Name} has no contact email" : null;
        foreach (var c in climbs.Where(c => why is not null || c.Action.NoReminders)) c.Say(why ?? "not reminded: its reminders are off");
        if (why is not null) return 0;
        var said = $"reminded {team.Name} at {team.ContactEmail}";
        var list = NotYetEmailed([.. climbs.Where(c => !c.Action.NoReminders)], EscalationDoes.Remind, team.ContactEmail!, said);
        if (list.Count == 0) return 0;
        var byAction = list.ToDictionary(c => c.Action.Id);
        // The email's ladder marks are saved with its contact marks, in the one save after it went.
        var (result, went, skipped) = await SendExternalReminderAsync(db, team, list.Select(c => c.Action), Hash(team.ContactEmail!), remindedToday,
            replies, ceiling, today, ct, also: go => [.. go.SelectMany(a => byAction[a.Id].EmailKeys(EscalationDoes.Remind, team.ContactEmail!))]);
        foreach (var a in skipped) byAction[a.Id].Say(SkippedReminder(team.ContactEmail!));
        return result is null ? 0 : Went(result, went.Select(a => byAction[a.Id]), said);
    }

    private async Task<int> RemindInternalAsync(IAppDbContext db, List<Climb> climbs, DateOnly today, CancellationToken ct)
    {
        var people = climbs.Select(c => c.Action.AssigneeId).OfType<string>().Concat(climbs.SelectMany(c => c.Team.Members.Select(m => m.UserId))).ToList();
        var active = Active(Permission.ReadActions);
        var late = await RecipientResolver.ResolveAsync(db, NotificationKinds.For(ReminderKind.Overdue), people, ct, active);
        var soon = await RecipientResolver.ResolveAsync(db, NotificationKinds.For(ReminderKind.DueSoon), people, ct, active);
        var byRecipient = new Dictionary<(string To, bool Late), List<Climb>>();
        foreach (var c in climbs)
        {
            var isLate = c.Due < today;
            var (to, optedOut, inactive) = RecipientsOf(c.Action, isLate ? late : soon);
            Inactive(inactive);
            if (to.Count == 0)
                c.Say(optedOut.Count > 0 ? "not reminded: they opted out"
                    : inactive.Count > 0 ? "not reminded: whoever it goes to is inactive" : "not reminded: no one has an address");
            foreach (var address in to)
            {
                var key = (address.ToLowerInvariant(), isLate);
                (byRecipient.TryGetValue(key, out var list) ? list : byRecipient[key] = []).Add(c);
            }
        }
        var sent = 0;
        foreach (var ((to, isLate), all) in byRecipient)
        {
            var list = NotYetEmailed(all, EscalationDoes.Remind, to, "reminded " + to);
            if (list.Count == 0) continue;
            var result = await SendAsync(DueEmail(to, InOrder(list), isLate, today), ct);
            sent += Went(result, list, "reminded " + to);
            await MarkEmailAsync(db, result, list, EscalationDoes.Remind, to);
        }
        return sent;
    }

    // --- copy the escalation contact ----------------------------------------------------------------------------

    // One email per team to its escalation contact, listing its actions that reached such a step. Someone outside TIDE
    // may read it, so an external team's names no TIDE page; an internal team's links each request to its page. An
    // external team's contact, or any contact outside the organization, gets it held to the team edition's ceiling: a
    // request marked above it is counted, not named (RequestsEmail), and its step is done all the same. A retired
    // external team's contact isn't copied, as its own reminders leave it out.
    private async Task<int> CopyContactsAsync(IAppDbContext db, List<Climb> climbs, IReadOnlyDictionary<Guid, string?> replies, TlpLevel ceiling,
        DateOnly today, CancellationToken ct)
    {
        var sent = 0;
        var inside = Boundary;
        foreach (var batch in climbs.GroupBy(c => c.Action.TeamId))
        {
            var team = batch.First().Team;
            if (team.IsExternal && team.IsRetired)
            {
                foreach (var c in batch) c.Say($"no escalation contact copied: {team.Name} is retired");
                continue;
            }
            if (string.IsNullOrWhiteSpace(team.EscalationEmail))
            {
                foreach (var c in batch) c.Say($"no escalation contact to copy for {team.Name}");
                continue;
            }
            var said = $"copied {team.EscalationName ?? team.EscalationEmail}, the escalation contact for {team.Name}";
            var list = NotYetEmailed([.. batch], EscalationDoes.CopyContact, team.EscalationEmail, said);
            if (list.Count == 0) continue;
            var held = team.IsExternal || !inside.IsInside(team.EscalationEmail);
            var result = await SendAsync(RequestsEmail(EmailTemplateCatalog.Escalation, team, team.EscalationEmail, team.EscalationName ?? "there",
                InOrder(list), today, replies, held ? ceiling : null, held ? null : app.Value.BaseUrl), ct);
            sent += Went(result, list, said);
            await MarkEmailAsync(db, result, list, EscalationDoes.CopyContact, team.EscalationEmail);
        }
        return sent;
    }

    // --- the actions' own changes -------------------------------------------------------------------------------

    // Every climb on one context, read afresh (so a colleague's edit since the scan read it isn't undone) and saved once. A
    // clash with a colleague's save at that moment loses the whole save, so each is then read again and saved on its own,
    // tried once more if it clashes again.
    private async Task ClimbAllAsync(List<Climb> climbs, DateOnly today)
    {
        if (climbs.Count == 0) return;
        try
        {
            await using var db = await dbs.CreateAsync(CancellationToken.None);
            var ids = climbs.Select(c => c.Action.Id).ToList();
            var rows = await db.Actions.Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, CancellationToken.None);
            foreach (var c in climbs) Apply(db, rows.GetValueOrDefault(c.Action.Id), c, today);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var c in climbs) await ClimbOneAsync(c, today);
        }
    }

    private async Task ClimbOneAsync(Climb c, DateOnly today)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbs.CreateAsync(CancellationToken.None);
            Apply(db, await db.Actions.FirstOrDefaultAsync(x => x.Id == c.Action.Id, CancellationToken.None), c, today);
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2) { /* read it again and redo the step */ }
        }
    }

    // One climb on its fresh row: what the steps do, unless it closed or moved its date meanwhile; its marks either way
    // (the steps were for that date).
    private void Apply(IAppDbContext db, ActionItem? a, Climb c, DateOnly today)
    {
        if (a is { IsOpen: true } && a.DueDate == c.Due) Escalate(db, a, c, today);
        foreach (var key in c.Keys) db.NotificationMarks.Add(new NotificationMark { Kind = EscalationMark, Key = key, SentAtUtc = DateTimeOffset.UtcNow });
    }

    private void Escalate(IAppDbContext db, ActionItem a, Climb c, DateOnly today)
    {
        var parts = new List<string>();
        var (priority, flagged) = (a.Priority, a.EscalatedForDue);
        if (c.Does.HasFlag(EscalationDoes.RaisePriority))
        {
            var raised = EscalationLadder.Raised(a.Priority);
            parts.Add(raised == a.Priority ? $"priority already {a.Priority}" : $"priority {a.Priority} → {raised}");
            a.Priority = raised;
        }
        if (c.Does.HasFlag(EscalationDoes.Flag))
        {
            parts.Add(a.IsEscalated ? "still flagged escalated" : "flagged escalated");
            if (!a.IsEscalated) (a.EscalatedForDue, a.EscalatedAtUtc) = (a.DueDate, DateTimeOffset.UtcNow);
        }
        parts.AddRange(c.Said);
        // An editor open on the action is refused only when the step changed what it shows.
        if (a.Priority != priority || a.EscalatedForDue != flagged) a.EditVersion = Guid.NewGuid();
        db.ActionEvents.Add(new ActionEvent
        {
            ActionId = a.Id, AtUtc = DateTimeOffset.UtcNow, ByName = EscalatedBy,
            Text = ActionService.ClipEvent($"Escalated, {EscalationLadder.Lateness(c.Due, today, clock.Days)}: {string.Join("; ", parts)}."),
        });
    }
}
