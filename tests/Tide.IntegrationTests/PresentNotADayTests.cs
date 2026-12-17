using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Org;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Present mode for an address that isn't a day offers "Go to today's brief". Today's brief is the current brief day's,
/// as the archive's Today's brief button has it: on a weekend that's Monday's, not the calendar day's.
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentNotADayTests(SaturdayApp app) : IClassFixture<SaturdayApp>
{
    [Fact]
    public async Task NotADay_GoToTodaysBrief_OpensTheCurrentBriefDay_NotTheWeekendDay()
    {
        var clock = app.Services.GetRequiredService<OrgClock>();
        clock.CurrentBriefDate.Should().Be(new DateOnly(2026, 11, 16), "on a Saturday today's brief is Monday's");

        await using var r = await RenderAsync<Present>(app, "/present/notaday", new() { ["Day"] = "notaday" }, SignIn.Analyst);
        var html = await r.Html();
        html.Should().Contain("isn't a day")
            .And.Contain("<a href=\"briefs/2026-11-16\">Go to today&#x27;s brief</a>", "today's brief is the current brief day's")
            .And.NotContain("briefs/2026-11-14", "Saturday has no brief");
    }
}
