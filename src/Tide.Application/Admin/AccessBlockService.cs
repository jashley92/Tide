using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Search;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Admin;

/// <summary>An account neither TIDE nor AD could vouch for: blocked only once the administrator says it's right, as a
/// mistyped name would otherwise look like a working block.</summary>
public sealed class UnknownAccountException(string message) : InvalidOperationException(message);

/// <summary>
/// Keeps one person out of TIDE, whatever their AD groups grant (ADR 0034), and lets them back in. A block is in force as
/// soon as it's saved. The blocks TIDE sets and ends by itself are <see cref="AccessBlockUpkeep"/>'s.
/// </summary>
public sealed class AccessBlockService(IAppDbContextFactory dbs, ICurrentUser user, IAccessBlocks blocks, TimeProvider time,
    IDirectoryAccounts? directory = null)
{
    /// <summary>The longest a block with an expiry may last.</summary>
    public static readonly TimeSpan MaxLasts = TimeSpan.FromDays(366);

    /// <summary>How many people <paramref name="rows"/> are about: someone can hold two, an administrator's and TIDE's own.</summary>
    public static int PeopleIn(IEnumerable<AccessBlock> rows) => rows.Select(b => b.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>The blocks in force, newest first.</summary>
    public async Task<IReadOnlyList<AccessBlock>> ListAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        return [.. (await LiveAsync(db, ct)).OrderByDescending(b => b.BlockedAtUtc)];
    }

    /// <summary>
    /// Blocks <paramref name="account"/> (a person's id as TIDE has it, or <c>DOMAIN\name</c>) for <paramref name="lasts"/>,
    /// or until it's lifted. Someone TIDE has seen is blocked before AD is asked anything; AD is then asked their SID, and
    /// without an answer the block stands by name (its <see cref="AccessBlock.WindowsSid"/> null). Any other name is
    /// checked with AD first, and unless it's found there needs <paramref name="confirmed"/>.
    /// </summary>
    /// <exception cref="UnknownAccountException">The name needs confirming.</exception>
    public async Task<AccessBlock> BlockAsync(string account, string reason, TimeSpan? lasts = null, bool confirmed = false, CancellationToken ct = default)
    {
        RequireAdmin();
        account = (account ?? "").Trim();
        reason = (reason ?? "").Trim();
        if (account.Length is 0 or > AccessBlock.MaxUserId) throw new ArgumentException("Choose a person, or type their account as DOMAIN\\name.");
        if (reason.Length is 0 or > AccessBlock.MaxReason) throw new ArgumentException($"Say why, in at most {AccessBlock.MaxReason} characters: it's kept in the audit log.");
        if (lasts is { } l && (l <= TimeSpan.Zero || l > MaxLasts)) throw new ArgumentException($"A block lasts up to {MaxLasts.TotalDays:0} days, or until it's lifted.");
        RefuseSelf(account, null);

        var person = await PersonAsync(account, ct);
        string? sid = null;
        if (person is null)
        {
            if (directory is not null && !account.Contains('\\')) throw new ArgumentException("Type the account with its domain: DOMAIN\\name.");
            var found = directory is null ? null : await directory.LookAsync(account);
            if (found?.Sid is not null)
            {
                // As a sign-in names it: a domain typed another way (its DNS name) would match nobody.
                (account, sid) = (found.Account ?? account, found.Sid);
                RefuseSelf(account, sid);
                person = await PersonAsync(account, ct);
            }
            else if (!confirmed) throw new UnknownAccountException(Unknown(account, found));
        }

        var userId = person?.Sid ?? account;
        var name = string.IsNullOrWhiteSpace(person?.DisplayName) ? userId : person.DisplayName;
        var block = await dbs.SerializedAsync(async db =>
        {
            var live = await LiveAsync(db, ct);
            // Two administrators blocking each other at once: the second reads the first's here, and is refused.
            RefuseBlocked(live);
            if (live.Any(b => b.Origin == BlockOrigin.Manual && b.IsOf(userId, sid))) throw new InvalidOperationException($"{name} is already blocked.");
            var now = time.GetUtcNow();
            var row = new AccessBlock
            {
                UserId = userId, WindowsSid = sid, DisplayName = name, Reason = reason,
                Origin = BlockOrigin.Manual, BlockedAtUtc = now, BlockedBy = user.UserId, ExpiresAtUtc = now + lasts,
            };
            db.AccessBlocks.Add(row);
            return row;
        }, ct);
        blocks.Enforce(block);

        // It's in force: a closed tab or a directory that doesn't answer takes nothing back from here.
        if (sid is not null || directory is null || await directory.LookAsync(userId) is not { Sid: { } known } late) return block;
        if (string.Equals(known, user.WindowsSid, StringComparison.OrdinalIgnoreCase))
        {
            // Their own account by another name, which AD didn't say when it was typed.
            await LiftAsync(block.Id, CancellationToken.None);
            RefuseSelf(account, known);
        }
        // A name TIDE didn't know is kept as a sign-in gives it, which is what the senders and pickers go by.
        if (await AccessBlockUpkeep.FillAsync(dbs, block.Id, known, person is null ? late.Account : null, CancellationToken.None) is not { } filled) return block;
        blocks.Reload();
        return filled;
    }

    /// <summary>Ends a block. One TIDE set comes back at the next check while the account is still disabled in AD.</summary>
    public async Task LiftAsync(Guid id, CancellationToken ct = default)
    {
        RequireAdmin();
        await dbs.SerializedAsync(async db =>
        {
            RefuseBlocked(await LiveAsync(db, ct));
            var row = await db.AccessBlocks.FirstOrDefaultAsync(b => b.Id == id, ct) ?? throw new KeyNotFoundException("That block no longer exists.");
            if (row.LiftedAtUtc is null) (row.LiftedAtUtc, row.LiftedBy) = (time.GetUtcNow(), user.UserId);
        }, ct);
        blocks.Reload();
    }

    private static string Unknown(string account, DirectoryAccount? found) =>
        $"TIDE has never seen {account}" + found?.State switch
        {
            null => "",
            DirectoryState.NotFound => ", and Active Directory has no such account",
            _ => ", and Active Directory didn't answer, so the name can't be checked",
        } + ". A mistyped name blocks nobody.";

    private async Task<List<AccessBlock>> LiveAsync(IAppDbContext db, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return [.. (await db.AccessBlocks.AsNoTracking().Where(b => b.LiftedAtUtc == null).ToListAsync(ct)).Where(b => b.IsLive(now))];
    }

    private async Task<AppUser?> PersonAsync(string account, CancellationToken ct)
    {
        await using var db = await dbs.CreateAsync(ct);
        var exact = SearchText.Literal(account);   // ignoring case on both providers
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => EF.Functions.Like(u.Sid, exact, SearchText.Escape), ct);
    }

    private void RefuseSelf(string account, string? sid)
    {
        if (string.Equals(account, user.UserId, StringComparison.OrdinalIgnoreCase)
            || (sid is not null && string.Equals(sid, user.WindowsSid, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("You can't block yourself. Ask another administrator.");
    }

    private void RefuseBlocked(List<AccessBlock> live)
    {
        if (live.Any(b => b.IsOf(user.UserId, user.WindowsSid))) throw new ForbiddenException("Only an administrator can block people.");
    }

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator can block people.");
    }
}
