using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Operations;
using Tide.TestSupport;

namespace Tide.IntegrationTests;

/// <summary>
/// The hold a test arms is the page's: the app's own background jobs read past it. The statistics job reads every table
/// as the app starts; on a loaded machine its read came after the arm, took the hold, and the page's read it was meant for
/// ran unheld (PresentDiscussedKeyTests ticked twice: docs/development/flaky-tests-2026-12.md).
/// </summary>
[Trait(Areas.Trait, Areas.Present)]
public class HeldReadsTests
{
    [Fact]
    public async Task AReadByTheAppsBackgroundJobs_IsNeverHeld()
    {
        await using var app = new HeldMeetingReadApp();
        // Armed before the app starts, so the statistics job's first pass is sure to read the table while it's armed.
        app.Held.Arm("FROM \"BriefItems\"");
        var jobs = app.Services.GetRequiredService<JobMonitor>();

        (await Poll.Until(() => jobs.Get(JobMonitor.Statistics).LastSuccessUtc is not null, seconds: 30))
            .Should().BeTrue("the statistics job's first pass finishes, its read of the brief items not held");
        app.Held.Reached.IsCompleted.Should().BeFalse("only a read the test's own steps make takes the hold");
        app.Held.Release();
    }
}
