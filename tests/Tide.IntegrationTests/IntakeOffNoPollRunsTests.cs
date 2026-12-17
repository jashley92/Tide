using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Intake;
using Tide.Application.Operations;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>With intake switched off, no source is polled, so a pass records no run of "Polling the sources": the job
/// history isn't filled with a "0 new items" success every minute, and Diagnostics doesn't show an off job as just run.</summary>
[Trait(Areas.Trait, Areas.Intake)]
public class IntakeOffNoPollRunsTests
{
    [Fact]
    public async Task APassWithIntakeOff_RecordsNoPollingRun()
    {
        using var rig = new SettingsRig(new() { ["Intake:Enabled"] = "false" });
        var jobs = new JobMonitor(TimeProvider.System);
        var hosted = new IntakeHostedService(rig.Get<IServiceScopeFactory>(), new ChangeFeed(), jobs, new HeldLease(), rig.Get<IOptionsMonitor<IntakeOptions>>(),
            rig.Get<IOptionsMonitor<CveOptions>>(), TimeProvider.System, NullLogger<IntakeHostedService>.Instance);

        await hosted.PassAsync(CancellationToken.None);
        await hosted.PassAsync(CancellationToken.None);

        jobs.Get(JobMonitor.FeedPoll).Should().Match<JobState>(s => !s.Enabled && s.NextDueUtc == null);
        jobs.Get(JobMonitor.FeedPoll).LastFinishedUtc.Should().BeNull("polling is off, so nothing was polled");
        jobs.TakeFinished().Where(r => r.Job == JobMonitor.FeedPoll.Key).Should().BeEmpty("an off job's passes aren't runs for the job history");
    }
}
