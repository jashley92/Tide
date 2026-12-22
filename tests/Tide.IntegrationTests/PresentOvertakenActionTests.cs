using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Briefs;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// An action closed, moved past or replaced while a present page is still reading it: the read is dropped, rather than
/// opening it over whatever the page has gone on to.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentOvertakenActionTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private static readonly SignIn Owner = new("dev:overtaken-owner", "Olive Owner", "ActionOwner");
    private const string Panel = "present-action-title";

    private LiveMeetings Meetings => app.Services.GetRequiredService<LiveMeetings>();

    // A past day's brief with two actions on its first article.
    private async Task<(DateOnly Day, int First, int Second)> Brief(int daysBack)
    {
        var day = await TwoArticleBrief(app, daysBack, "Overtaken action");
        await using var scope = SignedIn(app, SignIn.Analyst);
        var article = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.Items.OrderBy(i => i.SortOrder).First().ArticleId;
        var team = (await scope.ServiceProvider.GetRequiredService<TeamService>().ListAsync())[0].Id;
        var actions = scope.ServiceProvider.GetRequiredService<ActionService>();
        return (day, (await actions.QuickAddAsync(article, "Sweep the proxy logs", ActionKind.IocSweep, team, null, day)).Number,
            (await actions.QuickAddAsync(article, "Block the domain", ActionKind.Other, team, null, day)).Number);
    }

    // Starts what a click would, whose read of an action is held; does the rest meanwhile; then lets the read land.
    private async Task WhileReading(Rendered<Present> page, Func<Task> opens, Func<Task> meanwhile)
    {
        app.Held.Arm("FROM \"Actions\"");
        Task opening;
        try
        {
            opening = opens();
            (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
            await meanwhile().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { app.Held.Release(); }
        await opening.WaitAsync(TimeSpan.FromSeconds(30));
        await Do(page, p => p.OnPresentKey("render"));
    }

    [Fact]
    public async Task AnActionThePresenterMovesPast_WhileItsStillLoading_DoesntOpenOverTheNextSlide()
    {
        var (day, first, _) = await Brief(141);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());

        await WhileReading(pat, () => pat.Click(p => p.ShowAction(first)), () => pat.Click(p => p.OnPresentKey("next")));

        Meetings.Get(day)!.Action.Should().BeNull();
        (await pat.Html()).Should().NotContain(Panel, "the room has none open");
        EndMeeting(app, day);
    }

    [Fact]
    public async Task AnActionClosedWithEsc_WhileItsStillLoading_StaysClosed()
    {
        var (day, first, _) = await Brief(142);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());

        await WhileReading(pat, () => pat.Click(p => p.ShowAction(first)), () => pat.Click(p => p.OnPresentKey("close")));

        Meetings.Get(day)!.Action.Should().BeNull("closed for the room too");
        (await pat.Html()).Should().NotContain(Panel);
        EndMeeting(app, day);
    }

    [Fact]
    public async Task TwoActionsOpenedQuickly_EndOnTheSecond()
    {
        var (day, first, second) = await Brief(143);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());

        await WhileReading(pat, () => pat.Click(p => p.ShowAction(first)), () => pat.Click(p => p.ShowAction(second)));

        Meetings.Get(day)!.Action.Should().Be(second);
        (await pat.Html()).Should().Contain($"aria-label=\"Close {Ui.ActionLabel(second)}\"").And.NotContain($"aria-label=\"Close {Ui.ActionLabel(first)}\"");
        EndMeeting(app, day);
    }

    [Theory]
    [InlineData(true, 144)]
    [InlineData(false, 145)]
    public async Task AnActionThePresenterCloses_WhileAFollowerIsStillLoadingIt_DoesntOpenForThem(bool locked, int daysBack)
    {
        var (day, first, _) = await Brief(daysBack);
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await using var owner = await Open(app, day, Owner);
        await Do(owner, p => p.JoinIfLive());
        if (locked) await Do(pat, p => p.ToggleLock());
        await Do(owner, p => p.Follow());
        // The presenter's page gone, a seat of theirs in its place: only the follower's page reads the action. The seat's
        // changes carry that page's origin, so it goes along with each when told to here, once, and not by itself as well.
        var seat = Meetings.Join(day, SignIn.Analyst.UserId, SignIn.Analyst.Name, true, "",
            owner.Scope.ServiceProvider.GetRequiredService<ChangeOrigin>().Id, Meetings.Get(day)!.Slide)!;
        await pat.DisposeAsync();

        Task Presenter(int? opens) => owner.Click(p =>
        {
            Meetings.Open(seat, opens).Should().BeTrue();
            return p.Follow();
        });
        await WhileReading(owner, () => Presenter(first), () => Presenter(null));

        (await owner.Html()).Should().NotContain(Panel, "the presenter closed it before it was read");
        EndMeeting(app, day);
    }
}
