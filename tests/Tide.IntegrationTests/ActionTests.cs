using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Files;
using Tide.Application.Org;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

[Trait(Areas.Trait, Areas.Actions)]
public class ActionServiceTests : IDisposable
{
    private readonly TestDb _db = new();

    public ActionServiceTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private async Task<Guid> Team(string name = "Cyber Defense") => await _db.Teams().AddAsync(name, null, null);

    [Fact]
    public async Task Outstanding_PutsP1AndP2First_ThenTeamsWithNoMembers_ThenTheLongestLate_AtMostEight()
    {
        var staffed = await Team("Vulnerability Management");
        await _db.Teams().AddMemberAsync(staffed, "S-1-5-21-OWNER", "Owner");
        var empty = await Team("IAM");
        var svc = _db.Actions();
        var today = svc.Today;
        await svc.CreateAsync(new ActionForm { Title = "old P3, staffed", TeamId = staffed, Priority = Priority.P3, DueDate = today.AddDays(-20) });
        await svc.CreateAsync(new ActionForm { Title = "P3 on IAM", TeamId = empty, Priority = Priority.P3, DueDate = today.AddDays(-2) });
        await svc.CreateAsync(new ActionForm { Title = "P1 late", TeamId = staffed, Priority = Priority.P1, DueDate = today.AddDays(-1) });
        await svc.CreateAsync(new ActionForm { Title = "not yet due", TeamId = staffed, Priority = Priority.P1, DueDate = today.AddDays(3) });
        for (var i = 0; i < 8; i++) await svc.CreateAsync(new ActionForm { Title = $"filler {i}", TeamId = staffed, Priority = Priority.P4, DueDate = today.AddDays(-1) });

        var open = await svc.OutstandingAsync(today, TlpLevel.AmberStrict);

        open.Overdue.Should().Be(11, "everything past due counts, shown or not");
        open.Rows.Should().HaveCount(ActionService.OutstandingSize);
        open.Rows.Select(o => o.Row.Title).Take(3).Should().Equal("P1 late", "P3 on IAM", "old P3, staffed");
        open.Rows[1].NoOneToOwn.Should().BeTrue();
        open.Rows[2].DaysLate.Should().Be(20);
        open.Rows.Should().NotContain(o => o.Row.Title == "not yet due");
        (await svc.TeamHasNoMembersAsync(empty)).Should().BeTrue();
        (await svc.TeamHasNoMembersAsync(staffed)).Should().BeFalse();
    }

    [Fact]
    public async Task AStatusMove_IsDatedByTheAppsClock_AndClosingAtTheSameMoment()
    {
        var team = await Team();
        var at = new DateTimeOffset(2026, 3, 2, 15, 0, 0, TimeSpan.Zero);
        var time = new TestClock(at);
        var svc = _db.Actions(new OrgClock(Options.Create(new OrgOptions()), time));
        await _db.Teams().AddMemberAsync(team, _db.User.UserId, _db.User.DisplayName);
        var number = await svc.CreateAsync(new ActionForm { Title = "Dated by the clock", Kind = ActionKind.PatchRemediate, TeamId = team });
        var id = (await svc.GetAsync(number))!.Action.Id;

        await svc.TakeAsync(id);
        (await svc.GetAsync(number))!.Action.StatusChangedAtUtc.Should().Be(at, "taking it on started it, at the app's time");

        time.Now = at.AddHours(3);
        await svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.Remediated, null);
        var closed = (await svc.GetAsync(number))!.Action;
        (closed.StatusChangedAtUtc, closed.ClosedAtUtc).Should().Be((at.AddHours(3), at.AddHours(3)), "closed, and in its Closed lane, at one time");
    }

    [Fact]
    public async Task Outstanding_AnActionSomeoneHolds_IsTheirs_EvenOnATeamWithNoMembers()
    {
        var empty = await Team("Fraud Operations");
        var svc = _db.Actions();
        var today = svc.Today;
        var held = await svc.CreateAsync(new ActionForm { Title = "Held on an empty team", TeamId = empty, DueDate = today.AddDays(-2) });
        await svc.CreateAsync(new ActionForm { Title = "Nobody's on an empty team", TeamId = empty, DueDate = today.AddDays(-2) });
        // Held by Sam, who isn't on the team (it has no members): given before holders had to be members.
        await using (var ctx = _db.PlainContext())
            await ctx.Actions.Where(a => a.Number == held)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.AssigneeId, "dev:sam").SetProperty(a => a.AssigneeName, "Sam"));

        var rows = (await svc.OutstandingAsync(today, TlpLevel.AmberStrict)).Rows;
        rows.Single(o => o.Row.Title == "Held on an empty team").NoOneToOwn.Should().BeFalse("Sam holds it, as the action page says");
        rows.Single(o => o.Row.Title == "Nobody's on an empty team").NoOneToOwn.Should().BeTrue();
    }

    [Fact]
    public async Task Outstanding_LeavesOutAnActionRaisedFromAnArticleAboveTheCeiling_AndDoesntCountIt()
    {
        var team = await Team();
        var svc = _db.Actions();
        var today = svc.Today;
        var red = await _db.Articles().CreateAsync("Partner RED report", "Partner", null, TlpLevel.Red);
        var amber = await _db.Articles().CreateAsync("ISAC note", "ISAC", null, TlpLevel.Amber);
        await svc.CreateAsync(new ActionForm { Title = "Block 203.0.113.7", TeamId = team, ArticleId = red, DueDate = today.AddDays(-3) });
        await svc.CreateAsync(new ActionForm { Title = "Reset partner keys", TeamId = team, ArticleId = amber, DueDate = today.AddDays(-2) });
        await svc.CreateAsync(new ActionForm { Title = "Rotate the VPN cert", TeamId = team, DueDate = today.AddDays(-1) });

        var atTeam = await svc.OutstandingAsync(today, TlpLevel.AmberStrict);
        atTeam.Rows.Select(o => o.Row.Title).Should().BeEquivalentTo(new[] { "Reset partner keys", "Rotate the VPN cert" });
        atTeam.Overdue.Should().Be(2, "the withheld one isn't counted either: the count would tell the room it exists");
        atTeam.Marking.Should().Be(TlpLevel.Amber, "an action is marked at its article's TLP");

        var atRed = await svc.OutstandingAsync(today, TlpLevel.Red);
        atRed.Rows.Should().HaveCount(3).And.Contain(o => o.Row.Title == "Block 203.0.113.7" && o.Tlp == TlpLevel.Red);
        atRed.Marking.Should().Be(TlpLevel.Red);

        var atClear = await svc.OutstandingAsync(today, TlpLevel.Clear);
        atClear.Rows.Should().ContainSingle().Which.Row.Title.Should().Be("Rotate the VPN cert");
        atClear.Marking.Should().BeNull("an action raised from no article carries no marking of its own");
    }

    private async Task<Guid> ArticleWithIndicators()
    {
        var svc = _db.Articles();
        var id = await svc.CreateAsync("Edge VPN zero-day", "Vendor", null, TlpLevel.Clear);
        var form = ArticleForm.From((await svc.GetAsync(id))!);
        form.Bluf = "Exploited.";
        form.Indicators = [new() { Type = IndicatorType.IpAddress, Value = "203.0.113.45" }, new() { Type = IndicatorType.Domain, Value = "bad.example.net" }];
        await svc.SaveAsync(form);
        return id;
    }

    [Fact]
    public async Task Create_TakesTheSlaDueDate_AndNumbersInOrder()
    {
        var team = await Team();
        var svc = _db.Actions();

        var first = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.Block, Priority = Priority.P1, TeamId = team });
        var second = await svc.CreateAsync(new ActionForm { Title = "Patch", Kind = ActionKind.PatchRemediate, Priority = Priority.P3, TeamId = team, DueDate = new DateOnly(2030, 1, 1) });

        second.Should().Be(first + 1);
        var a = (await svc.GetAsync(first))!.Action;
        a.DueDate.Should().Be(ActionSla.DueDate(_db.Clock.Today, 1), "P1 gets one business day by default");
        a.Events.Single().Text.Should().StartWith("Created for Cyber Defense");
        (await svc.GetAsync(second))!.Action.DueDate.Should().Be(new DateOnly(2030, 1, 1), "a date given wins over the SLA");
    }

    [Fact]
    public async Task Sla_AnAdministeredKindTargetWins()
    {
        await _db.Sla().SaveAsync(new Dictionary<Priority, int?>(), new Dictionary<ActionKind, int?> { [ActionKind.IocSweep] = 2 });
        (await _db.Actions().SuggestedDueAsync(Priority.P4, ActionKind.IocSweep)).Should().Be(ActionSla.DueDate(_db.Clock.Today, 2));
        (await _db.Actions().SuggestedDueAsync(Priority.P4, ActionKind.Block)).Should().Be(ActionSla.DueDate(_db.Clock.Today, 20));
    }

    // The Teams page's form: every priority and kind, as the targets in force fill it.
    private static (Dictionary<Priority, int?> ByPriority, Dictionary<ActionKind, int?> ByKind) SlaForm(SlaTargets t) =>
        (Enum.GetValues<Priority>().ToDictionary(p => p, p => t.ByPriority.TryGetValue(p, out var v) ? v : (int?)null),
         Enum.GetValues<ActionKind>().ToDictionary(k => k, k => t.ByKind.TryGetValue(k, out var v) ? v : (int?)null));

    [Fact]
    public async Task Sla_SavingOneTarget_KeepsAnotherAdministratorsNewerTarget_AndLeavesTheRestOnTheServerDefaults()
    {
        var loaded = await _db.Sla().GetAsync();
        var (byPriority, byKind) = SlaForm(loaded);
        await _db.Sla().SaveAsync(new Dictionary<Priority, int?> { [Priority.P1] = 2 }, new Dictionary<ActionKind, int?>());

        byKind[ActionKind.IocSweep] = 3;
        await _db.Sla().SaveAsync(byPriority, byKind, loaded);

        var now = await _db.Sla().GetAsync();
        now.ByPriority[Priority.P1].Should().Be(2, "the other administrator's change wasn't made on this page");
        now.ByKind[ActionKind.IocSweep].Should().Be(3);
        await using var db = await _db.CreateAsync();
        (await db.Settings.Where(s => s.Key.StartsWith("Actions:Sla:")).Select(s => s.Key).ToListAsync())
            .Should().BeEquivalentTo(["Actions:Sla:Priority:P1", "Actions:Sla:Kind:IocSweep"], "a target left alone still follows the server's");
    }

    [Fact]
    public async Task Sla_ChangingATargetSomeoneElseChangedSinceThePageLoaded_IsRefused()
    {
        var loaded = await _db.Sla().GetAsync();
        var (byPriority, byKind) = SlaForm(loaded);
        await _db.Sla().SaveAsync(new Dictionary<Priority, int?> { [Priority.P1] = 2 }, new Dictionary<ActionKind, int?>());

        byPriority[Priority.P1] = 5;
        var save = () => _db.Sla().SaveAsync(byPriority, byKind, loaded);
        await save.Should().ThrowAsync<StaleEditException>();
        (await _db.Sla().GetAsync()).ByPriority[Priority.P1].Should().Be(2);
    }

    [Fact]
    public async Task Status_DoneNeedsAnOutcome_AHuntNeedsWhatItFound_ReopenClears()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team });
        var id = (await svc.GetAsync(n))!.Action.Id;

        var noOutcome = () => svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.None, null);
        await noOutcome.Should().ThrowAsync<ArgumentException>();
        var wrongOutcome = () => svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.Remediated, null);
        await wrongOutcome.Should().ThrowAsync<ArgumentException>().WithMessage("*no hits*");

        await svc.RanCleanAsync(id);   // a query run clean, on record: what "no hits" needs
        await svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.NoHits, "30 days of proxy logs");
        var done = (await svc.GetAsync(n))!.Action;
        done.ClosedDate.Should().Be(_db.Clock.Today);
        done.OutcomeNote.Should().Be("30 days of proxy logs");
        done.Events.Select(e => e.Text).Should().Contain("Status: Open → Done (No hits): 30 days of proxy logs", "the note is in the history too");
        ActionSla.StateOf(done, _db.Clock.Today).Should().Be(SlaState.Met);

        await svc.SetStatusAsync(id, ActionStatus.InProgress, ActionOutcome.None, null);
        var reopened = (await svc.GetAsync(n))!.Action;
        reopened.ClosedDate.Should().BeNull();
        reopened.Outcome.Should().Be(ActionOutcome.None);
        reopened.Events.Select(e => e.Text).Should().Contain(t => t.StartsWith("Status: Done → In progress"));
    }

    [Fact]
    public async Task ALongOutcomeNote_IsClippedInTheHistory_AndKeptWholeOnTheAction()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Patch", Kind = ActionKind.PatchRemediate, TeamId = team });
        var id = (await svc.GetAsync(n))!.Action.Id;
        var note = string.Concat(Enumerable.Repeat("Patched the gateways; ", 100))[..2000];

        // TestDb refuses a string longer than its column, as SQL Server does: this save failed there before.
        await svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.Remediated, note);
        await svc.MoveAsync(id, ActionStatus.Done, ActionStatus.InProgress);
        await svc.MoveAsync(id, ActionStatus.InProgress, ActionStatus.Done, ActionOutcome.Remediated, note);

        var done = (await svc.GetAsync(n))!.Action;
        done.OutcomeNote.Should().Be(note, "the note itself is kept whole");
        var lines = done.Events.Where(e => e.Text.StartsWith("Status:", StringComparison.Ordinal) && e.Text.Contains("→ Done")).ToList();
        lines.Should().HaveCount(2).And.OnlyContain(e => e.Text.Length == ActionService.EventTextMax && e.Text.EndsWith('…'));
    }

    [Fact]
    public async Task TheTestDatabase_RefusesAStringLongerThanItsColumn_AsSqlServerDoes()
    {
        await using var db = _db.Context();
        db.ActionEvents.Add(new ActionEvent { ActionId = Guid.NewGuid(), ByName = "x", Text = new string('x', ActionService.EventTextMax + 1) });
        await FluentActions.Invoking(() => db.SaveChangesAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Text*1001*1000*");
    }

    [Fact]
    public async Task TheTestDatabase_IsTheMigratedOne_AndRefusesARowWhoseParentIsMissing()
    {
        // Each test's database is a copy of one migrated once per run (TestDb): it must be as if migrated here, foreign
        // keys enforced (a per-connection setting in SQLite, not one the copy carries) as SQL Server enforces them.
        await using var db = _db.Context();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(db.Database.GetMigrations());
        db.ActionEvents.Add(new ActionEvent { ActionId = Guid.NewGuid(), ByName = "x", Text = "x" });
        (await FluentActions.Invoking(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>()).WithInnerException<Microsoft.Data.Sqlite.SqliteException>().WithMessage("*FOREIGN KEY*");
    }

    [Fact]
    public async Task Permissions_TeamMembersWorkTheirTeamsActions_OthersCant()
    {
        var team = await Team();
        var other = await Team("Vulnerability Management");
        var svc = _db.Actions();
        var mine = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Ours", TeamId = team })))!.Action.Id;
        var theirs = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Theirs", TeamId = other })))!.Action.Id;
        await _db.Teams().AddMemberAsync(team, "S-1-5-21-OWNER", "Owner");

        _db.User.Roles = new HashSet<AppRole> { AppRole.ActionOwner };
        _db.User.UserId = "S-1-5-21-OWNER";
        await svc.TakeAsync(mine);
        await svc.AddCommentAsync(mine, "Looking now.");
        (await svc.ListAsync(new ActionFilter(ActionView.Mine))).Select(r => r.Title).Should().Equal("Ours");
        (await svc.ListAsync(new ActionFilter(ActionView.MyTeams))).Select(r => r.Title).Should().Equal("Ours");

        var foreign = () => svc.SetStatusAsync(theirs, ActionStatus.InProgress, ActionOutcome.None, null);
        await foreign.Should().ThrowAsync<ForbiddenException>();
        var create = () => svc.CreateAsync(new ActionForm { Title = "x", TeamId = team });
        await create.Should().ThrowAsync<ForbiddenException>("only analysts create actions");

        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        var read = () => svc.ListAsync(new ActionFilter());
        await read.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Board_Move_ChangesTheStatus_RefusesAStaleColumn_AndClosingFollowsTheOutcomeRules()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team });
        var id = (await svc.GetAsync(n))!.Action.Id;

        await svc.MoveAsync(id, ActionStatus.Open, ActionStatus.InProgress);
        var moved = (await svc.GetAsync(n))!.Action;
        moved.Status.Should().Be(ActionStatus.InProgress);
        moved.Events.Select(e => e.Text).Should().Contain("Status: Open → In progress.");

        var stale = () => svc.MoveAsync(id, ActionStatus.Open, ActionStatus.Blocked);
        await stale.Should().ThrowAsync<StaleEditException>("the board showed it in Open, but it's moved since");
        (await svc.GetAsync(n))!.Action.Status.Should().Be(ActionStatus.InProgress);

        var noOutcome = () => svc.MoveAsync(id, ActionStatus.InProgress, ActionStatus.Done);
        await noOutcome.Should().ThrowAsync<ArgumentException>();
        var wrongOutcome = () => svc.MoveAsync(id, ActionStatus.InProgress, ActionStatus.Done, ActionOutcome.Remediated);
        await wrongOutcome.Should().ThrowAsync<ArgumentException>().WithMessage("*no hits*");
        ActionService.OutcomesFor(ActionKind.IocSweep, ActionStatus.Done).Should().Equal(ActionOutcome.NoHits, ActionOutcome.HitsEscalated, ActionOutcome.Other);

        await svc.RanCleanAsync(id);
        await svc.MoveAsync(id, ActionStatus.InProgress, ActionStatus.Done, ActionOutcome.NoHits, "Clean");
        var done = (await svc.GetAsync(n))!.Action;
        done.Outcome.Should().Be(ActionOutcome.NoHits);
        done.ClosedDate.Should().Be(_db.Clock.Today);

        var counts = await svc.ViewCountsAsync(new ActionFilter(ActionView.Overdue), closedDays: ActionService.BoardClosedDays);
        counts.ClosedAs(ActionStatus.Done).Should().Be(1, "a recently closed action is counted under the board, and Overdue shows all there");
        (await svc.BoardAsync(new ActionFilter(ActionView.Overdue))).Cards.Should().BeEmpty("it isn't drawn");
        var open = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Another", Kind = ActionKind.Block, TeamId = team })))!.Action.Number;
        var board = await svc.BoardAsync(new ActionFilter(ActionView.Overdue));
        board.Cards.Single().Number.Should().Be(open);
        board.CanMove(board.Cards[0]).Should().BeTrue("an analyst works every action");

        await svc.MoveAsync(id, ActionStatus.Done, ActionStatus.Cancelled);
        (await svc.GetAsync(n))!.Action.Outcome.Should().Be(ActionOutcome.None, "cancelling needs no outcome");
    }

    [Fact]
    public async Task Board_Move_IsOnlyForAnalystsAndTheOwningTeam()
    {
        var team = await Team();
        var other = await Team("Vulnerability Management");
        var svc = _db.Actions();
        var mine = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Ours", TeamId = team })))!.Action.Id;
        var theirs = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Theirs", TeamId = other })))!.Action.Id;
        await _db.Teams().AddMemberAsync(team, "S-1-5-21-OWNER", "Owner");

        _db.User.Roles = new HashSet<AppRole> { AppRole.ActionOwner };
        _db.User.UserId = "S-1-5-21-OWNER";
        var board = await svc.BoardAsync(new ActionFilter());
        board.Cards.Where(board.CanMove).Select(c => c.Title).Should().Equal("Ours");

        await svc.MoveAsync(mine, ActionStatus.Open, ActionStatus.Blocked);
        (await svc.GetAsync((await svc.RowAsync(mine))!.Number))!.Action.Status.Should().Be(ActionStatus.Blocked);
        var foreign = () => svc.MoveAsync(theirs, ActionStatus.Open, ActionStatus.InProgress);
        await foreign.Should().ThrowAsync<ForbiddenException>();
        (await svc.RowAsync(theirs))!.Status.Should().Be(ActionStatus.Open);

        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        var reader = () => svc.MoveAsync(mine, ActionStatus.Blocked, ActionStatus.Open);
        await reader.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Save_FromAStaleCopy_IsRefused_AndChangesAreInTheHistory()
    {
        var team = await Team();
        var other = await Team("Vulnerability Management");
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", TeamId = team });
        var form = ActionForm.From((await svc.GetAsync(n))!.Action);
        var stale = ActionForm.From((await svc.GetAsync(n))!.Action);

        form.TeamId = other;
        form.Priority = Priority.P1;
        await svc.SaveAsync(form);
        // Another team in the editor is a hand-off (EP-86): its own line, beside the other changes'.
        var history = (await svc.GetAsync(n))!.Action.Events.Select(e => e.Text).ToList();
        history.Should().Contain(t => t.Contains("priority: P3 → P1"))
            .And.Contain($"Handed from Cyber Defense to Vulnerability Management: {ActionService.EditorHandoffReason}");

        stale.Title = "Something else";
        var act = () => svc.SaveAsync(stale);
        await act.Should().ThrowAsync<StaleEditException>();
    }

    [Fact]
    public async Task Create_ForAPastDaysBrief_RecordsThatDay_ButTheSlaStartsToday()
    {
        var team = await Team();
        var svc = _db.Actions();
        var today = _db.Clock.Today;
        var pastDay = WorkingDays.Weekdays.Previous(WorkingDays.Weekdays.Previous(today));
        var plain = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Now", Kind = ActionKind.Block, Priority = Priority.P2, TeamId = team })))!.Action;

        var n = (await svc.QuickAddAsync(await ArticleWithIndicators(), "Block the C2", ActionKind.Block, team, null, raisedOn: pastDay)).Number;

        var a = (await svc.GetAsync(n))!.Action;
        a.RaisedOn.Should().Be(pastDay);
        a.DueDate.Should().Be(plain.DueDate, "the SLA runs from when it was recorded, so it isn't overdue at once");
        a.Events.Should().Contain(e => e.Text.Contains("raised for"));
        var future = () => svc.CreateAsync(new ActionForm { Title = "Later", TeamId = team, RaisedOn = today.AddDays(3) });
        await future.Should().ThrowAsync<ArgumentException>();
        (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Today", TeamId = team, RaisedOn = today })))!.Action.RaisedOn
            .Should().BeNull("today is the default");
    }

    [Fact]
    public async Task Parts_SplitOneLevelDeep()
    {
        var team = await Team();
        var svc = _db.Actions();
        var parent = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Remediate", Kind = ActionKind.PatchRemediate, TeamId = team })))!.Action;
        var childN = await svc.CreateAsync(new ActionForm { Title = "Patch servers", TeamId = team, ParentId = parent.Id });
        var child = (await svc.GetAsync(childN))!;
        child.Parent!.Number.Should().Be(parent.Number);
        (await svc.GetAsync(parent.Number))!.Children.Select(c => c.Number).Should().Equal(childN);

        var grandchild = () => svc.CreateAsync(new ActionForm { Title = "Too deep", TeamId = team, ParentId = child.Action.Id });
        await grandchild.Should().ThrowAsync<ArgumentException>().WithMessage("*one level*");

        // Nor can an action with parts become a part.
        var other = await svc.CreateAsync(new ActionForm { Title = "Another", TeamId = team });
        var form = ActionForm.From((await svc.GetAsync(parent.Number))!.Action);
        form.ParentId = (await svc.GetAsync(other))!.Action.Id;
        var nest = () => svc.SaveAsync(form);
        await nest.Should().ThrowAsync<ArgumentException>().WithMessage("*already has parts*");
    }

    [Fact]
    public async Task Hunt_FromTheStory_UsesEveryArticlesIndicators_AndLooksBackFurtherForAnOldStory()
    {
        var team = await Team();
        var articles = _db.Articles();
        // The action hangs off the first report, which has no indicators; a later one in the story has them.
        var first = await articles.CreateAsync("PHP2Shell disclosed", "Vendor", null, TlpLevel.Clear);
        var later = await ArticleWithIndicators();
        var story = await _db.Stories().CreateAsync("PHP2Shell", null);
        await _db.Stories().LinkAsync(first, story);
        await _db.Stories().LinkAsync(later, story);
        await using (var ctx = _db.Context())
        {
            (await ctx.Articles.SingleAsync(x => x.Id == first)).PublishedAtUtc = DateTimeOffset.UtcNow.AddDays(-60);
            await ctx.SaveChangesAsync();
        }
        var svc = _db.Actions();
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Hunt", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = first })))!.Action;

        (await svc.HuntSourcesAsync(action.Id) with { Own = [], Story = [], Days = HuntQueryBuilder.DefaultDays, StoryDays = HuntQueryBuilder.DefaultDays }).Should().Be(new HuntSources(0, 2, 2));
        var own = () => svc.GenerateHuntAsync(action.Id, "kql");
        await own.Should().ThrowAsync<InvalidOperationException>().WithMessage("*build it from the story*");

        var hunt = await svc.GenerateHuntAsync(action.Id, "kql", fromStory: true);

        hunt.Text.Should().Contain("\"203.0.113.45\"").And.Contain("ago(67d)", "a week before the story's first report, 60 days ago");
        (await svc.GetAsync(action.Number))!.Action.Events.Should().Contain(e => e.Text.Contains("from the story's 2 articles"));
    }

    [Fact]
    public async Task Comments_AnOwnerOnAnotherTeam_CanComment_AndEditOrDeleteTheirOwn_ButNotAttachOrWork()
    {
        var other = await Team("Vulnerability Management");
        var svc = _db.Actions();
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Patch the gateways", TeamId = other })))!.Action;

        _db.User.Roles = new HashSet<AppRole> { AppRole.ActionOwner };
        _db.User.UserId = "S-1-5-21-OWNER";
        _db.User.DisplayName = "Owner Elsewhere";

        var detail = (await svc.GetAsync(action.Number))!;
        detail.CanWork.Should().BeFalse();
        detail.CanComment.Should().BeTrue("anyone who reads the team edition may comment (ADR 0008, amended)");

        await svc.AddCommentAsync(action.Id, "We saw this on two SOC hosts too.");
        var comment = (await svc.GetAsync(action.Number))!.Action.Comments.Single();
        comment.AuthorName.Should().Be("Owner Elsewhere");

        await svc.EditCommentAsync(comment.Id, "We saw this on three SOC hosts too.");
        (await svc.GetAsync(action.Number))!.Action.Comments.Single().Text.Should().Be("We saw this on three SOC hosts too.");

        var attach = () => svc.AddCommentAsync(action.Id, "Evidence", [new ScreenshotUpload("hosts.png", TestDb.Png)]);
        await attach.Should().ThrowAsync<ForbiddenException>("files on a comment stay with whoever works the action");
        var status = () => svc.SetStatusAsync(action.Id, ActionStatus.InProgress, ActionOutcome.None, null);
        await status.Should().ThrowAsync<ForbiddenException>("status stays with the owning team");

        await svc.DeleteCommentAsync(comment.Id);
        (await svc.GetAsync(action.Number))!.Action.Comments.Should().BeEmpty();
    }

    [Fact]
    public async Task Comments_SomeoneElsesComment_StaysTheirs_ForAnOwnerOnAnotherTeam()
    {
        var other = await Team("Vulnerability Management");
        var svc = _db.Actions();
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Patch", TeamId = other })))!.Action;
        await svc.AddCommentAsync(action.Id, "Analyst's note.");
        var comment = (await svc.GetAsync(action.Number))!.Action.Comments.Single();

        _db.User.Roles = new HashSet<AppRole> { AppRole.ActionOwner };
        _db.User.UserId = "S-1-5-21-OWNER";
        var edit = () => svc.EditCommentAsync(comment.Id, "Changed.");
        await edit.Should().ThrowAsync<ForbiddenException>();
        var delete = () => svc.DeleteCommentAsync(comment.Id);
        await delete.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Comments_TheOwningTeamStillAttaches_AndAReaderCantComment()
    {
        var team = await Team();
        var svc = _db.Actions();
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Sweep", TeamId = team })))!.Action;
        await _db.Teams().AddMemberAsync(team, "S-1-5-21-OWNER", "Owner");

        _db.User.Roles = new HashSet<AppRole> { AppRole.ActionOwner };
        _db.User.UserId = "S-1-5-21-OWNER";
        await svc.AddCommentAsync(action.Id, "Proxy hits", [new ScreenshotUpload("hits.png", TestDb.Png)]);
        (await svc.GetAsync(action.Number))!.Action.Comments.Single().Files.Should().ContainSingle();

        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        _db.User.UserId = "S-1-5-21-READER";
        var comment = () => svc.AddCommentAsync(action.Id, "Me too.");
        await comment.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Comments_CanBeEditedAndDeleted_ByTheirAuthorOnly_AndTheHistorySaysSo()
    {
        var team = await Team();
        var svc = _db.Actions();
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Patch", TeamId = team })))!.Action;
        await svc.AddCommentAsync(action.Id, "Pached the gateways.");
        var comment = (await svc.GetAsync(action.Number))!.Action.Comments.Single();

        await svc.EditCommentAsync(comment.Id, "Patched the gateways.");

        var after = (await svc.GetAsync(action.Number))!.Action;
        after.Comments.Single().Text.Should().Be("Patched the gateways.");
        after.Comments.Single().EditedAtUtc.Should().NotBeNull();
        after.Events.Should().Contain(e => e.Text.Contains("edited a comment"));

        _db.User.UserId = "S-someone-else";
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        var notTheirs = () => svc.DeleteCommentAsync(comment.Id);
        await notTheirs.Should().ThrowAsync<ForbiddenException>();

        _db.User.UserId = "S-1-5-21-TEST-1";
        await svc.DeleteCommentAsync(comment.Id);
        var gone = (await svc.GetAsync(action.Number))!.Action;
        gone.Comments.Should().BeEmpty();
        gone.Events.Should().Contain(e => e.Text.Contains("deleted a comment"));
    }

    [Fact]
    public async Task EditingAComment_DatesItInTheHistory_ByTheOrganizationsDay()
    {
        var team = await Team();
        var svc = _db.Actions(new OrgClock(Options.Create(new OrgOptions { TimeZone = "America/New_York" })));
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Patch", TeamId = team })))!.Action;
        await svc.AddCommentAsync(action.Id, "Pached the gateways.");
        var comment = (await svc.GetAsync(action.Number))!.Action.Comments.Single();
        // Written at 9pm in New York on March 2, which is already March 3 in UTC.
        await using (var ctx = _db.PlainContext())
            await ctx.ActionComments.Where(c => c.Id == comment.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.AtUtc, new DateTimeOffset(2026, 3, 3, 2, 0, 0, TimeSpan.Zero)));

        await svc.EditCommentAsync(comment.Id, "Patched the gateways.");

        var after = (await svc.GetAsync(action.Number))!.Action;
        after.Events.Should().Contain(e => e.Text.Contains("edited a comment from Mar 2."),
            "the comment was written on March 2 in the organization's time zone");
    }

    [Fact]
    public async Task LikelyDuplicates_AreOpenActionsOfTheSameKindAndTeam_AnywhereInTheStory()
    {
        var team = await Team();
        var other = await _db.Teams().AddAsync("Vulnerability Management", null, null);
        var first = await ArticleWithIndicators();
        var second = await _db.Articles().CreateAsync("Follow-up", null, null, TlpLevel.Clear);
        var story = await _db.Stories().CreateAsync("Edge VPN", null);
        await _db.Stories().LinkAsync(first, story);
        await _db.Stories().LinkAsync(second, story);
        var svc = _db.Actions();
        var sweep = await svc.CreateAsync(new ActionForm { Title = "IOC sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = first });
        await svc.CreateAsync(new ActionForm { Title = "Patch", Kind = ActionKind.PatchRemediate, TeamId = team, ArticleId = first });
        await svc.CreateAsync(new ActionForm { Title = "Their sweep", Kind = ActionKind.IocSweep, TeamId = other, ArticleId = first });

        var dupes = await svc.LikelyDuplicatesAsync(second, ActionKind.IocSweep, team);

        dupes.Select(d => d.Number).Should().Equal(sweep);
    }

    [Fact]
    public async Task Hunt_CanBeWrittenByHand_AndIsMarkedSo()
    {
        var team = await Team();
        var svc = _db.Actions();
        var action = (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = "Behavioural hunt", TeamId = team })))!.Action;

        var hunt = await svc.AddHandWrittenHuntAsync(action.Id, "kql", "DeviceProcessEvents | where InitiatingProcessFileName == \"php-fpm\" and FileName == \"sh\"");

        hunt.GeneratedText.Should().BeEmpty("that's how a hand-written query is told apart");
        hunt.Text.Should().StartWith("DeviceProcessEvents");
        var empty = () => svc.AddHandWrittenHuntAsync(action.Id, "kql", "  ");
        await empty.Should().ThrowAsync<ArgumentException>();
        var unknown = () => svc.AddHandWrittenHuntAsync(action.Id, "sql", "select 1");
        await unknown.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Hunt_IsGeneratedFromTheArticlesIndicators_EditedAndItsResultRecordedWithEvidence()
    {
        var team = await Team();
        var article = await ArticleWithIndicators();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = article });
        var action = (await svc.GetAsync(n))!.Action;

        var hunt = await svc.GenerateHuntAsync(action.Id, "kql");
        hunt.Text.Should().Contain("\"203.0.113.45\"").And.Contain("\"bad.example.net\"").And.Contain("DeviceNetworkEvents");

        await svc.SaveHuntTextAsync(hunt.Id, hunt.Text + "| take 100", hunt.Text);
        var evidence = await _db.Screenshots().StoreEvidenceAsync(new ScreenshotUpload("result.png", TestDb.Png));
        await svc.RecordHuntResultAsync(hunt.Id, HuntResult.Hits, 3, "Two hosts", evidence);
        (await _db.Screenshots().OpenAttachmentAsync(evidence))!.Value.FileName.Should().Be("result.png", "the screenshot dialog downloads it");

        var saved = (await svc.GetAsync(n))!.Action.Hunts.Single();
        saved.Text.Should().EndWith("| take 100");
        saved.GeneratedText.Should().NotEndWith("| take 100", "what was generated is kept beside what was run");
        saved.Result.Should().Be(HuntResult.Hits);
        saved.ResultCount.Should().Be(3);
        saved.RunByName.Should().Be(_db.User.DisplayName);
        (await _db.Screenshots().OpenAsync(evidence)).Should().NotBeNull("the team sees a hunt's evidence");

        var remove = () => svc.RemoveHuntAsync(hunt.Id);
        await remove.Should().ThrowAsync<InvalidOperationException>("a hunt with a result is kept");
        saved.EditedAfterResultAtUtc.Should().BeNull("edited before its result");
    }

    [Fact]
    public async Task AHuntQuery_EditedAfterItsResult_IsMarked_AndTheHistorySaysSo()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Hunt", Kind = ActionKind.ThreatHunt, TeamId = team });
        var hunt = await svc.AddHandWrittenHuntAsync((await svc.GetAsync(n))!.Action.Id, "kql", "DeviceProcessEvents");
        await svc.RecordHuntResultAsync(hunt.Id, HuntResult.NoHits, null, null, null);

        await svc.SaveHuntTextAsync(hunt.Id, "DeviceProcessEvents", "DeviceProcessEvents");
        (await svc.GetAsync(n))!.Action.Hunts.Single().EditedAfterResultAtUtc.Should().BeNull("the text didn't change");

        await svc.SaveHuntTextAsync(hunt.Id, "DeviceProcessEvents | take 10", "DeviceProcessEvents");
        var a = (await svc.GetAsync(n))!.Action;
        a.Hunts.Single().Should().Match<HuntQuery>(h => h.Text == "DeviceProcessEvents | take 10" && h.EditedAfterResultAtUtc != null && h.Result == HuntResult.NoHits);
        a.Events.Select(e => e.Text).Should().Contain("Edited the Microsoft Sentinel / Defender (KQL) hunt query after its result was recorded.");
    }

    [Fact]
    public async Task AHuntQuery_SavedFromTextAColleagueHasSinceChanged_IsRefusedAsStale_AndKeepsTheirEdit()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Hunt", Kind = ActionKind.ThreatHunt, TeamId = team });
        var hunt = await svc.AddHandWrittenHuntAsync((await svc.GetAsync(n))!.Action.Id, "kql", "DeviceProcessEvents");
        var opened = hunt.Text;   // A clicks Edit

        await svc.SaveHuntTextAsync(hunt.Id, "DeviceProcessEvents\n| where FileName == \"evil.exe\"", opened);   // B saves first

        var stale = () => svc.SaveHuntTextAsync(hunt.Id, "DeviceProcessEvents | take 10", opened);
        await stale.Should().ThrowAsync<StaleEditException>();
        (await svc.GetAsync(n))!.Action.Hunts.Single().Text.Should().Be("DeviceProcessEvents\n| where FileName == \"evil.exe\"", "B's lines aren't written over");

        await svc.SaveHuntTextAsync(hunt.Id, "DeviceProcessEvents\n| where FileName == \"evil.exe\"", opened);   // the same text as now: nothing to refuse
    }

    [Fact]
    public async Task Hunt_RefusesAnArticlesScreenshotAsEvidence()
    {
        var team = await Team();
        var article = await ArticleWithIndicators();
        var shot = (await _db.Screenshots().AddAsync(article, [new ScreenshotUpload("a.png", TestDb.Png)])).Single();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = article });
        var hunt = await svc.GenerateHuntAsync((await svc.GetAsync(n))!.Action.Id, "xql");

        var act = () => svc.RecordHuntResultAsync(hunt.Id, HuntResult.NoHits, null, null, shot.FileId);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Workload_CountsOpenOverdueAndClosures()
    {
        var team = await Team();
        await _db.Teams().AddMemberAsync(team, "u1", "Robin");
        var svc = _db.Actions();
        var today = _db.Clock.Today;
        await svc.CreateAsync(new ActionForm { Title = "late", TeamId = team, DueDate = today.AddDays(-10) });
        await svc.CreateAsync(new ActionForm { Title = "fine", TeamId = team, DueDate = today.AddDays(30), AssigneeId = "u1", AssigneeName = "Robin" });
        var done = await svc.CreateAsync(new ActionForm { Title = "done", Kind = ActionKind.PatchRemediate, TeamId = team, DueDate = today.AddDays(30) });
        await svc.SetStatusAsync((await svc.GetAsync(done))!.Action.Id, ActionStatus.Done, ActionOutcome.Remediated, null);

        var load = (await svc.WorkloadAsync()).Single();
        load.Open.Should().Be(2);
        load.Overdue.Should().Be(1);
        load.ClosedLastWeek.Should().Be(1);
        load.MetLastWeek.Should().Be(1);
        load.ByAssignee.Select(x => x.Assignee).Should().Equal("Robin", "Unassigned");
        var robin = load.ByAssignee[0].AssigneeId!;
        (await svc.ListAsync(new ActionFilter(ActionView.Open, AssigneeId: robin))).Should().OnlyContain(r => r.AssigneeId == robin);
        (await svc.ListAsync(new ActionFilter(ActionView.Open, AssigneeId: ActionFilter.Unassigned))).Should().OnlyContain(r => r.AssigneeId == null).And.NotBeEmpty();
    }

    // Workload's Due soon, Blocked and P1 link to the list filtered due=soon, status=blocked and priority=p1: each lists
    // the actions its count counted.
    [Fact]
    public async Task WorkloadsDueSoonBlockedAndP1_AreTheActionsTheListFiltersShow()
    {
        var team = await Team();
        var svc = _db.Actions();
        var today = _db.Clock.Today;
        var next = _db.Clock.Days.Next(today);
        async Task<Guid> Make(string title, DateOnly? due, Priority priority = Priority.P3) =>
            (await svc.GetAsync(await svc.CreateAsync(new ActionForm { Title = title, Kind = ActionKind.PatchRemediate, TeamId = team, DueDate = due, Priority = priority })))!.Action.Id;
        await Make("due today", today);
        await Make("due next working day", next, Priority.P1);
        await Make("due after that", _db.Clock.Days.Next(next));
        await Make("late", today.AddDays(-3), Priority.P1);
        await svc.SetStatusAsync(await Make("blocked", null), ActionStatus.Blocked, ActionOutcome.None, null);
        await svc.SetStatusAsync(await Make("done today", today, Priority.P1), ActionStatus.Done, ActionOutcome.Remediated, null);

        var load = (await svc.WorkloadAsync()).Single(t => t.Team.Id == team);
        async Task<string[]> Listed(ActionFilter f) => [.. (await svc.ListAsync(f with { View = ActionView.Open, TeamId = team })).Select(r => r.Title).Order()];

        var soon = await Listed(new ActionFilter { Due = ActionDue.Soon });
        soon.Should().Equal("due next working day", "due today").And.HaveCount(load.DueSoon);
        var blocked = await Listed(new ActionFilter { Status = ActionStatus.Blocked });
        blocked.Should().Equal("blocked").And.HaveCount(load.Blocked);
        var p1 = await Listed(new ActionFilter { Priorities = [Priority.P1] });
        p1.Should().Equal("due next working day", "late").And.HaveCount(load.P1);
    }

    [Fact]
    public async Task Filters_HeldBy_InternalOrExternal_AndRaisedByMe_NarrowTheList_AndTheHoldersAreCounted()
    {
        var team = await Team();
        await _db.Teams().AddMemberAsync(team, "u1", "Robin");
        await _db.Teams().AddMemberAsync(team, "u2", "Alex");
        var outside = await _db.Teams().AddExternalAsync("Hosting Provider", "noc@provider.example", confirmOutside: true);
        var svc = _db.Actions();
        var me = _db.User.UserId;
        await svc.CreateAsync(new ActionForm { Title = "mine, internal", TeamId = team, AssigneeId = "u1", AssigneeName = "Robin" });
        await svc.CreateAsync(new ActionForm { Title = "mine, external", TeamId = outside });
        var them = _db.User.UserId = "S-1-5-21-SOMEONE-ELSE";
        await _db.Actions().CreateAsync(new ActionForm { Title = "theirs, internal", TeamId = team, AssigneeId = "u2", AssigneeName = "Alex" });
        await _db.Actions().CreateAsync(new ActionForm { Title = "theirs, also Robin's", TeamId = team, AssigneeId = "u1", AssigneeName = "Robin" });
        _db.User.UserId = me;

        async Task<IEnumerable<string>> Titles(ActionFilter f) => (await svc.ListAsync(f)).Select(r => r.Title).Order();
        (await Titles(new ActionFilter(ActionView.Open) { Teams = ActionTeams.External })).Should().Equal("mine, external");
        (await Titles(new ActionFilter(ActionView.Open) { Teams = ActionTeams.Internal })).Should().Equal("mine, internal", "theirs, also Robin's", "theirs, internal");
        (await Titles(new ActionFilter(ActionView.Open) { RaisedByMe = true })).Should().Equal("mine, external", "mine, internal");
        (await Titles(new ActionFilter(ActionView.Open, AssigneeId: "u1") { RaisedByMe = true })).Should().ContainSingle().Which.Should().Be("mine, internal", "they combine");
        (await svc.BoardAsync(new ActionFilter(ActionView.Open) { RaisedByMe = true, Teams = ActionTeams.External })).Cards.Select(c => c.Title).Should().Equal("mine, external");

        (await svc.HoldersAsync()).Should().Equal(new ActionHolder("u2", "Alex", 1), new ActionHolder("u1", "Robin", 2));
        them.Should().NotBe(me);
    }

    [Fact]
    public async Task MyOverdueCount_IsMyOpenActionsPastDue_Only()
    {
        var team = await Team();
        var svc = _db.Actions();
        var today = _db.Clock.Today;
        var me = _db.User.UserId;
        await _db.Teams().AddMemberAsync(team, me, "Me");
        await _db.Teams().AddMemberAsync(team, "u1", "Robin");
        await svc.CreateAsync(new ActionForm { Title = "mine, late", TeamId = team, DueDate = today.AddDays(-3), AssigneeId = me, AssigneeName = "Me" });
        await svc.CreateAsync(new ActionForm { Title = "mine, due today", TeamId = team, DueDate = today, AssigneeId = me, AssigneeName = "Me" });
        await svc.CreateAsync(new ActionForm { Title = "theirs, late", TeamId = team, DueDate = today.AddDays(-3), AssigneeId = "u1", AssigneeName = "Robin" });
        await svc.CreateAsync(new ActionForm { Title = "nobody's, late", TeamId = team, DueDate = today.AddDays(-3) });
        var done = await svc.CreateAsync(new ActionForm { Title = "mine, late, done", Kind = ActionKind.PatchRemediate, TeamId = team,
            DueDate = today.AddDays(-3), AssigneeId = me, AssigneeName = "Me" });
        await svc.SetStatusAsync((await svc.GetAsync(done))!.Action.Id, ActionStatus.Done, ActionOutcome.Remediated, null);

        (await svc.MyOverdueCountAsync()).Should().Be(1, "only my open action past its due date; due today isn't overdue yet");

        _db.User.Roles = new HashSet<AppRole> { AppRole.Reader };
        var reader = () => _db.Actions().MyOverdueCountAsync();
        await reader.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Teams_RetireDeletesAnUnusedTeam_AndRetiresAUsedOne()
    {
        var unused = await Team("Unused");
        var used = await Team("Used");
        await _db.Actions().CreateAsync(new ActionForm { Title = "x", TeamId = used });

        await _db.Teams().SetRetiredAsync(unused, true);
        await _db.Teams().SetRetiredAsync(used, true);

        var all = await _db.Teams().ListAsync(includeRetired: true);
        all.Select(t => (t.Name, t.IsRetired)).Should().Equal(("Used", true));
        var assign = () => _db.Actions().CreateAsync(new ActionForm { Title = "y", TeamId = used });
        await assign.Should().ThrowAsync<ArgumentException>().WithMessage("*retired*");
    }

    [Fact]
    public async Task QueryTemplates_AreAdministered_AndMustSayWhereTheValuesGo()
    {
        var q = _db.Queries();
        var bad = () => q.SaveTemplateAsync("kql", HuntValueKind.Domain, "DnsEvents | where Name == 'x'", opened: null);
        await bad.Should().ThrowAsync<ArgumentException>().WithMessage("*{{values}}*");

        await q.SaveTemplateAsync("kql", HuntValueKind.Domain, "DnsEvents | where Name in~ ({{values}})", opened: null);
        var text = await q.BuildAsync("kql", [new ArticleIndicator { Type = IndicatorType.Domain, Value = "bad.example.net" }]);
        text.Should().Contain("DnsEvents | where Name in~ (\"bad.example.net\")");

        await q.ResetTemplateAsync("kql", HuntValueKind.Domain, opened: "DnsEvents | where Name in~ ({{values}})");
        (await q.TemplatesAsync()).Single(r => r.Dialect.Key == "kql" && r.Kind == HuntValueKind.Domain).Saved.Should().BeNull();

        // A kind with no built-in template can be given one, and any kind can be turned off.
        var rows = await q.TemplatesAsync();
        rows.Should().HaveCount(QueryDialects.All.Count * Enum.GetValues<HuntValueKind>().Length, "every kind is listed for every language");
        const string Custom = "#event_simpleName=DnsRequest | in(field=DomainName, values=[{{values}}])";
        await q.SaveTemplateAsync("fql", HuntValueKind.Url, Custom, opened: null);
        (await q.BuildAsync("fql", [new ArticleIndicator { Type = IndicatorType.Url, Value = "https://x.example" }])).Should().Contain("values=[\"https://x.example\"]");
        await q.SaveTemplateAsync("fql", HuntValueKind.Url, "", opened: Custom);
        (await q.TemplatesAsync()).Single(r => r.Dialect.Key == "fql" && r.Kind == HuntValueKind.Url).IsOff.Should().BeTrue();

        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        var analyst = () => q.SaveTemplateAsync("kql", HuntValueKind.Domain, "{{values}}", opened: null);
        await analyst.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task AQueryTemplate_SavedFromAnOlderCopy_IsRefused_AndTheColleaguesKept()
    {
        const string Theirs = "OurDns | where Name in~ ({{values}})", Mine = "DnsEvents | where Name in~ ({{values}}) | take 10";
        var q = _db.Queries();
        async Task<string?> Saved() => (await q.TemplatesAsync()).Single(r => r.Dialect.Key == "kql" && r.Kind == HuntValueKind.Domain).Saved;
        await q.SaveTemplateAsync("kql", HuntValueKind.Domain, Theirs, opened: null);

        var overNew = () => q.SaveTemplateAsync("kql", HuntValueKind.Domain, Mine, opened: null);
        await overNew.Should().ThrowAsync<StaleEditException>("it was the built-in one when the page opened");
        (await Saved()).Should().Be(Theirs);

        await q.SaveTemplateAsync("kql", HuntValueKind.Domain, "", opened: Theirs);
        var overOff = () => q.SaveTemplateAsync("kql", HuntValueKind.Domain, Mine, opened: Theirs);
        await overOff.Should().ThrowAsync<StaleEditException>("a colleague turned the kind off");
        (await Saved()).Should().BeEmpty();

        await q.ResetTemplateAsync("kql", HuntValueKind.Domain, opened: "");
        var overReset = () => q.SaveTemplateAsync("kql", HuntValueKind.Domain, Mine, opened: "");
        await overReset.Should().ThrowAsync<StaleEditException>("a colleague went back to the built-in one");
        (await Saved()).Should().BeNull();
    }

    [Fact]
    public async Task GoingBackToTheBuiltInQueryTemplate_FromAnOlderCopy_IsRefused_AndTheColleaguesKept()
    {
        const string First = "DnsEvents | where Name in~ ({{values}})", Theirs = "OurDns | where Name in~ ({{values}})";
        var q = _db.Queries();
        async Task<string?> Saved() => (await q.TemplatesAsync()).Single(r => r.Dialect.Key == "kql" && r.Kind == HuntValueKind.Domain).Saved;
        await q.SaveTemplateAsync("kql", HuntValueKind.Domain, First, opened: null);
        await q.SaveTemplateAsync("kql", HuntValueKind.Domain, Theirs, opened: First);

        var stale = () => q.ResetTemplateAsync("kql", HuntValueKind.Domain, opened: First);
        await stale.Should().ThrowAsync<StaleEditException>("a colleague rewrote it");
        (await Saved()).Should().Be(Theirs);

        await q.SaveTemplateAsync("kql", HuntValueKind.Domain, "", opened: Theirs);
        await stale.Should().ThrowAsync<StaleEditException>("a colleague turned the kind off");
        (await Saved()).Should().BeEmpty();

        await q.ResetTemplateAsync("kql", HuntValueKind.Domain, opened: "");
        (await Saved()).Should().BeNull();
        await stale.Should().NotThrowAsync("a colleague's reset left it as asked");
    }

    // An article at a priority: a threat at P1, say, or an informational one (no priority).
    private async Task<Guid> ArticleAt(Priority? priority)
    {
        var svc = _db.Articles();
        var id = await svc.CreateAsync("GitLab account takeover", "Vendor", null, TlpLevel.Clear);
        var form = ArticleForm.From((await svc.GetAsync(id))!);
        form.Bluf = "Exploited.";
        form.Classification = priority is null ? Classification.Informational : Classification.Threat;
        form.Priority = priority;
        await svc.SaveAsync(form);
        return id;
    }

    [Fact]
    public async Task QuickAdd_TakesTheArticlesPriority_CappedForANotice_AndTheDueDateStillFollowsTheSla()
    {
        var team = await Team();
        await _db.Sla().SaveAsync(new Dictionary<Priority, int?> { [Priority.P1] = 1, [Priority.P2] = 3, [Priority.P3] = 10 },
            new Dictionary<ActionKind, int?> { [ActionKind.IocSweep] = 5 });
        var svc = _db.Actions();
        var p1 = await ArticleAt(Priority.P1);
        var info = await ArticleAt(null);

        var patch = (await svc.GetAsync((await svc.QuickAddAsync(p1, "Patch GitLab", ActionKind.PatchRemediate, team, null)).Number))!.Action;
        patch.Priority.Should().Be(Priority.P1);
        patch.DueDate.Should().Be(ActionSla.DueDate(_db.Clock.Today, 1));

        var notice = (await svc.GetAsync((await svc.QuickAddAsync(p1, "Tell the service desk", ActionKind.Awareness, team, null)).Number))!.Action;
        notice.Priority.Should().Be(Priority.P2, "telling people is never above P2");
        notice.DueDate.Should().Be(ActionSla.DueDate(_db.Clock.Today, 3));

        var sweep = (await svc.GetAsync((await svc.QuickAddAsync(p1, "Sweep for the IOCs", ActionKind.IocSweep, team, null)).Number))!.Action;
        sweep.Priority.Should().Be(Priority.P1);
        sweep.DueDate.Should().Be(ActionSla.DueDate(_db.Clock.Today, 5), "a kind's own SLA target still wins (ADR 0008)");

        var fromInfo = (await svc.GetAsync((await svc.QuickAddAsync(info, "Block the domain", ActionKind.Block, team, null)).Number))!.Action;
        fromInfo.Priority.Should().Be(Priority.P2, "an informational article has no priority, so the kind's stands");
    }

    [Fact]
    public async Task TeamsByKind_IsTheTeamThatLastHadThatKind()
    {
        var soc = await Team("SOC");
        var vm = await Team("Vulnerability Management");
        var svc = _db.Actions();
        await svc.CreateAsync(new ActionForm { Title = "a", Kind = ActionKind.PatchRemediate, TeamId = soc });
        await svc.CreateAsync(new ActionForm { Title = "b", Kind = ActionKind.PatchRemediate, TeamId = vm });
        await svc.CreateAsync(new ActionForm { Title = "c", Kind = ActionKind.IocSweep, TeamId = soc });

        var byKind = await svc.TeamsByKindAsync();
        byKind[ActionKind.PatchRemediate].Should().Be(vm);
        byKind[ActionKind.IocSweep].Should().Be(soc);
        byKind.Should().NotContainKey(ActionKind.Awareness);
    }

    [Fact]
    public async Task Closing_OffersTheKindsOutcomes_ButKeepsOneItWasClosedWith()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Patch", Kind = ActionKind.PatchRemediate, TeamId = team });
        var id = (await svc.GetAsync(n))!.Action.Id;

        var wrong = () => svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.Answered, null);
        await wrong.Should().ThrowAsync<ArgumentException>().WithMessage("*Remediated, Not affected, Risk accepted, Other*");

        // Closed as Answered before the choices narrowed: moving it to Cancelled may keep that.
        await using (var db = _db.Context())
        {
            var a = await db.Actions.SingleAsync(x => x.Id == id);
            (a.Status, a.Outcome, a.ClosedDate) = (ActionStatus.Done, ActionOutcome.Answered, _db.Clock.Today);
            await db.SaveChangesAsync();
        }
        await svc.SetStatusAsync(id, ActionStatus.Cancelled, ActionOutcome.Answered, null);
        (await svc.GetAsync(n))!.Action.Outcome.Should().Be(ActionOutcome.Answered);
    }

    [Fact]
    public async Task AHuntsResult_IsRefusedAsStale_WhenItsQueryWasEditedSinceItWasShown()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = await ArticleWithIndicators() });
        var hunt = await svc.GenerateHuntAsync((await svc.GetAsync(n))!.Action.Id, "kql");
        var ran = hunt.Text;
        await svc.SaveHuntTextAsync(hunt.Id, ran + "\n| take 100", ran);

        await FluentActions.Invoking(() => svc.CloseWithNoHitsAsync(hunt.Id, 30, false, ran)).Should().ThrowAsync<StaleEditException>();
        await FluentActions.Invoking(() => svc.RecordHuntResultAsync(hunt.Id, HuntResult.NoHits, null, null, null, ran)).Should().ThrowAsync<StaleEditException>();
        var a = (await svc.GetAsync(n))!.Action;
        (a.Status, a.Hunts.Single().Result).Should().Be((ActionStatus.Open, HuntResult.NotRun), "no result is recorded against a query nobody ran");

        await svc.CloseWithNoHitsAsync(hunt.Id, 30, false, ran + "\n| take 100");
        (await svc.GetAsync(n))!.Action.Status.Should().Be(ActionStatus.Done);
    }

    [Fact]
    public async Task NoHitsClose_RecordsTheHuntAndClosesTheAction_InOneLineOfHistory()
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = await ArticleWithIndicators() });
        var hunt = await svc.GenerateHuntAsync((await svc.GetAsync(n))!.Action.Id, "kql");
        var before = (await svc.GetAsync(n))!.Action.Events.Count;

        await svc.CloseWithNoHitsAsync(hunt.Id, 30, checkedLeftOut: false);

        var a = (await svc.GetAsync(n))!.Action;
        a.Status.Should().Be(ActionStatus.Done);
        a.Outcome.Should().Be(ActionOutcome.NoHits);
        a.ClosedDate.Should().Be(_db.Clock.Today);
        a.Hunts.Single().Result.Should().Be(HuntResult.NoHits);
        a.Hunts.Single().RunByName.Should().Be(_db.User.DisplayName);
        a.Events.Should().HaveCount(before + 1, "one step, one line");
        a.Events.First().Text.Should().Be("Ran the Microsoft Sentinel / Defender (KQL) hunt: no hits. Status: Open → Done (No hits): Searched 30 days.");

        var again = () => svc.CloseWithNoHitsAsync(hunt.Id, 30, false);
        await again.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task NoHitsClose_NeedsTheLeftOutValuesChecked_AndSaysSo()
    {
        var team = await Team();
        var svc = _db.Actions();
        var articles = _db.Articles();
        var article = await ArticleWithIndicators();
        var form = ArticleForm.From((await articles.GetAsync(article))!);
        form.Indicators = [.. form.Indicators, new() { Type = IndicatorType.Url, Value = "https://evil.example/drop" }];
        await articles.SaveAsync(form);
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = article });
        var hunt = await svc.GenerateHuntAsync((await svc.GetAsync(n))!.Action.Id, "fql");
        HuntQueryBuilder.LeftOut(hunt.GeneratedText).Should().Be(1, "CrowdStrike has no URL template");

        var unchecked_ = () => svc.CloseWithNoHitsAsync(hunt.Id, 45, checkedLeftOut: false);
        await unchecked_.Should().ThrowAsync<ArgumentException>().WithMessage("*left out 1 value*");
        var noWindow = () => svc.CloseWithNoHitsAsync(hunt.Id, 0, true);
        await noWindow.Should().ThrowAsync<ArgumentException>();
        (await svc.GetAsync(n))!.Action.Status.Should().Be(ActionStatus.Open);

        await svc.CloseWithNoHitsAsync(hunt.Id, 45, checkedLeftOut: true);
        var a = (await svc.GetAsync(n))!.Action;
        a.Events.First().Text.Should().EndWith("Searched 45 days; 1 value not included, checked separately.");
        a.OutcomeNote.Should().Be("Searched 45 days; 1 value not included, checked separately.");
    }

    [Fact]
    public async Task NoHitsClose_IsRefused_WhenAnotherQueryFoundHitsOrIsntRun_OrTheActionIsntAHunt()
    {
        var team = await Team();
        var svc = _db.Actions();
        var article = await ArticleWithIndicators();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = article });
        var id = (await svc.GetAsync(n))!.Action.Id;
        var first = await svc.GenerateHuntAsync(id, "kql");
        var second = await svc.AddHandWrittenHuntAsync(id, "xql", "dataset = xdr_data | filter action_remote_ip = \"203.0.113.45\"");

        var unrun = () => svc.CloseWithNoHitsAsync(second.Id, 30, false);
        await unrun.Should().ThrowAsync<InvalidOperationException>().WithMessage("*hasn't been run*");
        await svc.RecordHuntResultAsync(first.Id, HuntResult.Hits, 2, null, null);
        var hits = () => svc.CloseWithNoHitsAsync(second.Id, 30, false);
        await hits.Should().ThrowAsync<InvalidOperationException>().WithMessage("*found hits*");
        (await svc.GetAsync(n))!.Action.IsOpen.Should().BeTrue();

        var block = await svc.CreateAsync(new ActionForm { Title = "Block", Kind = ActionKind.Block, TeamId = team, ArticleId = article });
        var blockHunt = await svc.AddHandWrittenHuntAsync((await svc.GetAsync(block))!.Action.Id, "kql", "x");
        var notAHunt = () => svc.CloseWithNoHitsAsync(blockHunt.Id, 30, false);
        await notAHunt.Should().ThrowAsync<InvalidOperationException>();
    }

    // A query a colleague adds between a close as no hits reading the action's queries and saving: the close is refused as
    // stale, so no sweep is closed as having found nothing with a query nobody ran.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoHits_IsRefusedAsStale_WhenAColleagueAddsAQueryWhileItCloses(bool fromTheQueriesCard)
    {
        var team = await Team();
        var svc = _db.Actions();
        var n = await svc.CreateAsync(new ActionForm { Title = "Sweep", Kind = ActionKind.IocSweep, TeamId = team, ArticleId = await ArticleWithIndicators() });
        var id = (await svc.GetAsync(n))!.Action.Id;
        var first = await svc.GenerateHuntAsync(id, "kql");
        if (!fromTheQueriesCard) await svc.RecordHuntResultAsync(first.Id, HuntResult.NoHits, 0, null, null);

        // The colleague's add lands as the close saves: after its check of the queries, before its write.
        _db.BeforeSave = _ =>
        {
            _db.BeforeSave = null;
            var colleague = _db.Actions();
            if (fromTheQueriesCard) colleague.AddHandWrittenHuntAsync(id, "xql", "dataset = xdr_data | filter action_remote_ip = \"203.0.113.45\"").GetAwaiter().GetResult();
            else colleague.GenerateHuntAsync(id, "fql").GetAwaiter().GetResult();
        };
        Func<Task> close = fromTheQueriesCard
            ? () => svc.CloseWithNoHitsAsync(first.Id, 30, checkedLeftOut: false)
            : () => svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.NoHits, null);

        await FluentActions.Awaiting(close).Should().ThrowAsync<StaleEditException>();
        var a = (await svc.GetAsync(n))!.Action;
        a.IsOpen.Should().BeTrue("the colleague's query hasn't been run");
        a.Hunts.Should().HaveCount(2).And.Contain(h => h.Result == HuntResult.NotRun);
    }
}

[Trait(Areas.Trait, Areas.Actions)]
public class ReminderTests : IDisposable
{
    private TestDb _db = new();

    public ReminderTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private async Task Person(string sid, string email)
    {
        await using var ctx = _db.Context();
        ctx.Users.Add(new AppUser { Sid = sid, DisplayName = sid, Email = email, RolesCsv = "ActionOwner", LastSeenUtc = DateTimeOffset.UtcNow });
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task DueSoon_GoesToTheAssignee_OrTheTeamMailbox_OnceEach_BatchedPerRecipient()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        await Person("S-ROBIN", "robin@example.org");
        await _db.Teams().AddMemberAsync(team, "S-ROBIN", "Robin");
        var today = _db.Clock.Today;
        var svc = _db.Actions();
        await svc.CreateAsync(new ActionForm { Title = "Robin first", TeamId = team, DueDate = today, AssigneeId = "S-ROBIN", AssigneeName = "Robin" });
        await svc.CreateAsync(new ActionForm { Title = "Robin second", TeamId = team, DueDate = WorkingDays.Weekdays.Next(today), AssigneeId = "S-ROBIN", AssigneeName = "Robin" });
        await svc.CreateAsync(new ActionForm { Title = "Nobody", TeamId = team, DueDate = today });
        await svc.CreateAsync(new ActionForm { Title = "Later", TeamId = team, DueDate = today.AddDays(20) });

        (await _db.Reminders().RunAsync(ReminderKind.DueSoon)).Should().Be(2);

        _db.Email.Sent.Should().HaveCount(2);
        var robin = _db.Email.Sent.Single(m => m.To.Contains("robin@example.org"));
        robin.Subject.Should().Contain("2 actions due soon");
        robin.Html.Should().Contain("Robin first").And.Contain("Robin second").And.NotContain("Nobody").And.Contain("https://tide.example.org/actions/");
        _db.Email.Sent.Single(m => m.To.Contains("defense@example.org")).Html.Should().Contain("Nobody").And.NotContain("Later");

        (await _db.Reminders().RunAsync(ReminderKind.DueSoon)).Should().Be(0, "each reminder goes once");
    }

    [Fact]
    public async Task Overdue_FallsBackToTheMembers_AndARelayFailureIsTriedAgain()
    {
        var team = await _db.Teams().AddAsync("Vulnerability Management", null, null);
        await Person("S-SAM", "sam@example.org");
        await _db.Teams().AddMemberAsync(team, "S-SAM", "Sam");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch it", TeamId = team, DueDate = _db.Clock.Today.AddDays(-3) });

        _db.Email.Result = new(Application.Distribution.EmailSendStatus.Failed, "down");
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(0);
        _db.Email.Result = new(Application.Distribution.EmailSendStatus.Sent);
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(1, "nothing was marked while the relay failed");
        _db.Email.Sent.Last().To.Should().Equal("sam@example.org");
        _db.Email.Sent.Last().Subject.Should().Contain("1 overdue action");
    }

    [Fact]
    public async Task DueSoon_AScanStoppedPartway_KeepsTheMarksOfWhatWent_AndDoesntEmailThoseAgain()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        await Person("S-ROBIN", "robin@example.org");
        await _db.Teams().AddMemberAsync(team, "S-ROBIN", "Robin");
        var today = _db.Clock.Today;
        await _db.Actions().CreateAsync(new ActionForm { Title = "Robin's", TeamId = team, DueDate = today, AssigneeId = "S-ROBIN", AssigneeName = "Robin" });
        await _db.Actions().CreateAsync(new ActionForm { Title = "The team's", TeamId = team, DueDate = today });
        // The server shuts down after the first email went.
        _db.Email.Fault = _ => _db.Email.Sent.Count >= 1 ? new OperationCanceledException() : null;

        var stopped = () => _db.Reminders().RunAsync(ReminderKind.DueSoon);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        var first = _db.Email.Sent.Single().To.Single();

        _db.Email.Fault = null;
        (await _db.Reminders().RunAsync(ReminderKind.DueSoon)).Should().Be(1, "only the one that didn't go");
        _db.Email.Sent.Should().HaveCount(2);
        _db.Email.Sent[1].To.Single().Should().NotBe(first);
    }

    [Fact]
    public async Task Overdue_ToEachMember_AScanStoppedPartway_StillReachesTheMembersNotYetEmailed()
    {
        var team = await _db.Teams().AddAsync("Vulnerability Management", null, null);
        foreach (var (sid, mail) in new[] { ("S-A", "a@example.org"), ("S-B", "b@example.org"), ("S-C", "c@example.org") })
        {
            await Person(sid, mail);
            await _db.Teams().AddMemberAsync(team, sid, sid);
        }
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch it", TeamId = team, DueDate = _db.Clock.Today.AddDays(-3) });
        _db.Email.Fault = _ => _db.Email.Sent.Count >= 1 ? new OperationCanceledException() : null;

        var stopped = () => _db.Reminders().RunAsync(ReminderKind.Overdue);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        _db.Email.Fault = null;
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(2, "the two members not reached yet");
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(0);

        _db.Email.Sent.SelectMany(m => m.To).Should().BeEquivalentTo(["a@example.org", "b@example.org", "c@example.org"]);
    }

    [Fact]
    public async Task RunDue_AScanThatFails_DoesntStopTheScansAfterIt()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        // 09:45 local on a Monday.
        var clock = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 10, 26, 13, 45, 0, TimeSpan.Zero)));
        await _db.Actions().CreateAsync(new ActionForm { Title = "Soon", TeamId = team, DueDate = clock.Today });
        await _db.Actions().CreateAsync(new ActionForm { Title = "Late", TeamId = team, DueDate = clock.Today.AddDays(-5) });
        var options = new ReminderOptions { DueSoon = { Enabled = true }, Overdue = { Enabled = true } };
        _db.Email.Fault = m => m.Subject.Contains("due soon", StringComparison.Ordinal) ? new InvalidOperationException("relay bug") : null;
        var log = new ReminderLog();

        await _db.Reminders(options, clock, log).RunDueAsync();

        _db.Email.Sent.Should().ContainSingle().Which.Subject.Should().Contain("overdue");
        log.Last(ReminderKind.DueSoon)!.Error.Should().Contain("relay bug");
    }

    [Fact]
    public async Task Reminders_AreMarkedWithTheirArticlesTlp_InTheSubjectAndBesideEachAction()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        var restricted = await _db.Articles().CreateAsync("Partner report", null, null, TlpLevel.AmberStrict);
        var open = await _db.Articles().CreateAsync("Public advisory", null, null, TlpLevel.Clear);
        await _db.Actions().CreateAsync(new ActionForm { Title = "Hunt the partner's IOCs", TeamId = team, DueDate = _db.Clock.Today, ArticleId = restricted });
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch the advisory's CVE", TeamId = team, DueDate = _db.Clock.Today, ArticleId = open });

        (await _db.Reminders().RunAsync(ReminderKind.DueSoon)).Should().Be(1);
        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(1);

        foreach (var mail in _db.Email.Sent)
        {
            mail.Subject.Should().EndWith("[TLP:AMBER+STRICT]", "the highest marking it lists");
            mail.Html.Should().Contain("TLP:CLEAR").And.Contain("TLP:AMBER+STRICT");
            mail.Text.Should().Contain("TLP:AMBER+STRICT");
        }
    }

    [Fact]
    public async Task Reminders_ForActionsRaisedOnTheirOwn_CarryNoMarking()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Review firewall rules", TeamId = team, DueDate = _db.Clock.Today });

        (await _db.Reminders().RunAsync(ReminderKind.DueSoon)).Should().Be(1);

        _db.Email.Sent.Single().Subject.Should().NotContain("TLP:");
        _db.Email.Sent.Single().Html.Should().NotContain("TLP:");
    }

    [Fact]
    public async Task Digest_GoesOncePerTeamPerWeek()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Open one", TeamId = team, DueDate = _db.Clock.Today.AddDays(-1) });

        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(1);
        _db.Email.Sent.Single().Html.Should().Contain("Open one").And.Contain("1</strong> overdue");
        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(0);
    }

    [Fact]
    public async Task Digest_ForTwoTeams_ListsEachTeamsOwnActions()
    {
        var defense = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        var vuln = await _db.Teams().AddAsync("Vulnerability Management", null, "vuln@example.org");
        var today = _db.Clock.Today;
        await _db.Actions().CreateAsync(new ActionForm { Title = "Defense later", TeamId = defense, DueDate = today.AddDays(9) });
        await _db.Actions().CreateAsync(new ActionForm { Title = "Defense late", TeamId = defense, DueDate = today.AddDays(-2) });
        await _db.Actions().CreateAsync(new ActionForm { Title = "Vuln one", TeamId = vuln, DueDate = today.AddDays(3) });

        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(2);

        var forDefense = _db.Email.Sent.Single(m => m.To.Contains("defense@example.org")).Html;
        forDefense.Should().Contain("Defense late").And.Contain("Defense later").And.NotContain("Vuln one").And.Contain("1</strong> overdue");
        forDefense.IndexOf("Defense late", StringComparison.Ordinal).Should().BeLessThan(forDefense.IndexOf("Defense later", StringComparison.Ordinal), "open actions are listed soonest due first");
        _db.Email.Sent.Single(m => m.To.Contains("vuln@example.org")).Html.Should().Contain("Vuln one").And.NotContain("Defense late");
        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(0);
    }

    [Fact]
    public async Task Overdue_AlreadySent_IsntSentAgain_UntilItsDueDateMoves()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        var today = _db.Clock.Today;
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch it", TeamId = team, DueDate = today.AddDays(-3) });

        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(1);
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(0, "it was marked");

        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch that", TeamId = team, DueDate = today.AddDays(-1) });
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(1);
        _db.Email.Sent.Last().Html.Should().Contain("Patch that").And.NotContain("Patch it");

        await using (var ctx = _db.Context())
            await ctx.Actions.Where(a => a.Title == "Patch it").ExecuteUpdateAsync(s => s.SetProperty(a => a.DueDate, today.AddDays(-2)));
        (await _db.Reminders().RunAsync(ReminderKind.Overdue)).Should().Be(1, "a new due date earns a new reminder");
        _db.Email.Sent.Last().Html.Should().Contain("Patch it").And.NotContain("Patch that");
    }

    // Two members of a team without a mailbox, and two actions overdue three days, both reminded (an overdue email to each
    // member, and the ladder's step) and listed in a personal digest; then one of them closed long enough ago to be pruned.
    private async Task<(Guid Closed, Guid Open, ReminderOptions Options)> RemindedThenOneClosedLongAgo()
    {
        var team = await _db.Teams().AddAsync("Vulnerability Management", null, null);
        foreach (var (sid, mail) in new[] { ("S-A", "a@example.org"), ("S-B", "b@example.org") })
        {
            await Person(sid, mail);
            await _db.Teams().AddMemberAsync(team, sid, sid);
        }
        var due = _db.Clock.Today.AddDays(-3);
        var closed = (await _db.Actions().GetAsync(await _db.Actions().CreateAsync(new ActionForm { Title = "Old and closed", TeamId = team, DueDate = due })))!.Action.Id;
        var open = (await _db.Actions().GetAsync(await _db.Actions().CreateAsync(new ActionForm { Title = "Still open", TeamId = team, DueDate = due })))!.Action.Id;
        var options = new ReminderOptions { Overdue = { Enabled = true }, Escalation = { Enabled = true, Steps = "before 2: remind" } };
        (await _db.Reminders(options).RunAsync(ReminderKind.Overdue)).Should().Be(2);
        (await _db.Reminders(options).RunAsync(ReminderKind.Escalation)).Should().BeGreaterThan(0);

        await _db.Actions().SetStatusAsync(closed, ActionStatus.Cancelled, ActionOutcome.None, null);
        var longAgo = _db.Clock.Now.ToUniversalTime().AddDays(-ReminderService.MarkRetentionDays - 10);
        await using var ctx = _db.Context();
        await ctx.Actions.Where(a => a.Id == closed).ExecuteUpdateAsync(u => u.SetProperty(a => a.ClosedAtUtc, longAgo));
        ctx.NotificationMarks.AddRange(
            new NotificationMark { Kind = "digest-seen", Key = $"0123456789abcdef:{closed:N}", SentAtUtc = longAgo },
            new NotificationMark { Kind = "digest-seen", Key = $"0123456789abcdef:{open:N}", SentAtUtc = longAgo });
        await ctx.SaveChangesAsync();
        return (closed, open, options);
    }

    private async Task<List<(string Kind, string Key)>> Marks()
    {
        await using var ctx = _db.Context();
        return [.. (await ctx.NotificationMarks.AsNoTracking().ToListAsync()).Select(m => (m.Kind, m.Key))];
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task PruningMarks_DropsAClosedActionsRecipientAndDigestMarks_AfterNinetyDays_AndAPastPeriods_KeepingWhatAScanWouldReadAgain(string provider)
    {
        _db = _db.On(provider);
        var (closed, open, _) = await RemindedThenOneClosedLongAgo();
        var now = _db.Clock.Now.ToUniversalTime();
        await using (var ctx = _db.Context())
        {
            ctx.NotificationMarks.AddRange(
                new NotificationMark { Kind = "digest", Key = "old-week", SentAtUtc = now.AddDays(-100) },
                new NotificationMark { Kind = "personal-digest", Key = "old-day", SentAtUtc = now.AddDays(-91) },
                new NotificationMark { Kind = "brief-not-ready", Key = "old-day", SentAtUtc = now.AddDays(-120) },
                new NotificationMark { Kind = "digest", Key = "this-week", SentAtUtc = now.AddDays(-2) },
                new NotificationMark { Kind = "personal-digest", Key = "last-month", SentAtUtc = now.AddDays(-30) });
            await ctx.SaveChangesAsync();
        }
        var before = await Marks();
        bool Of(Guid id, (string Kind, string Key) m) => m.Key.Contains(id.ToString("N"), StringComparison.Ordinal);

        (await _db.Reminders().PruneMarksAsync()).Should().BeGreaterThan(0);

        var after = await Marks();
        after.Where(m => Of(open, m)).Should().BeEquivalentTo(before.Where(m => Of(open, m)), "an open action keeps every mark");
        before.Count(m => m.Kind == "overdue" && Of(closed, m)).Should().Be(3, "its own and one for each member");
        var kept = after.Where(m => Of(closed, m)).ToList();
        kept.Should().ContainSingle(m => m.Kind == "overdue", "its own overdue mark stays, so a scan still finds it reminded")
            .Which.Key.Should().NotContain("|");
        kept.Should().Contain(m => m.Kind == "escalation", "the ladder's step would run again without it");
        kept.Should().NotContain(m => m.Kind == "digest-seen");
        after.Where(m => m.Kind is "digest" or "personal-digest" or "brief-not-ready").Select(m => m.Key)
            .Should().BeEquivalentTo(["this-week", "last-month"], "a period over more than ninety days ago is pruned, a recent one kept");
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task AfterPruning_NobodyIsRemindedAgain_EvenWhenTheClosedActionIsReopened(string provider)
    {
        _db = _db.On(provider);
        var (closed, _, options) = await RemindedThenOneClosedLongAgo();
        (await _db.Reminders(options).PruneMarksAsync()).Should().BeGreaterThan(0);
        var sent = _db.Email.Sent.Count;
        (await _db.Reminders(options).RunAsync(ReminderKind.Overdue)).Should().Be(0);

        await _db.Actions().SetStatusAsync(closed, ActionStatus.Open, ActionOutcome.None, null);
        (await _db.Reminders(options).RunAsync(ReminderKind.Overdue)).Should().Be(0, "its own overdue mark for that due date is still there");
        (await _db.Reminders(options).RunAsync(ReminderKind.Escalation)).Should().Be(0, "so are the ladder's");
        _db.Email.Sent.Should().HaveCount(sent);
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task PruningMarks_DropsAClosedActionsEscalationEmailMarks_WhereTheirStepIsMarked_AndKeepsAnOpenActionsAndARecentlyClosedOnes(string provider)
    {
        _db = _db.On(provider);
        var (closed, open, options) = await RemindedThenOneClosedLongAgo();
        Guid team;
        await using (var ctx = _db.Context())
            team = await ctx.Actions.Where(a => a.Id == open).Select(a => a.TeamId).SingleAsync();
        var recent = (await _db.Actions().GetAsync(await _db.Actions().CreateAsync(new ActionForm
        {
            Title = "Closed last week", TeamId = team, DueDate = _db.Clock.Today.AddDays(-3),
        })))!.Action.Id;
        (await _db.Reminders(options).RunAsync(ReminderKind.Escalation)).Should().BeGreaterThan(0);
        await _db.Actions().SetStatusAsync(recent, ActionStatus.Cancelled, ActionOutcome.None, null);
        // An email that went in a run that stopped before its step was marked: the ladder still reads it, so it stays.
        var unclaimed = $"{closed:N}:{_db.Clock.Today.AddDays(-3):yyyy-MM-dd}:-9.1|r:0123456789abcdef";
        await using (var ctx = _db.Context())
        {
            ctx.NotificationMarks.Add(new NotificationMark { Kind = "escalation-email", Key = unclaimed, SentAtUtc = _db.Clock.Now.ToUniversalTime().AddDays(-120) });
            await ctx.SaveChangesAsync();
        }
        var before = await Marks();
        bool Of(Guid id, (string Kind, string Key) m) => m.Key.Contains(id.ToString("N"), StringComparison.Ordinal);
        foreach (var id in new[] { closed, open, recent })
            before.Count(m => m.Kind == "escalation-email" && Of(id, m) && m.Key != unclaimed).Should().Be(2, "the ladder's reminder went to each member");

        (await _db.Reminders(options).PruneMarksAsync()).Should().BeGreaterThan(0);

        var after = await Marks();
        after.Where(m => Of(closed, m) && m.Kind == "escalation-email").Should().Equal([("escalation-email", unclaimed)],
            "an email whose step is marked is never read again; one whose step isn't, is");
        after.Where(m => Of(closed, m) && m.Kind == "escalation").Should().BeEquivalentTo(before.Where(m => Of(closed, m) && m.Kind == "escalation"),
            "the step's own mark stays, so the ladder never runs it again");
        after.Where(m => Of(open, m)).Should().BeEquivalentTo(before.Where(m => Of(open, m)), "an open action keeps every mark");
        after.Where(m => Of(recent, m)).Should().BeEquivalentTo(before.Where(m => Of(recent, m)), "one closed within the retention keeps every mark");
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task AfterPruningTheLaddersEmailMarks_ReopeningTheAction_SendsNoEscalationAgain(string provider)
    {
        _db = _db.On(provider);
        var (closed, _, options) = await RemindedThenOneClosedLongAgo();
        (await _db.Reminders(options).PruneMarksAsync()).Should().BeGreaterThan(0);
        (await Marks()).Should().NotContain(m => m.Kind == "escalation-email" && m.Key.StartsWith(closed.ToString("N"), StringComparison.Ordinal));
        var sent = _db.Email.Sent.Count;

        await _db.Actions().SetStatusAsync(closed, ActionStatus.Open, ActionOutcome.None, null);
        (await _db.Reminders(options).RunAsync(ReminderKind.Escalation)).Should().Be(0, "its step is still marked for that due date");
        _db.Email.Sent.Should().HaveCount(sent);
        await using var ctx = _db.Context();
        (await ctx.ActionEvents.CountAsync(e => e.ActionId == closed && e.ByName == ReminderService.EscalatedBy)).Should().Be(1, "it climbed once, before it closed");
    }

    [Fact]
    public async Task PruningMarks_RunsWithTheReminderJob_AtMostOnceADay()
    {
        var time = new TestClock(_db.Clock.Now.ToUniversalTime());
        var clock = new OrgClock(Options.Create(new OrgOptions()), time);
        async Task OldMark(string key)
        {
            await using var ctx = _db.Context();
            ctx.NotificationMarks.Add(new NotificationMark { Kind = "digest", Key = key, SentAtUtc = time.Now.AddDays(-100) });
            await ctx.SaveChangesAsync();
        }
        async Task<bool> Kept(string key) => (await Marks()).Contains(("digest", key));

        await OldMark("first");
        await _db.Reminders(clock: clock).RunDueAsync();
        (await Kept("first")).Should().BeFalse("the job's pass prunes");

        await OldMark("second");
        time.Now += TimeSpan.FromHours(23);
        await _db.Reminders(clock: clock).RunDueAsync();
        (await Kept("second")).Should().BeTrue("it ran less than a day ago");

        time.Now += TimeSpan.FromHours(1);
        await _db.Reminders(clock: clock).RunDueAsync();
        (await Kept("second")).Should().BeFalse("a day on, it runs again");
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task PruningMarks_ReadsEachClosedActionsKeys_AsItsOwnRange_TouchingNoNeighboursAndMissingNone(string provider)
    {
        _db = _db.On(provider);
        var team = await _db.Teams().AddAsync("Vulnerability Management", null, null);
        var longAgo = _db.Clock.Now.ToUniversalTime().AddDays(-ReminderService.MarkRetentionDays - 10);
        // Ids next to each other in hex, one at the very end, and enough others to need more than one query of ranges.
        var edge = Guid.Parse("0000000000000000000000000000000f");
        var neighbour = Guid.Parse("00000000000000000000000000000010");
        var last = Guid.Parse("ffffffffffffffffffffffffffffffff");
        var closed = new[] { edge, last }.Concat(Enumerable.Range(0, 120).Select(_ => Guid.NewGuid())).ToList();
        await using (var ctx = _db.Context())
        {
            var number = 9000;
            foreach (var id in closed)
                ctx.Actions.Add(new ActionItem { Id = id, Number = ++number, Title = "Closed", TeamId = team, Status = ActionStatus.Cancelled, ClosedAtUtc = longAgo });
            ctx.Actions.Add(new ActionItem { Id = neighbour, Number = ++number, Title = "Open", TeamId = team });
            foreach (var id in closed.Append(neighbour))
                ctx.NotificationMarks.AddRange(
                    new NotificationMark { Kind = "overdue", Key = $"{id:N}:2026-01-01", SentAtUtc = longAgo },
                    new NotificationMark { Kind = "overdue", Key = $"{id:N}:2026-01-01|0123456789abcdef", SentAtUtc = longAgo },
                    new NotificationMark { Kind = "digest-seen", Key = $"0123456789abcdef:{id:N}", SentAtUtc = longAgo });
            await ctx.SaveChangesAsync();
        }

        (await _db.Reminders().PruneMarksAsync()).Should().Be(closed.Count * 2, "each closed action's recipient mark and digest listing");

        var after = await Marks();
        after.Where(m => m.Key.Contains(neighbour.ToString("N"), StringComparison.Ordinal)).Should().HaveCount(3, "the open neighbour keeps every mark");
        foreach (var id in closed)
            after.Where(m => m.Key.Contains(id.ToString("N"), StringComparison.Ordinal)).Should().Equal([("overdue", $"{id:N}:2026-01-01")]);
    }

    [Fact]
    public async Task Overdue_OverManyActions_ReadsAsOftenAsOverAFew_AndSavesOncePerEmailSent()
    {
        var few = await OverdueCost(4);
        var many = await OverdueCost(40);

        few.Emails.Should().Be(3, "Robin, Sam and the team's mailbox, each once");
        many.Emails.Should().Be(few.Emails, "one email per recipient, however many actions it lists");
        many.Saves.Should().Be(many.Emails + 1,
            "each email's marks are saved as it goes, so a pass stopped partway doesn't send it again; then the actions' own marks once");
        many.Queries.Should().Be(few.Queries, "the actions, their marks and their recipients are each read once, not once per action");
    }

    // What an overdue pass over this many actions (a quarter each Robin's and Sam's, the rest the team's) costs: the queries
    // it reads with, its saves, and its emails. Each on a database of its own, so the two passes compare.
    private static async Task<(int Queries, int Saves, int Emails)> OverdueCost(int actions)
    {
        using var db = new TestDb();
        db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var team = await db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        await using (var ctx = db.Context())
        {
            foreach (var (sid, email) in new[] { ("S-ROBIN", "robin@example.org"), ("S-SAM", "sam@example.org") })
                ctx.Users.Add(new AppUser { Sid = sid, DisplayName = sid, Email = email, RolesCsv = "ActionOwner", LastSeenUtc = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync();
        }
        await db.Teams().AddMemberAsync(team, "S-ROBIN", "Robin");
        await db.Teams().AddMemberAsync(team, "S-SAM", "Sam");
        var today = db.Clock.Today;
        for (var i = 0; i < actions; i++)
            await db.Actions().CreateAsync(new ActionForm
            {
                Title = $"Patch {i}", TeamId = team, DueDate = today.AddDays(-1 - i % 5),
                AssigneeId = (i % 4) switch { 0 => "S-ROBIN", 1 => "S-SAM", _ => null },
                AssigneeName = (i % 4) switch { 0 => "Robin", 1 => "Sam", _ => null },
            });

        var saves = 0;
        db.BeforeSave = _ => saves++;
        db.Commands.Reset();
        db.Commands.Record = true;
        await db.Reminders().RunAsync(ReminderKind.Overdue);
        db.Commands.Record = false;
        return (db.Commands.Sql.Count(sql => sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)), saves, db.Email.Sent.Count);
    }

    [Fact]
    public async Task TheLastSevenDays_AreTodayAndTheSixBefore_InWorkloadAndTheDigest()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        var svc = _db.Actions();
        var today = _db.Clock.Today;
        foreach (var (title, ago) in new[] { ("Closed six days ago", 6), ("Closed seven days ago", 7) })
        {
            var n = await svc.CreateAsync(new ActionForm { Title = title, Kind = ActionKind.PatchRemediate, TeamId = team, DueDate = today.AddDays(30) });
            var id = (await svc.GetAsync(n))!.Action.Id;
            await svc.SetStatusAsync(id, ActionStatus.Done, ActionOutcome.Remediated, null);
            await using var ctx = _db.Context();
            await ctx.Actions.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ClosedDate, today.AddDays(-ago)));
        }

        (await svc.WorkloadAsync()).Single().ClosedLastWeek.Should().Be(1, "seven days back is the eighth day");
        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(1);
        _db.Email.Sent.Single().Html.Should().Contain("Closed six days ago").And.NotContain("Closed seven days ago");
    }

    [Fact]
    public async Task TheDigest_SaysACancelledActionWasCancelled_NotClosedWithTheOutcomeNone()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        var svc = _db.Actions();
        foreach (var (title, status) in new[] { ("Dropped", ActionStatus.Cancelled), ("Not ours", ActionStatus.NotApplicable) })
        {
            var n = await svc.CreateAsync(new ActionForm { Title = title, Kind = ActionKind.PatchRemediate, TeamId = team, DueDate = _db.Clock.Today.AddDays(30) });
            await svc.SetStatusAsync((await svc.GetAsync(n))!.Action.Id, status, ActionOutcome.None, null);
        }

        (await _db.Reminders().RunAsync(ReminderKind.Digest)).Should().Be(1);

        _db.Email.Sent.Single().Html.Should().Contain("(Cancelled)").And.Contain("(Not applicable)").And.NotContain("(None)");
    }

    [Fact]
    public async Task BriefNotReady_NudgesTheAnalyst_OrTheFallback_AndNotOnceReady()
    {
        // 09:30 local on a Monday, before the 10:30 meeting.
        var monday = new DateTimeOffset(2026, 10, 26, 13, 45, 0, TimeSpan.Zero);
        var clock = new OrgClock(Options.Create(new OrgOptions()), new TestClock(monday));
        var options = new ReminderOptions { BriefNotReady = { Enabled = true, Time = "09:30", Recipients = ["lead@example.org"] } };

        await _db.Reminders(options, clock).RunDueAsync();
        _db.Email.Sent.Single().To.Should().Equal("lead@example.org");
        _db.Email.Sent.Single().Html.Should().Contain("no brief for today");

        await _db.Reminders(options, clock).RunDueAsync();
        _db.Email.Sent.Should().HaveCount(1, "once a day");
    }

    [Fact]
    public async Task RunDue_SkipsScansThatAreOff_OrNotYetDue()
    {
        var team = await _db.Teams().AddAsync("Cyber Defense", null, "defense@example.org");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Late", TeamId = team, DueDate = _db.Clock.Today.AddDays(-5) });
        var early = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 10, 26, 10, 0, 0, TimeSpan.Zero)));   // 06:00 local

        await _db.Reminders(new ReminderOptions(), early).RunDueAsync();
        await _db.Reminders(new ReminderOptions { Overdue = { Enabled = true } }, early).RunDueAsync();

        _db.Email.Sent.Should().BeEmpty("one scan is off, and the other's time hasn't come");
    }

    [Fact]
    public async Task RunNow_IsForAdministrators()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };
        var act = () => _db.Reminders().RunNowAsync(ReminderKind.Digest);
        await act.Should().ThrowAsync<ForbiddenException>();
    }
}
