using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Application.Scorecard;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Actions;

/// <summary>
/// The teams that own actions, and who is on them. Administrators manage them; a team that owns an action is retired,
/// not deleted. Being on a team lets a person with WorkActions work that team's actions.
/// </summary>
public sealed class TeamService(IAppDbContextFactory dbs, ICurrentUser user, IOptionsMonitor<ReminderOptions> reminders,
    Distribution.EmailBoundary? boundary = null, TimeProvider? time = null)
{
    private Distribution.OrganizationBoundary Boundary => boundary.CurrentOrUnknown();

    /// <summary>Whether <paramref name="address"/> is outside the organization (an external team's contact usually is): the
    /// forms say so beside it.</summary>
    public bool IsOutside(string? address) => !string.IsNullOrWhiteSpace(address) && !Boundary.IsInside(address.Trim());

    /// <summary>The organization's domains as said on a form ("example.org").</summary>
    public string InsideText => Boundary.Describe;

    // A team's contact or escalation address outside the organization is confirmed the first time it's set, and whenever
    // it changes; one it already had is saved without asking. An external team's contact is outside by nature: its emails
    // are held to the team edition's ceiling, which is the real guard, so this only makes sure it's meant.
    private void CheckOutside(bool confirmed, params (string? Was, string? Now, string Consequence)[] changes) =>
        Boundary.Check(changes.Where(c => !string.Equals(c.Was, c.Now, StringComparison.OrdinalIgnoreCase)).Select(c => (c.Now, c.Consequence)), confirmed);

    private const string HeldToCeiling = "Requests marked above what the team edition carries are counted there, not named.";
    private const string ContactGets = "Their reminders go there. " + HeldToCeiling;
    private const string EscalationGets = "The escalation ladder emails slipping requests there. " + HeldToCeiling;
    private const string MailboxGets = "The team's reminders and digests go there, with everything they list.";
    /// <summary>
    /// Every team with its members, in order; retired ones too when <paramref name="includeRetired"/>. With
    /// <paramref name="holdersOnly"/>, each team's members are only those an action may be given to, for the assignee
    /// pickers: a member who is blocked from TIDE, or whose roles, as last seen at sign-in, don't let them work actions (a Reader or Viewer kept on a
    /// team) stays on it, but isn't offered, as ActionService refuses them as holders (<see cref="TeamMemberRoles.CanHold"/>).
    /// </summary>
    public async Task<IReadOnlyList<Team>> ListAsync(bool includeRetired = false, bool holdersOnly = false, CancellationToken ct = default)
    {
        RequireRead();
        await using var db = await dbs.CreateAsync(ct);
        var teams = await db.Teams.AsNoTracking().Include(t => t.Members)
            .Where(t => includeRetired || !t.IsRetired).ToListAsync(ct);
        var cant = holdersOnly
            ? (await db.Users.AsNoTracking().Where(u => db.TeamMembers.Any(m => m.UserId == u.Sid)).Select(u => new { u.Sid, u.RolesCsv }).ToListAsync(ct))
                .Where(u => !TeamMemberRoles.HoldsActions(u.RolesCsv)).Select(u => u.Sid)
                .Concat(await BlockedPeople.IdsAsync(db, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        foreach (var t in teams) t.Members = t.Members.Where(m => !cant.Contains(m.UserId)).OrderByName(m => m.DisplayName).ToList();
        return teams.InOrder(t => t.SortOrder, t => t.Name).ToList();
    }

    /// <summary>Adds an internal team. A mailbox outside the organization is refused
    /// (<see cref="Distribution.OutsideAddressesException"/>) unless <paramref name="confirmOutside"/>.</summary>
    public async Task<Guid> AddAsync(string name, string? description, string? email, bool confirmOutside = false, CancellationToken ct = default)
    {
        RequireAdmin();
        var clean = AdminLists.Name(name);
        var mailbox = Email(email);
        Boundary.CheckAdded(mailbox is null ? [] : [mailbox], [], confirmOutside, MailboxGets);
        await using var db = await dbs.CreateAsync(ct);
        var team = new Team { Name = clean, Description = AdminLists.Description(description), Email = mailbox };
        await AddTeamAsync(db, team, ct);
        return team.Id;
    }

    // A new team gets a unique key from its name and goes last.
    private static async Task AddTeamAsync(IAppDbContext db, Team team, CancellationToken ct)
    {
        await NameFreeAsync(db, team, null, ct);
        team.Key = await AdminLists.UniqueKeyAsync(ScorecardService.KeyFor(team.Name), k => db.Teams.AnyAsync(t => t.Key == k, ct));
        team.SortOrder = (await db.Teams.Select(t => (int?)t.SortOrder).MaxAsync(ct) ?? -1) + 1;
        db.Teams.Add(team);
        await db.SaveChangesAsync(ct);
    }

    // --- external teams -----------------------------------------------------------------------------------------

    /// <summary>
    /// Adds a team that's tracked here but works elsewhere (<see cref="Team.IsExternal"/>): anyone who works actions may,
    /// as they hand work to it. It has no members; its contact gets its reminders. Audited like any team.
    /// </summary>
    public async Task<Guid> AddExternalAsync(ExternalTeamForm form, CancellationToken ct = default)
    {
        RequireExternal();
        await using var db = await dbs.CreateAsync(ct);
        var team = new Team { IsExternal = true };
        form.ApplyTo(team);
        CheckOutside(form.ConfirmOutside, (null, team.ContactEmail, ContactGets), (null, team.EscalationEmail, EscalationGets));
        await AddTeamAsync(db, team, ct);
        return team.Id;
    }

    /// <summary>Why <paramref name="team"/> won't be emailed, with its cause, or null (<see cref="ExternalCadence.NotEmailed"/>):
    /// its contact is emailed while external team reminders or the escalation ladder's remind step is on.</summary>
    public NotEmailedReason? NotEmailed(Team team)
    {
        var o = reminders.CurrentValue;
        return ExternalCadence.NotEmailed(team, o.ExternalReminders.Enabled || o.Escalation.RemindsExternalTeam(team));
    }

    /// <summary>
    /// Turns an external team's own reminders on, from the note that said they're off: its schedule stays as it was. For
    /// whoever may keep the external teams; audited, and moves the team's edit version as any change to it does.
    /// </summary>
    public async Task TurnRemindersOnAsync(Guid id, CancellationToken ct = default)
    {
        RequireExternal();
        await using var db = await dbs.CreateAsync(ct);
        var team = await TeamAsync(db, id, ct);
        if (!team.IsExternal) throw new ArgumentException("Only an external team's reminders are turned on here.");
        if (team.RemindersOn) return;
        team.RemindersOn = true;
        await SaveMovedAsync(db, team, ct);
    }

    /// <summary>A blank form for a new external team: its reminders on or off, and their schedule, as an administrator
    /// set for new teams (<see cref="ReminderOptions.ExternalReminderOptions"/>), the rest at their defaults.</summary>
    public ExternalTeamForm NewExternalForm()
    {
        var o = reminders.CurrentValue.ExternalReminders;
        return new() { RemindersOn = o.NewTeamsOn, RemindBeforeDays = o.BeforeDays, RemindOverdueEveryDays = o.EveryDays };
    }

    /// <summary>An external team with just a name and, optionally, its contact's email (the split dialog's quick add),
    /// its reminders on or off as set for new teams. A contact outside the organization is confirmed
    /// (<paramref name="confirmOutside"/>), as on the form.</summary>
    public Task<Guid> AddExternalAsync(string name, string? contactEmail, bool confirmOutside = false, CancellationToken ct = default)
    {
        var form = NewExternalForm();
        (form.Name, form.ContactEmail, form.ConfirmOutside) = (name, contactEmail, confirmOutside);
        return AddExternalAsync(form, ct);
    }

    /// <summary>
    /// Saves an external team's form: its profile, reminders and escalation contact, and, when the caller administers,
    /// its limit. Refused for an internal team (an administrator's), and when someone else changed the team since
    /// <paramref name="form"/> opened (its <see cref="ExternalTeamForm.EditVersion"/>). One save: all or none, one audit
    /// entry, one change heard.
    /// </summary>
    public async Task UpdateExternalAsync(Guid id, ExternalTeamForm form, CancellationToken ct = default)
    {
        RequireExternal();
        var admin = user.Has(Permission.Administer);
        if (admin) CheckLimit(form.ActiveLimit, form.LimitMode);
        await using var db = await dbs.CreateAsync(ct);
        var team = await TeamAsync(db, id, ct);
        if (!team.IsExternal) throw new ForbiddenException("Only an administrator can change an internal team.");
        NotStale(team, form.EditVersion);
        var (contactWas, escalationWas, nameWas) = (team.ContactEmail, team.EscalationEmail, team.Name);
        form.ApplyTo(team);
        CheckOutside(form.ConfirmOutside, (contactWas, team.ContactEmail, ContactGets), (escalationWas, team.EscalationEmail, EscalationGets));
        if (admin) (team.ActiveLimit, team.LimitMode) = (form.ActiveLimit, form.LimitMode);
        await SaveMovedAsync(db, team, ct, nameWas);
    }

    /// <summary>
    /// Saves an internal team's form (Teams &amp; SLA): its name, description, mailbox, limit, escalation contact, and the
    /// defaults it overrides (its SLA targets, reminder time, digest day and time, and escalation switch). Refused when
    /// someone else changed the team since <paramref name="form"/> opened (its <see cref="TeamForm.EditVersion"/>). One
    /// save: all or none, one audit entry, one change heard.
    /// </summary>
    public async Task UpdateAsync(Guid id, TeamForm form, CancellationToken ct = default)
    {
        RequireAdmin();
        CheckLimit(form.ActiveLimit, form.LimitMode);
        CheckOverrides(form);
        var (name, description, email) = (AdminLists.Name(form.Name), AdminLists.Description(form.Description), Email(form.Email));
        var escalation = EscalationContact(form.EscalationName, form.EscalationEmail);
        await using var db = await dbs.CreateAsync(ct);
        var team = await TeamAsync(db, id, ct);
        NotStale(team, form.EditVersion);
        CheckOutside(form.ConfirmOutside, (team.Email, email, MailboxGets), (team.EscalationEmail, escalation.Email, EscalationGets));
        var (nameWas, mailboxWas, digestDayWas) = (team.Name, team.Email, reminders.CurrentValue.DigestAtFor(team).Day);
        (team.Name, team.Description, team.Email) = (name, description, email);
        (team.ActiveLimit, team.LimitMode) = (form.ActiveLimit, form.LimitMode);
        (team.EscalationName, team.EscalationEmail) = escalation;
        // An external team has no defaults of its own to set (its form, on External teams, has none).
        if (!team.IsExternal) form.ApplyOverridesTo(team);
        if ((mailboxWas is null && email is not null) || reminders.CurrentValue.DigestAtFor(team).Day != digestDayWas) await DigestFromNowAsync(db, id, ct);
        await SaveMovedAsync(db, team, ct, nameWas);
    }

    // A team's own values have the organization-wide settings' limits: an SLA target of up to ActionSla.MaxDays business
    // days, where blank or 0 follows the default (as 0 is none on the defaults' form; a team can't take a priority's
    // target away), and a day of the week.
    private static void CheckOverrides(TeamForm form)
    {
        if (form.Sla.Values.Any(v => v is < 0 or > ActionSla.MaxDays))
            throw new ArgumentException($"A team's SLA target is 1 to {ActionSla.MaxDays} business days; blank or 0 follows the default.");
        if (form.DigestDay is { } day && !Enum.IsDefined(day)) throw new ArgumentException("The digest day is a day of the week, such as Monday.");
    }

    /// <summary>Sets a team's active limit (null: none) and what happens at it. Administrators only, for any team.</summary>
    public async Task SetLimitAsync(Guid id, int? limit, ActiveLimitMode mode, CancellationToken ct = default)
    {
        RequireAdmin();
        CheckLimit(limit, mode);
        await using var db = await dbs.CreateAsync(ct);
        var team = await TeamAsync(db, id, ct);
        (team.ActiveLimit, team.LimitMode) = (limit, mode);
        await SaveMovedAsync(db, team, ct);
    }

    private static void CheckLimit(int? limit, ActiveLimitMode mode)
    {
        if (limit is < 1 or > MaxActiveLimit) throw new ArgumentException($"A limit is 1 to {MaxActiveLimit} active actions, or blank for none.");
        if (!Enum.IsDefined(mode)) throw new ArgumentException("Choose what happens at the limit.");
    }

    /// <summary>The highest active limit accepted.</summary>
    public const int MaxActiveLimit = 999;

    /// <summary>Whether the current user may add and change external teams: anyone who works actions.</summary>
    public bool CanManageExternal => user.Has(Permission.WorkActions) || user.Has(Permission.Administer);

    private void RequireExternal()
    {
        if (!CanManageExternal) throw new ForbiddenException("Only someone who works actions can change the external teams.");
    }

    /// <summary>Changes an internal team's name, description and mailbox; a mailbox outside the organization, newly set
    /// or changed, is confirmed (<paramref name="confirmOutside"/>).</summary>
    public async Task UpdateAsync(Guid id, string name, string? description, string? email, bool confirmOutside = false, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var team = await TeamAsync(db, id, ct);
        var mailbox = Email(email);
        Boundary.CheckAdded(mailbox is null ? [] : [mailbox], team.Email is null ? [] : [team.Email], confirmOutside, MailboxGets);
        if (team.Email is null && mailbox is not null) await DigestFromNowAsync(db, id, ct);
        var nameWas = team.Name;
        team.Name = AdminLists.Name(name);
        team.Description = AdminLists.Description(description);
        team.Email = mailbox;
        await SaveMovedAsync(db, team, ct, nameWas);
    }

    // Marks the team as due its weekly digests only from now, in the save of the change that makes it so (brought back,
    // first given someone to send to, its digest day moved): one whose day had passed this week wasn't missed, so it isn't
    // caught up (ReminderService.DigestAsync). A new team's CreatedAtUtc says the same.
    private async Task DigestFromNowAsync(IAppDbContext db, Guid id, CancellationToken ct)
    {
        var key = id.ToString("N");
        var mark = await db.NotificationMarks.FirstOrDefaultAsync(m => m.Kind == ReminderService.DigestFromMark && m.Key == key, ct);
        if (mark is null) db.NotificationMarks.Add(mark = new NotificationMark { Kind = ReminderService.DigestFromMark, Key = key });
        mark.SentAtUtc = (time ?? TimeProvider.System).GetUtcNow();
    }

    // An escalation contact as it's kept: the name tidied, the address checked.
    internal static (string? Name, string? Email) EscalationContact(string? name, string? email) =>
        (Articles.ArticleService.CleanOrNull(name, Team.MaxContactName), Email(email));

    // Whether a webhook's team filter names the team (ids as Guid.ToString writes them, space-separated). Deleted from
    // under it, the filter would name a team that's gone, and a hook filtered to it alone would quietly get nothing.
    private static Task<bool> NamedByAWebhookAsync(IAppDbContext db, Guid id, CancellationToken ct)
    {
        var text = id.ToString();
        return db.Webhooks.AnyAsync(w => w.Teams != null && w.Teams.Contains(text), ct);
    }

    /// <summary>Retires (or brings back) a team. One that never owned an action, and that no card rule, stack product or
    /// webhook filter names, is deleted instead (a rule's team can't be deleted from under it, a product would quietly
    /// lose its owner, and a webhook filtered to it would quietly get nothing). Moves the edit version: a form opened before can't save over the retirement, and one opened on a retired
    /// team can't save once it's back.</summary>
    public async Task SetRetiredAsync(Guid id, bool retired, CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        var team = await TeamAsync(db, id, ct);
        // An external team is retired by whoever keeps the external teams; an internal one only by an administrator.
        if (team.IsExternal) RequireExternal();
        else RequireAdmin();
        // A deleted action counts: it's kept (an administrator may restore it), and its foreign key holds the team.
        if (retired && !await db.Actions.IgnoreQueryFilters([ActionItem.DeletedFilter]).AnyAsync(a => a.TeamId == id || a.HandedFromTeamId == id, ct)
            && !await db.ActionCardRules.AnyAsync(r => r.TeamId == id, ct) && !await db.StackProducts.AnyAsync(p => p.TeamId == id, ct)
            && !await NamedByAWebhookAsync(db, id, ct))
            db.Teams.Remove(team);
        else
        {
            if (team.IsRetired && !retired) await DigestFromNowAsync(db, id, ct);
            team.IsRetired = retired;
        }
        await SaveMovedAsync(db, team, ct);
    }

    /// <summary>Moves an internal team in service up or down past the next one shown with it (Teams & SLA lists the
    /// external and retired ones apart), so a hidden one between them doesn't take a click to pass. A team's place is on
    /// no form, so this moves no edit version.</summary>
    public async Task MoveAsync(Guid id, int by, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var all = (await db.Teams.ToListAsync(ct)).InOrder(t => t.SortOrder, t => t.Name).ToList();
        AdminLists.SwapAmong(all, all.FirstOrDefault(t => t.Id == id), by, t => !t.IsExternal && !t.IsRetired, (t, i) => t.SortOrder = i);
        try { await db.SaveChangesAsync(ct); }
        // A colleague's change to one of the teams landed between the read and the save.
        catch (DbUpdateConcurrencyException) { throw new StaleEditException("Someone else changed the teams at the same moment. Try the move again."); }
    }

    private static async Task<Team> TeamAsync(IAppDbContext db, Guid id, CancellationToken ct) =>
        await db.Teams.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new KeyNotFoundException("That team no longer exists.");

    // Another person's save, limit or retirement since the form opened: saving would put back what they changed. Null
    // skips the check (a form not opened on the team).
    private static void NotStale(Team team, Guid? began)
    {
        if (began is { } v && v != team.EditVersion) throw new StaleEditException(Stale(team));
    }

    // A team's name is its own: one another team has, in any case (names are kept on one line, single-spaced), is
    // refused, a retired or external team's included, so no two teams read the same in a picker. Checked only when the
    // name changes, so a pair named alike before this rule can still have their other details saved.
    private static async Task NameFreeAsync(IAppDbContext db, Team team, string? was, CancellationToken ct)
    {
        if (team.Name == was) return;
        // Matched ignoring case on both providers (LIKE, as search does: ADR 0011); SQL Server's collation would, SQLite wouldn't.
        var exact = Search.SearchText.Literal(team.Name);
        var taken = await db.Teams.AsNoTracking().Where(t => t.Id != team.Id && EF.Functions.Like(t.Name, exact, Search.SearchText.Escape))
            .Select(t => new { t.Name, t.IsRetired }).FirstOrDefaultAsync(ct);
        if (taken is not null)
            throw new ArgumentException($"There's already a team called “{taken.Name}”{(taken.IsRetired ? " (retired)" : "")}. Choose another name.");
    }

    // Every change to the team's own fields moves its version, so EF's UPDATE ... WHERE EditVersion = @old also refuses
    // a save that lost a race the read didn't see. A changed name is checked first (NameFreeAsync).
    private static async Task SaveMovedAsync(IAppDbContext db, Team team, CancellationToken ct, string? nameWas = null)
    {
        if (nameWas is not null) await NameFreeAsync(db, team, nameWas, ct);
        team.EditVersion = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new StaleEditException(Stale(team)); }
    }

    private static string Stale(Team t) =>
        $"Someone else changed {t.Name} since you opened it (a save, a limit or a retirement). Reload to see their changes, then make yours again.";

    public async Task AddMemberAsync(Guid teamId, string userId, string displayName, CancellationToken ct = default)
    {
        RequireAdmin();
        if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("Choose a person.");
        await using var db = await dbs.CreateAsync(ct);
        var external = await db.Teams.Where(t => t.Id == teamId).Select(t => (bool?)t.IsExternal).FirstOrDefaultAsync(ct)
                       ?? throw new KeyNotFoundException("That team no longer exists.");
        if (external) throw new ArgumentException("An external team works outside TIDE, so it has no members here.");
        var id = userId.Trim();
        if (await db.TeamMembers.AnyAsync(m => m.TeamId == teamId && m.UserId == id, ct)) return;
        if (await db.Teams.AnyAsync(t => t.Id == teamId && t.Email == null && t.Members.Count == 0, ct)) await DigestFromNowAsync(db, teamId, ct);
        db.TeamMembers.Add(new TeamMember
        {
            TeamId = teamId, UserId = id, DisplayName = Articles.ArticleService.Clean(displayName, 256), AddedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Takes someone off a team. Their open actions for it go back to the team, unassigned and said so in each one's
    /// history: left with them they'd be on nobody's list (the team's queue reads them as a colleague's, they may no
    /// longer work them, and the reminders would still go only to them). A deleted one goes back too, so a restore doesn't
    /// give it to someone who has left. Returns how many were handed back, the deleted ones not counted.
    /// </summary>
    public async Task<int> RemoveMemberAsync(Guid teamId, string userId, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        if (await db.TeamMembers.FirstOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId, ct) is not { } row) return 0;
        db.TeamMembers.Remove(row);
        var team = await db.Teams.AsNoTracking().Where(t => t.Id == teamId).Select(t => t.Name).FirstAsync(ct);
        var theirs = await db.Actions.IgnoreQueryFilters([ActionItem.DeletedFilter]).WhereOpen().Where(a => a.TeamId == teamId && a.AssigneeId == userId).ToListAsync(ct);
        foreach (var a in theirs)
        {
            a.AssigneeId = null;
            a.AssigneeName = null;
            a.EditVersion = Guid.NewGuid();
            db.ActionEvents.Add(new ActionEvent
            {
                ActionId = a.Id, AtUtc = DateTimeOffset.UtcNow, ByName = user.DisplayName,
                Text = $"Back to {team}, unassigned: {row.DisplayName} left the team.",
            });
        }
        await db.SaveChangesAsync(ct);
        return theirs.Count(a => a.DeletedAtUtc is null);
    }

    internal static string? Email(string? e)
    {
        var t = (e ?? "").Trim();
        if (t.Length == 0) return null;
        if (t.Length > 256 || !MailAddress.TryCreate(t, out var parsed) || !parsed.Address.Equals(t, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{t}' isn't an email address.");
        return t;
    }

    // The teams and who is on them are read by whoever reads actions (the board, an action's team picker, the meeting);
    // a Reader has no page that needs them, and a list of user ids and names isn't theirs to see.
    private void RequireRead()
    {
        if (!user.Has(Permission.ReadTeamEdition) && !user.Has(Permission.WorkActions)) throw new ForbiddenException("You don't have access to the teams.");
    }

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can change the teams.");
    }
}

/// <summary>A team member as the actions rule reads them: the name the team has for them, and their roles as last seen at
/// sign-in (null when TIDE has no record of them signing in), and whether they're blocked from TIDE.</summary>
internal sealed record TeamMemberRoles(string Name, string? Roles, bool Blocked)
{
    /// <summary>Whether actions may be given to them: their roles let them work actions (an analyst, an action owner or an
    /// administrator), as Take it asks of whoever takes one. A member with no sign-in on record isn't refused for want of
    /// roles to read; one who's blocked is.</summary>
    public bool CanHold => !Blocked && (Roles is null || HoldsActions(Roles));

    /// <summary>Why <see cref="CanHold"/> refuses them.</summary>
    public string CantHold => Blocked ? $"{Name} has no access to TIDE now, so an action can't be given to them."
        : $"{Name} can't work actions (their role doesn't allow it), so an action can't be given to them.";

    /// <summary>Whether stored roles (<c>RolesCsv</c>) let their holder work actions.</summary>
    public static bool HoldsActions(string rolesCsv) => StoredRoles.Has(rolesCsv, Permission.WorkActions);

    /// <summary>The member <paramref name="userId"/> of <paramref name="teamId"/>, or null when they aren't on it.</summary>
    public static async Task<TeamMemberRoles?> OfAsync(IAppDbContext db, Guid teamId, string userId, CancellationToken ct)
    {
        var member = await db.TeamMembers.Where(m => m.TeamId == teamId && m.UserId == userId)
            .Select(m => new { m.DisplayName, Roles = db.Users.Where(u => u.Sid == m.UserId).Select(u => u.RolesCsv).FirstOrDefault() })
            .FirstOrDefaultAsync(ct);
        return member is null ? null : new(member.DisplayName, member.Roles, (await BlockedPeople.IdsAsync(db, ct)).Contains(userId));
    }
}

/// <summary>An internal team's form on Teams &amp; SLA, saved whole by <see cref="TeamService.UpdateAsync(Guid, TeamForm, CancellationToken)"/>.</summary>
public sealed class TeamForm
{
    /// <summary>The team's <see cref="Team.EditVersion"/> when the form opened; a save over someone else's change made
    /// since is refused. Null skips the check.</summary>
    public Guid? EditVersion { get; set; }

    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>The team's mailbox.</summary>
    public string? Email { get; set; }

    /// <summary>The most actions it may have active at once (null: none), and what happens at it.</summary>
    public int? ActiveLimit { get; set; }
    public ActiveLimitMode LimitMode { get; set; } = ActiveLimitMode.Show;

    /// <summary>Who the escalation ladder copies when its actions slip.</summary>
    public string? EscalationName { get; set; }
    public string? EscalationEmail { get; set; }

    /// <summary>The mailbox or escalation contact is meant to be outside the organization (the page asked, and was told so).</summary>
    public bool ConfirmOutside { get; set; }

    // The defaults the team overrides, each null (or left out of Sla) to follow the organization's.

    /// <summary>The team's own SLA target per priority, in business days.</summary>
    public Dictionary<Priority, int?> Sla { get; set; } = [];
    public TimeOnly? ReminderTime { get; set; }
    public DayOfWeek? DigestDay { get; set; }
    public TimeOnly? DigestTime { get; set; }
    public bool? EscalationOn { get; set; }

    public static TeamForm From(Team t) => new()
    {
        EditVersion = t.EditVersion, Name = t.Name, Description = t.Description, Email = t.Email, ActiveLimit = t.ActiveLimit, LimitMode = t.LimitMode,
        EscalationName = t.EscalationName, EscalationEmail = t.EscalationEmail,
        Sla = Enum.GetValues<Priority>().ToDictionary(p => p, t.SlaDaysFor),
        ReminderTime = t.ReminderTime, DigestDay = t.DigestDay, DigestTime = t.DigestTime, EscalationOn = t.EscalationOn,
    };

    /// <summary>Copies the overrides onto <paramref name="team"/>, times to the minute (as the organization's are kept).</summary>
    internal void ApplyOverridesTo(Team team)
    {
        (team.SlaP1Days, team.SlaP2Days, team.SlaP3Days, team.SlaP4Days) = (Days(Priority.P1), Days(Priority.P2), Days(Priority.P3), Days(Priority.P4));
        (team.ReminderTime, team.DigestDay, team.DigestTime, team.EscalationOn) = (Minute(ReminderTime), DigestDay, Minute(DigestTime), EscalationOn);
    }

    // A priority's target as kept: 0, like blank, follows the default.
    private int? Days(Priority p) => Sla.GetValueOrDefault(p) is > 0 and var d ? d : null;

    private static TimeOnly? Minute(TimeOnly? t) => t is { } v ? new TimeOnly(v.Hour, v.Minute) : null;
}

/// <summary>An external team's profile, reminders and limit, as its form edits them (the limit is an administrator's).</summary>
public sealed class ExternalTeamForm
{
    /// <summary>The team's <see cref="Team.EditVersion"/> when the form opened; a save over someone else's change made
    /// since is refused. Null skips the check (a new team, or a caller that means to overwrite).</summary>
    public Guid? EditVersion { get; set; }

    public string Name { get; set; } = "";

    /// <summary>What they do, and the context someone handing work to them needs.</summary>
    public string? Description { get; set; }
    public string? ContactName { get; set; }

    /// <summary>Their mailbox: where their reminders go.</summary>
    public string? ContactEmail { get; set; }

    /// <summary>How to engage them: their ticket queue, a form, who to call.</summary>
    public string? Engage { get; set; }
    public bool RemindersOn { get; set; } = true;
    public int RemindBeforeDays { get; set; } = Team.DefaultRemindBefore;

    /// <summary>Business days between reminders while overdue; null reminds once.</summary>
    public int? RemindOverdueEveryDays { get; set; } = Team.DefaultRemindEvery;

    /// <summary>Who the escalation ladder copies when their actions slip (their manager, say).</summary>
    public string? EscalationName { get; set; }
    public string? EscalationEmail { get; set; }

    /// <summary>The most actions it may have active at once (null: none), and what happens at it. Saved only when an
    /// administrator saves the form; a new team has none.</summary>
    public int? ActiveLimit { get; set; }
    public ActiveLimitMode LimitMode { get; set; } = ActiveLimitMode.Show;

    /// <summary>A contact or escalation address set or changed outside the organization is meant (the page asked, and was
    /// told so).</summary>
    public bool ConfirmOutside { get; set; }

    public static ExternalTeamForm From(Team t) => new()
    {
        EditVersion = t.EditVersion, Name = t.Name, Description = t.Description, ContactName = t.ContactName, ContactEmail = t.ContactEmail, Engage = t.Engage,
        RemindersOn = t.RemindersOn, RemindBeforeDays = t.RemindBeforeDays, RemindOverdueEveryDays = t.RemindOverdueEveryDays,
        EscalationName = t.EscalationName, EscalationEmail = t.EscalationEmail, ActiveLimit = t.ActiveLimit, LimitMode = t.LimitMode,
    };

    /// <summary>Checks the form and copies it onto <paramref name="team"/>; throws <see cref="ArgumentException"/> saying what's wrong.</summary>
    internal void ApplyTo(Team team)
    {
        if (RemindBeforeDays is < 0 or > Team.MaxRemindBefore)
            throw new ArgumentException($"Remind them 0 to {Team.MaxRemindBefore} business days before the due date (0: on the day).");
        if (RemindOverdueEveryDays is < Team.MinRemindEvery or > Team.MaxRemindEvery)
            throw new ArgumentException($"While overdue, remind them every {Team.MinRemindEvery} to {Team.MaxRemindEvery} business days, or once.");
        var contact = Articles.ArticleService.CleanOrNull(ContactName, Team.MaxContactName);
        // With no contact email, their reminders have nowhere to go: none is sent until one is given.
        var email = TeamService.Email(ContactEmail);
        var escalation = TeamService.EscalationContact(EscalationName, EscalationEmail);
        team.Name = AdminLists.Name(Name);
        team.Description = AdminLists.Description(Description);
        team.ContactName = contact;
        team.ContactEmail = email;
        team.Engage = Articles.ArticleService.CleanOrNull(Engage, Team.MaxEngage, multiline: true);
        team.RemindersOn = RemindersOn;
        team.RemindBeforeDays = RemindBeforeDays;
        team.RemindOverdueEveryDays = RemindOverdueEveryDays;
        (team.EscalationName, team.EscalationEmail) = escalation;
    }
}
