using Tide.Application.Abstractions;
using Tide.Application.Api;
using Tide.Application.Distribution;
using Tide.Application.Operations;

namespace Tide.Web.Services;

/// <summary>
/// Warns administrators before an API token in use expires (<see cref="TokenExpiryWarnings"/>, roadmap 22.2): a pass
/// every hour while this process holds the job lease, the first a few minutes after start-up. Each warning goes once.
/// </summary>
public sealed class TokenExpiryHostedService(IServiceScopeFactory scopes, JobMonitor jobs, IJobLease lease, TimeProvider time,
    ILogger<TokenExpiryHostedService> log) : BackgroundService
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(FirstDelay, time, stoppingToken); }
        catch (OperationCanceledException) { return; }
        var job = JobMonitor.TokenExpiry;
        while (!stoppingToken.IsCancellationRequested)
        {
            await jobs.PassAsync(job, lease, job.Interval, null, () => RunAsync(stoppingToken), log,
                "The API token expiry warnings failed; they're tried again in an hour.", stoppingToken);
            try { await Task.Delay(job.Interval, time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task<string?> RunAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync(ct);
        return await TokenExpiryWarnings.RunAsync(db, scope.ServiceProvider.GetRequiredService<IEmailSender>(), time.GetUtcNow(), ct);
    }
}
