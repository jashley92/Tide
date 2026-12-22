using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Distribution;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>The flash dialog and log on an article's page (ADR 0032), as an analyst and as someone who doesn't send.</summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class FlashRenderTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Owner = new("dev:owner", "Owner", "ActionOwner");

    // A ready AMBER article, with both editions' lists set.
    private async Task<Guid> ReadyAmber(string title)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var sp = scope.ServiceProvider;
        var articles = sp.GetRequiredService<ArticleService>();
        var id = await articles.CreateAsync(title, "Vendor", null, TlpLevel.Amber);
        var form = ArticleForm.From((await articles.GetAsync(id))!);
        form.Bluf = "Patch now.";
        form.Bullets = [new() { Text = "a bullet" }];
        await articles.SaveAsync(form);
        await articles.SetStatusAsync(id, ArticleStatus.Ready);
        var settings = sp.GetRequiredService<DistributionSettings>();
        await settings.SaveRecipientsAsync(Edition.Team, "cti@example.org");
        await settings.SaveRecipientsAsync(Edition.Public, "everyone@example.org");
        return id;
    }

    [Fact]
    public async Task TheDialog_ShowsEachEdition_AndOneWithNothingInIt_CantBeTicked_NorSentUntilThereIsAReason()
    {
        var id = await ReadyAmber("Partner-only flash");
        await using var r = await RenderAsync<FlashDialog>(app, "/", new() { ["ArticleId"] = id, ["Title"] = "Partner-only flash" });
        (await r.Html()).Should().Contain("id=\"flash-open\"");

        await r.Click(d => d.Open());
        var html = await r.HtmlOnce("flash-team-checked");

        html.Should().Contain("Nothing in this edition.").And.NotContain("id=\"flash-public-checked\"", "the company-wide edition can't be ticked")
            .And.Contain("Why can't it wait for the next brief?").And.Contain("cti@example.org").And.Contain("TLP:AMBER");
        html.Should().Contain("id=\"flash-team-send\" disabled");
        var res = await app.CreateClient().GetAsync($"/articles/{id}/flash/team/email");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadAsStringAsync()).Should().Contain("Partner-only flash");
    }

    // The dialog's plans are one article's: left open, it would name the next article and send the one left.
    [Fact]
    public async Task SteppingToAnotherArticle_ClosesTheDialog_RatherThanNamingThatOneOverThisOnesFlash()
    {
        Guid left = await ReadyAmber("Flash left article"), next = await ReadyAmber("Flash next article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        FlashDialog Dialog(ArticleEditorPanel p) =>
            (FlashDialog)typeof(ArticleEditorPanel).GetField("_flash", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p)!;
        await r.Click(p => Dialog(p).Open());
        (await r.HtmlOnce("flash-team-checked")).Should().Contain("Flash: Flash left article");

        await r.Click(p => p.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = next })));

        (await r.Html()).Should().Contain("Flash next article").And.NotContain("Flash: Flash").And.NotContain("flash-team-checked");
        await r.Click(p => Dialog(p).Open());
        (await r.HtmlOnce("flash-team-checked")).Should().Contain("Flash: Flash next article").And.NotContain("Flash left article");
    }

    // The dialog that would say why is gone with the article it was on: an urgent email that didn't go can't pass in silence.
    [Fact]
    public async Task AFlashRefusedAfterSteppingToAnotherArticle_IsToldInAToast()
    {
        Guid left = await ReadyAmber("Flash refused article"), next = await ReadyAmber("Flash stepped to article");
        await using var r = await RenderAsync<ArticleEditorPanel>(app, $"/articles/{left}", new() { ["Id"] = left });
        FlashDialog dialog = null!;
        await r.Click(p => (dialog = (FlashDialog)typeof(ArticleEditorPanel).GetField("_flash", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p)!).Open());
        await r.HtmlOnce("flash-team-checked");
        FlashPlan plan = null!;
        await r.Click(async _ => plan = await r.Scope.ServiceProvider.GetRequiredService<DistributionService>().FlashPlanAsync(left, Edition.Team));
        await r.Click(p => p.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = next })));

        await r.Click(_ => dialog.Send(plan));   // refused: it was given no reason

        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts.Should()
            .Contain(t => t.IsError && t.Message.StartsWith("“Flash refused article” wasn't flashed: "));
    }

    [Fact]
    public async Task AFlashRefusedAfterItsDialogWasClosed_IsToldInAToast()
    {
        var id = await ReadyAmber("Flash closed article");
        await using var r = await RenderAsync<FlashDialog>(app, $"/articles/{id}", new() { ["ArticleId"] = id, ["Title"] = "Flash closed article" });
        await r.Click(d => d.Open());
        FlashPlan plan = null!;
        await r.Click(async _ => plan = await r.Scope.ServiceProvider.GetRequiredService<DistributionService>().FlashPlanAsync(id, Edition.Team));
        await r.Click(d =>
        {
            ((ConfirmDialog)typeof(FlashDialog).GetField("_dialog", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(d)!).Cancel();
            return Task.CompletedTask;
        });

        await r.Click(d => d.Send(plan));   // refused: it was given no reason

        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts.Should()
            .Contain(t => t.IsError && t.Message.StartsWith("“Flash closed article” wasn't flashed: "));
    }

    [Fact]
    public async Task AFlashThatWent_IsntToldAsNotSent_WhenOnlyTheReadingAfterItFailed()
    {
        var id = await ReadyAmber("Flash that went");
        await using var r = await RenderAsync<FlashDialog>(app, "/", new()
        {
            ["ArticleId"] = id, ["Title"] = "Flash that went",
            ["Sent"] = EventCallback.Factory.Create<FlashSent>(new object(), _ => throw new InvalidOperationException("The article is gone.")),
        });
        await r.Click(d => d.Open());
        await r.HtmlOnce("flash-team-checked");
        await r.Click(async d =>
        {
            d.ReasonTyped("Exploited this morning.");
            var plan = await r.Scope.ServiceProvider.GetRequiredService<DistributionService>().FlashPlanAsync(id, Edition.Team);
            d.Dispose();   // the page went on to another article
            await d.Send(plan);
        });

        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts.Select(t => t.Message).Should()
            .Contain(m => m.StartsWith("Flashed to")).And.NotContain(m => m.Contains("wasn't flashed"));
    }

    [Fact]
    public async Task AnEditionWithNoRecipients_LinksToTheRecipients()
    {
        var id = await ReadyAmber("Flash to nobody yet");
        await using (var scope = SignedIn(app, SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<DistributionSettings>().SaveRecipientsAsync(Edition.Team, "");
        await using var r = await RenderAsync<FlashDialog>(app, "/", new() { ["ArticleId"] = id, ["Title"] = "x" });

        await r.Click(d => d.Open());

        (await r.HtmlOnce("Set the list")).Should().Contain("<a href=\"admin/access?item=recipients\">Set the list</a>");
    }

    [Fact]
    public async Task ChangingTheReason_ClearsTheTicks_SoItsConfirmedAgain()
    {
        var id = await ReadyAmber("Reason re-confirmed flash");
        await using var r = await RenderAsync<FlashDialog>(app, "/", new() { ["ArticleId"] = id, ["Title"] = "x" });
        await r.Click(d => d.Open());
        await r.HtmlOnce("flash-team-checked");

        await r.Click(d => { d.ReasonTyped("Exploited this morning."); d.Tick(Edition.Team, true); return Task.CompletedTask; });
        (await r.Html()).Should().NotContain("id=\"flash-team-send\" disabled", "the reason is written and the edition ticked");

        await r.Click(d => { d.ReasonTyped("Exploited this morning, and at a partner."); return Task.CompletedTask; });
        (await r.Html()).Should().Contain("id=\"flash-team-send\" disabled", "a rewritten reason is confirmed again");
    }

    [Fact]
    public async Task AReasonInAnEditionThatLeavesPartsOut_WarnsNotToRepeatThem()
    {
        Guid id;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var sp = scope.ServiceProvider;
            var articles = sp.GetRequiredService<ArticleService>();
            id = await articles.CreateAsync("Partly withheld flash", "Vendor", null, TlpLevel.Clear);
            var form = ArticleForm.From((await articles.GetAsync(id))!);
            form.Bluf = "Patch now.";
            form.Bullets = [new() { Text = "an open bullet" }, new() { Text = "an ISAC-only bullet", Tlp = TlpLevel.Amber }];
            await articles.SaveAsync(form);
            await articles.SetStatusAsync(id, ArticleStatus.Ready);
            var settings = sp.GetRequiredService<DistributionSettings>();
            await settings.SaveRecipientsAsync(Edition.Team, "cti@example.org");
            await settings.SaveRecipientsAsync(Edition.Public, "everyone@example.org");
        }
        await using var r = await RenderAsync<FlashDialog>(app, "/", new() { ["ArticleId"] = id, ["Title"] = "x" });
        await r.Click(d => d.Open());
        await r.HtmlOnce("flash-public-checked");
        (await r.Html()).Should().NotContain("flash-public-reason-parts", "no reason yet");

        await r.Click(d => { d.ReasonTyped("Exploited this morning."); return Task.CompletedTask; });

        var html = await r.Html();
        html.Should().Contain("id=\"flash-public-reason-parts\"").And.Contain("parts of the article don")
            .And.NotContain("flash-team-reason-parts", "the team edition carries the whole article");
    }

    [Fact]
    public async Task TheAccessPage_SetsEachEditionsUrgentList()
    {
        await using var page = await RenderAsync<Tide.Web.Components.Pages.Admin.AccessAdmin>(app, "/admin/access?item=flashes");
        (await page.Html()).Should().Contain("Urgent recipients (flashes)").And.Contain("id=\"team-urgent\"").And.Contain("id=\"public-urgent\"");

        await page.Click(a =>
        {
            a.Urgent = ("soc-oncall@example.org", "");
            return a.SaveUrgent();
        });

        await using var scope = SignedIn(app, SignIn.Analyst);
        var settings = scope.ServiceProvider.GetRequiredService<DistributionSettings>();
        (await settings.GetUrgentRecipientsAsync(Edition.Team)).Should().Equal("soc-oncall@example.org");
        (await settings.GetUrgentRecipientsAsync(Edition.Public)).Should().BeEmpty();
        await settings.SaveUrgentRecipientsAsync(Edition.Team, "");
    }

    [Fact]
    public async Task APublishedFlash_IsListedAsAFlash_AndShownOnItsDay_ForAReader()
    {
        Guid id;
        DateOnly day;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var sp = scope.ServiceProvider;
            var articles = sp.GetRequiredService<ArticleService>();
            id = await articles.CreateAsync("Company-wide flash headline", "Vendor", null, TlpLevel.Clear);
            var form = ArticleForm.From((await articles.GetAsync(id))!);
            form.Bluf = "Patch now.";
            form.Bullets = [new() { Text = "an open bullet" }];
            await articles.SaveAsync(form);
            await articles.SetStatusAsync(id, ArticleStatus.Ready);
            await sp.GetRequiredService<DistributionSettings>().SaveRecipientsAsync(Edition.Public, "everyone@example.org");
            var sends = sp.GetRequiredService<DistributionService>();
            day = (await sends.SendFlashAsync(await sends.FlashPlanAsync(id, Edition.Public), "Exploited.")).Send.BriefDate;
        }
        var reader = new SignIn("dev:reader", "Reader", "Reader");

        await using var list = await RenderAsync<Tide.Web.Components.Pages.Published>(app, "/published", @as: reader);
        (await list.HtmlOnce("Company-wide flash headline")).Should().Contain(">Flash</span>");
        await using var page = await RenderAsync<Tide.Web.Components.Pages.Published>(app, "/published/" + day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            new() { ["Day"] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, reader);
        var html = await page.HtmlOnce("tide-published-flash");
        html.Should().Contain("an open bullet").And.Contain(BriefRenderer.FlashReasonHeading)
            .And.Contain("Exploited.", "an unmarked reason counts at the article's TLP, so the copy carries it");
    }

    [Fact]
    public void TheRunningOrder_AndTheNextBrief_SayWhenItWasFlashed()
    {
        var at = new DateTimeOffset(2026, 12, 8, 15, 4, 0, TimeSpan.Zero);
        RunningOrder.FlashedLabel(at).Should().Be("Flashed Tue 15:04");
        BriefRenderer.FlashedLine(at.DateTime).Should().Be("First sent as a flash on Tue Dec 8 at 15:04.");
    }

    [Fact]
    public async Task SomeoneWhoDoesntSendTheBrief_GetsNoFlashButton()
    {
        var id = await ReadyAmber("Not for owners to flash");

        await using var r = await RenderAsync<FlashDialog>(app, "/", new() { ["ArticleId"] = id, ["Title"] = "x" }, Owner);

        (await r.Html()).Should().NotContain("flash-open");
    }

    [Fact]
    public async Task TheLog_ListsTheArticlesFlashes_WithTheReason_AndOffersACorrection()
    {
        var id = await ReadyAmber("Logged flash");
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var sends = scope.ServiceProvider.GetRequiredService<DistributionService>();
            await sends.SendFlashAsync(await sends.FlashPlanAsync(id, Edition.Team), "Exploited this morning.");
        }

        await using var r = await RenderAsync<FlashLog>(app, "/", new() { ["ArticleId"] = id });

        (await r.HtmlOnce("flash-log-h")).Should().Contain("Exploited this morning.").And.Contain("View as sent").And.Contain(">Send a correction</button>");
    }

    private const string Withdrawn = " The flash is withdrawn from the published briefs";
    private const string Refused = "3 addresses were refused by the relay.";

    [Theory]
    [InlineData(true, SendStatus.Sent, null, "Slip notice sent to 10 recipients." + Withdrawn + ".")]
    [InlineData(true, SendStatus.Sent, Refused, "Slip notice sent to 10 recipients. " + Refused + Withdrawn + ".")]
    [InlineData(true, SendStatus.Failed, "The relay said no.", "The relay said no." + Withdrawn + " all the same; send the slip again to reach the recipients.")]
    [InlineData(false, SendStatus.Sent, null, "Correction sent to 10 recipients.")]
    [InlineData(false, SendStatus.Sent, Refused, "Correction sent to 10 recipients. " + Refused)]
    [InlineData(false, SendStatus.Unknown, "Check with a recipient.", "Check with a recipient.")]
    public async Task ACorrectionFromTheLog_SaysHowItWent_AsAnErrorUnlessItReachedEveryone(bool slip, SendStatus status, string? error, string said)
    {
        await using var r = await RenderAsync<FlashLog>(app, "/", new() { ["ArticleId"] = Guid.NewGuid() });

        await r.Click(l => l.Corrected(new BriefCorrection { IsTlpSlip = slip, Edition = Edition.Public, Status = status, RecipientCount = 10, Error = error }));

        var toast = RefusedAddresses.Toasts(r).Should().ContainSingle().Which;
        (toast.Message, toast.IsError).Should().Be((said, status != SendStatus.Sent || error is not null));
    }
}
