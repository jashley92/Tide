using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;

namespace Tide.Application.Admin;

/// <summary>
/// What TIDE does to access blocks by itself, as the system and with no one's permission checked: ends the expired ones,
/// learns a blocked person's SID, and sets and lifts the ones that follow AD (<see cref="BlockOrigin.Directory"/>). Never
/// called for a person's request; that's <see cref="AccessBlockService"/>.
/// </summary>
public sealed class AccessBlockUpkeep(IAppDbContextFactory dbs, IAccessBlocks blocks, TimeProvider time)
{
    /// <summary>Marks the blocks whose expiry has passed as lifted, so their end is audited and is a security event. They
    /// stopped applying at that moment, whenever this runs.</summary>
    public async Task CloseExpiredAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        await LiftAsync(b => b.ExpiresAtUtc <= now, AccessBlock.ByExpiry, ct);
    }

    /// <summary>Keeps the SID a blocked person signed in with, for a block made by name alone.</summary>
    public async Task FillSidAsync(Guid id, string sid, CancellationToken ct = default)
    {
        if (await FillSidAsync(dbs, id, sid, ct) is not null) blocks.Reload();
    }

    /// <summary>The block with its SID now kept; null when it had one, or is gone.</summary>
    internal static async Task<AccessBlock?> FillSidAsync(IAppDbContextFactory dbs, Guid id, string sid, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        if (await db.AccessBlocks.FirstOrDefaultAsync(b => b.Id == id && b.WindowsSid == null, ct) is not { } row) return null;
        row.WindowsSid = sid;
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>The blocks TIDE set for a disabled account and hasn't lifted.</summary>
    public async Task<IReadOnlyList<AccessBlock>> FromDirectoryAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        return await LiveFromDirectoryAsync(db, ct);
    }

    /// <summary>Blocks someone whose AD account is disabled, unless TIDE already has. Whether it did.</summary>
    public async Task<bool> BlockFromDirectoryAsync(string userId, string? sid, string reason, CancellationToken ct = default)
    {
        var made = await dbs.SerializedAsync(async db =>
        {
            // Read and written as one, so two processes checking at once don't make two.
            if ((await LiveFromDirectoryAsync(db, ct)).Exists(b => b.IsOf(userId, sid))) return null;
            var name = await db.Users.AsNoTracking().Where(u => u.Sid == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
            var row = new AccessBlock
            {
                UserId = userId, WindowsSid = sid, DisplayName = string.IsNullOrWhiteSpace(name) ? userId : name, Reason = reason,
                Origin = BlockOrigin.Directory, BlockedAtUtc = time.GetUtcNow(), BlockedBy = AccessBlock.BySystem,
            };
            db.AccessBlocks.Add(row);
            return row;
        }, ct);
        if (made is null) return false;
        blocks.Enforce(made);
        return true;
    }

    /// <summary>Lifts a block TIDE set, its account being enabled again. An administrator's is never lifted here.</summary>
    public async Task LiftFromDirectoryAsync(Guid id, CancellationToken ct = default)
    {
        if (await LiftAsync(b => b.Id == id && b.Origin == BlockOrigin.Directory, AccessBlock.BySystem, ct)) blocks.Reload();
    }

    private static Task<List<AccessBlock>> LiveFromDirectoryAsync(IAppDbContext db, CancellationToken ct) =>
        db.AccessBlocks.AsNoTracking().Where(b => b.LiftedAtUtc == null && b.Origin == BlockOrigin.Directory).ToListAsync(ct);

    private async Task<bool> LiftAsync(Expression<Func<AccessBlock, bool>> which, string by, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var rows = await db.AccessBlocks.Where(b => b.LiftedAtUtc == null).Where(which).ToListAsync(ct);
        foreach (var row in rows) (row.LiftedAtUtc, row.LiftedBy) = (time.GetUtcNow(), by);
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
        return rows.Count > 0;
    }
}
