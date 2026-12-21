using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Api;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// API access as one list of tokens and webhooks beside an inspector (ListInspector): with nothing chosen the inspector
/// says how calling TIDE and its posts work; ?item= chooses a token (what it may do, Renew and Revoke) or a webhook (its
/// last post and its settings' form); leaving a webhook with its settings changed asks first; the chips and the filter
/// narrow the list; and a new token's value is shown once it's issued.
/// </summary>
[Trait(Areas.Trait, Areas.Api)]
public class ApiInspectorTests(TideApp app) : IClassFixture<TideApp>
{

    private async Task<Guid> NewToken(string name)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<ApiTokenService>().IssueAsync(name, [ApiScopes.ActionsRead], TlpLevel.Green, 30)).Id;
    }

    private async Task<Guid> NewHook(string url)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<WebhookService>().AddAsync(url, [WebhookService.ActionRaised])).Id;
    }

    [Fact]
    public async Task NothingChosen_SaysHowItWorks_WithNoRowCurrent()
    {
        await NewToken(Named("Overview caller"));
        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/admin/api"));

        html.Should().Contain("How API access works").And.Contain("<div class=\"tide-li\">").And.NotContain("Back to the list")
            .And.NotContain("tide-li-row-pinned").And.NotContain("aria-current=\"true\"")
            .And.Contain("href=\"admin/api?item=new-token\"").And.Contain("href=\"admin/api?item=new-webhook\"");
        html.Should().NotContain("id=\"tok-name\"").And.NotContain("id=\"hook-url\"", "no form is open");
    }

    [Fact]
    public async Task ATokenChosenByItsAddress_IsMarkedInTheList_WithWhatItMayDo_RenewAndRevoke()
    {
        var name = Named("Inspector SOAR");
        var id = await NewToken(name);

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/api?item={id}"));

        html.Should().Contain($"href=\"admin/api?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">").And.Contain("<a class=\"tide-li-back\" href=\"admin/api\">")
            .And.Contain("<code>actions:read</code>").And.Contain("Anywhere").And.Contain("Renew</button>").And.Contain(">Revoke</button>");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
    }

    [Fact]
    public async Task LeavingAWebhookWithItsSettingsChanged_AsksFirst_StayKeepsThem_DiscardPutsThemBack()
    {
        var url = $"https://{Guid.NewGuid():N}.example.org/hook";
        var id = await NewHook(url);
        await using var page = await RenderAsync<ApiAdmin>(app, $"/admin/api?item={id}");
        page.Component.Chosen!.Hook!.Id.Should().Be(id, "the address chose it");
        page.Component.HookDirty.Should().BeFalse("the form is the webhook as saved");
        (await page.Html()).Should().Contain("Save the webhook</button>").And.Contain("id=\"hook-tlp\"").And.NotContain("id=\"hook-url\"", "its address is as it was added");

        await page.Set(p => { p._hookFormat = WebhookFormat.Slack; });
        page.Component.HookDirty.Should().BeTrue();

        (await page.AskedAndStayed(p => p.HookGuard!)).Should().Contain("You've changed the webhook for").And.Contain(">Save and leave</button>");
        page.Component.HookDirty.Should().BeTrue("Stay keeps what's chosen");

        (await page.AskedAndDiscarded(p => p.HookGuard!)).Should().BeTrue();
        page.Component.HookDirty.Should().BeFalse("Discard and leave puts the webhook as saved back");
    }

    [Fact]
    public async Task SavingAWebhook_KeepsItsInspectorOpen_OnTheWebhookAsSaved()
    {
        var id = await NewHook($"https://{Guid.NewGuid():N}.example.org/hook");
        await using var page = await RenderAsync<ApiAdmin>(app, $"/admin/api?item={id}");
        var row = page.Component.Chosen!.Hook!;
        await page.Set(p => { p._hookFormat = WebhookFormat.Teams; });

        var saved = false;
        await page.Click(async p => saved = await p.SaveHook(row));
        saved.Should().BeTrue();
        page.Component.Chosen!.Hook!.Format.Should().Be(WebhookFormat.Teams);
        page.Component.HookDirty.Should().BeFalse();
    }

    private async Task Lower(Guid id, TlpLevel ceiling)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        await scope.ServiceProvider.GetRequiredService<WebhookService>().UpdateAsync(id, new WebhookSetup(ceiling));
    }

    [Fact]
    public async Task TurningAWebhookOff_BeforeSavingItsForm_StillKeepsAColleaguesLoweredCeiling()
    {
        var id = await NewHook($"https://{Guid.NewGuid():N}.example.org/hook");
        await Lower(id, TlpLevel.Amber);
        await using var page = await RenderAsync<ApiAdmin>(app, $"/admin/api?item={id}");
        await page.Set(p => { p._hookFormat = WebhookFormat.Teams; });

        // A colleague lowers it, then turning it off here reads the list again.
        await Lower(id, TlpLevel.Green);
        await page.Click(p => p.Enable(p.Chosen!.Hook!, false));
        page.Component.Chosen!.Hook!.Ceiling.Should().Be(TlpLevel.Green, "the list was read again");
        page.Component._hookFormat.Should().Be(WebhookFormat.Teams, "what's chosen and not saved is kept");

        await page.Click(p => p.SaveHook(p.Chosen!.Hook!));
        var saved = page.Component.Chosen!.Hook!;
        (saved.Ceiling, saved.Format).Should().Be((TlpLevel.Green, WebhookFormat.Teams), "only the format was changed here");
    }

    [Fact]
    public async Task TurningAWebhookOff_WithNothingChangedInItsForm_ShowsAColleaguesCeilingInIt()
    {
        var id = await NewHook($"https://{Guid.NewGuid():N}.example.org/hook");
        await Lower(id, TlpLevel.Amber);
        await using var page = await RenderAsync<ApiAdmin>(app, $"/admin/api?item={id}");

        await Lower(id, TlpLevel.Green);
        await page.Click(p => p.Enable(p.Chosen!.Hook!, false));
        page.Component.HookDirty.Should().BeFalse("nothing was changed here");

        // A ceiling chosen now is a change to theirs, seen in the form, so it's saved.
        await page.Set(p => { p._hookFormat = WebhookFormat.Slack; });
        await page.Click(p => p.SaveHook(p.Chosen!.Hook!));
        var saved = page.Component.Chosen!.Hook!;
        (saved.Ceiling, saved.Format).Should().Be((TlpLevel.Green, WebhookFormat.Slack));
    }

    [Fact]
    public async Task TheChipsAndTheFilter_NarrowTheList_ARevokedTokenUnderItsOwnChip()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var live = await NewToken($"Chip live {tag}");
        var revoked = await NewToken($"Chip revoked {tag}");
        var hook = await NewHook($"https://{tag}.example.org/hook");
        await using (var scope = SignedIn(app, SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<ApiTokenService>().RevokeAsync(revoked);

        await using var page = await RenderAsync<ApiAdmin>(app, "/admin/api");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Select(Id).Should().Equal([live, hook], "All is the tokens in service, then the webhooks");

        await page.Set(p => { p.List.View = "tokens"; });
        page.Component.List.Listed.Select(Id).Should().Equal(live);
        await page.Set(p => { p.List.View = "webhooks"; });
        page.Component.List.Listed.Select(Id).Should().Equal(hook);
        await page.Set(p => { p.List.View = "ended"; });
        page.Component.List.Listed.Select(Id).Should().Equal(revoked);
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain("revoked ").And.Contain("tide-li-dot tide-badge-neutral");

        await page.Set(p => { p.List.View = "all"; p.List.Filter = $"{tag} webhook action.raised"; });
        page.Component.List.Listed.Select(Id).Should().Equal([hook], "every word, in its address, events or kind");

        await using var chosen = await RenderAsync<ApiAdmin>(app, $"/admin/api?item={revoked}");
        chosen.Component.List.View.Should().Be("ended", "a revoked token chosen by its address shows under its chip");
    }

    private static Guid Id(ApiAdmin.Item i) => i.Token?.Id ?? i.Hook!.Id;

    [Fact]
    public async Task NewToken_IsIssued_ItsValueShownOnce_AndTheFormEmptied()
    {
        var name = Named("Inspector new caller");
        await using var page = await RenderAsync<ApiAdmin>(app, "/admin/api?item=new-token");
        var html = await page.Html();
        html.Should().Contain("<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">New token").And.Contain("Issue the token</button>")
            .And.Contain("id=\"scope-actions-write\"").And.Contain("<div class=\"tide-li tide-li-chosen\">");
        page.Component.TokenDirty.Should().BeFalse();

        await page.Set(p => { p.TokenName = name; p.TokenScopes.Add(ApiScopes.ActionsRead); });
        page.Component.TokenDirty.Should().BeTrue();
        var issued = false;
        await page.Click(async p => issued = await p.Issue());

        issued.Should().BeTrue();
        page.Component.TokenDirty.Should().BeFalse("the form is emptied for the next");
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain($"The token for {name}. Copy it now").And.Contain("data-shown-once>tide_pat_");
        page.Component.List.Listed.Should().Contain(i => i.Token != null && i.Token.Name == name);
    }

    [Fact]
    public async Task NewWebhook_IsAdded_ItsSecretShownOnce()
    {
        var url = $"https://{Guid.NewGuid():N}.example.org/new-hook";
        await using var page = await RenderAsync<ApiAdmin>(app, "/admin/api?item=new-webhook");
        await page.Set(p => p.HookUrl = url);
        page.Component.HookDirty.Should().BeTrue("an address is typed");

        var added = false;
        await page.Click(async p => added = await p.AddHook());

        added.Should().BeTrue();
        page.Component.HookDirty.Should().BeFalse();
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain($"The signing secret for {url}").And.Contain($"title=\"{url}\"", "its row is listed");
    }

    // The leave question's Save and leave, answered for a new token's form as a link to target is followed: whether the
    // page went on (the navigation wasn't stopped).
    private static async Task<bool> SavedAndLeft(Rendered<ApiAdmin> page, string target)
    {
        var ctx = new LocationChangingContext { TargetLocation = target };
        Task? asking = null;
        // Pressed, as a click is: the save it leads to runs signed in.
        await page.Press(p => asking = p.TokenGuard!.ConfirmLeave(ctx));
        await page.HtmlOnce("Leave with unsaved changes?");
        await page.Renderer.Dispatcher.InvokeAsync(() => page.Component.TokenGuard!.Leave.Close(LeaveDialog.Choice.Save));
        await asking!;
        var stopped = typeof(LocationChangingContext).GetProperty("DidPreventNavigation",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        return !(bool)stopped.GetValue(ctx)!;
    }

    // A token issued as the page is left for another page would go with it, never shown: the page stays, its value shown
    // to copy. Going to another item of this page, the value stays shown above the list, so the page goes on.
    [Fact]
    public async Task IssuingATokenAsThePageIsLeft_StaysToShowIt_UnlessTheMoveIsWithinThePage()
    {
        var first = Named("Leaving caller");
        await using var page = await RenderAsync<ApiAdmin>(app, "/admin/api?item=new-token");
        await page.Set(p => { p.TokenName = first; p.TokenScopes.Add(ApiScopes.ActionsRead); });

        (await SavedAndLeft(page, "http://localhost/admin/teams")).Should().BeFalse("to another page, the token would never be shown");
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain($"The token for {first}.").And.Contain("data-shown-once>tide_pat_");
        page.Component.TokenDirty.Should().BeFalse("it was issued, once");

        var second = Named("Staying caller");
        await page.Set(p => { p.TokenName = second; p.TokenScopes.Add(ApiScopes.ActionsRead); });
        (await SavedAndLeft(page, "http://localhost/admin/api?item=new-webhook")).Should().BeTrue("within the page, the values stay shown");
        await page.Drawn();
        var html = WebUtility.HtmlDecode(await page.Html());
        html.Should().Contain($"The token for {first}.").And.Contain($"The token for {second}.", "each is kept until its own Done");
        html.Split("data-shown-once").Should().HaveCount(3);
    }

    [Fact]
    public async Task APlainNew_IsNothingChosen_OnAPageThatAddsKindsOfThing()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/api?item=new");
        html.Should().Contain("<div class=\"tide-li\">", "the list shows, on a phone too").And.Contain("How API access works");
    }
}
