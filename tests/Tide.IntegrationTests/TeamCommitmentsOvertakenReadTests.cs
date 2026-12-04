using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Content;
using Tide.Application.Org;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Team commitments, or a team's by-person page, moved to another window while it's still building the last one: the
/// build it moved on from is dropped, so the figures are the window the buttons and the address show.
/// </summary>
public class TeamCommitmentsOvertakenReadTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private DateOnly Today => app.Services.GetRequiredService<OrgClock>().Today;

    private string Due(int days) => $"Due {Words.MonthDayYear(ActionQueries.LastDaysFrom(Today, days))} to";

    // Picks the `held` window (its build stopped where it reads the teams), then `shown` before that build is done.
    private async Task PickWhileBuilding<T>(Rendered<T> r, Action<T, string> window, string held, string shown) where T : IComponent
    {
        app.Held.Arm("FROM \"Teams\"");
        Task first = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(p => { window(p, held); return p.SetParametersAsync(ParameterView.Empty); }); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
        try
        {
            await r.Click(p => { window(p, shown); return p.SetParametersAsync(ParameterView.Empty); }).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { app.Held.Release(); }
        await first.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task PickingAnotherWindow_WhileTheLastIsStillBuilding_ShowsTheWindowPicked()
    {
        await using var r = await RenderAsync<TeamCommitments>(app, "/reports/teams");
        await PickWhileBuilding(r, (p, d) => p.DaysParam = d, "30", "180");

        var html = await r.Html();
        html.Should().Contain(Due(180)).And.NotContain(Due(30), "the scorecard is the window picked, not the one it moved on from");
    }

    [Fact]
    public async Task PickingAnotherWindow_ByPerson_WhileTheLastIsStillBuilding_ShowsTheWindowPicked()
    {
        Guid team;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            team = (await scope.ServiceProvider.GetRequiredService<TeamService>().ListAsync())[0].Id;

        await using var r = await RenderAsync<TeamCommitmentsPeople>(app, $"/reports/teams/{team}", new() { ["TeamId"] = team });
        await PickWhileBuilding(r, (p, d) => p.DaysParam = d, "30", "180");

        var html = await r.Html();
        html.Should().Contain(Due(180)).And.NotContain(Due(30), "the team's line is the window picked, not the one it moved on from");
    }
}
