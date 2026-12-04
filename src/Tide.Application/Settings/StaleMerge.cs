using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Articles;

namespace Tide.Application.Settings;

/// <summary>
/// The three-way rule a page's save keeps to, for each value it shows: one the page didn't change keeps what's stored
/// now (someone else's change to it stands); one it changed is saved, unless what's stored now is neither what the page
/// loaded nor what it submits, when someone else has changed it since and the save is refused as stale rather than
/// putting theirs back.
/// </summary>
public static class StaleMerge
{
    /// <summary>Whether someone else has changed the value since the page loaded it, to something other than what the page
    /// submits.</summary>
    public static bool Conflicts<T>(T loaded, T mine, T now) =>
        !EqualityComparer<T>.Default.Equals(now, loaded) && !EqualityComparer<T>.Default.Equals(now, mine);

    /// <summary>The value to save: <paramref name="now"/> when the page left it as it loaded it, else
    /// <paramref name="mine"/>, setting <paramref name="stale"/> when it <see cref="Conflicts"/>.</summary>
    public static T Pick<T>(T mine, T loaded, T now, ref bool stale)
    {
        if (EqualityComparer<T>.Default.Equals(mine, loaded)) return now;
        if (Conflicts(loaded, mine, now)) stale = true;
        return mine;
    }
}

/// <summary>Running a settings save's check and the save it guards as one serializable transaction.</summary>
public static class StaleSave
{
    /// <summary>Runs <paramref name="change"/> serialized (<see cref="SerializedChanges.SerializedAsync{T}"/>). Another save
    /// that added the same setting's row first (<see cref="OperationalSettingsService.KeyTaken"/>) is as stale as a change
    /// seen before saving: <paramref name="stale"/> is thrown.</summary>
    public static async Task<T> SerializedAsync<T>(IAppDbContextFactory dbs, StaleEditException stale, Func<IAppDbContext, Task<T>> change,
        CancellationToken ct)
    {
        try { return await dbs.SerializedAsync(change, ct); }
        catch (DbUpdateException e) when (OperationalSettingsService.KeyTaken(e)) { throw stale; }
    }

    /// <inheritdoc cref="SerializedAsync{T}"/>
    public static Task SerializedAsync(IAppDbContextFactory dbs, StaleEditException stale, Func<IAppDbContext, Task> change, CancellationToken ct) =>
        SerializedAsync(dbs, stale, async db => { await change(db); return true; }, ct);
}
