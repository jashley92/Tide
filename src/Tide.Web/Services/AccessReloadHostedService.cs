using Tide.Application.Admin;
using Tide.Infrastructure.Security;

namespace Tide.Web.Services;

/// <summary>
/// Reads the role mappings and access blocks again every <see cref="Every"/> (ADR 0034), so a change this process wasn't
/// told of takes effect: another process's, or a row changed on the server when no administrator can get in. It first
/// closes the blocks whose expiry has passed. Every process does it: each keeps its own copy.
/// </summary>
public sealed class AccessReloadHostedService(IServiceScopeFactory scopes, RoleDirectory directory, TimeProvider time,
    ILogger<AccessReloadHostedService> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Every, time, stoppingToken);
                await PassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    internal async Task PassAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AccessBlockUpkeep>().CloseExpiredAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogDebug(ex, "Couldn't close the expired access blocks; they no longer apply, and it's tried again shortly");
        }
        directory.Refresh();
    }
}
