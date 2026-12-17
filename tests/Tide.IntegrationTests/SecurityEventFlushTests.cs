using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Security;
using Tide.TestSupport;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>Roadmap 22.3: a burst of failures that goes quiet still reaches the SOC with its count, on a timer and at shutdown.</summary>
public class SecurityEventFlushTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly RecordedSecurityEvents _sink = new();

    private SecurityEventLog BurstOfThree()
    {
        var log = new SecurityEventLog(_clock, NullLoggerFactory.Instance, [_sink]);
        for (var i = 0; i < 3; i++) log.Record(SecurityEventKind.TokenSignInFailed, "a caller at 10.0.0.9", "A token that isn't valid", burstKey: "abcd");
        _sink.Written.Should().ContainSingle("the first is written; the other two are held");
        _clock.Now += TimeSpan.FromSeconds(61);
        return log;
    }

    [Fact]
    public async Task A_held_count_is_written_after_the_minute_with_no_further_event()
    {
        var ticks = new ManualClock();
        using var flusher = new SecurityEventFlushHostedService(BurstOfThree(), ticks);
        await flusher.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && ticks.Pending == 0; i++) await Task.Delay(10);

        ticks.Advance(SecurityEventFlushHostedService.Every);
        for (var i = 0; i < 200 && _sink.Written.Count < 2; i++) await Task.Delay(10);

        _sink.Written.Should().HaveCount(2);
        _sink.Written[1].Count.Should().Be(2, "the two held in the minute");
        await flusher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_held_count_is_written_as_the_host_stops()
    {
        using var flusher = new SecurityEventFlushHostedService(BurstOfThree(), new ManualClock());
        await flusher.StartAsync(CancellationToken.None);
        await flusher.StopAsync(CancellationToken.None);
        _sink.Written.Should().HaveCount(2);
        _sink.Written[1].Count.Should().Be(2);
    }

    [Fact]
    public async Task A_count_held_in_the_current_minute_is_written_as_the_host_stops()
    {
        var log = new SecurityEventLog(_clock, NullLoggerFactory.Instance, [_sink]);
        for (var i = 0; i < 40; i++) log.Record(SecurityEventKind.TokenSignInFailed, "a caller at 10.0.0.9", "A token that isn't valid", burstKey: "abcd");
        _clock.Now += TimeSpan.FromSeconds(20);

        using var flusher = new SecurityEventFlushHostedService(log, new ManualClock());
        await flusher.StartAsync(CancellationToken.None);
        await flusher.StopAsync(CancellationToken.None);

        _sink.Written.Should().HaveCount(2, "the minute isn't over, but the app is stopping");
        _sink.Written[1].Count.Should().Be(39);
    }
}
