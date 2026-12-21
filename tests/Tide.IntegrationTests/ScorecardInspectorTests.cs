using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Scorecard;
using Tide.Web.Components.Pages.Admin;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Scorecard tags as a list of categories beside an inspector (ListInspector), as Opening metrics is: with none chosen
/// the pinned "How tags roll up" row is the one shown, with the set in use; ?item= chooses a category, marked in the
/// list, with its name and description (its own Save) and its tags; leaving it with its name changed asks first; a
/// retired category is under its own chip; New category adds one, and Add tag adds a tag to the one chosen.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class ScorecardInspectorTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task<Guid> NewCategory(string name, params string[] tags)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var svc = scope.ServiceProvider.GetRequiredService<ScorecardService>();
        var id = await svc.AddCategoryAsync(name, null);
        foreach (var t in tags) await svc.AddTagAsync(id, t, null);
        return id;
    }

    [Fact]
    public async Task NoCategoryChosen_ShowsTheSetInUse_AndThePinnedRowCurrent()
    {
        var name = Named("Overview category");
        var id = await NewCategory(name, "Overview tag one", "Overview tag two");

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/admin/scorecard"));

        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/scorecard\" aria-current=\"true\"", "how tags roll up is the one shown")
            .And.Contain("How tags roll up").And.Contain("<div class=\"tide-li\">").And.NotContain("Back to the list")
            .And.Contain($"href=\"admin/scorecard?item={id}\">{name}</a>", "the set in use links to each category")
            .And.Contain("Overview tag one, Overview tag two");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
        html.Should().NotContain("id=\"cat-name\"", "no category's form is open");
    }

    [Fact]
    public async Task ACategoryChosenByItsAddress_IsMarkedInTheList_WithItsTags_AndAWayBack()
    {
        var name = Named("Inspector Fraud");
        var id = await NewCategory(name, "Card skimming", "Gift card scams");

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/scorecard?item={id}"));

        html.Should().Contain($"href=\"admin/scorecard?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">").And.Contain("<a class=\"tide-li-back\" href=\"admin/scorecard\">")
            .And.Contain($"Save {name}</button>").And.Contain("id=\"cat-name\"").And.Contain("Card skimming").And.Contain("Gift card scams")
            .And.Contain("Add tag").And.Contain($"aria-label=\"Retire {name}\"").And.Contain("aria-label=\"Edit Card skimming\"");
    }

    [Fact]
    public async Task LeavingACategoryWithItsNameChanged_AsksFirst_StayKeepsIt_DiscardPutsItBack()
    {
        var name = Named("Inspector Insider");
        var id = await NewCategory(name);
        await using var page = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={id}");
        page.Component.Chosen!.Id.Should().Be(id);
        page.Component.CategoryDirty.Should().BeFalse();

        await page.Set(p => { p.CategoryName = name + " (typed)"; });
        page.Component.CategoryDirty.Should().BeTrue();

        (await page.AskedAndStayed(p => p.CategoryGuard!)).Should().Contain($"You've changed {name} and not saved it.");
        page.Component.CategoryName.Should().Be(name + " (typed)", "Stay keeps what's typed");

        (await page.AskedAndDiscarded(p => p.CategoryGuard!)).Should().BeTrue();
        page.Component.CategoryName.Should().Be(name, "Discard and leave puts the saved name back");
    }

    [Fact]
    public async Task SavingACategory_RenamesItAndSetsItsDescription_ItsInspectorStayingOpen()
    {
        var name = Named("Inspector Cloud");
        var id = await NewCategory(name, "SaaS outage");
        await using var page = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={id}");
        await page.Set(p => { p.CategoryName = name + " renamed"; p.CategoryDescription = "Providers we depend on."; });

        var saved = false;
        await page.Click(async p => saved = await p.SaveCategory());

        saved.Should().BeTrue();
        page.Component.Chosen!.Name.Should().Be(name + " renamed");
        page.Component.Chosen.Description.Should().Be("Providers we depend on.");
        page.Component.CategoryDirty.Should().BeFalse("the form is the category as saved");
    }

    // Admin B, in a request of their own.
    private async Task AsColleague(Func<ScorecardService, Task> change)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        await change(scope.ServiceProvider.GetRequiredService<ScorecardService>());
    }

    [Fact]
    public async Task SavingACategorysDescription_OnAPageOpenedBefore_KeepsAColleaguesRename()
    {
        var name = Named("Inspector Stale rename");
        var id = await NewCategory(name);
        await using var page = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={id}");

        await AsColleague(s => s.UpdateCategoryAsync(id, name + " by B", null));
        // A's list is read again by a change of their own; the form still shows the category as it opened.
        await page.Set(p => { p.NewTag = "Any tag"; });
        await page.Click(p => p.AddTag(id));
        page.Component.CategoryDirty.Should().BeFalse("A has typed nothing");
        await page.Set(p => { p.CategoryDescription = "Corrected by A."; });
        var saved = false;
        await page.Click(async p => saved = await p.SaveCategory());

        saved.Should().BeTrue();
        page.Component.Chosen!.Name.Should().Be(name + " by B", "A left the name alone, so the colleague's stands");
        page.Component.Chosen.Description.Should().Be("Corrected by A.");
        page.Component.CategoryName.Should().Be(name + " by B", "the form shows the category as saved");
    }

    [Fact]
    public async Task RenamingACategoryAColleagueRenamedSince_IsRefused_AndDiscardShowsTheirs()
    {
        var name = Named("Inspector Stale clash");
        var id = await NewCategory(name);
        await using var page = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={id}");

        await AsColleague(s => s.UpdateCategoryAsync(id, name + " by B", null));
        await page.Set(p => { p.CategoryName = name + " by A"; });
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var saved = true;
            await page.Click(async p => saved = await p.SaveCategory());
            saved.Should().BeFalse($"attempt {attempt} would undo the colleague's rename");
        }

        page.Component.Chosen!.Name.Should().Be(name + " by B");
        page.Component.CategoryName.Should().Be(name + " by A", "what's typed stays");
        (await page.AskedAndDiscarded(p => p.CategoryGuard!)).Should().BeTrue();
        page.Component.CategoryName.Should().Be(name + " by B", "Discard starts from theirs");
    }

    [Fact]
    public async Task SavingATagsDescription_InADialogOpenedBefore_KeepsAColleaguesRename_AndAClashIsRefused()
    {
        var name = Named("Inspector Stale tag");
        var id = await NewCategory(name, "Vishing");
        await using var page = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={id}");
        var tag = page.Component.Chosen!.Tags.Single();
        await page.Press(p => p.EditTag(tag));

        await AsColleague(s => s.UpdateTagAsync(tag.Id, "Voice phishing", null));
        var saved = false;
        await page.Click(async p => { p.TagDescription = "By phone."; saved = await p.SaveTag(); });

        saved.Should().BeTrue();
        var now = page.Component.Chosen!.Tags.Single();
        now.Name.Should().Be("Voice phishing", "A left the name alone, so the colleague's stands");
        now.Description.Should().Be("By phone.");

        // The dialog still holds the tag as it opened: a rename of A's own would undo the colleague's.
        await page.Click(async p => { p.TagName = "Phone fraud"; saved = await p.SaveTag(); });
        saved.Should().BeFalse();
        page.Component.Chosen!.Tags.Single().Name.Should().Be("Voice phishing");
    }

    [Fact]
    public async Task AddTag_AddsItToTheCategoryChosen_AndEmptiesTheBox()
    {
        var name = Named("Inspector Phishing");
        var id = await NewCategory(name, "Smishing");
        await using var page = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={id}");

        await page.Set(p => { p.NewTag = "Quishing"; });
        await page.Click(p => p.AddTag(id));

        page.Component.Chosen!.Tags.Select(t => t.Name).Should().Equal("Smishing", "Quishing");
        page.Component.NewTag.Should().BeEmpty("a second Add can't add it again");
    }

    [Fact]
    public async Task ARetiredCategory_IsUnderItsChip_AndChosenByItsAddressShowsThere_WithBringBack()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var inUse = await NewCategory($"Chip in use {tag}");
        var retired = await NewCategory($"Chip retired {tag}", "Old tag");
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            db.ScorecardCategories.Single(c => c.Id == retired).IsRetired = true;
            await db.SaveChangesAsync();
        }

        await using var page = await RenderAsync<ScorecardAdmin>(app, "/admin/scorecard");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Select(c => c.Id).Should().Equal(inUse);
        await page.Set(p => { p.List.View = "retired"; });
        page.Component.List.Listed.Select(c => c.Id).Should().Equal(retired);

        await using var chosen = await RenderAsync<ScorecardAdmin>(app, $"/admin/scorecard?item={retired}");
        chosen.Component.List.View.Should().Be("retired");
        WebUtility.HtmlDecode(await chosen.Html()).Should().Contain($"aria-label=\"Bring back Chip retired {tag}\"").And.NotContain("Add tag</button>", "a retired category takes no new tags");
    }

    [Fact]
    public async Task NewCategory_AddsTheCategory_AndEmptiesTheForm()
    {
        var name = Named("Inspector New category");
        await using var page = await RenderAsync<ScorecardAdmin>(app, "/admin/scorecard?item=new");
        (await page.Html()).Should().Contain("<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">New category").And.Contain("Add category</button>");

        await page.Set(p => { p.CategoryName = name; });
        page.Component.CategoryDirty.Should().BeTrue();
        var saved = false;
        await page.Click(async p => saved = await p.SaveCategory(go: false));

        saved.Should().BeTrue();
        page.Component.List.Listed.Should().Contain(c => c.Name == name);
        page.Component.CategoryDirty.Should().BeFalse();
    }
}
