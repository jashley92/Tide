using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The Actions list after a colleague's change: the row the person selected stays selected, as on Triage, the board and
/// the other lists, rather than whichever action now sits at its place.
/// </summary>
[Trait(Areas.Trait, Areas.Actions)]
public class ActionsListLiveSelectionTests(TideApp app) : IClassFixture<TideApp>
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly SignIn Colleague = new("dev:live-select-robin", "Robin Colleague", "Analyst", "Admin");

    private async Task<T> As<T>(SignIn who, Func<IServiceProvider, Task<T>> what)
    {
        await using var scope = SignedIn(app, who);
        return await what(scope.ServiceProvider);
    }

    private static IReadOnlyList<ActionRow> Rows(Rendered<ActionsBoard> r) =>
        (IReadOnlyList<ActionRow>)typeof(ActionsBoard).GetField("_rows", Private)!.GetValue(r.Component)!;

    private static ActionRow? SelectedRow(Rendered<ActionsBoard> r) =>
        (ActionRow?)typeof(ActionsBoard).GetProperty("SelectedRow", Private)!.GetValue(r.Component);

    [Fact]
    public async Task AColleagueRemovingARowAboveTheSelection_KeepsTheSameActionSelected()
    {
        var team = await As(SignIn.Analyst, sp => sp.GetRequiredService<TeamService>().AddAsync($"Live select {Guid.NewGuid():N}"[..40], null, null));
        for (var i = 0; i < 3; i++)
            await As(SignIn.Analyst, sp => sp.GetRequiredService<ActionService>().CreateAsync(new ActionForm { Title = $"Live select {i} {Guid.NewGuid():N}", TeamId = team }));

        await using var r = await RenderAsync<ActionsBoard>(app, $"/actions?view=open&layout=list&team={team}&row=1");
        (await r.Until(c => Rows(r).Count == 3)).Should().BeTrue("the team's three actions are listed");
        var first = Rows(r)[0];
        var chosen = SelectedRow(r);
        chosen.Should().NotBeNull();
        chosen!.Id.Should().Be(Rows(r)[1].Id, "?row=1 selects the second row");

        // A colleague deletes the action above the selection; the page hears it on the change feed.
        await As(Colleague, async sp => { await sp.GetRequiredService<ActionService>().DeleteAsync(first.Id, "A duplicate."); return 0; });
        app.Services.GetRequiredService<ChangeFeed>().Publish(new Change(ChangeFeed.Actions, Colleague.UserId, Colleague.Name, Guid.NewGuid()));
        (await r.Until(c => Rows(r).Count == 2)).Should().BeTrue("the live refresh drops the deleted row");

        SelectedRow(r)!.Id.Should().Be(chosen.Id, "the action the person selected (and focused) is still the selected one");
    }
}
