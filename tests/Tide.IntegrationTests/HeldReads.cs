using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tide.IntegrationTests;

/// <summary>
/// Holds the next async read whose SQL names <see cref="Arm"/>'s table until <see cref="Release"/>, so a newer load can
/// overtake it: a page's guard against an older, slower answer landing last. It awaits rather than blocking its thread,
/// so a renderer stays free meanwhile. On the whole app's contexts (<see cref="HeldMeetingReadApp"/>) and on every
/// <see cref="TestDb"/>'s (<see cref="TestDb.Held"/>). Once per <see cref="Arm"/>; it gives up after 30 seconds.
/// </summary>
public sealed class HeldReads : DbCommandInterceptor
{
    private string? _table;
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => _reached.Task;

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
        if (_table is { } table && command.CommandText.Contains(table, StringComparison.Ordinal)
            && Interlocked.CompareExchange(ref _table, null, table) == table)
        {
            _reached.TrySetResult();
            // A test that fails before it releases the read doesn't leave it waiting for ever.
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        return result;
    }
}
