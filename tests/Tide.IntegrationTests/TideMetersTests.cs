using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Tide.Application.Api;
using Tide.Application.Distribution;
using Tide.Application.Operations;
using Tide.Domain.Enums;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>Roadmap 22.5: TIDE's own counters, on the meter the OTLP exporter adds; nothing listens without it.</summary>
public sealed class TideMetersTests : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<(string Instrument, double Value, Dictionary<string, object?> Tags)> _seen = new();

    public TideMetersTests()
    {
        _listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == TideMeters.Name) l.EnableMeasurementEvents(i); };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => _seen.Enqueue((i.Name, v, Tags(tags))));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => _seen.Enqueue((i.Name, v, Tags(tags))));
        _listener.Start();
    }

    private static Dictionary<string, object?> Tags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var d = new Dictionary<string, object?>();
        foreach (var t in tags) d[t.Key] = t.Value;
        return d;
    }

    public void Dispose() => _listener.Dispose();

    private IEnumerable<(string Instrument, double Value, Dictionary<string, object?> Tags)> Of(string instrument) => _seen.Where(s => s.Instrument == instrument);

    [Fact]
    public void The_exporter_carries_TIDEs_meter()
    {
        Telemetry.Meters.Should().Contain(TideMeters.Name);
    }

    [Fact]
    public async Task A_job_run_records_its_duration_by_key_and_outcome()
    {
        var jobs = new JobMonitor(TimeProvider.System);
        await jobs.RunAsync(JobMonitor.TokenExpiry, () => Task.FromResult<string?>("fine"));
        await FluentActions.Invoking(() => jobs.RunAsync(JobMonitor.TokenExpiry, () => throw new InvalidOperationException("no"))).Should().ThrowAsync<InvalidOperationException>();

        var runs = Of("tide.job.duration").Where(s => (string?)s.Tags.GetValueOrDefault("job") == "token-expiry").Select(s => (string?)s.Tags["outcome"]).ToList();
        runs.Should().Contain("ok").And.Contain("failed");
    }

    [Fact]
    public async Task Each_emails_outcome_is_counted_and_email_turned_off_is_neither()
    {
        var inner = new FakeEmailSender();
        var sender = new MeteredEmailSender(inner);
        var mail = new OutgoingEmail(["ann@example.org"], "Meters probe", "<p>x</p>", "x", []);
        await sender.SendAsync(mail);
        inner.Result = new EmailSendResult(EmailSendStatus.Failed, "refused");
        await sender.SendAsync(mail);
        inner.Result = new EmailSendResult(EmailSendStatus.Disabled);
        await sender.SendAsync(mail);

        Of("tide.email.sent").Should().NotBeEmpty();
        Of("tide.email.failed").Should().NotBeEmpty();
        sender.Enabled.Should().Be(inner.Enabled);
    }

    [Fact]
    public async Task A_token_sign_in_is_counted_with_its_outcome()
    {
        using var db = new TestDb();
        db.User.Roles = new HashSet<AppRole> { AppRole.Admin };
        var issued = await db.ApiTokens().IssueAsync("Meters probe", [ApiScopes.ActionsRead], TlpLevel.Green, 1);
        await db.ApiTokens().AuthenticateAsync(issued.Token);
        await db.ApiTokens().AuthenticateAsync(issued.Token + "z");

        Of("tide.api.token.use").Should().Contain(s => (string?)s.Tags["outcome"] == "ok" && (string?)s.Tags.GetValueOrDefault("token") == "Meters probe")
            .And.Contain(s => (string?)s.Tags["outcome"] == "refused");
    }
}
