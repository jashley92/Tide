using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Security;
using Tide.TestSupport;

namespace Tide.UnitTests;

/// <summary>Security events for a SOC (roadmap 22.3): fixed, documented ids, and failures held to one event a minute.</summary>
public class SecurityEventTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly RecordedSecurityEvents _sink = new();

    private SecurityEventLog Log() => new(_clock, NullLoggerFactory.Instance, [_sink]);

    [Fact]
    public void Every_event_id_is_documented_for_the_SOC_with_its_name()
    {
        var doc = DeployScriptTests.ReadText("docs", "operations", "troubleshooting.md");
        foreach (var kind in Enum.GetValues<SecurityEventKind>())
            doc.Should().Contain($"| {(int)kind} | {kind} |", "troubleshooting.md lists every security event id");
        Enum.GetValues<SecurityEventKind>().Select(k => (int)k).Should().OnlyHaveUniqueItems().And.AllSatisfy(id => id.Should().BeInRange(7301, 7399));
    }

    [Fact]
    public void A_burst_of_failures_from_one_key_is_one_event_a_minute_with_a_count()
    {
        var log = Log();
        for (var i = 0; i < 5; i++) log.Record(SecurityEventKind.TokenSignInFailed, "a caller at 10.0.0.9", "A token that isn't valid", burstKey: "abcd");
        log.Record(SecurityEventKind.TokenSignInFailed, "a caller at 10.0.0.9", "A token that isn't valid", burstKey: "wxyz");
        _sink.Written.Should().HaveCount(2, "one for each token hint");

        _clock.Now += TimeSpan.FromSeconds(61);
        log.Record(SecurityEventKind.TokenSignInFailed, "a caller at 10.0.0.9", "A token that isn't valid", burstKey: "abcd");
        var written = _sink.Written;
        written.Should().HaveCount(3, "the other hint's burst held nothing, so it ends without an event");
        written[2].Count.Should().Be(5, "the four held in the first minute and this one");
        written[2].Message.Should().Contain("Count: 5");

        // A token issued isn't a failure: never held. The next event of any kind writes a finished burst's count.
        for (var i = 0; i < 3; i++) log.Record(SecurityEventKind.AccessDenied, "CONTOSO\\pat", "Refused at GET /admin.");
        _clock.Now += TimeSpan.FromSeconds(61);
        log.Record(SecurityEventKind.TokenIssued, "Ann Admin (S-1-5-21-1)", "Issued the API token \"XSOAR\" (····9f2a).");
        _sink.Of(SecurityEventKind.TokenIssued).Should().ContainSingle();
        _sink.Of(SecurityEventKind.AccessDenied).Select(e => e.Count).Should().Equal(1, 2);
    }

    [Fact]
    public void A_flood_of_new_keys_shares_one_burst_past_the_cap()
    {
        var log = Log();
        for (var i = 0; i < SecurityEventLog.MaxBursts + 50; i++)
            log.Record(SecurityEventKind.CircuitOriginRefused, "a browser", "Refused", burstKey: "https://evil" + i);
        _sink.Written.Should().HaveCount(SecurityEventLog.MaxBursts + 1, "every key past the cap counts in one burst");
    }

    [Fact]
    public void An_event_is_one_record_whatever_the_caller_names()
    {
        Log().Record(SecurityEventKind.AccessDenied, "eve\r\nWho: admin", new string('x', 1000));
        var e = _sink.Written.Single();
        e.Who.Should().NotContain("\n");
        e.What.Length.Should().BeLessThan(410);
        e.Message.Should().StartWith("TIDE security event 7301 AccessDenied: ").And.Contain("When: 2026-12-10T09:00:00Z");
    }

    [Fact]
    public void A_sink_that_throws_never_fails_what_it_records()
    {
        var log = new SecurityEventLog(_clock, NullLoggerFactory.Instance, [new Throwing(), _sink]);
        log.Record(SecurityEventKind.TokenRevoked, "Ann", "Revoked");
        _sink.Written.Should().ContainSingle("the next sink still gets it");
    }

    private sealed class Throwing : ISecurityEventSink
    {
        public void Write(SecurityEvent e) => throw new InvalidOperationException("the log is full");
    }
}
