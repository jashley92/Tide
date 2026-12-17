using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tide.IntegrationTests;

/// <summary>
/// Holds the next async read whose SQL names <see cref="Arm"/>'s table until <see cref="Release"/>, so a newer load can
/// overtake it: a page's guard against an older, slower answer landing last. It awaits rather than blocking its thread,
/// so a renderer stays free meanwhile. On the whole app's contexts (<see cref="HeldMeetingReadApp"/>) and on every
/// <see cref="TestDb"/>'s (<see cref="TestDb.Held"/>). Once per <see cref="Arm"/>; it gives up after 30 seconds.
/// The app's own background jobs (<see cref="StartingBackgroundJobs"/>) are never held: the statistics job reads every
/// table at startup, and on a loaded machine it could take the hold meant for the page, which then ran unheld.
/// </summary>
public sealed class HeldReads : DbCommandInterceptor
{
    private string? _table;
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => _reached.Task;

    private static readonly AsyncLocal<bool> Background = new();

    /// <summary>
    /// Runs <paramref name="start"/> with what it starts marked as the app's background jobs, whose reads are never
    /// held: the host's start (<see cref="HeldMeetingReadApp"/>), so every hosted service's loop carries the mark.
    /// </summary>
    public static T StartingBackgroundJobs<T>(Func<T> start)
    {
        Background.Value = true;
        try { return start(); }
        finally { Background.Value = false; }
    }

    public void Arm(string table)
    {
        _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _table = table;
    }

    public void Release() => _release.TrySetResult();

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (!Background.Value && _table is { } table && command.CommandText.Contains(table, StringComparison.Ordinal)
            && Interlocked.CompareExchange(ref _table, null, table) == table)
        {
            _reached.TrySetResult();
            // A test that fails before it releases the read doesn't leave it waiting for ever.
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        return result;
    }
}
