using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Briefs;
using Tide.Application.Org;
using Tide.Application.Rotation;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

[Trait(Areas.Trait, Areas.Rotation)]
public class RotationServiceTests : IDisposable
{
    private readonly TestDb _db = new(connectionPerContext: true);   // some tests race two approvals

    private const string Me = "S-1-5-21-TEST-1", Robin = "dev:robin", Sam = "dev:sam";

    // Next week and the week after: always in the future, whatever day the tests run.
    private readonly DateOnly _week1, _week2;

    public RotationServiceTests()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        _week1 = RotationService.WeekStart(_db.Clock.Today).AddDays(7);
        _week2 = _week1.AddDays(7);
    }

    public void Dispose() => _db.Dispose();

    // The roster, Test Analyst, Robin and Sam in that order, put straight in the database: no week is set yet (adding them
    // on the page would fill the coming weeks).
    private async Task Roster()
    {
        await _db.Rotation().SaveManagerEmailsAsync("manager@example.org");
        await using var ctx = _db.Context();
        ctx.RotationMembers.AddRange(
            new RotationMember { UserId = Me, DisplayName = "Test Analyst", SortOrder = 0 },
            new RotationMember { UserId = Robin, DisplayName = "Robin", SortOrder = 1 },
            new RotationMember { UserId = Sam, DisplayName = "Sam", SortOrder = 2 });
        ctx.Users.AddRange(
            new AppUser { Sid = Me, DisplayName = "Test Analyst", Email = "me@example.org", RolesCsv = "Analyst", LastSeenUtc = DateTimeOffset.UtcNow },
            new AppUser { Sid = Robin, DisplayName = "Robin", Email = "robin@example.org", RolesCsv = "Analyst", LastSeenUtc = DateTimeOffset.UtcNow });
        await ctx.SaveChangesAsync();
    }

    // A rotation from before the cycle, as an upgrade finds it: the roster in its order, and these weeks (from this one)
    // already set.
    private async Task Upgraded(params string?[] weeks)
    {
        await Roster();
        await using var ctx = _db.Context();
        var names = new Dictionary<string, string> { [Me] = "Test Analyst", [Robin] = "Robin", [Sam] = "Sam" };
        var thisWeek = RotationService.WeekStart(_db.Clock.Today);
        for (var i = 0; i < weeks.Length; i++)
            if (weeks[i] is { } id) ctx.RotationWeeks.Add(new RotationWeek { WeekStart = thisWeek.AddDays(7 * i), AnalystId = id, AnalystName = names[id], UpdatedBy = "x" });
        await ctx.SaveChangesAsync();
    }

    private void As(string id, params AppRole[] roles)
    {
        _db.User.UserId = id;
        _db.User.Roles = roles.Length == 0 ? new HashSet<AppRole> { AppRole.Analyst } : roles.ToHashSet();
    }

    [Fact]
    public async Task SavingTheManagers_AfterAColleagueRemovedOneSince_IsRefused_NotPutBack()
    {
        var r = _db.Rotation();
        await r.SaveManagerEmailsAsync("manager@example.org; deputy@example.org");
        var opened = string.Join(Environment.NewLine, await r.ManagerEmailsAsync());   // the page shows the list

        // Meanwhile a colleague takes the deputy off.
        await r.SaveManagerEmailsAsync("manager@example.org", loaded: string.Join(Environment.NewLine, await r.ManagerEmailsAsync()));

        // The first adds a lead to the list as it was shown: refused, rather than putting the deputy back.
        var save = () => r.SaveManagerEmailsAsync(opened + Environment.NewLine + "lead@example.org", loaded: opened);
        await save.Should().ThrowAsync<Tide.Application.Articles.StaleEditException>();
        (await r.ManagerEmailsAsync()).Should().Equal("manager@example.org");

        // Saving the page unchanged changes nothing; from the list as it is now, the lead is added.
        await r.SaveManagerEmailsAsync(opened, loaded: opened);
        (await r.ManagerEmailsAsync()).Should().Equal("manager@example.org");
        await r.SaveManagerEmailsAsync("manager@example.org\nlead@example.org", loaded: "manager@example.org");
        (await r.ManagerEmailsAsync()).Should().Equal("manager@example.org", "lead@example.org");
    }

    // Who has each of the coming weeks, from this one.
    private async Task<List<string?>> Weeks(RotationService r, int count = 6) =>
        [.. (await r.RotaAsync(RotationService.WeekStart(_db.Clock.Today), count)).Select(w => w.AnalystName)];

    [Fact]
    public async Task KeepFilled_GivesTheComingWeeksRoundTheCycle_InItsOrder()
    {
        await Roster();
        var r = _db.Rotation();

        (await r.KeepFilledAsync()).Should().Be(RotationService.CycleWeeks, "every coming week was empty");

        (await Weeks(r)).Should().Equal("Test Analyst", "Robin", "Sam", "Test Analyst", "Robin", "Sam");
        (await r.KeepFilledAsync()).Should().Be(0, "the weeks already follow the cycle");
    }

    [Fact]
    public async Task AWeekGivenByHand_IsAnException_TheCycleLeavesBe_UntilPutBack()
    {
        await Roster();
        var r = _db.Rotation();
        await r.KeepFilledAsync();

        await r.SetWeekAsync(_week1, Sam);
        var rota = await r.RotaAsync(_week1, 2);
        rota[0].Should().Match<RotaWeek>(w => w.AnalystName == "Sam" && w.IsException && w.CycleName == "Robin");
        rota[1].Should().Match<RotaWeek>(w => w.AnalystName == "Sam" && !w.IsException, "the cycle carries on as it was: Sam's turn is still the week after");

        await r.KeepFilledAsync();
        (await Weeks(r, 3)).Should().Equal("Test Analyst", "Sam", "Sam");

        await r.ResetWeekAsync(_week1);
        (await r.RotaAsync(_week1, 1))[0].Should().Match<RotaWeek>(w => w.AnalystName == "Robin" && !w.IsException);

        await r.SetWeekAsync(_week1, Robin);
        (await r.RotaAsync(_week1, 1))[0].IsException.Should().BeFalse("giving the week to whoever the cycle gives it isn't an exception");
    }

    [Fact]
    public async Task SomeoneJoiningAhead_TakesTheirTurnFromTheirWeek_AndWeeksBeforeStay()
    {
        await Roster();
        var r = _db.Rotation();
        await r.KeepFilledAsync();

        // Dana joins in three weeks' time, after Robin.
        (await r.AddMemberAsync("dev:dana", "Dana", _week1.AddDays(14), after: Robin)).Should().BePositive("a change to the cycle fills the coming weeks itself");

        (await Weeks(r, 7)).Should().Equal("Test Analyst", "Robin", "Sam", "Test Analyst", "Robin", "Dana", "Sam");
        (await r.MembersAsync(activeOnly: true)).Select(m => m.DisplayName).Should().NotContain("Dana", "Dana isn't in the cycle yet");
    }

    [Fact]
    public async Task SomeoneLeaving_TheirWeeksFromThenGoRound_TheirsBeforeAndExceptionsStay()
    {
        await Roster();
        var r = _db.Rotation();
        await r.KeepFilledAsync();
        await r.SetWeekAsync(_week1.AddDays(35), Sam);   // an exception, in Test Analyst's turn

        await r.SetLeavingAsync(Sam, _week2.AddDays(7));
        await r.KeepFilledAsync();

        (await Weeks(r, 7)).Should().Equal("Test Analyst", "Robin", "Sam", "Test Analyst", "Robin", "Test Analyst", "Sam");
        await r.SetLeavingAsync(Sam, null);
        await r.KeepFilledAsync();
        (await Weeks(r, 6)).Should().Equal(new[] { "Test Analyst", "Robin", "Sam", "Test Analyst", "Robin", "Sam" }, "keeping Sam puts Sam's turns back");
    }

    [Fact]
    public async Task Reordering_MovesTheComingWeeks_ButNotThisWeekOrOnesGoneBy()
    {
        await Roster();
        var r = _db.Rotation();
        await r.KeepFilledAsync();

        await r.MoveMemberAsync(Sam, -1);   // Test Analyst, Sam, Robin
        await r.KeepFilledAsync();

        // This week stays Test Analyst's; the cycle carries on after it in the new order.
        (await Weeks(r, 4)).Should().Equal("Test Analyst", "Sam", "Robin", "Test Analyst");

        // A week on, Sam has this week; back in the first order, the cycle carries on after Sam, and the week gone by
        // stays as it was.
        var later = _db.Rotation(Later(days: 0));
        await later.MoveMemberAsync(Sam, 1);   // Test Analyst, Robin, Sam
        await later.KeepFilledAsync();
        (await later.RotaAsync(RotationService.WeekStart(_db.Clock.Today), 4)).Select(w => w.AnalystName)
            .Should().Equal("Test Analyst", "Sam", "Test Analyst", "Robin");
    }

    [Fact]
    public async Task GivingThisWeekByHand_AfterItsAnalystLeft_LeavesTheComingWeeksAsTheyWere()
    {
        await Roster();
        var r = _db.Rotation();
        await r.KeepFilledAsync();
        var lastWeek = _week1.AddDays(-14);
        await using (var ctx = _db.Context())
        {
            ctx.RotationWeeks.Add(new RotationWeek { WeekStart = lastWeek, AnalystId = Sam, AnalystName = "Sam", UpdatedBy = "x" });
            await ctx.SaveChangesAsync();
        }
        await r.SetLeavingAsync(Me, _db.Clock.Today);   // from now: this week stays theirs
        (await Weeks(r, 5)).Should().Equal("Test Analyst", "Robin", "Sam", "Robin", "Sam");

        await r.SetWeekAsync(_db.Clock.Today, Robin);

        (await r.KeepFilledAsync()).Should().Be(0, "an exception doesn't move the cycle");
        (await Weeks(r, 5)).Should().Equal("Robin", "Robin", "Sam", "Robin", "Sam");

        // Given again, to someone else or to the same person, or last week set by hand too: still the cycle's turn it was.
        await r.SetWeekAsync(_db.Clock.Today, Sam);
        await r.SetWeekAsync(_db.Clock.Today, Sam, correctPastDays: true);
        await r.SetWeekAsync(lastWeek, Robin);
        (await r.KeepFilledAsync()).Should().Be(0);
        (await r.RotaAsync(_db.Clock.Today, 1))[0].Should().Match<RotaWeek>(w => w.AnalystName == "Sam" && w.IsException && w.CycleName == "Test Analyst");

        await r.ResetWeekAsync(_db.Clock.Today);
        (await r.KeepFilledAsync()).Should().Be(0);
        (await Weeks(r, 5)).Should().Equal("Test Analyst", "Robin", "Sam", "Robin", "Sam");
    }

    [Fact]
    public async Task GivingThisWeekByHand_AfterAReorder_LeavesTheComingWeeksAsTheyWere()
    {
        await Upgraded(Me);
        var r = _db.Rotation();
        await r.KeepFilledAsync();
        await r.MoveMemberAsync(Me, 1);   // Robin, Test Analyst, Sam: Sam is next after this week
        var coming = (await Weeks(r, 6))[1..];

        await r.SetWeekAsync(_db.Clock.Today, Sam);

        (await r.KeepFilledAsync()).Should().Be(0, "an exception doesn't move the cycle");
        (await Weeks(r, 6))[1..].Should().Equal(coming);
    }

    [Fact]
    public async Task TheFirstFill_KeepsWeeksAlreadySet_AsExceptions()
    {
        // Next week already Sam's, where the cycle would give Robin.
        await Upgraded(null, Sam);
        var r = _db.Rotation();

        await r.KeepFilledAsync();

        (await r.RotaAsync(_week1, 1))[0].Should().Match<RotaWeek>(w => w.AnalystName == "Sam" && w.IsException);
        (await Weeks(r, 3)).Should().Equal("Test Analyst", "Sam", "Sam");
        await r.SetWeekAsync(_week2, Robin);
        await r.ResetWeekAsync(_week2);
        (await r.RotaAsync(_week2, 1))[0].AnalystName.Should().Be("Sam", "later, a week put back goes to the cycle's person");
    }

    [Fact]
    public async Task TheFirstFill_KeepsWeeksSetFurtherAheadThanItFills_AsExceptions()
    {
        // A year filled in the roster's order before the upgrade, with a far week given by hand to Robin in Sam's turn.
        const int far = RotationService.CycleWeeks + 4;
        string[] order = [Me, Robin, Sam];
        var weeks = Enumerable.Range(0, 52).Select(i => order[i % 3]).ToArray();
        weeks[far] = Robin;
        await Upgraded(weeks);

        await _db.Rotation().KeepFilledAsync();

        // Five weeks on, the far week has come within the weeks the cycle fills.
        var later = _db.Rotation(Later(days: 28));
        (await later.KeepFilledAsync()).Should().Be(0, "every week is the cycle's or an exception");
        var rota = await later.RotaAsync(RotationService.WeekStart(_db.Clock.Today), 52);
        rota[far].Should().Match<RotaWeek>(w => w.AnalystName == "Robin" && w.IsException && w.CycleName == "Sam");
        rota.Should().ContainSingle(w => w.IsException, "the far weeks in step with the cycle follow it");
    }

    [Fact]
    public async Task TheCyclesFirstChange_KeepsTheRotaAsItWas_NotAsExceptionsAgainstTheChange()
    {
        await Upgraded(Me, Robin, Sam);
        var r = _db.Rotation();

        // The first change to the cycle: Dana joins after Test Analyst from next week.
        await r.AddMemberAsync("dev:dana", "Dana", _week1, after: Me);
        await r.KeepFilledAsync();

        var rota = await r.RotaAsync(RotationService.WeekStart(_db.Clock.Today), 4);
        rota.Should().NotContain(w => w.IsException, "the weeks set before followed the cycle as it was; the change moves them");
        rota.Select(w => w.AnalystName).Should().Equal("Test Analyst", "Dana", "Robin", "Sam");
    }

    [Fact]
    public async Task SomeoneLeavingBeforeTheyJoin_DoesntJoin_AndAComingWeekCantBeLeftEmpty()
    {
        await Roster();
        var r = _db.Rotation();
        await r.KeepFilledAsync();
        await r.AddMemberAsync("dev:dana", "Dana", _week1.AddDays(28));

        await r.SetLeavingAsync("dev:dana", _week1);

        var dana = (await r.MembersAsync()).Single(m => m.UserId == "dev:dana");
        Enumerable.Range(0, RotationService.CycleWeeks).Should().NotContain(i => dana.InOn(_week1.AddDays(7 * i)), "Dana never joins");
        (await Weeks(r, RotationService.CycleWeeks)).Should().NotContain("Dana");

        var clear = () => r.SetWeekAsync(_week2, null);
        await clear.Should().ThrowAsync<ArgumentException>().WithMessage("The cycle fills every coming week*");
    }

    [Fact]
    public async Task ACoverPartner_MustBeInTheCycleForEveryWeekOfTheDays()
    {
        await Roster();
        var r = _db.Rotation();
        await r.SetLeavingAsync(Robin, _week2);
        As(Me);

        // Robin is in the cycle next week but not the week after: covering both weeks is refused, next week alone isn't.
        var both = () => r.RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week2.AddDays(4) });
        await both.Should().ThrowAsync<ArgumentException>().WithMessage("Robin isn't in the rotation for all of those days*");
    }

    [Fact]
    public async Task ASwap_ThatGivesTheRequesterDaysAfterTheyLeave_IsRefused()
    {
        await Roster();
        var r = _db.Rotation();
        await r.SetWeekAsync(_week1, Sam);
        await r.SetWeekAsync(_week2, Robin);
        await r.SetLeavingAsync(Sam, _week2);
        As(Sam);

        var swap = () => r.RequestAsync(new RotationRequest
        {
            Kind = RotationChangeKind.Swap, PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(4), TakeFrom = _week2, TakeTo = _week2.AddDays(4),
        });
        await swap.Should().ThrowAsync<ArgumentException>().WithMessage("Sam isn't in the rotation for all of the days taken*");

        // Giving days away is still fine: Sam holds them, and Robin is in the cycle.
        await r.RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1 });
    }

    [Theory]
    [InlineData(Robin, "Robin")]   // the partner, who'd take the days given
    [InlineData(Sam, "Sam")]       // the requester, who'd take the days in return
    public async Task Approval_IsRefused_WhenSomeoneWouldTakeDaysAfterTheyLeave_SetSinceTheRequest(string leaver, string name)
    {
        await Roster();
        var r = _db.Rotation();
        // The days the leaver would take are in the second week, whichever side they're on.
        var other = leaver == Sam ? Robin : Sam;
        await r.SetWeekAsync(_week1, leaver);
        await r.SetWeekAsync(_week2, other);
        var (sams, robins) = leaver == Sam ? (_week1, _week2) : (_week2, _week1);
        As(Sam);
        var change = await r.RequestAsync(new RotationRequest
        {
            Kind = RotationChangeKind.Swap, PartnerId = Robin, GiveFrom = sams, GiveTo = sams, TakeFrom = robins, TakeTo = robins,
        });

        As(Me, AppRole.Admin);
        await r.SetLeavingAsync(leaver, _week2);
        await r.SetWeekAsync(_week2, other);   // still theirs, whatever the cycle moved
        As(Robin);
        var approve = () => _db.Rotation().ApproveAsync(change.Id);
        await approve.Should().ThrowAsync<InvalidOperationException>().WithMessage($"{name} isn't in the rotation for all of the days they'd take*");
        await _db.Rotation().DeclineAsync(change.Id);
    }

    [Fact]
    public void Plan_PassesByWhoeverIsntInTheCycleThatWeek_AndGivesNobodyWhenNoOneIs()
    {
        var monday = new DateOnly(2027, 1, 4);
        var order = new List<RotationMember>
        {
            new() { UserId = "a", DisplayName = "A" },
            new() { UserId = "b", DisplayName = "B", JoinsOn = monday.AddDays(14) },
            new() { UserId = "c", DisplayName = "C", LeavesOn = monday.AddDays(7) },
        };

        RotationService.Plan(order, "a", monday, 4).Select(m => m?.UserId).Should().Equal("c", "a", "b", "a");
        RotationService.Plan(order, null, monday, 1).Select(m => m?.UserId).Should().Equal(new[] { "a" }, "with no week before, the cycle starts at its start");
        RotationService.Plan([new() { UserId = "x", LeavesOn = monday }], "x", monday, 2).Select(m => m?.UserId).Should().Equal(null, null);
    }

    [Fact]
    public async Task Cover_IsApprovedByThePartnerOnly_ThenTheDaysMove_AndTheManagerIsTold()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);

        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(2), Note = "Conference" });

        _db.Email.Sent.Single().To.Should().Equal("robin@example.org");
        _db.Email.Sent.Single().Html.Should().Contain("Robin covers Test Analyst").And.Contain("Conference");
        var selfApprove = () => _db.Rotation().ApproveAsync(change.Id);
        await selfApprove.Should().ThrowAsync<ForbiddenException>("only the colleague taking the days on approves");

        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id, "Happy to");

        var days = await _db.Rotation().CalendarAsync(_week1, _week1.AddDays(4));
        days.Select(d => d.AnalystName).Should().Equal("Robin", "Robin", "Robin", "Test Analyst", "Test Analyst");
        days[0].IsChanged.Should().BeTrue();
        days[0].RegularName.Should().Be("Test Analyst");
        _db.Email.Sent.Should().Contain(m => m.To.Contains("manager@example.org") && m.Subject.Contains("Robin covers Test Analyst"));
        _db.Email.Sent.Should().Contain(m => m.To.Contains("me@example.org") && m.Html.Contains("Happy to"));
    }

    [Fact]
    public async Task ACover_CantBeApprovedBySomeoneWhoCanNoLongerPresent_OnlyDeclined()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(2) });

        // Robin was moved to a read-only role since.
        As(Robin, AppRole.Viewer);
        await FluentActions.Invoking(() => _db.Rotation().ApproveAsync(change.Id)).Should().ThrowAsync<ForbiddenException>().WithMessage("*decline it*");
        (await _db.Rotation().CalendarAsync(_week1, _week1.AddDays(4))).Should().OnlyContain(d => d.AnalystId == Me);

        await _db.Rotation().DeclineAsync(change.Id);
        (await _db.Rotation().ChangesAsync()).Single().Status.Should().Be(RotationChangeStatus.Declined);
    }

    [Fact]
    public async Task ASwap_CantBeApprovedOnceTheRequesterCanNoLongerPresent_ButTheirDaysCanStillBeCovered()
    {
        await Roster();
        var r = _db.Rotation();
        await r.SetWeekAsync(_week1, Me);
        await r.SetWeekAsync(_week2, Robin);
        As(Me);
        var swap = await _db.Rotation().RequestAsync(new RotationRequest
        {
            Kind = RotationChangeKind.Swap, PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(1), TakeFrom = _week2, TakeTo = _week2.AddDays(1),
        });
        var cover = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1.AddDays(2), GiveTo = _week1.AddDays(2) });

        // The requester was moved to a read-only role since, and has signed in with it.
        await using (var ctx = _db.Context())
        {
            (await ctx.Users.SingleAsync(u => u.Sid == Me)).RolesCsv = "Viewer";
            await ctx.SaveChangesAsync();
        }
        As(Robin);
        await FluentActions.Invoking(() => _db.Rotation().ApproveAsync(swap.Id)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Test Analyst's role can't present briefs any more*Decline it*");
        (await _db.Rotation().CalendarAsync(_week2, _week2.AddDays(4))).Should().OnlyContain(d => d.AnalystId == Robin, "the partner keeps the days");

        // A cover gives the requester no days, so it can still be approved.
        await _db.Rotation().ApproveAsync(cover.Id);
        (await _db.Rotation().CalendarAsync(_week1.AddDays(2), _week1.AddDays(2))).Should().OnlyContain(d => d.AnalystId == Robin);
    }

    [Fact]
    public async Task Swap_WholeWeeks_TradesEveryDay()
    {
        await Roster();
        var r = _db.Rotation();
        await r.SetWeekAsync(_week1, Me);
        await r.SetWeekAsync(_week2, Robin);
        As(Me);

        var change = await _db.Rotation().RequestAsync(new RotationRequest
        {
            Kind = RotationChangeKind.Swap, PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(4), TakeFrom = _week2, TakeTo = _week2.AddDays(4),
        });
        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id);

        var days = await _db.Rotation().CalendarAsync(_week1, _week2.AddDays(4));
        days.Take(5).Should().OnlyContain(d => d.AnalystId == Robin);
        days.Skip(5).Should().OnlyContain(d => d.AnalystId == Me);
    }

    [Fact]
    public async Task Request_MustBeForDaysYouHave_InTheFuture_AndWithinTheLimit()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);
        As(Me);
        var notMine = () => _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Sam, GiveFrom = _week1, GiveTo = _week1 });
        await notMine.Should().ThrowAsync<InvalidOperationException>().WithMessage("Test Analyst isn't presenting*");

        var past = () => _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Sam, GiveFrom = _db.Clock.Today.AddDays(-7), GiveTo = _db.Clock.Today.AddDays(-7) });
        await past.Should().ThrowAsync<ArgumentException>().WithMessage("*past*");

        var tooLong = () => _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Sam, GiveFrom = _week1, GiveTo = _week1.AddDays(40) });
        await tooLong.Should().ThrowAsync<ArgumentException>().WithMessage("*at most*");

        var forSomeoneElse = () => _db.Rotation().RequestAsync(new RotationRequest { RequesterId = Robin, PartnerId = Sam, GiveFrom = _week1, GiveTo = _week1 });
        await forSomeoneElse.Should().ThrowAsync<ForbiddenException>("only an administrator arranges cover for someone else");
    }

    [Fact]
    public async Task AnAdministrator_ArrangesCover_StillApprovedByTheColleague_AndCanUndoIt()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);

        var change = await _db.Rotation().RequestAsync(new RotationRequest { RequesterId = Robin, PartnerId = Sam, GiveFrom = _week1, GiveTo = _week1 });
        change.CreatedByName.Should().Be("Test Analyst");
        change.RequesterName.Should().Be("Robin");

        As(Sam);
        await _db.Rotation().ApproveAsync(change.Id);
        (await _db.Rotation().PresenterAsync(_week1))!.Value.Name.Should().Be("Sam");

        As(Me, AppRole.Admin);
        await _db.Rotation().CancelAsync(change.Id);
        (await _db.Rotation().PresenterAsync(_week1))!.Value.Name.Should().Be("Robin", "undoing it gives the day back to the rota");
    }

    [Fact]
    public async Task Undo_AChangeLayeredOnAnEarlierOne_GivesTheDayBackToTheEarlierChange_NotTheRota()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Sam);
        // Robin covers Sam's Monday, then gives that Monday on to me.
        var first = await _db.Rotation().RequestAsync(new RotationRequest { RequesterId = Sam, PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1 });
        As(Robin);
        await _db.Rotation().ApproveAsync(first.Id);
        var second = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Me, GiveFrom = _week1, GiveTo = _week1 });
        As(Me);
        await _db.Rotation().ApproveAsync(second.Id);
        (await _db.Rotation().PresenterAsync(_week1))!.Value.Name.Should().Be("Test Analyst");

        As(Me, AppRole.Admin);
        await _db.Rotation().CancelAsync(second.Id);

        (await _db.Rotation().PresenterAsync(_week1))!.Value.Name.Should().Be("Robin", "the first change still stands");
        await _db.Rotation().CancelAsync(first.Id);
        (await _db.Rotation().PresenterAsync(_week1))!.Value.Name.Should().Be("Sam", "with both undone, the rota");
    }

    [Fact]
    public async Task Undo_OfAChangePartlyPast_GivesBackOnlyTheDaysToCome()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(4) });
        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id);

        var wednesday = Later(days: 2);
        As(Me, AppRole.Admin);
        await _db.Rotation(wednesday).CancelAsync(change.Id);

        var days = await _db.Rotation(wednesday).CalendarAsync(_week1, _week1.AddDays(4));
        // Monday and Tuesday were Robin's to present; only the days to come go back.
        days.Select(d => d.AnalystId).Should().Equal(Robin, Robin, Me, Me, Me);
    }

    [Fact]
    public async Task Undo_OfAChangeWhoseDaysAllPassed_IsRefused_AsThePageDoesNotOfferIt()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(1) });
        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id);

        As(Me, AppRole.Admin);
        var tooLate = () => _db.Rotation(Later(days: 9)).CancelAsync(change.Id);
        await tooLate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*nothing to undo*");
        (await _db.Rotation(Later(days: 9)).CalendarAsync(_week1, _week1)).Single().AnalystId.Should().Be(Robin);
    }

    [Fact]
    public async Task Approval_OfTwoRequestsForTheSameDay_AtTheSameMoment_LetsOnlyOneThrough()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var toRobin = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1 });
        var toSam = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Sam, GiveFrom = _week1, GiveTo = _week1 });
        RotationService As2(string id) => new(_db, new FakeUser(AppRole.Analyst) { UserId = id }, _db.Clock, _db.Email,
            Microsoft.Extensions.Options.Options.Create(new Tide.Application.Distribution.AppOptions()));

        var results = await Task.WhenAll(
            Try(() => As2(Robin).ApproveAsync(toRobin.Id)),
            Try(() => As2(Sam).ApproveAsync(toSam.Id)));

        results.Count(ok => ok).Should().Be(1, "once one is approved, the requester no longer holds the day");
        await using var ctx = _db.Context();
        (await ctx.RotationChanges.CountAsync(c => c.Status == RotationChangeStatus.Approved)).Should().Be(1);

        static async Task<bool> Try(Func<Task> approve)
        {
            try { await approve(); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    [Fact]
    public async Task Approval_IsRefused_WhenTheDaysChangedHandsMeanwhile()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1 });

        As(Me, AppRole.Admin);
        await _db.Rotation().SetWeekAsync(_week1, Sam);
        As(Robin);
        var approve = () => _db.Rotation().ApproveAsync(change.Id);
        await approve.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ApprovedLate_OnlyTheDaysStillToCome_ChangeHands()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(4) });

        var wednesday = Later(days: 2);
        As(Robin);
        await _db.Rotation(wednesday).ApproveAsync(change.Id);

        var days = await _db.Rotation(wednesday).CalendarAsync(_week1, _week1.AddDays(4));
        days.Select(d => d.AnalystName).Should().Equal("Test Analyst", "Test Analyst", "Robin", "Robin", "Robin");
        await using var ctx = _db.Context();
        var saved = await ctx.RotationChanges.SingleAsync(c => c.Id == change.Id);
        (saved.GiveFrom, saved.GiveTo).Should().Be((_week1.AddDays(2), _week1.AddDays(4)), "the request is narrowed to what moved");
    }

    [Fact]
    public async Task ApprovedLate_WithEveryDayPast_IsRefused_AndCanBeDeclined()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1.AddDays(1) });

        As(Robin);
        var approve = () => _db.Rotation(Later()).ApproveAsync(change.Id);
        await approve.Should().ThrowAsync<InvalidOperationException>().WithMessage("*passed*nothing to hand over*");
        await _db.Rotation(Later()).DeclineAsync(change.Id);
        (await _db.Rotation(Later()).CalendarAsync(_week1, _week1)).Single().AnalystName.Should().Be("Test Analyst");
    }

    [Fact]
    public async Task ASwapApprovedLate_TradesTheDaysToComeOnBothSides_ButNotOneSideAlone()
    {
        await Roster();
        var r = _db.Rotation();
        await r.SetWeekAsync(_week1, Me);
        await r.SetWeekAsync(_week2, Robin);
        As(Me);
        var swap = new RotationRequest { Kind = RotationChangeKind.Swap, PartnerId = Robin, GiveFrom = _week1.AddDays(3), GiveTo = _week1.AddDays(4), TakeFrom = _week2, TakeTo = _week2.AddDays(1) };
        var partly = await _db.Rotation().RequestAsync(swap);
        var gone = await _db.Rotation().RequestAsync(new RotationRequest
        {
            Kind = RotationChangeKind.Swap, PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1, TakeFrom = _week2.AddDays(4), TakeTo = _week2.AddDays(4),
        });

        var friday = Later(days: 4);
        As(Robin);
        var oneSided = () => _db.Rotation(friday).ApproveAsync(gone.Id);
        await oneSided.Should().ThrowAsync<InvalidOperationException>().WithMessage("*can't be a swap*");

        await _db.Rotation(friday).ApproveAsync(partly.Id);
        var days = await _db.Rotation(friday).CalendarAsync(_week1.AddDays(3), _week2.AddDays(1));
        days.Select(d => d.AnalystId).Should().Equal(Me, Robin, Me, Me);
    }

    [Fact]
    public async Task Decline_AndWithdraw_LeaveTheRotaAlone()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Me);
        As(Me);
        var a = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1, GiveTo = _week1 });
        var b = await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Robin, GiveFrom = _week1.AddDays(1), GiveTo = _week1.AddDays(1) });
        await _db.Rotation().CancelAsync(b.Id);
        As(Robin);
        await _db.Rotation().DeclineAsync(a.Id, "Away myself");

        (await _db.Rotation().CalendarAsync(_week1, _week1.AddDays(4))).Should().OnlyContain(d => d.AnalystId == Me);
        _db.Email.Sent.Should().Contain(m => m.To.Contains("me@example.org") && m.Subject.Contains("declined"));
        var statuses = (await _db.Rotation().ChangesAsync()).Select(c => c.Status);
        statuses.Should().BeEquivalentTo([RotationChangeStatus.Declined, RotationChangeStatus.Cancelled]);
    }

    [Fact]
    public async Task Upcoming_ShowsMyRuns_AndWhatWaitsForMe()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);
        await _db.Rotation().SetWeekAsync(_week2, Me);
        As(Robin);
        await _db.Rotation().RequestAsync(new RotationRequest { PartnerId = Me, GiveFrom = _week1, GiveTo = _week1 });

        As(Me);
        var up = await _db.Rotation().UpcomingAsync();
        up.MyRuns.Single().Should().Be(new RotationRun(Me, "Test Analyst", _week2, _week2.AddDays(4)));
        up.ToApprove.Single().RequesterName.Should().Be("Robin");
        (await _db.Rotation().MyCalendarAsync()).Should().Contain($"DTSTART;VALUE=DATE:{_week2:yyyyMMdd}");
    }

    [Fact]
    public async Task TheCalendarFile_DownloadedAgainMidWeek_GivesEachRunWholeAsTheSameEvent()
    {
        // Cut at a week ago and six months ahead, a run was a different event, by its dates, each day it was downloaded.
        await Roster();
        var monday = new DateOnly(2026, 6, 8);
        await using (var ctx = _db.Context())
        {
            foreach (var (weeks, id, name) in new[] { (0, Me, "Test Analyst"), (1, Robin, "Robin"), (27, Me, "Test Analyst") })
                ctx.RotationWeeks.Add(new RotationWeek { WeekStart = monday.AddDays(7 * weeks), AnalystId = id, AnalystName = name, UpdatedBy = "x" });
            await ctx.SaveChangesAsync();
        }
        async Task<List<string>> Events(DateOnly today)
        {
            var clock = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(today.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero)));
            return (await _db.Rotation(clock).MyCalendarAsync()).Split("\r\n").Where(l => l.StartsWith("UID:", StringComparison.Ordinal)).ToList();
        }
        string[] both = ["UID:tide-brief-20260608-20260612@tide", "UID:tide-brief-20261214-20261218@tide"];

        (await Events(monday.AddDays(9))).Should().Equal(both, "a Wednesday: last week's run, and one six months on, are whole");
        (await Events(monday.AddDays(10))).Should().Equal(both, "and the same events the day after");
        (await Events(monday.AddDays(11))).Should().Contain(both[0], "it ended a week ago");
        (await Events(monday.AddDays(12))).Should().Equal([both[1]], "it ended longer ago");
    }

    [Fact]
    public async Task TheBrief_IsStartedForWhoeverIsPresenting()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);
        var brief = await _db.Briefs().GetOrStartAsync(_week1.AddDays(1));
        brief.AnalystName.Should().Be("Robin");
    }

    [Fact]
    public async Task ABriefStartedOnAWeekNobodyHad_PassesToWhoeverTheWeekIsGivenOrFilledWith()
    {
        await Roster();
        var r = _db.Rotation();
        var tuesday = _week1.AddDays(1);
        (await _db.Briefs().GetOrStartAsync(tuesday)).AnalystName.Should().Be("Test Analyst", "nobody has the week, so whoever started it");
        await r.SetWeekAsync(_week1, Robin);
        (await r.PresenterAsync(tuesday))!.Value.Name.Should().Be("Robin");
        (await _db.Briefs().GetAsync(tuesday))!.AnalystName.Should().Be("Robin", "the week was given to Robin");

        var nextTuesday = _week2.AddDays(1);
        (await _db.Briefs().GetOrStartAsync(nextTuesday)).AnalystName.Should().Be("Test Analyst");
        await r.KeepFilledAsync();   // the cycle gives Sam the week after Robin's
        (await r.PresenterAsync(nextTuesday))!.Value.Name.Should().Be("Sam");
        (await _db.Briefs().GetAsync(nextTuesday))!.AnalystName.Should().Be("Sam", "filling the week gives it to Sam");
    }

    [Fact]
    public async Task ABriefStartedEarly_FollowsACoverApprovedLater_UnlessItsPresenterWasSetByHand()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Sam);
        var tuesday = _week1.AddDays(1);
        var wednesday = _week1.AddDays(2);
        (await _db.Briefs().GetOrStartAsync(tuesday)).AnalystName.Should().Be("Sam", "carry-over starts tomorrow's brief early");
        var byHand = await _db.Briefs().GetOrStartAsync(wednesday);
        await _db.Briefs().SetDetailsAsync(byHand.Id, Me, "Test Analyst", null);

        var change = await _db.Rotation().RequestAsync(new RotationRequest { RequesterId = Sam, PartnerId = Robin, GiveFrom = tuesday, GiveTo = wednesday });
        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id);

        var brief = (await _db.Briefs().GetAsync(tuesday))!;
        brief.AnalystId.Should().Be(Robin);
        brief.AnalystName.Should().Be("Robin", "the emails say who presents it now");
        (await _db.Briefs().GetAsync(wednesday))!.AnalystName.Should().Be("Test Analyst", "a presenter set by hand is kept");

        var local = tuesday.ToDateTime(new TimeOnly(9, 45));
        var morning = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(local, _db.Clock.Zone.GetUtcOffset(local))));
        await _db.Reminders(new ReminderOptions { BriefNotReady = { Enabled = true, Time = "09:30", Recipients = ["lead@example.org"] } }, morning).RunDueAsync();
        _db.Email.Sent[^1].To.Should().Equal(["robin@example.org"], "the \"not ready\" reminder goes to whoever presents it now");

        As(Me, AppRole.Admin);
        await _db.Rotation().CancelAsync(change.Id);
        (await _db.Briefs().GetAsync(tuesday))!.AnalystName.Should().Be("Sam", "undone, the day and its brief go back to the rota");
        await _db.Rotation().SetWeekAsync(_week1, Me);
        (await _db.Briefs().GetAsync(tuesday))!.AnalystName.Should().Be("Test Analyst", "and follow the rota when the week changes hands");
    }

    [Fact]
    public async Task ACoverApprovedWhileTheMeetingRuns_KeepsWhoIsPresentingIt()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Sam);
        var tuesday = _week1.AddDays(1);
        var id = (await _db.Briefs().GetOrStartAsync(tuesday)).Id;
        await using (var ctx = _db.Context())
            await ctx.Briefs.Where(b => b.Id == id).ExecuteUpdateAsync(u => u.SetProperty(b => b.PresentedByName, "Carol"));
        _db.Live = new InMeeting(id);
        var change = await _db.Rotation().RequestAsync(new RotationRequest { RequesterId = Sam, PartnerId = Robin, GiveFrom = tuesday, GiveTo = tuesday });

        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id);

        var brief = (await _db.Briefs().GetAsync(tuesday))!;
        (brief.AnalystId, BriefService.PresentedBy(brief)).Should().Be((Robin, "Carol"), "she's running it, though the day is Robin's now");
    }

    [Fact]
    public async Task ABriefWhoseMeetingWasStartedByMistake_NamesWhoeverTheRotaHandsItsDayTo_NotItsStarter()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Sam);
        var tuesday = _week1.AddDays(1);
        var id = (await _db.Briefs().GetOrStartAsync(tuesday)).Id;
        // Present mode started and left: what RecordPresentersAsync keeps of it.
        async Task StartedAndLeftBy(string name)
        {
            await using var ctx = _db.Context();
            (await ctx.Briefs.SingleAsync(b => b.Id == id)).PresentedByName = name;
            await ctx.SaveChangesAsync();
        }
        async Task<string> PresentedBy() => BriefService.PresentedBy((await _db.Briefs().GetAsync(tuesday))!);

        await StartedAndLeftBy("Sam");
        var change = await _db.Rotation().RequestAsync(new RotationRequest { RequesterId = Sam, PartnerId = Robin, GiveFrom = tuesday, GiveTo = tuesday });
        As(Robin);
        await _db.Rotation().ApproveAsync(change.Id);
        (await PresentedBy()).Should().Be("Robin", "Robin covers the day");
        (await _db.Rotation().PresenterOfAsync((await _db.Briefs().GetAsync(tuesday))!)).Name.Should().Be("Robin", "so no cover back to Sam is offered");

        await StartedAndLeftBy("Robin");
        As(Me, AppRole.Admin);
        await _db.Rotation().CancelAsync(change.Id);
        (await PresentedBy()).Should().Be("Sam", "the cover was undone");

        await StartedAndLeftBy("Sam");
        await _db.Rotation().SetWeekAsync(_week1, Me);
        (await PresentedBy()).Should().Be("Test Analyst", "the week was given to someone else");
    }

    // A clock some days after week one: week one is in the past.
    private OrgClock Later(int days = 9, int hour = 15)
    {
        var clock = _db.Clock;
        var local = _week1.AddDays(days).ToDateTime(new TimeOnly(hour, 0));
        return new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(local, clock.Zone.GetUtcOffset(local))));
    }

    [Fact]
    public async Task APastDaysBrief_IsPresentedByWhoeverWritesItUp_AndTheCoverCanBeRecorded()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);
        var later = Later();
        var friday = _week1.AddDays(4);
        As(Sam);
        _db.User.DisplayName = "Sam";

        var brief = await new BriefService(_db, _db.User, later, _db.Rotation(later)).GetOrStartAsync(friday);
        brief.AnalystName.Should().Be("Sam", "the rota says Robin, but Sam is writing up the day after the fact");

        var change = await _db.Rotation(later).RecordPastCoverAsync(friday);
        change!.Status.Should().Be(RotationChangeStatus.Approved);
        (change.RequesterName, change.PartnerName).Should().Be(("Robin", "Sam"));
        (await _db.Rotation(later).CalendarAsync(friday, friday)).Single().AnalystName.Should().Be("Sam");
        _db.Email.Sent.Should().Contain(e => e.To.Contains("manager@example.org")).And.Contain(e => e.To.Contains("robin@example.org"));
        (await _db.Rotation(later).RecordPastCoverAsync(friday)).Should().BeNull("it's already recorded");

        var future = () => _db.Rotation(later).RecordPastCoverAsync(later.Today.AddDays(1));
        await future.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task APastDaysCover_IsRecordedForWhoeverRanItsMeeting_NotTheBriefsNamedPresenter()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);
        var later = Later();
        var (tuesday, wednesday) = (_week1.AddDays(1), _week1.AddDays(2));
        As(Robin);
        _db.User.DisplayName = "Robin";
        var briefs = new BriefService(_db, _db.User, later, _db.Rotation(later));
        await briefs.GetOrStartAsync(tuesday);   // started naming the rota's analyst, as a carry-over does
        await briefs.GetOrStartAsync(wednesday);
        await using (var ctx = _db.Context())
        {
            // Sam ran both days' live meetings; Wednesday's brief had been set by hand to name Test Analyst.
            foreach (var b in await ctx.Briefs.Where(b => b.BriefDate == tuesday || b.BriefDate == wednesday).ToListAsync())
                (b.Status, b.PresentedByName) = (BriefStatus.Presented, "Sam");
            var wed = await ctx.Briefs.SingleAsync(b => b.BriefDate == wednesday);
            (wed.AnalystId, wed.AnalystName) = (Me, "Test Analyst");
            await ctx.SaveChangesAsync();
        }

        As(Sam);
        _db.User.DisplayName = "Sam";
        var brief = (await briefs.GetAsync(tuesday))!;
        (await _db.Rotation(later).PresenterOfAsync(brief)).Should().Be((Sam, "Sam"), "the brief page offers the cover for whoever presented");
        var change = await _db.Rotation(later).RecordPastCoverAsync(tuesday);
        (change!.RequesterName, change.PartnerName).Should().Be(("Robin", "Sam"), "Sam presented the day, though the brief names Robin");
        (await _db.Rotation(later).RecordPastCoverAsync(wednesday))!.PartnerId.Should().Be(Sam, "the one who presented, not the brief's named presenter");
        (await _db.Rotation(later).CalendarAsync(tuesday, wednesday)).Select(d => d.AnalystName).Should().Equal("Sam", "Sam");
    }

    [Fact]
    public async Task RecordingAPastCover_IsForThePeopleInvolved_OrAnAdministrator()
    {
        await Roster();
        await _db.Rotation().SetWeekAsync(_week1, Robin);
        var later = Later();
        As(Sam);
        await new BriefService(_db, _db.User, later, _db.Rotation(later)).GetOrStartAsync(_week1);

        As(Me);
        var act = () => _db.Rotation(later).RecordPastCoverAsync(_week1);
        await act.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task EndingAPastDaysMeeting_RecordsBothWhenItWasHeld_AndWhenItWasRecorded()
    {
        var later = Later();
        var briefs = new BriefService(_db, _db.User, later, _db.Rotation(later));
        var tuesday = await briefs.GetOrStartAsync(_week1.AddDays(1));
        var wednesday = await briefs.GetOrStartAsync(_week1.AddDays(2));

        await briefs.MarkPresentedAsync(tuesday.Id);
        var chosen = later.MeetingStart(_week1.AddDays(2)).AddMinutes(45);
        await briefs.MarkPresentedAsync(wednesday.Id, chosen);

        var t = (await briefs.GetAsync(_week1.AddDays(1)))!;
        t.MeetingHeldAtUtc.Should().Be(later.MeetingStart(_week1.AddDays(1)), "a past day's meeting defaults to that day's meeting time");
        t.PresentedAtUtc.Should().Be(later.Now);
        (await briefs.GetAsync(_week1.AddDays(2)))!.MeetingHeldAtUtc.Should().Be(chosen);

        var thursday = await briefs.GetOrStartAsync(_week1.AddDays(3));
        var early = () => briefs.MarkPresentedAsync(thursday.Id, later.MeetingStart(_week1.AddDays(2)));
        await early.Should().ThrowAsync<ArgumentException>().WithMessage("*before the brief's day*");
        var ahead = () => briefs.MarkPresentedAsync(thursday.Id, later.Now.AddDays(1));
        await ahead.Should().ThrowAsync<ArgumentException>().WithMessage("*future*");
    }

    [Fact]
    public async Task PresentingReminder_GoesTheBusinessDayBefore_Once_AndNotToSomeoneAlreadyOn()
    {
        await Roster();
        await using (var ctx = _db.Context())
        {
            ctx.RotationWeeks.AddRange(
                new RotationWeek { WeekStart = new DateOnly(2026, 10, 26), AnalystId = Me, AnalystName = "Test Analyst" },
                new RotationWeek { WeekStart = new DateOnly(2026, 11, 2), AnalystId = Robin, AnalystName = "Robin" });
            await ctx.SaveChangesAsync();
        }
        OrgClock At(int month, int day) => new(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, month, day, 14, 0, 0, TimeSpan.Zero)));
        var options = new ReminderOptions { Presenting = { Enabled = true } };

        await _db.Reminders(options, At(10, 29)).RunDueAsync();
        _db.Email.Sent.Should().BeEmpty("Thursday's next business day is still Test Analyst's");

        await _db.Reminders(options, At(10, 30)).RunDueAsync();
        await _db.Reminders(options, At(10, 30)).RunDueAsync();
        var mail = _db.Email.Sent.Single();
        mail.To.Should().Equal("robin@example.org");
        mail.Subject.Should().Contain("presenting the brief from Mon Nov 2");
    }

    [Fact]
    public async Task BriefNotReady_GoesToWhoeverIsPresenting_WhenThereIsNoBriefYet()
    {
        await Roster();
        await using (var ctx = _db.Context())
        {
            ctx.RotationWeeks.Add(new RotationWeek { WeekStart = new DateOnly(2026, 10, 26), AnalystId = Robin, AnalystName = "Robin" });
            await ctx.SaveChangesAsync();
        }
        var monday = new OrgClock(Options.Create(new OrgOptions()), new TestClock(new DateTimeOffset(2026, 10, 26, 14, 0, 0, TimeSpan.Zero)));

        await _db.Reminders(new ReminderOptions { BriefNotReady = { Enabled = true, Time = "09:30", Recipients = ["lead@example.org"] } }, monday).RunDueAsync();

        _db.Email.Sent.Single().To.Should().Equal("robin@example.org");
    }
}
