using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Tide.Application.Abstractions;

namespace Tide.Web.Security;

/// <summary>
/// The circuit's auth-state provider, re-checking the signed-in user's roles and permissions every
/// <see cref="Interval"/> against the current role directory (<see cref="SessionPermissionRefresher"/>). When they've
/// changed it publishes the updated principal, so page authorization, AuthorizeViews and service-level checks all
/// follow — someone whose access is removed loses it within minutes instead of whenever they next reconnect, and
/// someone granted access gets it without reloading.
/// <para>It doesn't wait for the tick when the person is blocked or let back in (<see cref="IAccessBlocks.Changed"/>).</para>
/// <para>It also keeps the circuit's principal free of the Windows sign-in's token (<see cref="Detached"/>): the host
/// hands it the connection's WindowsPrincipal, whose claims are read from a logon token that IIS closes when that
/// connection ends. A circuit outlives its connection (a reconnect, a laptop waking), and then every permission check
/// on the page, and this re-check, failed with "Cannot access a disposed object ... SafeAccessTokenHandle".</para>
/// </summary>
public sealed class PermissionRevalidatingAuthStateProvider : ServerAuthenticationStateProvider, IDisposable
{
    /// <summary>How often an open session's access is re-derived. In-memory lookups only, so cheap.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    private readonly SessionPermissionRefresher _refresher;
    private readonly ILogger<PermissionRevalidatingAuthStateProvider> _log;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private bool _looping;
    private bool _publishing;
    private readonly IAccessBlocks? _blocks;
    // One re-check at a time: one begun before a block, waiting on a slow directory, would otherwise publish the old
    // permissions over the ones just taken away.
    private readonly SemaphoreSlim _checking = new(1, 1);
    private bool _wasBlocked;

    public PermissionRevalidatingAuthStateProvider(SessionPermissionRefresher refresher,
        ILogger<PermissionRevalidatingAuthStateProvider> log, IAccessBlocks? blocks = null)
        : this(refresher, log, TimeProvider.System, blocks) { }

    /// <param name="time">Tests only: the clock the re-check's ticks come from. Internal, so the container never picks
    /// it (it would hand over a registered app clock).</param>
    internal PermissionRevalidatingAuthStateProvider(SessionPermissionRefresher refresher,
        ILogger<PermissionRevalidatingAuthStateProvider> log, TimeProvider time, IAccessBlocks? blocks = null)
    {
        _refresher = refresher;
        _log = log;
        _time = time;
        _blocks = blocks;
        AuthenticationStateChanged += OnChanged;
    }

    // The host sets the circuit's initial state once; it's detached from the sign-in's token at once, and re-checked
    // from then. Our own publishes also raise the event, which the flags ignore.
    private void OnChanged(Task<AuthenticationState> state)
    {
        if (_publishing) return;
        _ = DetachAsync(state);
        if (_looping) return;
        _looping = true;
        if (_blocks is not null) _blocks.Changed += OnBlocksChanged;
        _ = LoopAsync(_stop.Token);
    }

    private void OnBlocksChanged() => _ = RecheckBlockAsync();

    // Every open session hears of each change; only the one it's about is re-checked.
    private async Task RecheckBlockAsync()
    {
        try
        {
            if (_blocks.On((await GetAuthenticationStateAsync()).User) is not null != _wasBlocked) await RevalidateAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't re-check a session after an access block changed; its next re-check will");
        }
    }

    // Read while the connection that brought it is still open, so its token is still good.
    private async Task DetachAsync(Task<AuthenticationState> state)
    {
        try
        {
            var user = (await state).User;
            if (!HoldsToken(user)) return;
            Publish(Detached(user));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't copy the session's sign-in; it keeps the one its connection gave it");
        }
    }

    // A principal whose identities are all plain ClaimsIdentity reads nothing from outside itself.
    private static bool HoldsToken(ClaimsPrincipal user) => user.Identities.Any(i => i.GetType() != typeof(ClaimsIdentity));

    /// <summary>
    /// <paramref name="user"/> as plain claims identities, with each identity's claims, authentication type, name and role
    /// claim types and label copied: the same sign-in, nothing left to read from a WindowsIdentity's token (which the
    /// connection that brought it disposes). Not WindowsIdentity.Clone, which duplicates the token, a handle per circuit.
    /// </summary>
    public static ClaimsPrincipal Detached(ClaimsPrincipal user) =>
        new(user.Identities.Select(i => new ClaimsIdentity(i.Claims.Select(c => c.Clone()), i.AuthenticationType, i.NameClaimType, i.RoleClaimType)
        {
            Label = i.Label,
        }));

    private void Publish(ClaimsPrincipal user)
    {
        _publishing = true;
        try { SetAuthenticationState(Task.FromResult(new AuthenticationState(user))); }
        finally { _publishing = false; }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // One failed re-check is logged and the next tick tries again; stopping would leave a circuit (open for
                // days on an analyst's desk) with permissions a later change revoked.
                try { await RevalidateAsync(); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Session permission re-check failed; trying again in {Minutes} min", Interval.TotalMinutes);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Re-derives the current principal's access and publishes it if it changed. Returns whether it did.</summary>
    public async Task<bool> RevalidateAsync()
    {
        await _checking.WaitAsync(CancellationToken.None);   // the check it waits for is bounded, and a page closing needs nothing from it
        try
        {
            var state = await GetAuthenticationStateAsync();
            _wasBlocked = _blocks.On(state.User) is not null;
            if (await _refresher.RefreshAsync(state.User) is not { } updated) return false;

            Publish(updated);
            _log.LogInformation("Refreshed TIDE permissions for an open session of {User}", updated.Identity?.Name);
            return true;
        }
        finally { _checking.Release(); }
    }

    public void Dispose()
    {
        AuthenticationStateChanged -= OnChanged;
        if (_blocks is not null) _blocks.Changed -= OnBlocksChanged;
        _stop.Cancel();
        _stop.Dispose();
    }
}
