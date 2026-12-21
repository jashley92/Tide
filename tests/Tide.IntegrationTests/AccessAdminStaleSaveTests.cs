using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Reviews;
using Tide.Application.Settings;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;

namespace Tide.IntegrationTests;

/// <summary>
/// Two administrators on Administration > Access at once. The page read both recipient lists and both ceilings when it
/// opened and saved them back whole, so a colleague's change made since (an address taken off the team list, the team
/// ceiling lowered) was silently put back by a save of the other list or ceiling.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AccessAdminStaleSaveTests(TideApp app) : IClassFixture<TideApp>
{
    private static void SetField<T>(T target, string name, object? value) =>
        typeof(T).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(target, value);

    // Admin B, in a request of their own.
    private async Task AsColleague(Func<DistributionSettings, Task> change)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        await change(scope.ServiceProvider.GetRequiredService<DistributionSettings>());
    }

    private async Task<(IReadOnlyList<string> Team, IReadOnlyList<string> Public, (TlpLevel Public, TlpLevel Team) Ceilings)> Saved()
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var settings = scope.ServiceProvider.GetRequiredService<DistributionSettings>();
        return (await settings.GetRecipientsAsync(Edition.Team), await settings.GetRecipientsAsync(Edition.Public), await settings.GetAsync());
    }

    [Fact]
    public async Task SavingTheCompanyWideList_OnAPageOpenedBefore_DoesNotPutBackAnAddressAColleagueTookOffTheTeamList()
    {
        await AsColleague(s => s.SaveRecipientsAsync("cti@example.org; all-staff@example.org", "everyone@example.org"));
        await using var page = await ComponentHarness.RenderAsync<AccessAdmin>(app, "/admin/access");

        await AsColleague(s => s.SaveRecipientsAsync(Edition.Team, "cti@example.org"));   // B takes all-staff off
        await page.Click(a =>
        {
            a.Recipients = (a.Recipients.Team, "everyone@example.org\nnews@example.org");   // A changes only the company-wide list
            return a.SaveRecipients();
        });

        var (team, pub, _) = await Saved();
        team.Should().Equal(["cti@example.org"], "the team list wasn't changed on this page, so the colleague's removal stands");
        pub.Should().Equal("everyone@example.org", "news@example.org");
    }

    [Fact]
    public async Task SavingAListAColleagueChangedSince_IsRefused_AndNothingIsSaved()
    {
        await AsColleague(s => s.SaveRecipientsAsync("cti@example.org; all-staff@example.org", "everyone@example.org"));
        await using var page = await ComponentHarness.RenderAsync<AccessAdmin>(app, "/admin/access");

        await AsColleague(s => s.SaveRecipientsAsync(Edition.Team, "cti@example.org"));
        await page.Click(a =>
        {
            a.Recipients = ("cti@example.org\nall-staff@example.org\nsoc@example.org", "everyone@example.org\nnews@example.org");
            return a.SaveRecipients();
        });

        var (team, pub, _) = await Saved();
        team.Should().Equal(["cti@example.org"], "A's change to a list B changed since is refused rather than putting B's removal back");
        pub.Should().Equal(["everyone@example.org"], "the refused save is refused whole");
    }

    [Fact]
    public async Task SavingThePublicCeiling_OnAPageOpenedBefore_DoesNotRaiseTheTeamCeilingAColleagueLowered()
    {
        await AsColleague(s => s.SaveAsync(TlpLevel.Clear, TlpLevel.Amber));
        await using var page = await ComponentHarness.RenderAsync<AccessAdmin>(app, "/admin/access");

        await AsColleague(s => s.SaveAsync(TlpLevel.Clear, TlpLevel.Green));   // B lowers the team ceiling
        await page.Click(a =>
        {
            SetField(a, "_public", TlpLevel.Green);   // A raises only the public one
            return a.SaveCeilings();
        });

        (await Saved()).Ceilings.Should().Be((TlpLevel.Green, TlpLevel.Green), "the team ceiling wasn't changed on this page");
    }

    // The review rule, set or read in a request of a colleague's own.
    private async Task<ReviewRule> ColleaguesRule(ReviewRule? set = null)
    {
        await using var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst);
        var reviews = scope.ServiceProvider.GetRequiredService<ReviewService>();
        if (set is { } rule) await reviews.SaveRuleAsync(rule);
        return await reviews.RuleAsync();
    }

    [Fact]
    public async Task SavingAReviewRuleAColleagueChangedSince_IsRefused_AndTheirsStands()
    {
        await ColleaguesRule(ReviewRule.Off);
        await using var page = await ComponentHarness.RenderAsync<AccessAdmin>(app, "/admin/access?item=review");

        await ColleaguesRule(ReviewRule.AmberAndAbove);
        var saved = true;
        await page.Click(async a =>
        {
            SetField(a, "_reviewRule", ReviewRule.Threats);
            saved = await a.SaveAll();
        });

        (await ColleaguesRule()).Should().Be(ReviewRule.AmberAndAbove, "articles the colleague's rule holds must still wait for review");
        saved.Should().BeFalse();
    }

    [Fact]
    public async Task SavingTheReviewRuleTwice_OnOnePage_IsntRefusedAsStale()
    {
        await ColleaguesRule(ReviewRule.Off);
        await using var page = await ComponentHarness.RenderAsync<AccessAdmin>(app, "/admin/access?item=review");

        foreach (var rule in new[] { ReviewRule.Threats, ReviewRule.Off })
        {
            await page.Click(a =>
            {
                SetField(a, "_reviewRule", rule);
                return a.SaveAll();
            });
            (await ColleaguesRule()).Should().Be(rule);
        }
    }
}
