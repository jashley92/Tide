using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests.Components;

/// <summary>
/// The story picker beside an article, over the real story service: a choice made before the search for what's typed has
/// run stands only if the fresh search still lists it, and an older, slower search doesn't land over a newer one.
/// </summary>
public sealed class StoryPickerTests : ComponentTest
{
    private readonly List<Guid?> _changed = [];

    private async Task<IRenderedComponent<StoryPicker>> RenderPicker()
    {
        var article = await Db.Articles().CreateAsync("Ransomware hits a hospital");
        return Render<StoryPicker>(p => p
            .Add(x => x.ArticleId, article)
            .Add(x => x.StoryChanged, id => _changed.Add(id)));
    }

    private static IReadOnlyList<string> Listed(IRenderedComponent<StoryPicker> cut) =>
        cut.FindAll(".tide-story-result-name").Select(e => e.TextContent).ToList();

    private const string Box = "#story-pick";

    private static Task Enter(IRenderedComponent<StoryPicker> cut) =>
        cut.Find(Box).KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

    [Fact]
    public async Task EnterRightAfterTyping_DoesNotLinkTheStoryListedForTheEarlierWords()
    {
        await Db.Stories().CreateAsync("Alpha campaign", null);
        var ransomware = await Db.Stories().CreateAsync("Ransomware cartel", null);
        var cut = await RenderPicker();
        cut.WaitForAssertion(() => Listed(cut).Should().Equal("Alpha campaign", "Ransomware cartel"));

        // Enter before the typing pause: the first story listed was for nothing typed, so it isn't linked.
        var typing = Type(cut, Box, "ransom");
        await Enter(cut);
        await typing;

        _changed.Should().BeEmpty("Alpha campaign was listed for the words before, and the fresh search doesn't list it");
        Listed(cut).Should().Equal("Ransomware cartel");

        await Enter(cut);
        _changed.Should().Equal(ransomware);
        Toasts.Toasts.Select(t => t.Message).Should().Equal("Linked to the story.");
    }

    [Fact]
    public async Task StartingAStoryRightAfterTyping_DoesNotMakeOneAClosedStoryIsAlreadyCalled()
    {
        await Db.Stories().CreateAsync("Alpha campaign", null);
        var closed = await Db.Stories().CreateAsync("Ransomware cartel", null);
        var detail = await Db.Stories().GetAsync(closed);
        await Db.Stories().UpdateAsync(closed, "Ransomware cartel", null, StoryStatus.Closed, detail!.Story.EditVersion);
        var cut = await RenderPicker();
        cut.WaitForAssertion(() => Listed(cut).Should().Equal(["Alpha campaign"], "a closed story waits to be searched for"));

        // Until the search runs, the list is the open stories', none called that, so it offers to start one.
        var typing = Type(cut, Box, "Ransomware cartel");
        var start = cut.WaitForElement(".tide-story-result-new");
        start.TextContent.Should().Contain("Start a story called “Ransomware cartel”");
        await start.ClickAsync(new MouseEventArgs());
        await typing;

        (await Db.Stories().ListAsync()).Should().HaveCount(2, "the search ran first and found the closed story by that name");
        _changed.Should().BeEmpty();
        Listed(cut).Should().Equal("Ransomware cartel");
        cut.FindAll(".tide-story-result-new").Should().BeEmpty();
        cut.Find(".tide-story-result-meta").TextContent.Should().Contain("closed");
    }

    [Fact]
    public async Task AnOlderSearchThatAnswersLast_DoesNotReplaceTheNewerResults()
    {
        await Db.Stories().CreateAsync("Phishing kit reused", null);
        await Db.Stories().CreateAsync("Ransomware cartel", null);
        var cut = await RenderPicker();
        cut.WaitForAssertion(() => Listed(cut).Should().HaveCount(2));

        // "phish" goes out first and is slow; "ransom" goes out after it and answers at once.
        // The search for typed words is a LIKE on the name; with nothing typed the picker reads the open stories without one.
        Db.Held.Arm(" LIKE ");
        var slow = Type(cut, Box, "phish");
        await Db.Held.Reached.WaitAsync(TimeSpan.FromSeconds(15));
        await Type(cut, Box, "ransom");
        Listed(cut).Should().Equal("Ransomware cartel");

        Db.Held.Release();
        await slow;

        Listed(cut).Should().Equal(["Ransomware cartel"], "the phishing results came back last but are for words no longer typed");
    }
}
