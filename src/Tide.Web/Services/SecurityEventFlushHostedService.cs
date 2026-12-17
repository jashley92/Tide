using Tide.Application.Security;

namespace Tide.Web.Services;

/// <summary>
/// Writes the count of a finished burst of failures (roadmap 22.3) without waiting for another event: every
/// <see cref="Every"/> it calls <see cref="SecurityEventLog.Flush"/>, and <see cref="SecurityEventLog.FlushAll"/> as the
/// host stops, so a burst that goes quiet still reaches the SOC with its count within a minute or so, and a recycle
/// doesn't lose one still in its minute.
/// </summary>
public sealed class SecurityEventFlushHostedService(SecurityEventLog events, TimeProvider time) : BackgroundService
{
    /// <summary>How often it looks for a burst whose minute is over.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(Every, time, stoppingToken); }
            catch (OperationCanceledException) { return; }
            events.Flush();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        events.FlushAll();
    }
}
