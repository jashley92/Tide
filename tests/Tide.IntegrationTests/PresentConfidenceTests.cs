using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Org;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// An article's confidence on its slide: "Confidence: High" under the bottom line in either edition, and its "based on"
/// line only in an edition whose ceiling allows the line's marking.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentConfidenceTests(TideApp app) : IClassFixture<TideApp>
{
    private const string Basis = "A partner incident report on slide";

    private DateOnly Today { get; } = app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;

    // A past day's brief with two CLEAR articles, the first High with an AMBER "based on" line.
    private async Task<DateOnly> Brief(int daysBack)
    {
        var day = Today;
        for (var i = 0; i < daysBack; i++) day = WorkingDays.Weekdays.Previous(day);
        await using var scope = SignedIn(app, SignIn.Analyst);
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
        var brief = await briefs.GetOrStartAsync(day);
        var sure = await articles.CreateAsync($"Confident article {daysBack}", "Vendor", null, TlpLevel.Clear);
        var form = ArticleForm.From((await articles.GetAsync(sure))!);
        form.Bluf = "Exploited in the wild.";
        form.Confidence = Confidence.High;
        form.ConfidenceBasis = Basis;
        form.ConfidenceBasisTlp = TlpLevel.Amber;
        await articles.SaveAsync(form);
        await briefs.AddArticleAsync(brief.Id, sure);
        await briefs.AddArticleAsync(brief.Id, await articles.CreateAsync($"Second article {daysBack}", null, null, TlpLevel.Clear));
        return day;
    }

    // The slide's confidence line, or null when it has none.
    private static string? Line(string html)
    {
        var at = html.IndexOf("<div class=\"tide-slide-confidence\">", StringComparison.Ordinal);
        return at < 0 ? null : html[at..html.IndexOf("</div>", at, StringComparison.Ordinal)];
    }

    [Fact]
    public async Task TheSlide_ShowsTheConfidence_InBothEditions_AndTheAmberBasis_OnlyOnTheTeams()
    {
        var day = await Brief(77);
        await using var pat = await Open(app, day);
        await pat.Click(p => p.OnPresentKey("last"));
        for (var i = 0; i < 20 && Line(await pat.Html()) is null; i++)
            await pat.Click(p => p.OnPresentKey("prev"));

        Line(await pat.Html()).Should().NotBeNull().And.Contain("Confidence: High").And.Contain("Based on: " + Basis).And.Contain("AMBER");

        await Do(pat, p => p.SetEdition(new ChangeEventArgs { Value = Edition.Public.ToString() }));
        var html = await pat.Html();
        Line(html).Should().NotBeNull().And.Contain("Confidence: High");
        html.Should().NotContain(Basis, "the company-wide edition's ceiling is below the line's marking").And.NotContain("Based on:");
    }
}
