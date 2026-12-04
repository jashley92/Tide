using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;

namespace Tide.Application.Settings;

/// <summary>
/// A moment a background job keeps in a settings row (the CVE refresh's last run, the latest prune's cutoff), read and
/// written one way: invariant, round-trip ("o"), UTC, updated by "system".
/// </summary>
internal static class SystemStamps
{
    public static DateTimeOffset? Parse(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    public static async Task<DateTimeOffset?> ReadAsync(IAppDbContext db, string key, CancellationToken ct) =>
        Parse(await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct));

    /// <summary>Sets <paramref name="key"/> to <paramref name="at"/>, unsaved. With <paramref name="onlyLater"/>, a stamp
    /// already at or after it is kept, and false is returned.</summary>
    public static async Task<bool> WriteAsync(IAppDbContext db, string key, DateTimeOffset at, DateTimeOffset now, CancellationToken ct, bool onlyLater = false)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (onlyLater && Parse(row?.Value) >= at) return false;
        if (row is null) db.Settings.Add(row = new AppSetting { Key = key });
        row.Value = at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        row.UpdatedAtUtc = now;
        row.UpdatedBy = "system";
        return true;
    }
}
