using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;

namespace Tide.Application.Security;

/// <summary>Who's blocked (<see cref="Domain.Entities.AccessBlock"/>), for the senders and pickers that go by the user mirror
/// rather than by someone's live access: they leave a blocked person out.</summary>
internal static class BlockedPeople
{
    /// <summary>The ids of the people blocked, ignoring case. A block past its expiry counts until it's closed (within
    /// moments).</summary>
    public static async Task<IReadOnlySet<string>> IdsAsync(IAppDbContext db, CancellationToken ct) =>
        (await db.AccessBlocks.AsNoTracking().Where(b => b.LiftedAtUtc == null).Select(b => b.UserId).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
