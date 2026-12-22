using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Settings;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages.Admin;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The meeting's open actions review (Org:OpenActionsReview): after Actions that need review, every other open action,
/// ten to a slide, soonest due first, an external team's left out; never, at every meeting or on chosen weekdays; the
/// presenter records what the room says of each, and can skip it for one meeting.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public partial class PresentActionsReviewTests
{
    private const string RollTable = "<table class=\"tide-slide-open tide-slide-roll\"";

    private async Task SetRoll(string value)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        await scope.ServiceProvider.GetRequiredService<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?>
        {
            [OperationalSettings.OpenActionsReview] = value,
        });
    }

    private async Task<IReadOnlyList<OutstandingAction>> Roll(DateOnly day)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var actions = scope.ServiceProvider.GetRequiredService<ActionService>();
        var review = await actions.MeetingActionsAsync(day, TlpLevel.AmberStrict);
        return await actions.MeetingRollAsync(day, TlpLevel.AmberStrict, [.. review.Rows.Select(o => o.Row.Id)]);
    }

    [Fact]
    public async Task TheRest_SoonestDueFirst_P1FirstWithinADay_NoDueDateLast_WithoutThoseThatNeedReview_OrAnExternalTeams()
    {
        var (day, _, team) = await Brief(81, "Roll order");
        Guid outside;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            outside = await scope.ServiceProvider.GetRequiredService<TeamService>().AddExternalAsync("Roll hosting provider", "noc@roll.example", confirmOutside: true);
        try
        {
            await Action(team, "Roll overdue", ActionStatus.Open, day, due: Back(day, 1));
            await Action(team, "Roll no due", ActionStatus.InProgress, day);
            await Action(team, "Roll later", ActionStatus.Open, day, due: day.AddDays(9));
            await Action(team, "Roll soon P2", ActionStatus.Blocked, day, due: day.AddDays(2), priority: Priority.P2);
            await Action(team, "Roll soon P1", ActionStatus.Tracking, day, due: day.AddDays(2), priority: Priority.P1);
            await Action(outside, "Roll external", ActionStatus.Open, day, due: day.AddDays(3), held: false);
            var closed = await Action(team, "Roll closed", ActionStatus.Open, day, due: day.AddDays(1));
            await using (var scope = SignedIn(app, SignIn.Analyst))
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Actions.Where(a => a.Number == closed)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, ActionStatus.Cancelled));

            var roll = await Roll(day);
            // This app's own sample actions are open too; this test's are those named Roll.
            var mine = roll.Where(o => o.Row.Title.StartsWith("Roll ", StringComparison.Ordinal)).ToList();
            mine.Select(o => o.Row.Title).Should().Equal(["Roll soon P1", "Roll soon P2", "Roll later", "Roll no due"],
                "the overdue one is on Actions that need review; the external and the closed aren't listed");
            mine.Should().OnlyContain(o => o.LastUpdate != null && o.QuietDays == 0);
            roll[^1].Row.Title.Should().Be("Roll no due", "no due date comes last");
        }
        finally { await Retire(); }
    }

    [Fact]
    public async Task OffByDefault_AtEveryMeeting_TenToASlide_AfterActionsThatNeedReview()
    {
        var (day, _, team) = await Brief(82, "Roll pages");
        try
        {
            await Action(team, "Roll late one", ActionStatus.Open, day, due: Back(day, 2));
            for (var i = 1; i <= 12; i++) await Action(team, $"Roll page item {i:00}", ActionStatus.Open, day, due: day.AddDays(i));

            await using (var off = await Open(app, day))
                foreach (var html in await LeadSlides(off)) html.Should().NotContain(RollTable, "off until an administrator turns it on");

            await SetRoll(OpenActionsRoll.EveryValue);
            await using var pat = await Open(app, day);
            // This app's own sample actions are open too, due later than these: they follow them.
            var all = (await Roll(day)).Count;
            var count = Tide.Application.Content.Words.Pages(all, OpenActionsRoll.PageSize);
            all.Should().BeGreaterThanOrEqualTo(12);
            var title = await pat.Html();
            title.Should().Contain($"After the articles: 1 action that needs review and {all} other open actions.");
            var slides = await LeadSlides(pat);
            var review = slides.FindIndex(h => h.Contains(Table, StringComparison.Ordinal));
            var pages = slides.Select((h, i) => (h, i)).Where(x => x.h.Contains(RollTable, StringComparison.Ordinal)).ToList();
            pages.Select(p => p.i).Should().Equal(Enumerable.Range(review + 1, count), "ten to a slide, straight after Actions that need review");
            slides[review + count + 1].Should().Contain("That's the brief", "then the wrap-up");
            pages[0].h.Should().Contain($"1 of {count}").And.Contain("Roll page item 01").And.Contain("Roll page item 10").And.NotContain("Roll page item 11")
                .And.NotContain("Roll late one");
            pages[1].h.Should().Contain($"2 of {count}").And.Contain("Roll page item 11").And.Contain("Roll page item 12")
                .And.Contain($"{all} open actions, soonest due first.");
            title.Should().Contain($"title=\"Open actions (1 of {count})\"").And.Contain($"title=\"Open actions (2 of {count})\"");
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task OnChosenDays_OnlyThoseDaysMeetingsHaveIt()
    {
        var (day, _, team) = await Brief(83, "Roll days");
        try
        {
            await Action(team, "Roll day item", ActionStatus.Open, day, due: day.AddDays(4));
            var other = OpenActionsRoll.Week.First(d => d != day.DayOfWeek);
            await SetRoll(other.ToString());
            await using (var not = await Open(app, day))
                foreach (var html in await LeadSlides(not)) html.Should().NotContain(RollTable);

            await SetRoll($"{other},{day.DayOfWeek}");
            await using var pat = await Open(app, day);
            (await LeadSlides(pat)).Should().Contain(h => h.Contains(RollTable, StringComparison.Ordinal) && h.Contains("Roll day item"));
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task ThePresenter_MarksOneReviewed_ItsHistorySaysSo_AndOnlyThePresenterHasTheButtons()
    {
        var (day, _, team) = await Brief(84, "Roll reviewed");
        try
        {
            var number = await Action(team, "Roll reviewed item", ActionStatus.Open, Back(day, 1), due: day.AddDays(3));
            await SetRoll(OpenActionsRoll.EveryValue);
            await using var pat = await Open(app, day);
            await Do(pat, p => p.StartMeeting());
            await using var owner = await Open(app, day, Owner);
            await Do(owner, p => p.JoinIfLive());

            var html = await ToRoll(pat);
            html.Should().Contain("Reviewed, no change: A-" + number).And.Contain("quiet 1 business day");
            (await ToRoll(owner)).Should().Contain("Roll reviewed item").And.NotContain("Reviewed, no change", "the presenter records it, for the room");

            await Do(pat, p => p.RollReviewed(p.Roll.Single(o => o.Row.Number == number)));
            await using (var scope = SignedIn(app, SignIn.Analyst))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var id = await db.Actions.Where(a => a.Number == number).Select(a => a.Id).SingleAsync();
                (await db.ActionEvents.AnyAsync(e => e.ActionId == id && e.Text == ActionService.ReviewedInMeeting)).Should().BeTrue();
            }
            var after = (await Roll(day)).Single(o => o.Row.Number == number);
            (after.QuietDays, after.LastUpdate).Should().Be((0, "reviewed in the meeting by Tester"), "a review is an update");

            // A click by mistake: Reviewed again takes it back, line and all.
            await Do(pat, p => p.RollReviewed(p.Roll.Single(o => o.Row.Number == number)));
            await using (var scope = SignedIn(app, SignIn.Analyst))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var id = await db.Actions.Where(a => a.Number == number).Select(a => a.Id).SingleAsync();
                (await db.ActionEvents.AnyAsync(e => e.ActionId == id && e.Text == ActionService.ReviewedInMeeting)).Should().BeFalse();
            }
            (await pat.Html()).Should().Contain("aria-pressed=\"false\" aria-label=\"Reviewed, no change: A-" + number);
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task AStatusThatTakesATeamOverItsLimit_AsksWhy_AndGoesAhead_OrCancelledPutsTheListBack()
    {
        var (day, _, team) = await Brief(87, "Roll limit");
        try
        {
            await Action(team, "Roll limit active", ActionStatus.Open, day, due: day.AddDays(2));
            var number = await Action(team, "Roll limit tracked", ActionStatus.Tracking, day, due: day.AddDays(2));
            await using (var scope = SignedIn(app, SignIn.Analyst))
                await scope.ServiceProvider.GetRequiredService<TeamService>().SetLimitAsync(team, 1, ActiveLimitMode.Warn);
            await SetRoll(OpenActionsRoll.EveryValue);
            await using var pat = await Open(app, day);
            await Do(pat, p => p.StartMeeting());
            await ToRoll(pat);
            OutstandingAction Row() => pat.Component.Roll.Single(o => o.Row.Number == number);
            async Task<Task> Pick()
            {
                Task moving = Task.CompletedTask;
                await pat.Renderer.Dispatcher.InvokeAsync(() =>
                {
                    moving = pat.Pressed(p => p.RollStatus(Row(), new ChangeEventArgs { Value = nameof(ActionStatus.InProgress) }));
                });
                (await pat.HtmlOnce("Why go over the limit?")).Should().Contain("Why go over the limit?", "the open actions slide asks why, as the rail does");
                return moving;
            }

            var cancelled = await Pick();
            await pat.Renderer.Dispatcher.InvokeAsync(pat.Component.OverLimit.Cancel);
            await cancelled.WaitAsync(TimeSpan.FromSeconds(30));
            Row().Row.Status.Should().Be(ActionStatus.Tracking, "cancelled, nothing changes");
            pat.Component.RollStatusResets.Should().Be(1, "the list is drawn afresh, not left on the status that wasn't saved");
            (await pat.Html()).Should().Contain("aria-pressed=\"false\" aria-label=\"Reviewed, no change: A-" + number, "nothing was recorded on it");

            var confirmed = await Pick();
            await pat.Renderer.Dispatcher.InvokeAsync(() =>
            {
                pat.Component.OverLimit.Reason = "Agreed in the meeting";
                return pat.Component.OverLimit.Confirm();
            });
            await confirmed.WaitAsync(TimeSpan.FromSeconds(30));
            Row().Row.Status.Should().Be(ActionStatus.InProgress);
            pat.Component.RollStatusResets.Should().Be(1, "kept");
            await using (var scope = SignedIn(app, SignIn.Analyst))
                (await scope.ServiceProvider.GetRequiredService<ActionService>().GetAsync(number))!.Action.Events
                    .Should().Contain(e => e.Text.Contains("(2 of 1 active): Agreed in the meeting"));
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task AStatusRefusedBecauseSomeoneMovedTheActionMeanwhile_ShowsTheStatusItHasNow()
    {
        var (day, _, team) = await Brief(88, "Roll moved");
        try
        {
            var number = await Action(team, "Roll moved item", ActionStatus.Open, day, due: day.AddDays(2));
            await SetRoll(OpenActionsRoll.EveryValue);
            await using var pat = await Open(app, day);
            await Do(pat, p => p.StartMeeting());
            await ToRoll(pat);
            var asDrawn = pat.Component.Roll.Single(o => o.Row.Number == number);
            await using (var scope = SignedIn(app, SignIn.Analyst))
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Actions.Where(a => a.Number == number)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, ActionStatus.Blocked));

            await Do(pat, p => p.RollStatus(asDrawn, new ChangeEventArgs { Value = nameof(ActionStatus.InProgress) }));

            pat.Component.Roll.Single(o => o.Row.Number == number).Row.Status.Should().Be(ActionStatus.Blocked, "read again, so the next choice starts from it");
            pat.Component.RollStatusResets.Should().Be(1, "the list isn't left on the status that wasn't saved");
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task ThePresenter_SkipsItForThisMeeting_ForEveryone()
    {
        var (day, _, team) = await Brief(85, "Roll skip");
        try
        {
            await Action(team, "Roll skip item", ActionStatus.Open, day, due: day.AddDays(2));
            await SetRoll(OpenActionsRoll.EveryValue);
            await using var pat = await Open(app, day);
            await Do(pat, p => p.StartMeeting());
            await using var owner = await Open(app, day, Owner);
            await Do(owner, p => p.JoinIfLive());
            (await pat.Html()).Should().Contain("Skip open actions today");
            (await owner.Html()).Should().NotContain("Skip open actions today", "the presenter's to choose");

            await Do(pat, p => p.ToggleRollSkip());
            foreach (var html in await LeadSlides(pat)) html.Should().NotContain(RollTable);
            await Do(owner, p => p.JoinIfLive());
            foreach (var html in await LeadSlides(owner)) html.Should().NotContain(RollTable, "skipped for everyone in the meeting");
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task SkippedBeforeTheMeetingStarts_StaysSkipped_ForThePresenterAndThoseWhoJoin()
    {
        var (day, _, team) = await Brief(86, "Roll skip early");
        try
        {
            await Action(team, "Roll skip early item", ActionStatus.Open, day, due: day.AddDays(2));
            await SetRoll(OpenActionsRoll.EveryValue);
            await using var pat = await Open(app, day);
            await Do(pat, p => p.ToggleRollSkip());
            await Do(pat, p => p.StartMeeting());

            app.Services.GetRequiredService<Tide.Web.Services.LiveMeetings>().Get(day)!.RollSkipped.Should().BeTrue("the skip goes to the room at Start");
            foreach (var html in await LeadSlides(pat)) html.Should().NotContain(RollTable);
            await using var owner = await Open(app, day, Owner);
            await Do(owner, p => p.JoinIfLive());
            foreach (var html in await LeadSlides(owner)) html.Should().NotContain(RollTable, "skipped for everyone who joins");
        }
        finally
        {
            await SetRoll(OpenActionsRoll.OffValue);
            await Retire();
        }
    }

    [Fact]
    public async Task AnAdministrator_ChoosesTheDays_InOrganizationSettings()
    {
        try
        {
            await using var page = await RenderAsync<OrganizationAdmin>(app, "/admin/organization?item=review", @as: SignIn.Analyst);
            (await page.Html()).Should().Contain("Go through the other open actions");
            await page.Click(p =>
            {
                p.RollWhen = OrganizationAdmin.RollDays;
                p.RollOn = [DayOfWeek.Thursday, DayOfWeek.Monday];
                return p.Save();
            });
            Clock.OpenActionsRoll.ToString().Should().Be("Monday,Thursday");
            OperationalSettings.Problem(OperationalSettings.OpenActionsReview, "Someday").Should().Contain("Off, Every, or weekdays");
        }
        finally { await SetRoll(OpenActionsRoll.OffValue); }
    }

    /// <summary>Steps on from the title to the first page of the open actions review.</summary>
    private static async Task<string> ToRoll(Rendered<Tide.Web.Components.Pages.Present> r)
    {
        var html = await r.Html();
        for (var i = 0; i < 12 && !html.Contains(RollTable, StringComparison.Ordinal); i++)
        {
            await r.Click(p => p.OnPresentKey("next"));
            html = await r.Html();
        }
        html.Should().Contain(RollTable);
        return html;
    }
}
