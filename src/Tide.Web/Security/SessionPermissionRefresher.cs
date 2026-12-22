using System.Security.Claims;
using Tide.Application.Abstractions;
using Tide.Application.Security;
using Tide.Domain.Enums;

namespace Tide.Web.Security;

/// <summary>
/// Re-derives a signed-in principal's TIDE roles and permissions from the <em>current</em> role directory.
/// A Blazor circuit keeps the principal it started with, so without this an admin removing an AD-group mapping only
/// reached open sessions when they reconnected. Windows sign-in:
/// roles come from the user's AD groups (the group SIDs/names on the Windows identity) through the current mappings.
/// Dev sign-in: the configured roles stay, their permissions are re-read. AD group membership itself only changes
/// with a new Windows logon — that's the OS token, not something an app can refresh.
/// </summary>
public sealed class SessionPermissionRefresher
{
    private readonly Func<IRoleDirectory> _directoryFactory;
    private readonly bool _windowsMode;
    private readonly SidNames? _sids;
    private readonly WindowsNames _names;
    private readonly IAccessBlocks? _blocks;

    public SessionPermissionRefresher(IRoleDirectory directory, bool windowsMode)
        : this(() => directory, windowsMode) { }

    /// <param name="directory">
    /// Resolved on first use: the directory loads itself through a DbContext whose audit interceptor needs the current
    /// user, whose auth-state provider needs this — taking it eagerly deadlocks the container at startup.
    /// </param>
    /// <param name="sids">The group-name lookup (tests stand in for the directory here); the sign-in's by default.</param>
    /// <param name="names">The display-name and email lookup (tests stand in for AD here); the sign-in's by default.</param>
    /// <param name="blocks">The access blocks in force (null: none). Someone blocked loses everything, whatever AD says or fails
    /// to say.</param>
    public SessionPermissionRefresher(Func<IRoleDirectory> directory, bool windowsMode, SidNames? sids = null, WindowsNames? names = null,
        IAccessBlocks? blocks = null)
    {
        _directoryFactory = directory;
        _windowsMode = windowsMode;
        _sids = sids;
        _names = names ?? WindowsNames.Shared;
        _blocks = blocks;
    }

    private IRoleDirectory Directory => _directoryFactory();

    /// <summary>
    /// The principal with its roles and permissions brought up to date, or <c>null</c> when nothing changed (so the
    /// caller doesn't churn the auth state). Identity claims (name, SID, UPN, groups, the email) are kept as they were.
    /// </summary>
    public ClaimsPrincipal? Refresh(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated != true ? null
            : _blocks.On(principal) is not null ? Stripped(principal)
            : Apply(principal, _windowsMode ? RoleClaimsTransformer.GroupCandidates(principal, _sids) : null);

    /// <summary>As <see cref="Refresh"/>, without holding the caller's thread while group names are looked up. A Windows
    /// session that started with no email (AD slow or down when the circuit connected) also gets its AD address once AD
    /// has answered, so Send a test copy works without a reload.</summary>
    public async Task<ClaimsPrincipal?> RefreshAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true) return null;
        // First: a slow directory mustn't hold this up, and a partial answer from it keeps roles (KeptOnPartialAnswer).
        if (_blocks.On(principal) is not null) return Stripped(principal);
        if (!_windowsMode) return Apply(principal, null);
        var groups = await RoleClaimsTransformer.GroupCandidatesAsync(principal, _sids);
        var lateEmail = principal.HasClaim(c => c.Type == ClaimTypes.Email) || ApiTokenAuthenticationHandler.IsToken(principal)
            ? null : await _names.EmailAsync(principal.Identity.Name);
        // Asked again: they may have been blocked while the directory was answering.
        return _blocks.On(principal) is not null ? Stripped(principal) : Apply(principal, groups, lateEmail);
    }

    // The principal with no role or permission; null when it has none already. A dev sign-in's roles are only on the
    // principal, so its open page doesn't get them back when the block is lifted: a reload does.
    private static ClaimsPrincipal? Stripped(ClaimsPrincipal principal) =>
        principal.HasClaim(c => c.Type == AppClaimTypes.Permission || IsAppRoleClaim(c)) ? WithoutGrants(principal) : null;

    /// <summary>The same sign-in holding no TIDE role and no permission.</summary>
    public static ClaimsPrincipal WithoutGrants(ClaimsPrincipal principal) => WithGrants(principal, [], [], null);

    // lateEmail: an AD address the session didn't have, added to it.
    private ClaimsPrincipal? Apply(ClaimsPrincipal principal, RoleClaimsTransformer.GroupNames? groups, string? lateEmail = null)
    {
        var heldRoles = AppRoleClaims(principal).Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var heldPerms = principal.FindAll(AppClaimTypes.Permission).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);

        IReadOnlySet<string> roles = groups switch
        {
            null => heldRoles,
            { Complete: true } => Directory.RolesForGroups(groups.Names),
            _ => KeptOnPartialAnswer(heldRoles, groups.Names),
        };
        var perms = Directory.PermissionsForRoles(roles);
        var permNames = perms.Select(p => p.ToString()).ToHashSet(StringComparer.Ordinal);

        if (heldRoles.SetEquals(roles) && heldPerms.SetEquals(permNames) && lateEmail is null) return null;

        return WithGrants(principal, roles, permNames, lateEmail);
    }

    private static ClaimsPrincipal WithGrants(ClaimsPrincipal principal, IEnumerable<string> roles, IEnumerable<string> permNames, string? lateEmail)
    {
        // Keep each authenticated identity minus the app-role and permission claims, then add the current ones.
        var identities = principal.Identities
            .Where(i => i.IsAuthenticated)
            .Select(i => new ClaimsIdentity(
                i.Claims.Where(c => c.Type != AppClaimTypes.Permission && !IsAppRoleClaim(c)).Select(c => c.Clone()),
                i.AuthenticationType, i.NameClaimType, i.RoleClaimType))
            .ToList();
        var granted = new ClaimsIdentity { Label = RoleClaimsTransformer.GrantsLabel };
        // The email address the sign-in added from AD rides on the grants identity; it's kept, not re-derived.
        foreach (var e in principal.Identities.Where(i => !i.IsAuthenticated && i.Label == RoleClaimsTransformer.GrantsLabel)
                     .SelectMany(i => i.FindAll(ClaimTypes.Email)))
            granted.AddClaim(e.Clone());
        if (lateEmail is not null) granted.AddClaim(new Claim(ClaimTypes.Email, lateEmail));
        foreach (var r in roles) granted.AddClaim(new Claim(ClaimTypes.Role, r));
        foreach (var p in permNames) granted.AddClaim(new Claim(AppClaimTypes.Permission, p));
        identities.Add(granted);
        return new ClaimsPrincipal(identities);
    }

    // A group whose name didn't come back in time would drop its name-mapped roles from an open session until the next
    // re-check, so a partial answer takes away only what it can rule out (skipping the refresh instead would leave an
    // admin's revocation unapplied for a whole AD outage). A held role stays while the groups that were named still map
    // to it, or any mapping by name does (an unnamed group may be that one); it's never added on a partial answer.
    private HashSet<string> KeptOnPartialAnswer(HashSet<string> held, IReadOnlySet<string> names)
    {
        var granted = Directory.RolesForGroups(names);
        var byName = Directory.RolesMappedByName;
        return held.Where(r => granted.Contains(r) || byName.Contains(r)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<Claim> AppRoleClaims(ClaimsPrincipal p) => p.FindAll(ClaimTypes.Role).Where(IsAppRoleClaim);

    // A TIDE role, as opposed to a Windows group SID carried as a role claim.
    private static bool IsAppRoleClaim(Claim c) => c.Type == ClaimTypes.Role && RoleDefinitions.TryParseRole(c.Value, out _);
}
