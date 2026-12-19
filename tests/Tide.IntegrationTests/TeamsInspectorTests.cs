using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Operations;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Teams &amp; SLA as a list beside an inspector (ListInspector): with no team chosen the pinned "Defaults for every team"
/// row is the one shown, with every setting's row; ?item= chooses a team, marked in the list, its inspector alone on a
/// narrow page with a way back; and leaving a team with its details changed and not saved asks first.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class TeamsInspectorTests(TideApp app) : IClassFixture<TideApp>
{
    private static string Named(string name) => $"{name} {Guid.NewGuid().ToString("N")[..6]}";

    private async Task<Guid> NewTeam(string name)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync(name, null, null);
    }

    [Fact]
    public async Task NoTeamChosen_ShowsTheDefaults_WithEverySettingsRow_AndThePinnedRowCurrent()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/teams");

        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/teams\" aria-current=\"true\">", "the defaults are the ones shown")
            .And.Contain("Defaults for every team").And.Contain("<div class=\"tide-li\">", "no item chosen: the list and the defaults, one under the other when narrow")
            .And.NotContain("Back to the list");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
        foreach (var s in SettingsCatalog.InApp.Where(s => s.EditedIn == "admin/teams"))
            html.Should().Contain($"id=\"{SettingField.Anchor(s.Key)}\"", $"\"{s.Label}\" has its row under the defaults");
        html.Should().Contain("data-find class=\"form-control form-control-sm\"", "\"/\" goes to the list's filter");
    }

    [Fact]
    public async Task ATeamChosenByItsAddress_IsMarkedInTheList_AndItsInspectorShows_WithAWayBack()
    {
        var name = Named("Inspector Network");
        var id = await NewTeam(name);

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/teams?item={id}"));

        html.Should().Contain($"href=\"admin/teams?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/teams\">", "the defaults aren't")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">", "a narrow page shows the team alone")
            .And.Contain("<a class=\"tide-li-back\" href=\"admin/teams\">", "with a way back to the list")
            .And.Contain($"Save {name}</button>").And.Contain($"aria-label=\"Person to add to {name}\"")
            .And.NotContain("id=\"set-", "the defaults' settings aren't drawn under a team");
    }

    [Fact]
    public async Task AnAddressThatIsntATeam_ShowsTheDefaults()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/teams?item=not-a-team");
        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/teams\" aria-current=\"true\">").And.NotContain("Back to the list");
    }

    [Fact]
    public async Task LeavingATeamWithItsDetailsChanged_AsksFirst_StayKeepsThem_DiscardPutsThemBack()
    {
        var name = Named("Inspector Identity");
        var id = await NewTeam(name);
        await using var page = await RenderAsync<TeamsAdmin>(app, $"/admin/teams?item={id}");
        page.Component.Chosen!.Id.Should().Be(id, "the address chose it");
        page.Component.TeamDirty.Should().BeFalse();

        await page.Click(p => { p.EditForm.Name = name + " (typed)"; return Task.CompletedTask; });
        page.Component.TeamDirty.Should().BeTrue();

        // Another row's link, as the guard's navigation lock is handed it.
        var stay = new LocationChangingContext { TargetLocation = "http://localhost/admin/teams" };
        Task? asking = null;
        await page.Renderer.Dispatcher.InvokeAsync(() => { asking = page.Component.TeamGuard!.ConfirmLeave(stay); });
        WebUtility.HtmlDecode(await page.HtmlOnce("Leave with unsaved changes?")).Should().Contain($"You've changed {name} and not saved it.")
            .And.Contain(">Save and leave</button>");
        await page.Renderer.Dispatcher.InvokeAsync(() => page.Component.TeamGuard!.Leave.Stay());
        await asking!;
        page.Component.EditForm.Name.Should().Be(name + " (typed)", "Stay keeps what's typed");

        Task<bool>? leaving = null;
        await page.Renderer.Dispatcher.InvokeAsync(() => { leaving = page.Component.TeamGuard!.MayLeave(); });
        await page.HtmlOnce("Leave with unsaved changes?");
        await page.Renderer.Dispatcher.InvokeAsync(() => page.Component.TeamGuard!.Leave.Close(LeaveDialog.Choice.Discard));
        (await leaving!).Should().BeTrue();
        page.Component.EditForm.Name.Should().Be(name, "Discard and leave puts the saved name back");
        page.Component.TeamDirty.Should().BeFalse();
    }

    [Fact]
    public async Task SavingATeam_KeepsItsInspectorOpen_OnTheTeamAsSaved()
    {
        var name = Named("Inspector Cloud");
        var id = await NewTeam(name);
        await using var page = await RenderAsync<TeamsAdmin>(app, $"/admin/teams?item={id}");
        await page.Click(p => { p.EditForm.Description = "Runs the cloud estate"; return Task.CompletedTask; });

        var saved = false;
        await page.Click(async p => saved = await p.Save(id));
        saved.Should().BeTrue();
        page.Component.Chosen!.Description.Should().Be("Runs the cloud estate");
        page.Component.TeamDirty.Should().BeFalse("the form is the team as saved");
    }

    [Fact]
    public async Task AnExternalTeam_IsListedUnderItsChip_AndEditedOnExternalTeams()
    {
        var name = Named("Inspector Legal");
        Guid external;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            external = await scope.ServiceProvider.GetRequiredService<TeamService>().AddExternalAsync(name, "legal@example.org");
        await using var page = await RenderAsync<TeamsAdmin>(app, $"/admin/teams?item={external}");

        page.Component.Listed.Should().Contain(t => t.Id == external, "a team chosen by its address shows under its chip");
        page.Component.Listed.Should().OnlyContain(t => t.IsExternal && !t.IsRetired);
        var html = WebUtility.HtmlDecode(await page.Html());
        html.Should().Contain("aria-pressed=\"true\"").And.Contain($"teams/external?edit={external}", "an external team is edited on External teams");
    }
    [Fact]
    public async Task ALinkToWhereThePageAlreadyIs_DoesntAsk_AndKeepsWhatsTyped()
    {
        var name = Named("Inspector Same");
        var id = await NewTeam(name);
        await using var page = await RenderAsync<TeamsAdmin>(app, $"/admin/teams?item={id}");
        await page.Click(p => { p.EditForm.Name = name + " (typed)"; return Task.CompletedTask; });
        var here = page.Scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri;

        // The team's own row again, and a jump to a section of the page: the same address.
        foreach (var target in new[] { here, here + "#team-members" })
        {
            var ctx = new LocationChangingContext { TargetLocation = target };
            await page.Renderer.Dispatcher.InvokeAsync(() => page.Component.TeamGuard!.ConfirmLeave(ctx));
        }
        (await page.Html()).Should().NotContain("Leave with unsaved changes?");
        page.Component.EditForm.Name.Should().Be(name + " (typed)");
    }

    [Fact]
    public async Task ExternalTeams_OpenedForARetiredTeam_ShowsTheRetiredOnes_WithItsForm()
    {
        Guid id;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var teams = scope.ServiceProvider.GetRequiredService<TeamService>();
            id = await teams.AddExternalAsync(Named("Inspector retired supplier"), "supplier@example.org");
            // Owned an action, so it's retired rather than deleted.
            await scope.ServiceProvider.GetRequiredService<ActionService>().CreateAsync(new ActionForm { Title = "Retired supplier's action", TeamId = id });
            await teams.SetRetiredAsync(id, true);
        }
        await using var page = await RenderAsync<Tide.Web.Components.Pages.ExternalTeams>(app, $"/teams/external?edit={id}");
        page.Component.Editing.Should().Be(id, "Teams & SLA's Edit on External teams opens it, retired or not");
    }
}
