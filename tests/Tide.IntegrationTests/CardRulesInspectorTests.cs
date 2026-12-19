using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Card rules as a list beside an inspector (ListInspector): with no rule chosen the inspector says how the rules work,
/// with no pinned row; ?item= chooses a rule, marked in the list, with its form, its place and Delete; leaving it with
/// its fields changed and not saved asks first; the chips and the filter narrow the list; and New rule adds one.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class CardRulesInspectorTests(TideApp app) : IClassFixture<TideApp>
{

    private async Task<Guid> NewRule(string name, bool on = true, bool filter = false)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await scope.ServiceProvider.GetRequiredService<CardRuleService>().SaveAsync(new ActionCardRule
        {
            Name = name, Colour = CardColour.Red, Sla = CardRuleSla.Overdue, IsActive = on, ShowAsFilter = filter,
        });
    }

    [Fact]
    public async Task NoRuleChosen_SaysHowTheRulesWork_WithNoPinnedRow_AndNoRowCurrent()
    {
        var name = Named("Overview rule");
        await NewRule(name);

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/admin/card-rules"));

        html.Should().Contain("How card rules work").And.Contain("<div class=\"tide-li\">").And.NotContain("Back to the list")
            .And.NotContain("tide-li-row-pinned", "nothing applies to every rule").And.NotContain("aria-current=\"true\"")
            .And.Contain(">" + name + "</span></a>", "its label is listed in order, linked to it")
            .And.Contain("href=\"library/board-rules\"");
        html.Should().NotContain("id=\"cr-name\"", "no rule's form is open");
    }

    [Fact]
    public async Task ARuleChosenByItsAddress_IsMarkedInTheList_WithItsFormAndAWayBack()
    {
        var name = Named("Inspector Late");
        var id = await NewRule(name);

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/card-rules?item={id}"));

        html.Should().Contain($"href=\"admin/card-rules?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">").And.Contain("<a class=\"tide-li-back\" href=\"admin/card-rules\">")
            .And.Contain($"Save {name}</button>").And.Contain("id=\"cr-name\"").And.Contain("id=\"cr-sla\"")
            .And.Contain($"aria-label=\"Move {name} up\"").And.Contain($"aria-label=\"Delete {name}\"");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
    }

    [Fact]
    public async Task LeavingARuleWithItsFieldsChanged_AsksFirst_StayKeepsThem_DiscardPutsThemBack()
    {
        var name = Named("Inspector Amber");
        var id = await NewRule(name);
        await using var page = await RenderAsync<CardRulesAdmin>(app, $"/admin/card-rules?item={id}");
        page.Component.RuleDirty.Should().BeFalse("the form is the rule as saved");

        await page.Set(p => { p.Editing!.Colour = CardColour.Amber; });
        page.Component.RuleDirty.Should().BeTrue();

        (await page.AskedAndStayed(p => p.RuleGuard!)).Should().Contain($"You've changed {name} and not saved it.")
            .And.Contain(">Save and leave</button>");
        page.Component.Editing!.Colour.Should().Be(CardColour.Amber, "Stay keeps what's chosen");

        (await page.AskedAndDiscarded(p => p.RuleGuard!)).Should().BeTrue();
        page.Component.Editing!.Colour.Should().Be(CardColour.Red, "Discard and leave puts the rule as saved back");
        page.Component.RuleDirty.Should().BeFalse();
    }

    [Fact]
    public async Task SavingARule_KeepsItsInspectorOpen_OnTheRuleAsSaved()
    {
        var name = Named("Inspector Teal");
        var id = await NewRule(name);
        await using var page = await RenderAsync<CardRulesAdmin>(app, $"/admin/card-rules?item={id}");
        await page.Set(p => { p.Editing!.Colour = CardColour.Teal; p.Editing.ShowAsFilter = true; });

        var saved = false;
        await page.Click(async p => saved = await p.Save());
        saved.Should().BeTrue();
        page.Component.Rules.Single(r => r.Id == id).Colour.Should().Be(CardColour.Teal);
        page.Component.Editing!.Id.Should().Be(id, "the inspector stays on it");
        page.Component.RuleDirty.Should().BeFalse("the form is the rule as saved");

        // Saved again straight after: the form carries the rule the save made, so it isn't refused as someone else's.
        await page.Set(p => { p.Editing!.Colour = CardColour.Purple; });
        await page.Click(async p => saved = await p.Save());
        saved.Should().BeTrue();
    }

    [Fact]
    public async Task TheChipsAndTheFilter_NarrowTheList_InOrder()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var on = await NewRule($"Chip on {tag}");
        var off = await NewRule($"Chip off {tag}", on: false);
        var filter = await NewRule($"Chip filter {tag}", filter: true);

        await using var page = await RenderAsync<CardRulesAdmin>(app, "/admin/card-rules");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Select(r => r.Id).Should().Equal([on, off, filter], "All, in the order they're tried");

        await page.Set(p => { p.List.View = "off"; });
        page.Component.List.Listed.Select(r => r.Id).Should().Equal(off);
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain("Off · overdue").And.Contain("tide-li-dot tide-badge-neutral");

        await page.Set(p => { p.List.View = "filters"; });
        page.Component.List.Listed.Select(r => r.Id).Should().Equal(filter);

        await page.Set(p => { p.List.View = "all"; p.List.Filter = $"{tag} overdue red on"; });
        page.Component.List.Listed.Select(r => r.Id).Should().Equal([on], "every word, in its label, color or what it matches");
    }

    [Fact]
    public async Task ARuleTheChipLeavesOut_ChosenByItsAddress_ShowsUnderAll()
    {
        var id = await NewRule(Named("Inspector off"), on: false);
        await using var page = await RenderAsync<CardRulesAdmin>(app, "/admin/card-rules");
        await page.Set(p => { p.List.View = "on"; });
        page.Component.List.Listed.Should().NotContain(r => r.Id == id);

        await using var chosen = await RenderAsync<CardRulesAdmin>(app, $"/admin/card-rules?item={id}");
        chosen.Component.List.View.Should().Be("all");
        chosen.Component.List.Listed.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public async Task NewRule_AddsTheRule_AndEmptiesTheForm()
    {
        var name = Named("Inspector New");
        await using var page = await RenderAsync<CardRulesAdmin>(app, "/admin/card-rules?item=new");
        var html = await page.Html();
        html.Should().Contain("<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">New rule").And.Contain("Add rule</button>")
            .And.Contain("aria-current=\"true\"", "New rule shows it's the one open");
        page.Component.RuleDirty.Should().BeFalse("nothing's typed yet");

        await page.Set(p => { p.Editing!.Name = name; p.Editing.Unassigned = true; });
        page.Component.RuleDirty.Should().BeTrue();
        var saved = false;
        await page.Click(async p => saved = await p.Save(go: false));

        saved.Should().BeTrue();
        page.Component.Rules.Should().Contain(r => r.Name == name && r.Unassigned);
        page.Component.RuleDirty.Should().BeFalse("the new rule's form is emptied for the next");
    }

    [Fact]
    public async Task ANewRuleWithNoCondition_IsRefused_AndKeepsWhatsTyped()
    {
        var name = Named("Inspector Bare");
        await using var page = await RenderAsync<CardRulesAdmin>(app, "/admin/card-rules?item=new");
        await page.Set(p => { p.Editing!.Name = name; });
        var saved = true;
        await page.Click(async p => saved = await p.Save(go: false));

        saved.Should().BeFalse();
        page.Component.Editing!.Name.Should().Be(name);
        page.Component.Rules.Should().NotContain(r => r.Name == name);
    }
}
