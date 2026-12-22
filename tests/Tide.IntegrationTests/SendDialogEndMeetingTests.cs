using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Briefs;
using Tide.Domain.Enums;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>The app on a clock a test sets, on a weekday morning: the meeting time is 10:30.</summary>
public sealed class EarlyMeetingApp : TideApp
{
    // A Wednesday in the org's zone (New York, EST in November).
    public static DateTimeOffset At(int hour, int minute) => new(2026, 11, 4, hour, minute, 0, TimeSpan.FromHours(-5));

    public TestClock Clock { get; } = new(At(8, 0));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Clock));
    }
}

/// <summary>Ending the meeting from the Send dialog, with its Held at box left as it is.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class SendDialogEndMeetingTests(EarlyMeetingApp app) : IClassFixture<EarlyMeetingApp>
{
    [Theory]
    [InlineData(4, 9, 50, 9, 50)]     // today's, before the meeting time: it was held early, so now
    [InlineData(4, 11, 15, 10, 30)]   // today's, after it
    [InlineData(3, 9, 50, 10, 30)]    // a day gone by
    public async Task EndingTheMeeting_RecordsTheMeetingTime_OrNowWhenTodaysHasntComeYet(int day, int hour, int minute, int heldHour, int heldMinute)
    {
        var date = new DateOnly(2026, 11, day);
        app.Clock.Now = EarlyMeetingApp.At(8, 0);   // the dialog is opened first thing, for a test copy
        Guid brief;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var briefs = scope.ServiceProvider.GetRequiredService<BriefService>();
            brief = (await briefs.GetOrStartAsync(date)).Id;
            // The theory's rows share the day: put back to ready by the row before.
            if ((await briefs.GetAsync(date))!.Status == BriefStatus.Presented) await briefs.ReopenAsync(brief);
        }
        await using var panel = await RenderAsync<DistributePanel>(app, "/", new() { ["Date"] = date, ["BriefId"] = brief, ["MeetingHeld"] = false });

        app.Clock.Now = EarlyMeetingApp.At(hour, minute);
        await panel.Click(p => p.EndMeeting());

        await using var check = SignedIn(app, SignIn.Analyst);
        var saved = (await check.ServiceProvider.GetRequiredService<BriefService>().GetAsync(date))!;
        saved.Status.Should().Be(BriefStatus.Presented, "the meeting isn't in the future");
        saved.MeetingHeldAtUtc.Should().Be(new DateTimeOffset(2026, 11, day, heldHour, heldMinute, 0, TimeSpan.FromHours(-5)).ToUniversalTime());
    }
}
