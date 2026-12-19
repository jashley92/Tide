using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Distribution;
using Tide.Application.Settings;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Every preview of a brief or a flash (the send dialog's, the flash dialog's and the brief page's) is BriefRenderer's
/// web copy of the edition that would go: the copy a send freezes and the published page shows, but for where its
/// images are read from. Sent, the frozen copy is the preview.
/// </summary>
[Trait(Areas.Trait, Areas.Distribution)]
public class PreviewIsWhatIsSentTests(TideApp app) : IClassFixture<TideApp>
{
    // What a preview region holds: the copy, between the region's tag and its end (the copy has no divs of its own).
    internal static string Region(string html, string label)
    {
        var at = html.IndexOf($"aria-label=\"{label}\"", StringComparison.Ordinal);
        at.Should().BePositive($"there's a region called \"{label}\"");
        var start = html.IndexOf('>', at) + 1;
        return html[start..html.IndexOf("</div>", start, StringComparison.Ordinal)];
    }

    // The frozen web copy as the published page shows it: its images read from TIDE.
    private static string AsPublished(Tide.Domain.Entities.BriefSend send) =>
        DistributionService.WithImageUrls(send.WebHtml!, send.Images, Ui.ImageUrl);

    [Fact]
    public async Task TheSendDialog_AndTheBriefPage_ShowTheWebCopyOfEachEdition_AndTheSendFreezesThatCopy()
    {
        var day = await SendBoth.DayAsync(app);
        await using var r = await RenderAsync<DistributePanel>(app, "/", new() { ["Date"] = day });
        var svc = SendFromTodayTests.SignedIn(r);
        var renderer = app.Services.GetRequiredService<BriefRenderer>();
        var dialog = await r.Html();
        var page = await app.CreateClient().GetStringAsync($"/briefs/{day:yyyy-MM-dd}?tab=preview");

        foreach (var edition in new[] { Edition.Team, Edition.Public })
        {
            var label = $"The {BriefRenderer.EditionName(edition).ToLowerInvariant()} as readers get it";
            var copy = renderer.WebCopy(await svc.EditionToSendAsync(day, edition, Ui.ImageUrl));
            copy.Should().Contain("<h2 data-article=", "the sample brief has articles in both editions");
            Region(dialog, label).Should().Be(copy, $"the send dialog previews the {edition} edition's web copy");
            Region(page, label).Should().Be(copy, $"the brief page previews the {edition} edition's web copy");
        }

        var plan = await svc.PlanAsync(day, Edition.Team);
        var sent = await svc.SendAsync(plan);
        AsPublished((await svc.GetSendAsync(sent.Id))!).Should().Be(Region(dialog, "The security team edition as readers get it"),
            "what was previewed is what went");
    }

    [Fact]
    public async Task TheBriefPagesCopy_IsCutAtTheConfiguredCeilings_AsTheSendCutsIt()
    {
        var day = await SendBoth.DayAsync(app);
        await using var r = await RenderAsync<DistributePanel>(app, "/", new() { ["Date"] = day });
        var svc = SendFromTodayTests.SignedIn(r);
        var renderer = app.Services.GetRequiredService<BriefRenderer>();
        Tide.Domain.Entities.Brief brief;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            brief = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!;

        foreach (var edition in new[] { Edition.Team, Edition.Public })
        {
            var copy = await svc.CopyAsync(brief, edition, Ui.ImageUrl);
            var sent = await svc.EditionToSendAsync(day, edition, Ui.ImageUrl);
            copy.Edition.Marking.Should().Be(sent.Edition.Marking, $"the {edition} edition is cut at the ceiling a send uses");
            renderer.WebCopy(copy).Should().Be(renderer.WebCopy(sent), $"the page's {edition} copy is the one a send would carry");
        }
    }

    [Fact]
    public async Task TheFlashDialog_ShowsEachEditionsWebCopy_WithTheReasonAsTyped_AndTheFlashFreezesThatCopy()
    {
        const string reason = "Exploited at a partner this morning.";
        Guid id;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var sp = scope.ServiceProvider;
            var articles = sp.GetRequiredService<ArticleService>();
            id = await articles.CreateAsync("Previewed flash", "Vendor", null, TlpLevel.Clear);
            var form = ArticleForm.From((await articles.GetAsync(id))!);
            form.Bluf = "Patch now.";
            form.Bullets = [new() { Text = "an open bullet" }, new() { Text = "an ISAC-only bullet", Tlp = TlpLevel.Amber }];
            await articles.SaveAsync(form);
            await articles.SetStatusAsync(id, ArticleStatus.Ready);
            var settings = sp.GetRequiredService<DistributionSettings>();
            await settings.SaveRecipientsAsync(Edition.Team, "cti@example.org");
            await settings.SaveRecipientsAsync(Edition.Public, "everyone@example.org");
        }
        await using var r = await RenderAsync<FlashDialog>(app, "/", new() { ["ArticleId"] = id, ["Title"] = "Previewed flash" });
        await r.Click(d => d.Open());
        await r.HtmlOnce("flash-public-checked");
        await r.Click(d => { d.ReasonTyped(reason); return Task.CompletedTask; });
        var html = await r.Html();
        var svc = SendFromTodayTests.SignedIn(r);
        var renderer = app.Services.GetRequiredService<BriefRenderer>();

        foreach (var edition in new[] { Edition.Team, Edition.Public })
        {
            var planned = await svc.FlashEditionToSendAsync(id, edition, Ui.ImageUrl);
            var copy = renderer.WebCopy(planned with { Edition = BriefEditions.WithFlashReason(planned.Edition, reason) });
            copy.Should().Contain(reason).And.Contain(BriefRenderer.FlashReasonHeading);
            Region(html, $"The flash in the {BriefRenderer.EditionName(edition).ToLowerInvariant()}, as readers get it").Should().Be(copy,
                $"the flash dialog previews the {edition} edition's web copy, reason and all");
        }
        Region(html, "The flash in the company-wide edition, as readers get it").Should().NotContain("ISAC-only bullet");

        var sent = await svc.SendFlashAsync(await svc.FlashPlanAsync(id, Edition.Public), reason);
        AsPublished((await svc.GetSendAsync(sent.Send.Id))!).Should().Be(Region(html, "The flash in the company-wide edition, as readers get it"),
            "what was previewed is what went");
    }
}
