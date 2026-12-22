using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Org;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Application.Preferences;
using Tide.Application.Settings;
using Tide.TestSupport;
using Tide.Web.Components.Pages.Admin;

namespace Tide.IntegrationTests;

/// <summary>
/// A team's own values for the organization-wide defaults (Team.SlaP1Days..SlaP4Days, ReminderTime, DigestDay,
/// DigestTime, EscalationOn), each null to follow the default: how a due date resolves (a kind's target, then the team's
/// for the priority, then the organization's), the reminders and the team digest at the team's own time (once), the
/// escalation ladder on or off per team, the limits a save holds them to, the audit trail, and the columns on each
/// provider.
/// </summary>
[Trait(Areas.Trait, Areas.Actions)]
public class TeamOverridesTests : IDisposable
{
    private TestDb _db = new();

    public TeamOverridesTests() =>
        (_db.User.UserId, _db.User.DisplayName, _db.User.Roles) = ("S-1-5-21-TEST-1", "Test Analyst", new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin });

    public void Dispose() => _db.Dispose();

    private Task Override(Guid id, Action<TeamForm> change) => _db.EditTeamAsync(id, change);

    private async Task<Team> TeamAsync(Guid id) => (await _db.Teams().ListAsync(includeRetired: true)).Single(t => t.Id == id);

    // A time in the organization's zone (America/New_York; October 2026 is daylight time, UTC-4).
    private static OrgClock Local(int day, int hour, int minute = 0) =>
        new(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 10, day, hour + 4, minute, 0, TimeSpan.Zero)));

    // --- resolving the SLA ---------------------------------------------------------------------------------------

    [Fact]
    public void ATeamsTarget_StandsInForThePrioritys_ButAKindsStillWins()
    {
        var targets = new SlaTargets(new Dictionary<Priority, int> { [Priority.P2] = 3, [Priority.P3] = 10 }, new Dictionary<ActionKind, int> { [ActionKind.IocSweep] = 1 });
        var team = new Team { SlaP2Days = 2, SlaP4Days = 15 };

        targets.DaysFor(Priority.P2, ActionKind.Block, team).Should().Be(2, "the team's own target for P2");
        targets.DaysFor(Priority.P3, ActionKind.Block, team).Should().Be(10, "no target of its own for P3: the organization's");
        targets.DaysFor(Priority.P4, ActionKind.Block, team).Should().Be(15, "its own even where the organization has none");
        targets.DaysFor(Priority.P2, ActionKind.IocSweep, team).Should().Be(1, "a kind's target says how urgent that work is, on any team");
        targets.DaysFor(Priority.P2, ActionKind.Block).Should().Be(3, "no team: the organization's");
        targets.DaysFor(Priority.P4, ActionKind.Block).Should().BeNull();
    }

    [Fact]
    public async Task ANewActionsDueDate_AndTheEditorsSuggestion_UseTheTeamsTarget()
    {
        var soc = await _db.Teams().AddAsync("SOC", null, null);
        var other = await _db.Teams().AddAsync("Network", null, null);
        await Override(soc, f => f.Sla[Priority.P3] = 2);
        var today = _db.Clock.Today;

        (await _db.Actions().SuggestedDueAsync(Priority.P3, ActionKind.Block, soc)).Should().Be(ActionSla.DueDate(today, 2, _db.Clock.Days));
        (await _db.Actions().SuggestedDueAsync(Priority.P3, ActionKind.Block, other)).Should().Be(ActionSla.DueDate(today, 10, _db.Clock.Days));
        (await _db.Actions().SuggestedDueAsync(Priority.P3, ActionKind.Block)).Should().Be(ActionSla.DueDate(today, 10, _db.Clock.Days), "no team yet");

        var mine = await _db.Actions().CreateAsync(new ActionForm { Title = "Block it", TeamId = soc, Priority = Priority.P3, Kind = ActionKind.Block });
        var theirs = await _db.Actions().CreateAsync(new ActionForm { Title = "Block it too", TeamId = other, Priority = Priority.P3, Kind = ActionKind.Block });
        var sweep = await _db.Actions().CreateAsync(new ActionForm { Title = "Sweep", TeamId = soc, Priority = Priority.P3, Kind = ActionKind.IocSweep });
        await using var ctx = _db.Context();
        var due = await ctx.Actions.AsNoTracking().ToDictionaryAsync(a => a.Number, a => a.DueDate);
        due[mine].Should().Be(ActionSla.DueDate(today, 2, _db.Clock.Days));
        due[theirs].Should().Be(ActionSla.DueDate(today, 10, _db.Clock.Days));
        due[sweep].Should().Be(ActionSla.DueDate(today, 2, _db.Clock.Days), "IocSweep's own target (2 here) wins over the team's");
    }

    // --- saving -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Saving_HoldsTheValuesToTheDefaultsLimits_KeepsTimesToTheMinute_AndIsAudited()
    {
        var id = await _db.Teams().AddAsync("SOC", null, null);

        foreach (var days in new[] { -1, ActionSla.MaxDays + 1 })
        {
            var save = () => Override(id, f => f.Sla[Priority.P1] = days);
            await save.Should().ThrowAsync<ArgumentException>().WithMessage($"A team's SLA target is 1 to {ActionSla.MaxDays} business days; blank or 0 follows the default.");
        }
        await Override(id, f => f.Sla[Priority.P1] = 0);
        (await TeamAsync(id)).SlaP1Days.Should().BeNull("0, as on the defaults' form, is none of its own: it follows the default");
        var badDay = () => Override(id, f => f.DigestDay = (DayOfWeek)9);
        await badDay.Should().ThrowAsync<ArgumentException>().WithMessage("The digest day is a day of the week*");

        await Override(id, f => (f.Sla[Priority.P2], f.ReminderTime, f.DigestDay, f.DigestTime, f.EscalationOn) =
            (2, new TimeOnly(7, 30, 45), DayOfWeek.Friday, new TimeOnly(16, 0), false));

        var team = await TeamAsync(id);
        (team.SlaP1Days, team.SlaP2Days, team.ReminderTime, team.DigestDay, team.DigestTime, team.EscalationOn)
            .Should().Be(((int?)null, (int?)2, (TimeOnly?)new TimeOnly(7, 30), (DayOfWeek?)DayOfWeek.Friday, (TimeOnly?)new TimeOnly(16, 0), (bool?)false));
        TeamsAdmin.OverrideCount(team).Should().Be(5);
        await using var ctx = _db.Context();
        var changes = await ctx.AuditLog.AsNoTracking().Where(e => e.EntityType == nameof(Team) && e.Action == "Modified").Select(e => e.ChangesJson).ToListAsync();
        changes.Should().ContainSingle().Which.Should().Contain("\"SlaP2Days\":[null,\"2\"]").And.Contain("\"ReminderTime\"").And.Contain("\"EscalationOn\":[null,\"False\"]");

        await Override(id, f => (f.Sla[Priority.P2], f.ReminderTime, f.DigestDay, f.DigestTime, f.EscalationOn) = (null, null, null, null, null));
        TeamsAdmin.OverrideCount(await TeamAsync(id)).Should().Be(0, "each set back to the default");
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task TheColumns_StartEmpty_AndKeepEachKindOfValue(string provider)
    {
        _db = _db.On(provider);
        (_db.User.UserId, _db.User.Roles) = ("S-1-5-21-TEST-1", new HashSet<AppRole> { AppRole.Admin });
        var id = await _db.Teams().AddAsync("SOC", null, null);
        TeamsAdmin.OverrideCount(await TeamAsync(id)).Should().Be(0, "a team starts on the defaults");

        await Override(id, f => (f.Sla[Priority.P4], f.ReminderTime, f.DigestDay, f.DigestTime, f.EscalationOn) =
            (ActionSla.MaxDays, new TimeOnly(23, 59), DayOfWeek.Sunday, new TimeOnly(0, 0), true));

        await using var ctx = _db.Context();
        var row = await ctx.Teams.AsNoTracking().SingleAsync(t => t.Id == id);
        (row.SlaP4Days, row.ReminderTime, row.DigestDay, row.DigestTime, row.EscalationOn)
            .Should().Be(((int?)ActionSla.MaxDays, (TimeOnly?)new TimeOnly(23, 59), (DayOfWeek?)DayOfWeek.Sunday, (TimeOnly?)new TimeOnly(0, 0), (bool?)true));
        (await ctx.Teams.AsNoTracking().CountAsync(t => t.EscalationOn == true && t.ReminderTime != null)).Should().Be(1, "the scans filter on them");
    }

    // --- reminders and the digest at a team's own time -------------------------------------------------------------

    [Fact]
    public async Task DueSoonReminders_GoAtEachTeamsOwnTime_EachOnce()
    {
        var early = await _db.Teams().AddAsync("Early", null, "early@example.org");
        var usual = await _db.Teams().AddAsync("Usual", null, "usual@example.org");
        var late = await _db.Teams().AddAsync("Late", null, "late@example.org");
        await Override(early, f => f.ReminderTime = new TimeOnly(7, 30));
        await Override(late, f => f.ReminderTime = new TimeOnly(10, 0));
        var monday = new DateOnly(2026, 10, 26);
        foreach (var team in new[] { early, usual, late })
            await _db.Actions().CreateAsync(new ActionForm { Title = "Due today", TeamId = team, DueDate = monday });
        var options = new ReminderOptions { DueSoon = { Enabled = true } };   // the organization's time: 08:00
        string[] To() => [.. _db.Email.Sent.SelectMany(m => m.To)];

        await _db.Reminders(options, Local(26, 7, 15)).RunDueAsync();
        To().Should().BeEmpty("no team's time has come");
        await _db.Reminders(options, Local(26, 7, 45)).RunDueAsync();
        To().Should().Equal(["early@example.org"], "the early team's own time");
        await _db.Reminders(options, Local(26, 9, 45)).RunDueAsync();
        To().Should().Equal(["early@example.org", "usual@example.org"], "the organization's time, for the team that follows it; the early one isn't sent again");
        await _db.Reminders(options, Local(26, 10, 15)).RunDueAsync();
        await _db.Reminders(options, Local(26, 11, 0)).RunDueAsync();
        To().Should().Equal(["early@example.org", "usual@example.org", "late@example.org"], "the late team at its own time, and once");

        (await _db.Reminders(options, Local(26, 7, 0)).RunAsync(ReminderKind.DueSoon)).Should().Be(0, "run now reaches every team, but each was reminded already");
    }

    [Fact]
    public async Task RunNow_RemindsATeamWhoseOwnTimeHasntCome()
    {
        var late = await _db.Teams().AddAsync("Late", null, "late@example.org");
        await Override(late, f => f.ReminderTime = new TimeOnly(18, 0));
        await _db.Actions().CreateAsync(new ActionForm { Title = "Overdue", TeamId = late, DueDate = new DateOnly(2026, 10, 20) });
        var options = new ReminderOptions { Overdue = { Enabled = true } };

        await _db.Reminders(options, Local(26, 9, 0)).RunDueAsync();
        _db.Email.Sent.Should().BeEmpty("its own time is the evening");
        (await _db.Reminders(options, Local(26, 9, 0)).RunAsync(ReminderKind.Overdue)).Should().Be(1);
    }

    [Fact]
    public async Task TheTeamDigest_GoesOnEachTeamsOwnDayAndTime_OnceAWeek()
    {
        _db.RecordedAt = Local(25, 12).Now;
        var usual = await _db.Teams().AddAsync("Usual", null, "usual@example.org");
        var midweek = await _db.Teams().AddAsync("Midweek", null, "midweek@example.org");
        await Override(midweek, f => (f.DigestDay, f.DigestTime) = (DayOfWeek.Wednesday, new TimeOnly(9, 0)));
        var options = new ReminderOptions { Digest = { Enabled = true } };   // the organization's: Monday at 08:00
        string[] To() => [.. _db.Email.Sent.SelectMany(m => m.To)];

        await _db.Reminders(options, Local(26, 9, 45)).RunDueAsync();
        To().Should().Equal(["usual@example.org"], "Monday: the team that follows the default");
        await _db.Reminders(options, Local(28, 8, 30)).RunDueAsync();
        To().Should().HaveCount(1, "Wednesday, before the midweek team's time");
        await _db.Reminders(options, Local(28, 9, 30)).RunDueAsync();
        await _db.Reminders(options, Local(30, 9, 30)).RunDueAsync();
        To().Should().Equal(["usual@example.org", "midweek@example.org"], "each once that week");
    }

    [Fact]
    public async Task ATeamDigestTimeAlone_KeepsTheDefaultDay()
    {
        _db.RecordedAt = Local(25, 12).Now;
        var team = await _db.Teams().AddAsync("Afternoon", null, "afternoon@example.org");
        await Override(team, f => f.DigestTime = new TimeOnly(15, 0));
        var options = new ReminderOptions { Digest = { Enabled = true } };

        await _db.Reminders(options, Local(26, 9, 45)).RunDueAsync();
        _db.Email.Sent.Should().BeEmpty();
        await _db.Reminders(options, Local(26, 15, 5)).RunDueAsync();
        _db.Email.Sent.Should().ContainSingle().Which.To.Should().Equal("afternoon@example.org");
    }

    // A team that wasn't there, or wasn't to be sent one, on its digest day hasn't missed a digest. The organization's is
    // Monday at 08:00; the change is on Wednesday the 28th or Thursday the 29th, and every team was there the week before.
    [Theory]
    [InlineData("added")]
    [InlineData("brought back")]
    [InlineData("given a mailbox")]
    [InlineData("given its first member")]
    [InlineData("moved to a day already past")]
    public async Task ATeamWhoseDigestDayPassedBeforeItWasDueOne_GetsItsFirstOnItsNextDigestDay(string how)
    {
        var options = new ReminderOptions { Digest = { Enabled = true } };
        async Task<int> SentAsync(OrgClock at) { await _db.Reminders(options, at).RunDueAsync(); return _db.Email.Sent.Count; }
        _db.RecordedAt = Local(20, 12).Now;
        await using (var ctx = _db.Context())
        {
            ctx.Users.Add(new AppUser { Sid = "S-ROBIN", DisplayName = "Robin", Email = "robin@example.org", RolesCsv = "Analyst", LastSeenUtc = Local(27, 9).Now });
            await ctx.SaveChangesAsync();
        }
        var reachable = how is "brought back" or "moved to a day already past";
        var id = how == "added" ? Guid.Empty : await _db.Teams().AddAsync("SOC", null, reachable ? "soc@example.org" : null);
        if (how == "brought back")
        {
            await _db.Actions().CreateAsync(new ActionForm { Title = "Keeps the team", TeamId = id });
            await _db.Teams().SetRetiredAsync(id, true);
        }
        if (how == "moved to a day already past") await Override(id, f => f.DigestDay = DayOfWeek.Friday);
        (await SentAsync(Local(26, 9))).Should().Be(0, "it isn't due one on Monday");

        _db.RecordedAt = Local(29, 10).Now;
        await (how switch
        {
            "added" => _db.Teams().AddAsync("SOC", null, "soc@example.org"),
            "brought back" => _db.Teams().SetRetiredAsync(id, false),
            "given a mailbox" => Override(id, f => f.Email = "soc@example.org"),
            "given its first member" => _db.Teams().AddMemberAsync(id, "S-ROBIN", "Robin"),
            _ => Override(id, f => f.DigestDay = null),
        });

        (await SentAsync(Local(29, 10, 5))).Should().Be(0, "its digest day was before that");
        (await SentAsync(Local(31, 9))).Should().Be(0);
        var nextMonday = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 11, 2, 14, 0, 0, TimeSpan.Zero)));
        (await SentAsync(nextMonday)).Should().Be(1, "its next digest day");
    }

    // Turned on, or its day moved, on Wednesday the 28th, for every team at once: none of them missed Monday's.
    [Theory]
    [InlineData("turned on")]
    [InlineData("moved to a day already past")]
    public async Task ADigestTurnedOn_OrMovedToADayAlreadyPast_ForEveryTeam_FirstGoesOnTheNextDigestDay(string how)
    {
        _db.RecordedAt = Local(20, 12).Now;
        await _db.Teams().AddAsync("SOC", null, "soc@example.org");
        var tuesdays = await _db.Teams().AddAsync("Tuesdays", null, "tuesdays@example.org");
        await Override(tuesdays, f => f.DigestDay = DayOfWeek.Tuesday);
        await new OperationalSettingsService(_db, _db.User, new SavedSettings(), new TestClock(Local(28, 14).Now)).SaveAsync(how == "turned on"
            ? new Dictionary<string, string?> { [OperationalSettings.Digest] = "true" }
            : new Dictionary<string, string?> { [OperationalSettings.DigestDay] = "Monday" });
        var options = new ReminderOptions { Digest = { Enabled = true } };

        await _db.Reminders(options, Local(28, 14, 5)).RunDueAsync();
        // A team with its own day isn't touched by the organization's moving: its Tuesday was missed, so it's caught up.
        _db.Email.Sent.SelectMany(m => m.To).Should().Equal(how == "turned on" ? [] : ["tuesdays@example.org"]);
        _db.Email.Sent.Clear();

        var nextMonday = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 11, 2, 14, 0, 0, TimeSpan.Zero)));
        await _db.Reminders(options, nextMonday).RunDueAsync();
        _db.Email.Sent.SelectMany(m => m.To).Should().Equal("soc@example.org");
    }

    [Fact]
    public async Task RunNow_SendsATeamAddedMidweek_ItsDigest()
    {
        _db.RecordedAt = Local(28, 10).Now;
        await _db.Teams().AddAsync("SOC", null, "soc@example.org");
        (await _db.Reminders(new ReminderOptions { Digest = { Enabled = true } }, Local(28, 11)).RunAsync(ReminderKind.Digest)).Should().Be(1);
    }

    [Fact]
    public async Task AMissedDigest_StillGoesLater_ToATeamOtherwiseChangedSince()
    {
        // Down on Monday; on Tuesday, before the first poll, its name, mailbox and digest time are changed.
        _db.RecordedAt = Local(20, 12).Now;
        var id = await _db.Teams().AddAsync("SOC", null, "soc@example.org");
        _db.RecordedAt = Local(27, 9).Now;
        await Override(id, f => (f.Name, f.Email, f.DigestTime) = ("Security operations", "secops@example.org", new TimeOnly(7, 0)));

        await _db.Reminders(new ReminderOptions { Digest = { Enabled = true } }, Local(27, 9, 5)).RunDueAsync();
        _db.Email.Sent.Should().ContainSingle().Which.To.Should().Equal("secops@example.org");
    }

    // --- escalation per team ----------------------------------------------------------------------------------

    private Task<ActionItem> DueWeekAgo(Guid team, string title) => _db.ActionDueAsync(team, title, new DateOnly(2026, 10, 19));

    private async Task<bool> Escalated(ActionItem a)
    {
        await using var ctx = _db.Context();
        return (await ctx.Actions.AsNoTracking().SingleAsync(x => x.Id == a.Id)).IsEscalated;
    }

    [Fact]
    public async Task TheLadder_ClimbsATeamTurnedOn_WithTheSwitchOff_AndSkipsATeamTurnedOff_WithItOn()
    {
        var on = await _db.Teams().AddAsync("Turned on", null, null);
        var off = await _db.Teams().AddAsync("Turned off", null, null);
        var follows = await _db.Teams().AddAsync("Follows", null, null);
        await Override(on, f => f.EscalationOn = true);
        await Override(off, f => f.EscalationOn = false);
        var (onAction, offAction, followsAction) = (await DueWeekAgo(on, "On"), await DueWeekAgo(off, "Off"), await DueWeekAgo(follows, "Follows"));

        await _db.Reminders(new ReminderOptions { Escalation = { Enabled = false, Steps = "after 1: flag" } }, Local(26, 9, 0)).RunDueAsync();
        (await Escalated(onAction)).Should().BeTrue("its own switch is on, whatever the organization's");
        (await Escalated(followsAction)).Should().BeFalse("it follows the organization's, which is off");

        await _db.Reminders(new ReminderOptions { Escalation = { Enabled = true, Steps = "after 1: flag" } }, Local(26, 9, 0)).RunDueAsync();
        (await Escalated(followsAction)).Should().BeTrue();
        (await Escalated(offAction)).Should().BeFalse("its own switch is off, whatever the organization's");

        await _db.Reminders(new ReminderOptions { Escalation = { Enabled = false, Steps = "after 1: flag" } }, Local(26, 9, 0)).RunAsync(ReminderKind.Escalation);
        (await Escalated(offAction)).Should().BeFalse("run now climbs whatever the organization's switch, but not a team turned off");
    }

    [Fact]
    public void TheLadderIsOnForATeam_ByItsOwnSwitch_ElseTheOrganizations()
    {
        var o = new EscalationOptions { Enabled = true };
        o.IsOnFor(new Team()).Should().BeTrue();
        o.IsOnFor(new Team { EscalationOn = false }).Should().BeFalse();
        EscalationOptions.RunNowClimbs(new Team { EscalationOn = false }).Should().BeFalse();
        EscalationOptions.RunNowClimbs(new Team()).Should().BeTrue("run now goes whatever the organization's switch");
        new EscalationOptions().IsOnFor(new Team { EscalationOn = true }).Should().BeTrue();
        new EscalationOptions().IsOnForAny([new Team(), new Team { EscalationOn = true }]).Should().BeTrue();
        new EscalationOptions().IsOnForAny([new Team()]).Should().BeFalse();
        new EscalationOptions { Steps = "after 1: flag" }.RemindsExternalTeam(new Team { EscalationOn = true }).Should().BeFalse("no step reminds");
        new EscalationOptions().RemindsExternalTeam(new Team { EscalationOn = true }).Should().BeTrue("the default steps remind");
    }

    // --- an external team's are never read --------------------------------------------------------------------

    [Fact]
    public void AnExternalTeamsColumns_AreIgnored_ItsDefaultsAreTheOrganizations()
    {
        var external = new Team { IsExternal = true, SlaP2Days = 9, ReminderTime = new TimeOnly(6, 0), DigestDay = DayOfWeek.Friday, EscalationOn = true };
        new SlaTargets(new Dictionary<Priority, int> { [Priority.P2] = 3 }, new Dictionary<ActionKind, int>()).DaysFor(Priority.P2, ActionKind.Block, external).Should().Be(3);
        var o = new ReminderOptions();
        o.ReminderTimeFor(external).Should().Be(new TimeOnly(8, 0));
        o.DigestAtFor(external).Should().Be((DayOfWeek.Monday, new TimeOnly(8, 0)));
        o.Escalation.IsOnFor(external).Should().BeFalse();
        o.DigestAtFor(new Team { DigestTime = new TimeOnly(15, 0) }).Should().Be((DayOfWeek.Monday, new TimeOnly(15, 0)), "an internal team's own time, the default day");
    }

    // --- who sees the ladder's reminders -----------------------------------------------------------------------

    [Fact]
    public async Task MyNotifications_LetsSomeoneOnATeamThatTurnedTheLadderOn_ChooseAboutItsReminders()
    {
        var on = await _db.Teams().AddAsync("Turned on", null, null);
        await Override(on, f => f.EscalationOn = true);
        await _db.Teams().AddMemberAsync(on, "S-1-5-21-ROBIN", "Robin");
        var options = new ReminderOptions();   // every scan off, the ladder too: its default steps remind
        var prefs = () => _db.NotificationPrefs(options);

        var mine = await prefs().GetMineAsync();
        mine.Switches.Single(s => s.Name == NotificationKinds.Overdue.Name).OffForEveryone.Should().BeTrue("not on a team that turned it on");

        (_db.User.UserId, _db.User.DisplayName, _db.User.Roles) = ("S-1-5-21-ROBIN", "Robin", new HashSet<AppRole> { AppRole.ActionOwner });
        mine = await prefs().GetMineAsync();
        mine.Switches.Single(s => s.Name == NotificationKinds.Overdue.Name).OffForEveryone.Should().BeFalse("their team's ladder reminds them");
        mine.Switches.Single(s => s.Name == NotificationKinds.DueSoon.Name).OffForEveryone.Should().BeFalse("its first step is before the due date");
        await prefs().SetMineAsync(NotificationKinds.Overdue.Name, UserPreferences.Off);
        (await prefs().GetMineAsync()).Switches.Single(s => s.Name == NotificationKinds.Overdue.Name).On.Should().BeFalse("turned off for them");
    }

    [Fact]
    public async Task TheBriefsQueue_KeepsATeamsEscalatedRows_WithTheOrganizationsLadderOff()
    {
        // Today's Escalated card asks with the organization's switch (ladderOn), which only spares the read when nothing is
        // flagged: a team that turned the ladder on has flagged rows, so they're read all the same.
        var on = await _db.Teams().AddAsync("Turned on", null, null);
        await Override(on, f => f.EscalationOn = true);
        await _db.Teams().AddMemberAsync(on, _db.User.UserId, _db.User.DisplayName);
        var a = await DueWeekAgo(on, "Slipping");
        await _db.Reminders(new ReminderOptions { Escalation = { Steps = "after 1: flag" } }, Local(26, 9, 0)).RunDueAsync();
        (await Escalated(a)).Should().BeTrue();

        (await _db.Actions().TeamQueueAsync(ladderOn: false)).Escalated.Select(r => r.Title).Should().Equal("Slipping");
    }

    [Fact]
    public void ARetiredTeamsValues_AreKept_ButItFollowsTheDefaults()
    {
        var team = new Team { IsRetired = true, EscalationOn = true, ReminderTime = new TimeOnly(6, 0), SlaP2Days = 9 };
        var o = new ReminderOptions();
        o.Escalation.IsOnFor(team).Should().BeFalse("retired, it doesn't turn the ladder on");
        o.Escalation.IsOnForAny([team]).Should().BeFalse();
        o.ReminderTimeFor(team).Should().Be(new TimeOnly(8, 0));
        new SlaTargets(new Dictionary<Priority, int> { [Priority.P2] = 3 }, new Dictionary<ActionKind, int>()).DaysFor(Priority.P2, ActionKind.Block, team).Should().Be(3);
    }

    [Fact]
    public async Task AnExternalTeamsForm_SavedAsAnInternalOnes_SetsNoDefaultsOfItsOwn()
    {
        var id = await _db.Teams().AddExternalAsync(new ExternalTeamForm { Name = "Provider", ContactEmail = "noc@example.org" });
        await Override(id, f => (f.Sla[Priority.P1], f.ReminderTime, f.EscalationOn) = (2, new TimeOnly(6, 0), true));
        TeamsAdmin.OverrideCount(await TeamAsync(id)).Should().Be(0);
    }

    [Fact]
    public async Task AValueTheSameAsTheDefaultNow_IsKept_SoItStaysWhenTheDefaultChanges()
    {
        var id = await _db.Teams().AddAsync("SOC", null, null);
        await Override(id, f => (f.ReminderTime, f.EscalationOn) = (new TimeOnly(8, 0), false));   // the defaults' own values
        var team = await TeamAsync(id);
        (team.ReminderTime, team.EscalationOn).Should().Be(((TimeOnly?)new TimeOnly(8, 0), (bool?)false));
        new ReminderOptions { ReminderTime = "09:30" }.ReminderTimeFor(team).Should().Be(new TimeOnly(8, 0), "the default moved; the team's stays");
        new EscalationOptions { Enabled = true }.IsOnFor(team).Should().BeFalse("the switch went on; the team kept it off");
    }
}
