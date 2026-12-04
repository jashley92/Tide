namespace Tide.Web.Services;

/// <summary>
/// A page's overlapping loads, counted, so one it has moved on from is dropped: each load calls <see cref="Begin"/> and
/// stops at its next await once the check it got back says it's gone (a newer load began, or <see cref="Drop"/> was
/// called), keeping nothing more. Used on a Blazor circuit, one event at a time, so it needs no locking.
/// </summary>
public sealed class ReadSequence
{
    private int _current;

    /// <summary>Starts a load; the check returned is true once the page has moved on from it.</summary>
    public Func<bool> Begin()
    {
        var read = ++_current;
        return () => read != _current;
    }

    /// <summary>Drops whatever load is still running.</summary>
    public void Drop() => _current++;
}
