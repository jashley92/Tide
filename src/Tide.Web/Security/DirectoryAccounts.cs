using System.Collections.Concurrent;
using System.DirectoryServices.AccountManagement;
using System.Runtime.Versioning;
using System.Security.Principal;
using Tide.Application.Abstractions;

namespace Tide.Web.Security;

/// <summary>
/// Asks AD whether an account is enabled. Not <see cref="WindowsNames"/>, which keeps its answers for a day and can't tell
/// "no such account" from "AD failed": here every call asks, and a failure is <see cref="DirectoryState.NoAnswer"/>, never
/// taken for anything about the account. Bounded like every directory call (<see cref="BoundedDirectoryCalls{T}"/>).
/// </summary>
public sealed class DirectoryAccounts : IDirectoryAccounts
{
    /// <summary>How long one account is waited for.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, (DirectoryAccount Answer, long At)> _landed = new(StringComparer.OrdinalIgnoreCase);
    private readonly BoundedDirectoryCalls<DirectoryAccount> _calls;
    private readonly TimeSpan _timeout;
    private readonly ILogger _log;
    private long _clock;

    public DirectoryAccounts(ILogger<DirectoryAccounts> log) : this(log, null) { }

    /// <param name="query">Tests only: stands in for AD, given the account and its SID.</param>
    internal DirectoryAccounts(ILogger log, Func<string, string?, DirectoryAccount>? query, TimeSpan? timeout = null)
    {
        _log = log;
        _timeout = timeout ?? Timeout;
        var ask = query ?? Ask;
        _calls = new BoundedDirectoryCalls<DirectoryAccount>(
            keys => keys.ToDictionary(k => k, k => Safe(ask, k), StringComparer.OrdinalIgnoreCase),
            (_, answers) =>
            {
                var at = Interlocked.Increment(ref _clock);
                foreach (var (key, answer) in answers) _landed[key] = (answer, at);
            },
            key => key[..key.IndexOf('\\')], WindowsNames.MaxInFlight, WindowsNames.MaxHung, log: log);
    }

    public async Task<DirectoryAccount> LookAsync(string account, string? sid = null)
    {
        var slash = account.IndexOf('\\');
        if (slash <= 0 || slash == account.Length - 1) return new(DirectoryState.NoAnswer);   // not DOMAIN\sam: nowhere to ask
        var key = account + Separator + sid;
        var asked = Interlocked.Read(ref _clock);
        await _calls.WaitAsync([key], _timeout);
        // Only an answer that came since: one left from an earlier call that was given up on says nothing about now.
        return _landed.TryGetValue(key, out var landed) && landed.At > asked ? landed.Answer : new(DirectoryState.NoAnswer);
    }

    private const char Separator = '\n';

    private DirectoryAccount Safe(Func<string, string?, DirectoryAccount> ask, string key)
    {
        var split = key.IndexOf(Separator);
        try { return ask(key[..split], split == key.Length - 1 ? null : key[(split + 1)..]); }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "AD couldn't say whether {Account} is enabled", key[..split]);
            return new(DirectoryState.NoAnswer);
        }
    }

    private static DirectoryAccount Ask(string account, string? sid) =>
        OperatingSystem.IsWindows() ? AskWindows(account, sid) : new(DirectoryState.NoAnswer);

    [SupportedOSPlatform("windows")]
    private static DirectoryAccount AskWindows(string account, string? sid)
    {
        var slash = account.IndexOf('\\');
        var (domain, sam) = (account[..slash], account[(slash + 1)..]);
        // The account's own domain, or this machine for a local account, as WindowsNames asks.
        using var context = string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            ? new PrincipalContext(ContextType.Machine)
            : new PrincipalContext(ContextType.Domain, domain);
        // Principal, not UserPrincipal: a service calling the API signs in as a gMSA, which AD holds as a computer. Looked for
        // among users only it would be "not found", and blocked.
        using var found = sid is null
            ? Principal.FindByIdentity(context, IdentityType.SamAccountName, sam)
            : Principal.FindByIdentity(context, IdentityType.Sid, sid);
        if (found is null) return new(DirectoryState.NotFound);
        var state = found is not AuthenticablePrincipal { Enabled: { } enabled } holder ? DirectoryState.NoAnswer   // a flag it won't show is unknown, never "enabled"
            : !enabled ? DirectoryState.Disabled
            : holder.AccountExpirationDate is { } expires && expires.ToUniversalTime() <= DateTime.UtcNow ? DirectoryState.Expired
            : DirectoryState.Enabled;
        return new(state, NameOf(found.Sid) ?? account, found.Sid?.Value);
    }

    // The account's name as a Windows sign-in gives it (DOMAIN\sam, the domain's short name).
    [SupportedOSPlatform("windows")]
    private static string? NameOf(SecurityIdentifier? sid)
    {
        try { return sid?.Translate(typeof(NTAccount)).Value; }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException) { return null; }
    }
}
