using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// A colleague's save to the brief heard while the page's own action is still reading what's around it, after it read the
/// brief: it's in neither read, so the page reads the brief once more when its action is done.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class BriefPageHeardWhileBusyTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    private static readonly SignIn Robin = new("dev:busy-robin", "Robin Analyst", "Analyst");

    [Fact]
    public async Task AnArticleAColleagueAdds_WhileThePagesOwnActionIsStillReading_ShowsOnceItsDone()
    {
        var day = await PresentHarness.TwoArticleBrief(app, 161, "Busy");
        await using var page = await RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" });
        Guid brief, first;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var read = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!;
            (brief, first) = (read.Id, read.Items.OrderBy(i => i.SortOrder).First().Id);
        }

        // Taking an article off reads the brief again, then is held as it reads the meeting's record.
        app.Held.Arm("FROM \"MeetingNotes\"");
        var removing = Task.CompletedTask;
        try
        {
            await page.Renderer.Dispatcher.InvokeAsync(() => { removing = page.Pressed(p => p.Remove(Shown(p, first))); });
            (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
            // In a flow of its own: signing Robin in on this one would sign the page's running action out.
            Task saving;
            using (ExecutionContext.SuppressFlow()) saving = Task.Run(() => RobinAdds(brief));
            await saving;
            await Task.Delay(LiveChanges.Pause * 3);   // the page hears it while its own action is still reading
            Shown(page.Component).Items.Should().ContainSingle("the brief was read before Robin's save");
        }
        finally { app.Held.Release(); }
        await removing.WaitAsync(TimeSpan.FromSeconds(30));

        (await page.Until(p => Shown(p).Items.Count == 2, seconds: 5)).Should().BeTrue("Robin's article is read once the page's own action is done");
        page.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Should().Contain(t => t.Message == "Robin Analyst updated this brief.");
    }

    private async Task RobinAdds(Guid brief)
    {
        await using var scope = SignedIn(app, Robin);
        var added = await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("Robin's late addition", "Vendor", null, TlpLevel.Clear);
        await scope.ServiceProvider.GetRequiredService<BriefService>().AddArticleAsync(brief, added);
    }

    private static Brief Shown(BriefPage page) =>
        (Brief)typeof(BriefPage).GetField("_brief", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static BriefItem Shown(BriefPage page, Guid item) => Shown(page).Items.Single(i => i.Id == item);
}
