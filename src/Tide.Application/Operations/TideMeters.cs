using System.Diagnostics.Metrics;

namespace Tide.Application.Operations;

/// <summary>
/// TIDE's own counters (roadmap 22.5), on the meter <see cref="Name"/>, for an operator to alert on: emails sent and
/// failed, feed polls and webhook posts that failed, how long each background job took, and API token sign-ins. Exported
/// only when OTLP is set up (<c>Telemetry:OtlpEndpoint</c>); otherwise nothing listens and each call does nothing. No
/// TIDE data is in them: a job's key, a token's name and an outcome are the only tags.
/// </summary>
public static class TideMeters
{
    public const string Name = "Tide";

    private static readonly Meter Meter = new(Name, AppVersionInfo.Display);

    /// <summary>Emails the relay took (or may have), counted once each, however many recipients.</summary>
    public static readonly Counter<long> EmailsSent = Meter.CreateCounter<long>("tide.email.sent", "{email}", "Emails the relay took");

    /// <summary>Emails the relay refused or that couldn't be handed to it.</summary>
    public static readonly Counter<long> EmailsFailed = Meter.CreateCounter<long>("tide.email.failed", "{email}", "Emails that weren't sent");

    public static readonly Counter<long> FeedPollFailures = Meter.CreateCounter<long>("tide.feed.poll.failures", "{poll}", "Source polls that failed");

    public static readonly Counter<long> WebhookFailures = Meter.CreateCounter<long>("tide.webhook.failures", "{post}", "Webhook posts the receiver didn't take");

    /// <summary>Each background job run's duration, tagged with the job's key and whether it succeeded.</summary>
    public static readonly Histogram<double> JobDuration = Meter.CreateHistogram<double>("tide.job.duration", "s", "How long a background job run took");

    /// <summary>API token sign-ins, tagged with the outcome (<c>ok</c> or <c>refused</c>) and, when ok, the token's name.</summary>
    public static readonly Counter<long> TokenUse = Meter.CreateCounter<long>("tide.api.token.use", "{call}", "API calls signed in with a token");

    internal static void Job(JobDefinition job, DateTimeOffset started, DateTimeOffset finished, bool succeeded) =>
        JobDuration.Record(Math.Max(0, (finished - started).TotalSeconds), new("job", job.Key), new("outcome", succeeded ? "ok" : "failed"));
}
