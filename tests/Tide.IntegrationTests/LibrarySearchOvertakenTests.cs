using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The Library's search, typed on while an earlier search is still reading: the search it moved on from is dropped, so
/// the tabs count what matches the words in the box, and an emptied box counts everything again.
/// </summary>
[Trait(Areas.Trait, Areas.Library)]
public partial class LibrarySearchOvertakenTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    // Two playbooks with the tag in their names, only one of them "alpha".
    private async Task<string> Seed()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var scope = SignedIn(app, SignIn.Analyst);
        var playbooks = scope.ServiceProvider.GetRequiredService<PlaybookService>();
        await playbooks.SaveAsync(new PlaybookForm { Name = $"Overtaken {tag} alpha", Steps = ["Look"] });
        await playbooks.SaveAsync(new PlaybookForm { Name = $"Overtaken {tag} beta", Steps = ["Look"] });
        return tag;
    }

    // The address's words changed (?q=, as a keystroke rewrites it): the page's parameters are set again.
    private static Task Search(Library page, string? words)
    {
#pragma warning disable BL0005 // the query string's value, as the router would supply it
        page.Q = words;
#pragma warning restore BL0005
        return page.SetParametersAsync(ParameterView.Empty);
    }

    // Searches for `held` (its read of the playbooks stopped), then for `shown` before that search is done.
    private async Task SearchAgainWhileSearching(Rendered<Library> r, string held, string? shown)
    {
        app.Held.Arm("FROM \"Playbooks\"");
        try
        {
            Task first = Task.CompletedTask;
            await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(p => Search(p, held)); });
            (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
            try { await r.Click(p => Search(p, shown)).WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { app.Held.Release(); }
            await first.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { app.Held.Release(); }
    }

    private static async Task<int> PlaybooksCount(Rendered<Library> r) =>
        int.Parse(PlaybooksTab().Match(WebUtility.HtmlDecode(await r.Html())).Groups[1].Value, CultureInfo.InvariantCulture);

    [Fact]
    public async Task TypingMoreWords_WhileTheEarlierSearchIsStillReading_CountsWhatMatchesTheWordsInTheBox()
    {
        var tag = await Seed();
        await using var r = await RenderAsync<Library>(app, "/library/queries", new() { ["Tab"] = "queries" });

        await SearchAgainWhileSearching(r, tag, tag + " alpha");

        (await PlaybooksCount(r)).Should().Be(1, "the tab counts what matches the words in the box, not the earlier, broader search");
    }

    [Fact]
    public async Task ClearingTheBox_WhileASearchIsStillReading_CountsEverythingAgain()
    {
        var tag = await Seed();
        await using var r = await RenderAsync<Library>(app, "/library/queries", new() { ["Tab"] = "queries" });
        var all = await PlaybooksCount(r);
        all.Should().BeGreaterThan(2);

        await SearchAgainWhileSearching(r, tag, null);

        (await PlaybooksCount(r)).Should().Be(all, "with no words the tab counts all it holds, not what the search cleared away matched");
    }

    [GeneratedRegex("href=\"library/playbooks[^\"]*\".*?<span class=\"tide-tabbar-count\">(\\d+)</span>", RegexOptions.Singleline)]
    private static partial Regex PlaybooksTab();
}
