using Microsoft.Extensions.Options;
using Tide.Web.Security;

namespace Tide.Web.Services;

/// <summary>
/// Runs the check of people's AD accounts (<see cref="DirectoryCheck"/>) every <c>Access:DirectoryCheckMinutes</c>, over
/// everyone with a page open or a request since the last one, and on someone who appears in between, without holding up
/// their request. Every process runs it, whoever holds the job lease: who's active is in each one's own memory.
/// Registered only with Windows sign-in.
/// </summary>
public sealed class DirectoryCheckHostedService(DirectoryCheck check, ActivePeople active, OpenConnections connections,
    IOptionsMonitor<AccessOptions> options, TimeProvider time, ILogger<DirectoryCheckHostedService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var due = time.GetUtcNow() + options.CurrentValue.Interval;
        var checkedAt = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var arrived = await ArrivalsAsync(due, stoppingToken);
                var now = time.GetUtcNow();
                var interval = options.CurrentValue.Interval;
                var everyone = now >= due;
                if (everyone)
                {
                    due = now + interval;
                    arrived = [.. active.Take(), .. connections.People];
                    foreach (var old in checkedAt.Where(c => now - c.Value >= interval).Select(c => c.Key).ToList()) checkedAt.Remove(old);
                }
                else arrived.RemoveAll(p => checkedAt.TryGetValue(p.UserId, out var at) && now - at < interval);
                if (!options.CurrentValue.DirectoryCheck) continue;
                foreach (var who in arrived) checkedAt[who.UserId] = now;
                await check.RunAsync(arrived, everyone, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Checking people's AD accounts failed; it's tried again at the next check");
            }
        }
    }

    // Whoever turned up, as soon as someone does; no one once the next whole check is due.
    private async Task<List<Person>> ArrivalsAsync(DateTimeOffset due, CancellationToken ct)
    {
        var arrived = new List<Person>();
        var left = due - time.GetUtcNow();
        if (left <= TimeSpan.Zero) return arrived;
        using var timer = new CancellationTokenSource(left, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, ct);
        try { await active.Arrivals.WaitToReadAsync(either.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return arrived; }
        while (active.Arrivals.TryRead(out var who)) arrived.Add(who);
        return arrived;
    }
}
