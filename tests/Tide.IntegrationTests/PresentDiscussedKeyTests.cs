using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Briefs;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// D pressed again before its save has landed (a held key's repeat, or a quick second press) ticks the article once: the
/// slide and the rail say what was saved, which is what the end-of-meeting summary goes by.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentDiscussedKeyTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    [Fact]
    public async Task D_PressedAgainBeforeItsSaveLands_TicksOnce_AndTheSlideSaysWhatWasSaved()
    {
        var day = await TwoArticleBrief(app, 431, "Held D");
        await using var pat = await Open(app, day);
        await Do(pat, p => p.StartMeeting());
        await pat.Click(p => p.OnPresentKey("first"));
        for (var i = 0; i < 8 && !(await pat.Html()).Contains("data-slide-key=\"article:", StringComparison.Ordinal); i++)
            await pat.Click(p => p.OnPresentKey("next"));

        // The first D's save is held on its read of the article; the second D comes in meanwhile.
        app.Held.Arm("FROM \"BriefItems\"");
        Task first = Task.CompletedTask;
        try
        {
            await pat.Renderer.Dispatcher.InvokeAsync(() => { first = pat.Pressed(p => p.OnPresentKey("discussed")); });
            (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
            await pat.Click(p => p.OnPresentKey("discussed")).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { app.Held.Release(); }
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        await Do(pat, p => p.OnPresentKey("render"));

        bool saved;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            saved = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.Items.OrderBy(i => i.SortOrder).First().Discussed;
        saved.Should().BeTrue("one press's toggle, the second dropped while the first was saving");
        (await pat.Html()).Should().Contain("tide-present-rail-discussed on", "the rail says what was saved");
        EndMeeting(app, day);
    }
}
