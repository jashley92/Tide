using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Web.Components.Pages;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests.Components;

/// <summary>The action form typed into and not saved, new or an open Edit: leaving asks, closing the tab included (the
/// guard is drawn with the field, though the page around it isn't).</summary>
public sealed class ActionFormLeavingTests : ComponentTest, IClassFixture<TideApp>
{
    private readonly AsyncServiceScope _app;

    public ActionFormLeavingTests(TideApp app)
    {
        // The page's many services are the app's own.
        _app = SignedIn(app, SignIn.Analyst);
        Services.AddFallbackServiceProvider(_app.ServiceProvider);
    }

    [Fact]
    public async Task ATitleTypedOnANewAction_HasTheBrowserAskBeforeTheTabCloses()
    {
        var page = Render<ActionPage>();
        page.WaitForElement("#a-title");
        bool Asks() => TabCloseAsks(page);
        Asks().Should().BeFalse("nothing typed yet");

        await page.Find("#a-title").ChangeAsync(new() { Value = "Half a new action" });

        page.WaitForAssertion(() => Asks().Should().BeTrue("the title typed would be lost"));
    }

    [Fact]
    public async Task AnEditTypedInto_AsksBeforeAnotherPage_ButNotForAnotherToolOnTheSamePage()
    {
        var services = _app.ServiceProvider;
        var team = await services.GetRequiredService<TeamService>().AddAsync("Leaving test team " + Guid.NewGuid().ToString("N")[..6], null, null);
        var number = await services.GetRequiredService<ActionService>().CreateAsync(new ActionForm { Title = "Guard the edit", TeamId = team });
        Services.GetRequiredService<NavigationManager>().NavigateTo($"actions/{number}");
        var page = Render<ActionPage>(p => p.Add(x => x.Number, number));
        page.WaitForElement("#comment-new");
        await page.InvokeAsync(() => page.Instance.StartEdit());
        page.Render();
        page.WaitForElement("#a-title");
        TabCloseAsks(page).Should().BeFalse("opened, nothing changed");

        await page.Find("#a-title").ChangeAsync(new() { Value = "Typed, not saved" });
        page.WaitForAssertion(() => TabCloseAsks(page).Should().BeTrue());

        (await Leave(page, $"actions/{number}?tool=outreach")).IsCompleted.Should().BeTrue("the edit stays open while another tool shows");
        var leaving = await Leave(page, "actions");
        leaving.IsCompleted.Should().BeFalse("it waits for an answer");
        page.WaitForAssertion(() => page.Markup.Should().Contain("Your changes to this action aren't saved."));
        await page.InvokeAsync(() => page.Instance.FormGuard.Leave.Close(LeaveDialog.Choice.Discard));
        await leaving;
        page.Instance.EditForm.Should().BeNull();
    }

    private static bool TabCloseAsks(IRenderedComponent<ActionPage> page) =>
        page.FindComponents<UnsavedGuard>().Single(g => g.Instance == page.Instance.FormGuard)
            .FindComponent<NavigationLock>().Instance.ConfirmExternalNavigation;

    // Follows a link, handing back the guard's answer to it as it stands.
    private static async Task<Task> Leave(IRenderedComponent<ActionPage> page, string to)
    {
        Task asking = Task.CompletedTask;
        await page.InvokeAsync(() => { asking = page.Instance.FormGuard.ConfirmLeave(new LocationChangingContext { TargetLocation = "http://localhost/" + to }); });
        return asking;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _app.Dispose();
    }
}
