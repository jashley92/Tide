using Tide.Domain.Common;

namespace Tide.Domain.Entities;

/// <summary>Who set an <see cref="AccessBlock"/>.</summary>
public enum BlockOrigin
{
    /// <summary>An administrator, on Access &amp; distribution (or a row written on the server: the break-glass).</summary>
    Manual = 0,

    /// <summary>TIDE itself, on finding the person's AD account disabled. Lifted by itself once the account is enabled
    /// again; that never lifts a <see cref="Manual"/> one.</summary>
    Directory = 1,
}

/// <summary>
/// One person kept out of TIDE whatever their AD groups grant (ADR 0034). In force from <see cref="BlockedAtUtc"/> until it's
/// lifted or expires; a lifted one is kept, as a revoked API token is. A person is blocked while any of theirs is in force.
/// </summary>
public class AccessBlock : Entity
{
    public const int MaxUserId = 256;
    public const int MaxSid = 184;
    public const int MaxReason = 400;

    /// <summary>What <see cref="LiftedBy"/> says when <see cref="ExpiresAtUtc"/> passed.</summary>
    public const string ByExpiry = "expiry";

    /// <summary>Who TIDE's own blocks are by.</summary>
    public const string BySystem = "system";

    /// <summary>The id TIDE knows the person by (<see cref="AppUser.Sid"/>): <c>DOMAIN\sam</c> with a Windows sign-in, never
    /// a SID. Compared ignoring case.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>The account's real SID, which survives a rename; null while AD hasn't said it.</summary>
    public string? WindowsSid { get; set; }

    public string DisplayName { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public BlockOrigin Origin { get; set; }
    public DateTimeOffset BlockedAtUtc { get; set; }
    public string BlockedBy { get; set; } = string.Empty;

    /// <summary>When it ends by itself; null for until it's lifted.</summary>
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public DateTimeOffset? LiftedAtUtc { get; set; }
    public string? LiftedBy { get; set; }

    public bool IsLive(DateTimeOffset now) => LiftedAtUtc is null && (ExpiresAtUtc is null || ExpiresAtUtc > now);

    /// <summary>
    /// Whether it's about the person with this id and SID. The SIDs decide when both are known, so a renamed account stays
    /// blocked and a newcomer given its old name isn't; otherwise the id does.
    /// </summary>
    public bool IsOf(string? userId, string? windowsSid) =>
        !string.IsNullOrEmpty(WindowsSid) && !string.IsNullOrEmpty(windowsSid)
            ? string.Equals(WindowsSid, windowsSid, StringComparison.OrdinalIgnoreCase)
            : !string.IsNullOrEmpty(userId) && string.Equals(UserId, userId, StringComparison.OrdinalIgnoreCase);
}
