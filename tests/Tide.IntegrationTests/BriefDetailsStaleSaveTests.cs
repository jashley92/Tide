using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Org;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The meeting's form on the brief page, saved after a colleague changed the presenter or the title slide line: what
/// wasn't changed here keeps what's saved now, and what both changed is refused rather than put back.
/// </summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class BriefDetailsStaleSaveTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Robin = new("dev:details-robin", "Robin Analyst", "Analyst");
    private const string Cara = "dev:details-cara";

    private static FieldInfo Field(string name) => typeof(BriefPage).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static Task Call(BriefPage p, string method) =>
        (Task)typeof(BriefPage).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p, null)!;
    private static Task Type(Rendered<BriefPage> page, string line) => page.Set(p => Field("_intro").SetValue(p, line));

    private async Task<(DateOnly Day, Guid Brief)> Brief(int weeksBack)
    {
        var day = app.Services.GetRequiredService<OrgClock>().CurrentBriefDate.AddDays(-7 * weeksBack);
        await using var scope = SignedIn(app, SignIn.Analyst);
        var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
        var brief = await briefs.GetOrStartAsync(day);
        await briefs.AddArticleAsync(brief.Id, await scope.ServiceProvider.GetRequiredService<ArticleService>()
            .CreateAsync($"Details test article {weeksBack}", "Vendor", null, TlpLevel.Clear));
        await briefs.SetDetailsAsync(brief.Id, SignIn.Analyst.UserId, SignIn.Analyst.Name, "The line as it was");
        return (day, brief.Id);
    }

    private Task<Rendered<BriefPage>> Open(DateOnly day) =>
        RenderAsync<BriefPage>(app, $"/briefs/{day:yyyy-MM-dd}", new() { ["Day"] = $"{day:yyyy-MM-dd}" });

    private async Task RobinSaves(Guid brief, string presenter, string presenterName, string line)
    {
        await using var scope = SignedIn(app, Robin);
        await scope.ServiceProvider.GetRequiredService<BriefService>().SetDetailsAsync(brief, presenter, presenterName, line);
    }

    private async Task<Brief> Saved(DateOnly day)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!;
    }

    private static Brief? Shown(BriefPage p) => (Brief?)Field("_brief").GetValue(p);

    private static bool Told(Rendered<BriefPage> page) =>
        page.Scope.ServiceProvider.GetRequiredService<ToastService>().Toasts.Any(t => t.IsError && t.Message.StartsWith("Someone else changed", StringComparison.Ordinal));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingTheLine_KeepsThePresenterAColleagueChangedMeanwhile(bool andLeave)
    {
        var (day, brief) = await Brief(andLeave ? 31 : 30);
        await using var page = await Open(day);
        await Type(page, "The line typed here");

        await RobinSaves(brief, Cara, "Cara", "The line as it was");
        (await page.Until(p => Shown(p)?.AnalystId == Cara && !(bool)Field("_loading").GetValue(p)!)).Should().BeTrue("the page hears it");
        await page.Click(p => andLeave ? p.SaveUnsaved() : Call(p, "SaveDetails"));

        var saved = await Saved(day);
        saved.Intro.Should().Be("The line typed here");
        saved.AnalystId.Should().Be(Cara, "only the line was changed here");
        saved.AnalystName.Should().Be("Cara");
    }

    [Fact]
    public async Task ALineBothChanged_StaysFlaggedThroughThePagesOwnActions_AndItsSaveIsRefused()
    {
        var (day, brief) = await Brief(32);
        await using var page = await Open(day);
        await Type(page, "The line typed here");

        await RobinSaves(brief, Cara, "Cara", "Robin's line");
        (await page.Until(p => Field("_changedBy").GetValue(p) is "Robin Analyst")).Should().BeTrue("the banner says who");
        await page.Click(p => p.Remove(Shown(p)!.Items.Single()));
        Field("_changedBy").GetValue(page.Component).Should().Be("Robin Analyst", "the page's own action doesn't settle it");

        await page.Click(p => Call(p, "SaveDetails"));
        Told(page).Should().BeTrue();
        Field("_intro").GetValue(page.Component).Should().Be("The line typed here", "what was typed is still there to copy");
        var saved = await Saved(day);
        (saved.AnalystId, saved.Intro).Should().Be((Cara, "Robin's line"));

        await page.Click(p => Call(p, "ReloadTheirs"));
        Field("_changedBy").GetValue(page.Component).Should().BeNull();
        await Type(page, "The line, with theirs read");
        await page.Click(p => Call(p, "SaveDetails"));
        (await Saved(day)).Intro.Should().Be("The line, with theirs read");
    }

    [Fact]
    public async Task ALineChangedWhileThePagesOwnActionRuns_IsRefused_AndFlagged()
    {
        var (day, brief) = await Brief(33);
        await using var page = await Open(day);
        await Type(page, "The line typed here");

        // As it is while an action of the page's runs: what's heard then is dropped, for the action's own read to bring.
        await page.Set(p => Field("_busy").SetValue(p, true));
        await RobinSaves(brief, Cara, "Cara", "Robin's line");
        await Task.Delay(1500);
        Shown(page.Component)!.AnalystId.Should().Be(SignIn.Analyst.UserId, "not read yet");
        await page.Click(p => Call(p, "SaveDetails"));

        (await Saved(day)).Intro.Should().Be("Robin's line");
        Told(page).Should().BeTrue();
        Field("_changedBy").GetValue(page.Component).Should().NotBeNull("the page read theirs, and says the save would be refused");
        Field("_analystId").GetValue(page.Component).Should().Be(Cara, "the presenter wasn't changed here, so the form shows theirs");
        Field("_intro").GetValue(page.Component).Should().Be("The line typed here");
    }
}
