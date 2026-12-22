using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Web.Components.Pages.Admin;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Query templates as a list beside an inspector: a chip a query language and a row a kind, each saying whether it's built
/// in, customized, turned off or missing; ?item= chooses one, under its language's chip, with its template in a box saved
/// from the inspector's Save (empty turns it off) and a way back to the built-in one; leaving it changed asks first.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class QueryTemplatesInspectorTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task<QueryTemplateRow> BuiltIn(int skipLanguages = 0)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var rows = await scope.ServiceProvider.GetRequiredService<HuntQueryBuilder>().TemplatesAsync();
        var language = QueryDialects.All[skipLanguages].Key;
        return rows.First(r => r.Dialect.Key == language && r.Default is not null && r.Saved is null);
    }

    [Fact]
    public async Task NothingChosen_SaysHowTemplatesWork_AndListsTheFirstLanguagesKinds()
    {
        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/admin/queries"));

        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/queries\" aria-current=\"true\"")
            .And.Contain("How templates work").And.Contain(QueryDialects.Placeholder).And.Contain(QueryDialects.All[0].Name)
            .And.NotContain("id=\"query-text\"", "no template's box is open");
    }

    [Fact]
    public async Task ATemplateChosenByItsAddress_ShowsUnderItsLanguage_AndSavesTurnsOffAndGoesBack()
    {
        var row = await BuiltIn(skipLanguages: 1);
        var key = QueryTemplatesAdmin.KeyOf(row);
        await using var page = await RenderAsync<QueryTemplatesAdmin>(app, $"/admin/queries?item={Uri.EscapeDataString(key)}");
        try
        {
            page.Component.Chosen!.Kind.Should().Be(row.Kind);
            page.Component.List.View.Should().Be(row.Dialect.Key, "it shows under its language's chip");
            page.Component.Text.Should().Be(row.Default);
            page.Component.Dirty.Should().BeFalse();

            var custom = row.Default + "\n" + row.Dialect.Comment("ours");
            await page.Set(p => { p.Text = custom; });
            page.Component.Dirty.Should().BeTrue();
            (await page.AskedAndStayed(p => p.Guard!)).Should().Contain("not saved");

            var saved = false;
            await page.Click(async p => saved = await p.Save());
            saved.Should().BeTrue();
            page.Component.Chosen!.Saved.Should().Be(custom);
            page.Component.Dirty.Should().BeFalse("the box is the template as saved");

            await page.Set(p => { p.Text = ""; });
            await page.Click(async p => saved = await p.Save());
            page.Component.Chosen!.IsOff.Should().BeTrue("an empty template turns the kind off");
            await page.Drawn();
            WebUtility.HtmlDecode(await page.Html()).Should().Contain(">Turned off</span>").And.Contain("Back to the built-in template</button>");
        }
        finally
        {
            await PutBack(row);
        }
    }

    [Fact]
    public async Task SavingATurnedOffTemplateAgain_Unchanged_LeavesTheKindOff()
    {
        var row = await BuiltIn(skipLanguages: 0);
        await using var page = await RenderAsync<QueryTemplatesAdmin>(app, $"/admin/queries?item={Uri.EscapeDataString(QueryTemplatesAdmin.KeyOf(row))}");
        try
        {
            await page.Set(p => { p.Text = ""; });
            await page.Click(p => p.Save());
            page.Component.Chosen!.IsOff.Should().BeTrue();
            page.Component.Text.Should().Contain(QueryDialects.Placeholder, "the box offers a start for a template of your own");

            await page.Click(p => p.Save());

            page.Component.Chosen!.IsOff.Should().BeTrue("the start the box offers was never typed, so it isn't saved as the kind's query");
        }
        finally { await PutBack(row); }
    }

    [Fact]
    public async Task ATemplateAColleagueTurnedOffSinceThePageOpened_IsntTurnedBackOnByItsSave()
    {
        var row = await BuiltIn(skipLanguages: 2);
        await using var page = await RenderAsync<QueryTemplatesAdmin>(app, $"/admin/queries?item={Uri.EscapeDataString(QueryTemplatesAdmin.KeyOf(row))}");
        try
        {
            await AsAColleague(q => q.SaveTemplateAsync(row.Dialect.Key, row.Kind, "", row.Saved));

            var mine = row.Default + "\n" + row.Dialect.Comment("mine");
            await page.Set(p => { p.Text = mine; });
            var saved = true;
            await page.Click(async p => saved = await p.Save());

            saved.Should().BeFalse("the template changed since the page opened");
            page.Component.Text.Should().Be(mine, "what's typed stays, to copy from");

            await page.Click(async p => saved = await p.Save());
            saved.Should().BeFalse("saving again from the same page is still refused");
            (await Now(row)).IsOff.Should().BeTrue("their change stands");
        }
        finally { await PutBack(row); }
    }

    [Fact]
    public async Task ATemplateAColleagueRewroteSinceThePageOpened_IsntDroppedByGoingBackToTheBuiltInOne()
    {
        var row = await BuiltIn(skipLanguages: 2);
        var first = row.Default + "\n" + row.Dialect.Comment("first");
        var theirs = row.Default + "\n" + row.Dialect.Comment("theirs");
        try
        {
            await AsAColleague(q => q.SaveTemplateAsync(row.Dialect.Key, row.Kind, first, row.Saved));
            await using var page = await RenderAsync<QueryTemplatesAdmin>(app, $"/admin/queries?item={Uri.EscapeDataString(QueryTemplatesAdmin.KeyOf(row))}");
            await AsAColleague(q => q.SaveTemplateAsync(row.Dialect.Key, row.Kind, theirs, first));

            await page.Click(p => p.Reset(p.Chosen!));

            (await Now(row)).Saved.Should().Be(theirs, "it changed since the page opened");
        }
        finally { await PutBack(row); }
    }

    private async Task<QueryTemplateRow> Now(QueryTemplateRow row)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<HuntQueryBuilder>().TemplatesAsync())
            .Single(r => r.Dialect.Key == row.Dialect.Key && r.Kind == row.Kind);
    }

    // Whatever a test left saved, the kind is built in again for the next.
    private async Task PutBack(QueryTemplateRow row)
    {
        var now = await Now(row);
        await AsAColleague(q => q.ResetTemplateAsync(row.Dialect.Key, row.Kind, now.Saved));
    }

    private async Task AsAColleague(Func<HuntQueryBuilder, Task> change)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        await change(scope.ServiceProvider.GetRequiredService<HuntQueryBuilder>());
    }
}
