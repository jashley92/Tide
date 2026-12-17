using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tide.Application.Org;
using Tide.TestSupport;
using Tide.Web.Components.Layout;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.IntegrationTests.Components;

/// <summary>
/// The command palette (Ctrl+K, the top bar's Go to) over the real search: it searches once typing pauses, drops a
/// search a newer keystroke overtook, says so quietly when the search fails, and after "&gt;" lists only the page's verbs.
/// </summary>
public sealed class CommandPaletteTests : ComponentTest
{
    // Every search reads the stories last; the palette reads nothing else.
    private const string StoriesRead = "\"Stories\"";

    private async Task<IRenderedComponent<CommandPalette>> Opened()
    {
        var cut = Render<CommandPalette>();
        await cut.Find(".tide-palette-btn").ClickAsync(new MouseEventArgs());
        return cut;
    }

    private static IReadOnlyList<string> Labels(IRenderedComponent<CommandPalette> cut) =>
        cut.FindAll(".tide-palette-label").Select(e => e.TextContent).ToList();

    private const string Box = ".tide-palette-input";

    // A key palette.js sends from the box.
    private static Task Key(IRenderedComponent<CommandPalette> cut, string key) => cut.InvokeAsync(() => cut.Instance.OnKey(key));

    [Fact]
    public async Task Typing_OffersTheSearchPageAtOnce_ThenWhatTheSearchFinds_AndEnterOpensIt()
    {
        var story = await Db.Stories().CreateAsync("Ransomware cartel", null);
        var cut = await Opened();

        await await TypeAndThen(cut, Box, "ransom", () =>
        {
            Labels(cut).Should().Equal(["Search everything for “ransom”"], "the search waits for typing to pause");
            return Task.CompletedTask;
        });

        Labels(cut).Should().Equal("Ransomware cartel", "Search everything for “ransom”");
        cut.Find(Box).GetAttribute("aria-activedescendant").Should().Be(cut.FindAll("[role=option]")[0].Id);
        cut.Find("[role=status]").TextContent.Should().Be("2 results.");

        await Key(cut, "enter");

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"stories/{story}");
        cut.FindAll("[role=dialog]").Should().BeEmpty("the palette closes as it goes");
    }

    [Fact]
    public async Task ASearchANewerKeystrokeOvertook_DoesNotReplaceTheNewerResults()
    {
        await Db.Stories().CreateAsync("Phishing kit reused", null);
        await Db.Stories().CreateAsync("Ransomware cartel", null);
        var cut = await Opened();

        // "phish" goes out first and is slow; "ransom" cancels it and answers at once.
        Db.Held.Arm(StoriesRead);
        var slow = Type(cut, Box, "phish");
        await Db.Held.Reached.WaitAsync(TimeSpan.FromSeconds(15));
        await Type(cut, Box, "ransom");
        Labels(cut).Should().Equal("Ransomware cartel", "Search everything for “ransom”");

        Db.Held.Release();
        await slow;

        Labels(cut).Should().Equal(["Ransomware cartel", "Search everything for “ransom”"], "the phishing search was for words no longer typed");
    }

    [Fact]
    public async Task AFailedSearch_SaysSo_KeepsTheSearchPage_AndTheNextSearchWorks()
    {
        await Db.Stories().CreateAsync("Ransomware cartel", null);
        var cut = await Opened();

        // The next search's read fails, as one whose database has gone away would; the one after works.
        Db.Commands.Before(sql => sql.Contains(StoriesRead, StringComparison.Ordinal), () => throw new InvalidOperationException("The test refused this read."));
        await Type(cut, Box, "ransom");

        cut.Find(".tide-palette-empty").TextContent.Should().StartWith("The search didn't answer.");
        Labels(cut).Should().Equal(["Search everything for “ransom”"], "the search page is still there to try");
        cut.Find("[role=status]").TextContent.Should().Be("The search didn't answer.");

        await Type(cut, Box, "ransomware");

        Labels(cut).Should().Equal("Ransomware cartel", "Search everything for “ransomware”");
        cut.FindAll(".tide-palette-empty").Should().BeEmpty();
    }

    [Fact]
    public async Task AfterGreaterThan_OnlyThePagesVerbsAreListed_NothingIsSearched_AndEnterRunsTheVerb()
    {
        var ran = 0;
        using var verbs = Services.GetRequiredService<PaletteCommands>().Register(
            () => [new PaletteCommand("Mark the brief ready", "ready finish", null, "Today", () => { ran++; return Task.CompletedTask; })],
            () => { });
        var cut = await Opened();
        var reads = Db.Commands.Reads;

        await Type(cut, Box, "> mark");

        Labels(cut).Should().Equal("Mark the brief ready");
        Db.Commands.Reads.Should().Be(reads, "a verb is found in the page's own list, not by the search");

        await Key(cut, "enter");

        cut.WaitForAssertion(() => ran.Should().Be(1, "the verb runs once the palette has closed"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task PresentTodaysBrief_OpensTheBriefDayWhenChosen_NotTheOneWhenThePaletteWasFirstDrawn()
    {
        // A Wednesday, 11:00 in New York: today's brief is Wednesday's.
        var time = new TestClock(new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.FromHours(-5)));
        Services.AddSingleton(new OrgClock(Options.Create(new OrgOptions()), time));
        var cut = await Opened();
        await Key(cut, "escape");

        // The session stays open overnight; the next morning, the palette (kept by the layout) is opened again.
        time.Now = time.Now.AddDays(1);
        await cut.Find(".tide-palette-btn").ClickAsync(new MouseEventArgs());
        await Type(cut, Box, "present today");
        await Key(cut, "enter");

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith(Ui.PresentUrl(new DateOnly(2026, 12, 17)));
    }
}
