using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Briefs;
using Tide.Application.Org;
using Tide.Web.Components.Pages;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;
using static Tide.IntegrationTests.PresentHarness;

namespace Tide.IntegrationTests;

/// <summary>A present page left open on a day with no brief picks the brief up when a colleague starts it, and its meeting.</summary>
[Trait(Areas.Trait, Areas.Present)]
public class PresentBriefStartedLaterTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly SignIn Robin = new("dev:later-robin", "Robin Analyst", "Analyst");

    [Theory]
    [InlineData(false, 151)]
    [InlineData(true, 152)]
    public async Task APageOpenedBeforeTheBriefIsStarted_ShowsItOnceItIs_AndJoinsItsMeeting(bool meetingAtOnce, int daysBack)
    {
        var meetings = app.Services.GetRequiredService<LiveMeetings>();
        var day = app.Services.GetRequiredService<OrgClock>().CurrentBriefDate;
        for (var i = 0; i < daysBack; i++) day = WorkingDays.Weekdays.Previous(day);
        await using var robin = await Open(app, day, Robin);
        await Do(robin, p => p.GoLive());   // the page is live in a browser
        (await robin.Html()).Should().Contain("No brief for");

        (await TwoArticleBrief(app, daysBack, "Started later")).Should().Be(day);
        Guid brief;
        await using (var scope = SignedIn(app, SignIn.Analyst))
            brief = (await scope.ServiceProvider.GetRequiredService<BriefService>().GetAsync(day))!.Id;
        void Start() => meetings.Start(day, brief, SignIn.Analyst.UserId, SignIn.Analyst.Name, "", Guid.NewGuid(), 0);
        if (meetingAtOnce) Start();   // before the page has read the brief
        (await robin.HtmlOnce("Started later first")).Should().NotContain("No brief for");
        if (!meetingAtOnce) await robin.Click(p =>
        {
            Start();
            return p.Follow();
        });

        (await robin.HtmlOnce("Following Tester")).Should().Contain("Following Tester");
        meetings.Get(day)!.People.Select(p => p.Name).Should().Contain("Robin Analyst");
        EndMeeting(app, day);
    }
}
