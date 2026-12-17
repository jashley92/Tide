using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Assist;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>
/// A suggestion drafted from text above the article's TLP goes into the form at the TLP the draft was made at, so text
/// from AMBER material doesn't reach an edition or recipient cleared only for the article's lower marking.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public class DraftPaneTlpTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private async Task<(ComponentHarness.Rendered<DraftAssist> Pane, ArticleForm Form)> Pane(TlpLevel inputTlp, params BulletForm[] bullets)
    {
        Guid id;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            id = await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("Draft pane TLP test", "Vendor", "https://vendor.example.com/tlp");
        var form = new ArticleForm { Tlp = TlpLevel.Green, Bullets = [.. bullets] };
        var pane = await ComponentHarness.RenderAsync<DraftAssist>(app, $"/articles/{id}", new() { ["ArticleId"] = id, ["Form"] = form });
        var draft = new DraftResult(Guid.NewGuid(), new Suggestions("The bottom line.",
            [new SuggestedBullet("A bullet from the vendor's report.", [])], "Why it matters.", "Patch it.", [], [], [], []), "the source") { InputTlp = inputTlp };
        await pane.Renderer.Dispatcher.InvokeAsync(() =>
        {
            typeof(DraftAssist).GetMethod("Show", Private)!.Invoke(pane.Component, [draft, "gpu01"]);
            typeof(DraftAssist).GetField("_open", Private)!.SetValue(pane.Component, true);
        });
        return (pane, form);
    }

    [Fact]
    public async Task ABulletDraftedFromAmberText_IsAddedAtAmber_OnAGreenArticle()
    {
        var (pane, form) = await Pane(TlpLevel.Amber);
        await using var _ = pane;
        await pane.Click(c => c.Accept("bullet:0", () => c.AddBullet("A bullet from the vendor's report.")));
        form.Bullets.Should().ContainSingle().Which.Tlp.Should().Be(TlpLevel.Amber);
    }

    [Fact]
    public async Task ABulletDraftedFromAmberText_FillingAnEmptyGreenBullet_RaisesItToAmber()
    {
        var (pane, form) = await Pane(TlpLevel.Amber, new BulletForm { Text = "", Tlp = TlpLevel.Green });
        await using var _ = pane;
        await pane.Click(c => c.Accept("bullet:0", () => c.AddBullet("A bullet from the vendor's report.")));
        form.Bullets.Should().ContainSingle().Which.Tlp.Should().Be(TlpLevel.Amber);
    }

    [Fact]
    public async Task WhyItMattersDraftedFromAmberStrictText_IsKeptAtAmberStrict()
    {
        var (pane, form) = await Pane(TlpLevel.AmberStrict);
        await using var _ = pane;
        await pane.Click(c => c.Accept("why", () => c.AddWhy("Why it matters.")));
        form.WhyItMattersTlp.Should().Be(TlpLevel.AmberStrict);
    }

    [Fact]
    public async Task TheBottomLineDraftedFromAmberText_RaisesTheGreenArticleToAmber()
    {
        var (pane, form) = await Pane(TlpLevel.Amber);
        await using var _ = pane;
        await pane.Click(c => c.Accept("bluf", () => c.UseBluf("The bottom line.")));
        form.Bluf.Should().Be("The bottom line.");
        form.Tlp.Should().Be(TlpLevel.Amber, "the bottom line has no marking of its own and goes out at the article's");
    }

    [Fact]
    public async Task RecommendedActionsDraftedFromAmberText_RaiseTheGreenArticleToAmber()
    {
        var (pane, form) = await Pane(TlpLevel.Amber);
        await using var _ = pane;
        await pane.Click(c => c.Accept("rec", () => c.AddRecommended("Patch it.")));
        form.Tlp.Should().Be(TlpLevel.Amber, "recommended actions have no marking of their own and go out at the article's");
    }

    [Fact]
    public async Task ASuggestionDraftedAtTheArticlesTlp_LeavesTheMarkingsAsTheyWere()
    {
        var (pane, form) = await Pane(TlpLevel.Green);
        await using var _ = pane;
        await pane.Click(c => c.Accept("bluf", () => c.UseBluf("The bottom line.")));
        await pane.Click(c => c.Accept("bullet:0", () => c.AddBullet("A bullet from the vendor's report.")));
        form.Tlp.Should().Be(TlpLevel.Green);
        form.Bullets.Should().ContainSingle().Which.Tlp.Should().Be(TlpLevel.Green);
    }

    [Fact]
    public async Task AddingASuggestedBullet_WhenTheArticleHasTheMostBullets_LeavesTheSuggestionToDecide()
    {
        var full = Enumerable.Range(1, Tide.Domain.Entities.Article.MaxBullets).Select(n => new BulletForm { Text = $"Bullet {n}", Tlp = TlpLevel.Green }).ToArray();
        var (pane, form) = await Pane(TlpLevel.Green, full);
        await using var _ = pane;
        await pane.Click(c => c.Accept("bullet:0", () => c.AddBullet("A bullet from the vendor's report.")));
        form.Bullets.Should().HaveCount(Tide.Domain.Entities.Article.MaxBullets);
        ((HashSet<string>)typeof(DraftAssist).GetField("_done", Private)!.GetValue(pane.Component)!).Should().NotContain("bullet:0", "it didn't go in, so it is still to add once a bullet is removed");
        ((string)typeof(DraftAssist).GetMethod("Summary", Private)!.Invoke(pane.Component, [])!).Should().StartWith("0 accepted");
    }
}
