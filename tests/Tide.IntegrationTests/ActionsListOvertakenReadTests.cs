using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The Actions list moved on (another tab, a filter pill, a link) while it's still reading the last address: the read it
/// moved on from is dropped, so the rows, the total and the pager are the ones for the address the tabs and pills show.
/// </summary>
[Trait(Areas.Trait, Areas.Actions)]
public class ActionsListOvertakenReadTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private async Task<T> As<T>(Func<IServiceProvider, Task<T>> what)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await what(scope.ServiceProvider);
    }

    private Task<Guid> Team(string name) =>
        As(sp => sp.GetRequiredService<TeamService>().AddAsync($"{name} {Guid.NewGuid():N}"[..40], null, null));

    private Task<int> Raise(Guid team, string title) =>
        As(sp => sp.GetRequiredService<ActionService>().CreateAsync(new ActionForm { Title = title, TeamId = team }));

    // The address arriving, as the router hands the page the new query when a tab or pill link is followed.
    private static Task Arrive(ActionsBoard p, Guid team)
    {
        p.TeamParam = team.ToString();
        return (Task)typeof(ComponentBase).GetMethod("OnParametersSetAsync", Private)!.Invoke(p, null)!;
    }

    [Fact]
    public async Task ChoosingAnotherFilter_WhileTheLastIsStillReading_ShowsTheRowsOfTheFilterChosen()
    {
        var token = $"alover{Guid.NewGuid():N}"[..14];
        var (start, older, newer) = (await Team("AL over start"), await Team("AL over older"), await Team("AL over newer"));
        await Raise(start, $"{token} start");
        await Raise(older, $"{token} older one");
        await Raise(older, $"{token} older two");
        var shown = await Raise(newer, $"{token} newer");

        await using var r = await RenderAsync<ActionsBoard>(app, $"/actions?view=open&layout=list&team={start}");
        (await r.Until(p => p.Rows.Count == 1)).Should().BeTrue("the start team's action is listed");

        // The first choice, held while it reads the actions; the second, made before it's done, reads in full.
        app.Held.Arm("FROM \"Actions\"");
        Task first = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(p => Arrive(p, older)); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
        try { await r.Click(p => Arrive(p, newer)).WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { app.Held.Release(); }
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        r.Component.Rows.Select(x => x.Number).Should().Equal([shown], "the list shows the team in the address, not the one it moved on from");
    }
}
