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
        var due = time.GetUtcNow() + Interval;
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // since the last whole check
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var arrived = await ArrivalsAsync(due, stoppingToken);
                var now = time.GetUtcNow();
                var everyone = now >= due;
                if (everyone)
                {
                    due = now + Interval;
                    arrived = [.. active.Take(), .. connections.People];
                    asked.Clear();
                }
                else arrived.RemoveAll(p => asked.Contains(p.UserId));
                if (!options.CurrentValue.DirectoryCheck || (!everyone && arrived.Count == 0)) continue;
                asked.UnionWith(arrived.Select(p => p.UserId));
                await check.RunAsync(arrived, everyone, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Checking people's AD accounts failed; it's tried again at the next check");
            }
        }
    }

    // A setting that can't be read (a word where the number goes) fails every read of the options: the check then fails each
    // time it's due, and says so, rather than at once and again without a pause.
    private TimeSpan Interval
    {
        get
        {
            try { return options.CurrentValue.Interval; }
            catch (Exception) { return new AccessOptions().Interval; }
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
