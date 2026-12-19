using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Detections;
using Tide.Domain.Entities;
using Tide.Web.Components.Pages.Admin;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Detection rules as a list beside an inspector (ListInspector), a page at a time: with no rule chosen the pinned
/// "Imports" row is the one shown, with the import, the latest imports and the pushed sets; ?item= chooses a rule, marked
/// in the list on the page that holds it, with what TIDE knows of it; and the chips and the filter narrow the list.
/// Each test imports its own CSV, which makes the rules of the one before it no longer count.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class DetectionsInspectorTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task Import(params string[] lines)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var csv = "name,techniques,id,platform,enabled\n" + string.Join('\n', lines);
        await scope.ServiceProvider.GetRequiredService<DetectionService>().ImportAsync(DetectionSource.Csv, "rules.csv", Encoding.UTF8.GetBytes(csv));
    }

    private async Task<Guid> IdOf(string name)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<DetectionService>().ListAsync()).Rules.Single(r => r.Rule.Name == name).Rule.Id;
    }

    [Fact]
    public async Task NoRuleChosen_ShowsTheImports_WithTheSampleCsv_AndThePinnedRowCurrent()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Import($"Imports rule {tag},T1078,imp-{tag},Windows,yes");

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/admin/detections"));

        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/detections\" aria-current=\"true\"", "the imports are the ones shown")
            .And.Contain("<div class=\"tide-li\">").And.NotContain("Back to the list")
            .And.Contain("id=\"det-source\"").And.Contain("id=\"det-file\"").And.Contain($"href=\"{DetectionsAdmin.SampleCsv}\"")
            .And.Contain("Latest imports").And.Contain("Pushed sets").And.Contain("CSV</dt>");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
    }

    [Fact]
    public async Task ARuleChosenByItsAddress_IsMarkedInTheList_WithItsTechniquesAndAWayBack()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var name = $"Inspector rule {tag}";
        await Import($"{name},T1059.001;T1003.001,soc-{tag},Windows,yes");
        var id = await IdOf(name);

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/detections?item={id}"));

        html.Should().Contain($"href=\"admin/detections?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/detections\">", "the imports aren't")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">").And.Contain("<a class=\"tide-li-back\" href=\"admin/detections\">")
            .And.Contain(">T1059.001</a>").And.Contain(">T1003.001</a>").And.Contain($"soc-{tag}").And.Contain("Enabled")
            .And.NotContain("id=\"det-source\"", "the imports aren't drawn under a rule");
    }

    [Fact]
    public async Task ALongList_IsPaged_AndARuleChosenByItsAddress_OpensOnItsPage()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Import([.. Enumerable.Range(0, 150).Select(i => $"Paged {tag} {i:000},T1078,paged-{tag}-{i},Windows,yes")]);

        await using var page = await RenderAsync<DetectionsAdmin>(app, "/admin/detections");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Should().HaveCount(150);
        await page.Drawn();
        var first = WebUtility.HtmlDecode(await page.Html());
        first.Should().Contain("1–100 of 150").And.Contain($"Paged {tag} 099").And.NotContain($"Paged {tag} 100", "a page of rows is drawn at a time")
            .And.Contain("aria-label=\"Pages of rules\"");

        await page.Set(p => { p.List.Page = 2; });
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain("101–150 of 150").And.Contain($"Paged {tag} 149").And.NotContain($"Paged {tag} 000");

        await page.Set(p => { p.List.Filter = $"{tag} 14"; });
        page.Component.List.Page.Should().Be(1, "a new filter starts from the first page");

        var late = await IdOf($"Paged {tag} 140");
        await using var chosen = await RenderAsync<DetectionsAdmin>(app, $"/admin/detections?item={late}");
        chosen.Component.Chosen!.Rule.Id.Should().Be(late);
        chosen.Component.List.Page.Should().Be(chosen.Component.List.Listed.ToList().FindIndex(r => r.Rule.Id == late) / 100 + 1, "the page that holds its row");
        WebUtility.HtmlDecode(await chosen.Html()).Should().Contain($"href=\"admin/detections?item={late}\" aria-current=\"true\"");
    }

    [Fact]
    public async Task TheChipsAndTheFilter_NarrowTheList()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Import($"Chip on {tag},T1078,on-{tag},Windows,yes", $"Chip off {tag},T1566,off-{tag},Linux,no", $"Chip gone {tag},T1110,gone-{tag},Windows,yes");
        // Imported again without it: the third rule is kept, and no longer counts.
        await Import($"Chip on {tag},T1078,on-{tag},Windows,yes", $"Chip off {tag},T1566,off-{tag},Linux,no");

        await using var page = await RenderAsync<DetectionsAdmin>(app, "/admin/detections");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Select(r => r.Rule.Name).Should().Equal([$"Chip gone {tag}", $"Chip off {tag}", $"Chip on {tag}"], "All, by name");

        await page.Set(p => { p.List.View = "enabled"; });
        page.Component.List.Listed.Select(r => r.Rule.Name).Should().Equal($"Chip on {tag}");
        await page.Set(p => { p.List.View = "disabled"; });
        page.Component.List.Listed.Select(r => r.Rule.Name).Should().Equal($"Chip off {tag}");
        await page.Set(p => { p.List.View = "stale"; });
        page.Component.List.Listed.Select(r => r.Rule.Name).Should().Equal($"Chip gone {tag}");
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain("T1110 · CSV · not in the last import").And.Contain("tide-li-dot tide-badge-warn");

        await page.Set(p => { p.List.View = "all"; p.List.Filter = $"{tag} linux t1566"; });
        page.Component.List.Listed.Select(r => r.Rule.Name).Should().Equal([$"Chip off {tag}"], "every word, in its name, techniques, platform or source");
    }
}
