using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Trends;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>Trends' Range belongs to its period kind: switching Monthly to Quarterly doesn't read a count of months as a
/// count of quarters.</summary>
[Trait(Areas.Trait, Areas.Metrics)]
public class TrendsRangeAcrossKindsTests(FollowLinkApp app) : IClassFixture<FollowLinkApp>
{
    [Theory]
    [InlineData(12)]
    [InlineData(24)]
    public async Task SwitchingMonthlyToQuarterly_DoesNotTakeTheMonthsCountAsQuarters(int months)
    {
        // A year of months (n=12) became twelve quarters, three years; 6 or 24 months went to the default 5 quarters.
        await using var r = await RenderAsync<Trends>(app, $"/trends?p=2026-10&n={months}");
        await r.Click(p =>
        {
            // The Period group's Quarterly button: what its OnPick does.
            var go = typeof(Trends).GetMethod("Go", BindingFlags.Instance | BindingFlags.NonPublic)!;
            go.Invoke(p, [p.Switched(PeriodKind.Quarter), null, "", null, null, null, "", ""]);
            return Task.CompletedTask;
        });

        var address = new Uri(r.Scope.ServiceProvider.GetRequiredService<NavigationManager>().Uri);
        var query = QueryHelpers.ParseQuery(address.Query);
        query["p"].ToString().Should().Be("2026-Q4");
        query.TryGetValue("n", out var n);
        n.ToString().Should().NotBe("12", $"{months} months is not twelve quarters (three years); {address}");
    }
}
