using Tide.Application.Content;
using Tide.Application.Operations;
using Tide.Application.Rotation;

namespace Tide.Web.Services;

/// <summary>
/// Keeps the brief rotation's coming weeks filled from its cycle (<see cref="RotationService.KeepFilledAsync"/>): a pass
/// a day while this process holds the job lease, the first a few minutes after start-up, so a week that comes into the
/// next 16 has its presenter, and someone joining or leaving on a week set ahead takes effect.
/// </summary>
public sealed class RotationCycleHostedService(IServiceScopeFactory scopes, JobMonitor jobs, IJobLease lease, TimeProvider time,
    ILogger<RotationCycleHostedService> log) : BackgroundService
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(FirstDelay, time, stoppingToken); }
        catch (OperationCanceledException) { return; }
        var job = JobMonitor.RotationCycle;
        while (!stoppingToken.IsCancellationRequested)
        {
            await jobs.PassAsync(job, lease, job.Interval, null, () => RunAsync(stoppingToken), log,
                "Filling the brief rotation's coming weeks failed; it's tried again tomorrow, and on the next change to the cycle.", stoppingToken);
            try { await Task.Delay(job.Interval, time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task<string?> RunAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var set = await scope.ServiceProvider.GetRequiredService<RotationService>().KeepFilledAsync(ct);
        return set == 0 ? null : $"Set {Words.Plural(set, "coming week")} from the cycle.";
    }
}
