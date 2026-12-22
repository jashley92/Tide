using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Api;

/// <summary>
/// What an API token may do (EP-75). Each scope is one or a few endpoints; a token holds only the scopes it was issued
/// with. Each scope also grants the permissions its endpoints' services check (so "actions:write" works an action as an
/// analyst would), but a token reaches nothing beyond <c>/api/v1</c>, and each endpoint checks its own scope first.
/// </summary>
public static class ApiScopes
{
    public const string BriefsRead = "briefs:read";
    public const string ActionsRead = "actions:read";
    public const string ActionsWrite = "actions:write";
    public const string MetricsRead = "metrics:read";
    public const string MetricsWrite = "metrics:write";
    public const string StackRead = "stack:read";
    public const string TriagePropose = "triage:propose";
    public const string DetectionsWrite = "detections:write";
    public const string AuditRead = "audit:read";

    /// <param name="TeamGrants">What it grants a token held to teams (roadmap 22.6), when that's less than <paramref name="Grants"/>.</param>
    public sealed record Scope(string Name, string About, Permission[] Grants, Permission[]? TeamGrants = null);

    public static readonly IReadOnlyList<Scope> All =
    [
        new(BriefsRead, "Read briefs as the team edition shows them, cut to the token's TLP", [Permission.ReadTeamEdition]),
        new(ActionsRead, "Read actions", [Permission.ReadTeamEdition]),
        new(ActionsWrite, "Change an action's status and add a note (never delete or reassign)", [Permission.ReadTeamEdition, Permission.WorkActions, Permission.WriteArticles],
            // Held to teams, it works only theirs, as a member does: WorkActions alone (ActionService.CanWork).
            [Permission.ReadTeamEdition, Permission.WorkActions]),
        new(MetricsRead, "Read the opening metrics", [Permission.ReadTeamEdition]),
        new(MetricsWrite, "Enter a day's metric value", [Permission.ReadTeamEdition, Permission.EnterMetrics]),
        new(StackRead, "Read Our stack", [Permission.ReadTeamEdition]),
        new(TriagePropose, "Propose an item for triage (an analyst still decides it)", [Permission.WriteArticles]),
        new(DetectionsWrite, "Push the SOC's detection rules (names and ATT&CK tags) for Coverage", [Permission.WriteArticles]),
        new(AuditRead, "Read the audit log since a point in time: who, when, what kind of change to which record, never the values", [Permission.ReadAuditLog]),
    ];

    /// <summary>The scopes in a space-separated list that are real, in the catalog's order.</summary>
    public static IReadOnlyList<string> Parse(string? scopes)
    {
        var named = (scopes ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return All.Where(s => named.Contains(s.Name)).Select(s => s.Name).ToList();
    }

    /// <summary>The permissions these scopes grant; <paramref name="teamScoped"/> for a token held to teams, which works
    /// their actions without <see cref="Permission.WriteArticles"/> (decided 2026-12-10, ADR 0016).</summary>
    public static IReadOnlySet<Permission> Permissions(IEnumerable<string> scopes, bool teamScoped = false) =>
        All.Where(s => scopes.Contains(s.Name)).SelectMany(s => teamScoped ? s.TeamGrants ?? s.Grants : s.Grants).ToHashSet();
}

/// <summary>A token as the API page lists it: never the token itself.</summary>
public sealed record ApiTokenRow(Guid Id, string Name, string Hint, IReadOnlyList<string> Scopes, TlpLevel MaxTlp, DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc, DateTimeOffset? LastUsedAtUtc, long Calls, string CreatedBy, DateTimeOffset CreatedAtUtc)
{
    public bool Active(DateTimeOffset now) => RevokedAtUtc is null && ExpiresAtUtc > now;

    /// <summary>A live token not used in <see cref="TokenExpiry.InUseWithin"/>: listed as unused, never warned about.</summary>
    public bool Unused(DateTimeOffset now) => Active(now) && TokenExpiry.Unused(CreatedAtUtc, LastUsedAtUtc, now);

    /// <summary>The warning it's due (14 or 3 days before it expires), or null; see <see cref="TokenExpiry.Stage"/>.</summary>
    public int? ExpiryStage(DateTimeOffset now) => TokenExpiry.Stage(ExpiresAtUtc, RevokedAtUtc, LastUsedAtUtc, now);

    /// <summary>Where it may call from; empty for anywhere (roadmap 22.6).</summary>
    public IReadOnlyList<string> Addresses { get; init; } = [];

    /// <summary>The teams whose actions it may change; empty for every team's (roadmap 22.6).</summary>
    public IReadOnlyList<Guid> Teams { get; init; } = [];
}

/// <summary>
/// What a token is held to beyond its scopes (roadmap 22.6): the addresses it may call from (IPs or CIDR ranges; a call
/// from elsewhere is refused at sign-in, and is a security event), and the teams whose actions it may change.
/// </summary>
public static class TokenLimits
{
    public static IReadOnlyList<string> Addresses(string? stored) =>
        (stored ?? "").Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IReadOnlyList<Guid> Teams(string? stored) =>
        [.. (stored ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty)];

    /// <summary>The addresses as stored (one space between), or null for none; an entry that isn't an IP or a CIDR range
    /// is refused, naming it.</summary>
    public static string? CheckedAddresses(string? typed)
    {
        var entries = Addresses(typed);
        if (entries.Count == 0) return null;
        var bad = entries.FirstOrDefault(e => Network(e) is null);
        if (bad is not null) throw new ArgumentException($"“{bad}” isn't an IP address or a CIDR range such as 10.20.0.0/16.");
        var joined = string.Join(' ', entries.Select(e => Network(e)!.Value.ToString()));
        return joined.Length <= ApiToken.MaxAddresses ? joined : throw new ArgumentException($"At most {ApiToken.MaxAddresses} characters of addresses.");
    }

    /// <summary>Whether a call from <paramref name="from"/> is allowed: anywhere when no address is set; otherwise only
    /// from one of them (an IPv4 address carried as IPv6 is read as IPv4). An unknown address is refused.</summary>
    public static bool Allows(IReadOnlyList<string> allowed, System.Net.IPAddress? from)
    {
        if (allowed.Count == 0) return true;
        if (from is null) return false;
        if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
        return allowed.Any(a => Network(a) is { } n && n.Contains(from));
    }

    private static System.Net.IPNetwork? Network(string entry) =>
        System.Net.IPNetwork.TryParse(entry, out var n) ? n
        : System.Net.IPAddress.TryParse(entry, out var ip) ? new System.Net.IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)
        : null;
}

/// <summary>
/// When a token in use is about to expire (roadmap 22.2): administrators are warned 14 days before and again 3 days
/// before, by email (<c>TokenExpiryWarnings</c>) and on Diagnostics. A token not used in the last 30 days isn't warned
/// about: it's listed as unused instead.
/// </summary>
public static class TokenExpiry
{
    public static readonly TimeSpan InUseWithin = TimeSpan.FromDays(30);

    /// <summary>What to do about a token that's about to expire, as Diagnostics and the Overview say it.</summary>
    public const string RenewAdvice = "Renew, put the new token in the integration, then revoke the old one.";

    /// <summary>The warnings, in days before expiry, latest last.</summary>
    public static readonly int[] Stages = [14, 3];

    /// <summary>Whole days until it expires, rounded up (0 once it has).</summary>
    public static int DaysLeft(DateTimeOffset expiresUtc, DateTimeOffset now) => Math.Max(0, (int)Math.Ceiling((expiresUtc - now).TotalDays));

    public static bool InUse(DateTimeOffset? lastUsedUtc, DateTimeOffset now) => lastUsedUtc is { } u && now - u <= InUseWithin;

    /// <summary>Not called in the last 30 days, and issued before them: one issued or renewed since has had no time to be used.</summary>
    public static bool Unused(DateTimeOffset createdUtc, DateTimeOffset? lastUsedUtc, DateTimeOffset now) => !InUse(lastUsedUtc ?? createdUtc, now);

    /// <summary>The nearest warning a token is within (3 inside 3 days, else 14 inside 14), when it's live and in use; null otherwise.</summary>
    public static int? Stage(DateTimeOffset expiresUtc, DateTimeOffset? revokedUtc, DateTimeOffset? lastUsedUtc, DateTimeOffset now)
    {
        if (revokedUtc is not null || expiresUtc <= now || !InUse(lastUsedUtc, now)) return null;
        var left = expiresUtc - now;
        return Stages.Where(d => left <= TimeSpan.FromDays(d)).Select(d => (int?)d).LastOrDefault();
    }
}

/// <summary>A token just issued: the only time <see cref="Token"/> is shown.</summary>
public sealed record IssuedToken(Guid Id, string Token)
{
    /// <summary>On a renewal, how many of the old token's teams had been removed and so weren't carried over.</summary>
    public int DroppedTeams { get; init; }
}

/// <summary>Who a valid token belongs to, for the API's sign-in.</summary>
public sealed record ApiCaller(Guid TokenId, string Name, IReadOnlyList<string> Scopes, TlpLevel MaxTlp)
{
    /// <summary>Where it may call from (roadmap 22.6); empty for anywhere. See <see cref="TokenLimits.Allows"/>.</summary>
    public IReadOnlyList<string> Addresses { get; init; } = [];

    /// <summary>The teams whose actions it may change (roadmap 22.6); empty for every team's.</summary>
    public IReadOnlyList<Guid> Teams { get; init; } = [];

    /// <summary>The token is live but was presented from an address it may not call from: the sign-in refuses it, and
    /// the call isn't counted as a use.</summary>
    public bool WrongAddress { get; init; }
}

/// <summary>
/// API tokens (EP-75): administrators issue them, scoped and expiring, and revoke them; the API's sign-in finds the
/// token's caller by its hash. A token is "tide_pat_" and 43 random characters; only its SHA-256 is stored.
/// </summary>
public sealed class ApiTokenService(IAppDbContextFactory dbs, ICurrentUser user, TimeProvider time, SecurityEventLog? events = null)
{
    public const string Prefix = "tide_pat_";
    public const int MaxDays = 366;

    public async Task<IReadOnlyList<ApiTokenRow>> ListAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var tokens = await db.ApiTokens.AsNoTracking().ToListAsync(ct);
        return tokens.OrderBy(t => t.RevokedAtUtc is not null).ThenBy(t => t.Name)
            .Select(t => new ApiTokenRow(t.Id, t.Name, t.Hint, ApiScopes.Parse(t.Scopes), t.MaxTlp, t.ExpiresAtUtc, t.RevokedAtUtc, t.LastUsedAtUtc, t.Calls, t.CreatedBy, t.CreatedAtUtc)
                { Addresses = TokenLimits.Addresses(t.AllowedAddresses), Teams = TokenLimits.Teams(t.TeamIds) })
            .ToList();
    }

    /// <summary>Issues a token for <paramref name="name"/> with <paramref name="scopes"/>, reading up to <paramref name="maxTlp"/>, for <paramref name="days"/>.
    /// <paramref name="addresses"/>, when given, are the only places it may call from (IPs or CIDR ranges, separated by
    /// spaces or commas); <paramref name="teams"/>, when given, the only teams whose actions it may change (roadmap 22.6).</summary>
    public async Task<IssuedToken> IssueAsync(string name, IReadOnlyCollection<string> scopes, TlpLevel maxTlp, int days,
        string? addresses = null, IReadOnlyCollection<Guid>? teams = null, CancellationToken ct = default)
    {
        RequireAdmin();
        name = (name ?? "").Trim();
        if (name.Length is 0 or > ApiToken.MaxName) throw new ArgumentException($"Name the caller (at most {ApiToken.MaxName} characters), such as “XSOAR playbooks”.");
        var kept = ApiScopes.Parse(string.Join(' ', scopes));
        if (kept.Count == 0) throw new ArgumentException("Choose at least one scope.");
        if (days is < 1 or > MaxDays) throw new ArgumentException($"A token lasts 1 to {MaxDays} days.");
        var allowed = TokenLimits.CheckedAddresses(addresses);
        var token = Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await using var db = await dbs.CreateAsync(ct);
        var teamIds = (teams ?? []).Distinct().ToList();
        if (teamIds.Count > 0 && await db.Teams.CountAsync(t => teamIds.Contains(t.Id), ct) != teamIds.Count)
            throw new ArgumentException("A team chosen for the token no longer exists.");
        var row = new ApiToken
        {
            Name = name, Hash = Hash(token), Hint = token[^4..], Scopes = string.Join(' ', kept), MaxTlp = Tlp.Checked(maxTlp),
            ExpiresAtUtc = time.GetUtcNow().AddDays(days),
            AllowedAddresses = allowed, TeamIds = teamIds.Count == 0 ? null : string.Join(' ', teamIds.Select(t => t.ToString("N"))),
        };
        db.ApiTokens.Add(row);
        await db.SaveChangesAsync(ct);
        events?.Record(SecurityEventKind.TokenIssued, Who(),
            $"Issued the API token {Describe(row)}, scopes {row.Scopes}, reading up to {row.MaxTlp}, expiring {row.ExpiresAtUtc.UtcDateTime:yyyy-MM-dd}.");
        return new IssuedToken(row.Id, token);
    }

    /// <summary>
    /// A new token for the same caller (roadmap 22.2): the same name, scopes and ceiling, for as long as the old one was
    /// issued for (1 to <see cref="MaxDays"/> days). The old one keeps working until its own expiry, so the integration
    /// can be moved over; revoke it after.
    /// </summary>
    public async Task<IssuedToken> RenewAsync(Guid id, CancellationToken ct = default)
    {
        RequireAdmin();
        ApiToken old;
        List<Guid> teams;
        await using (var db = await dbs.CreateAsync(ct))
        {
            old = await db.ApiTokens.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("That token no longer exists.");
            // A team removed since the old one was issued is dropped, not a reason the renewal fails: Renew can't change the teams.
            var held = TokenLimits.Teams(old.TeamIds).ToList();
            teams = held.Count == 0 ? [] : await db.Teams.Where(t => held.Contains(t.Id)).Select(t => t.Id).ToListAsync(ct);
        }
        if (old.RevokedAtUtc is not null) throw new ArgumentException("That token was revoked: issue a new one instead.");
        var dropped = TokenLimits.Teams(old.TeamIds).Count - teams.Count;
        // Held to teams that are all gone, the new token would change every team's actions: that's a new token, not a renewal.
        if (dropped > 0 && teams.Count == 0)
            throw new ArgumentException("Every team this token was held to has been removed: issue a new token with the teams it should have.");
        var days = (int)Math.Clamp(Math.Round((old.ExpiresAtUtc - old.CreatedAtUtc).TotalDays), 1, MaxDays);
        return await IssueAsync(old.Name, ApiScopes.Parse(old.Scopes), old.MaxTlp, days, old.AllowedAddresses, teams, ct) with { DroppedTeams = dropped };
    }

    public async Task RevokeAsync(Guid id, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var t = await db.ApiTokens.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("That token no longer exists.");
        if (t.RevokedAtUtc is not null) return;
        t.RevokedAtUtc = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        events?.Record(SecurityEventKind.TokenRevoked, Who(), $"Revoked the API token {Describe(t)}.");
    }

    /// <summary>The user id a token's changes are recorded under, in the audit log and the stamps.</summary>
    public static string UserId(Guid tokenId) => "api:" + tokenId.ToString("N");

    /// <summary>A token as a security event names it: never the token, only its name and last four characters.</summary>
    public static string Describe(ApiToken t) => $"\"{t.Name}\" (····{t.Hint})";

    private string Who() => $"{user.DisplayName} ({user.UserId})";

    /// <summary>
    /// The caller a presented token belongs to, when it's a live one (not revoked, not expired), counting the call; null
    /// otherwise. No permission check: this is the sign-in. A live token presented from an address it may not call from
    /// (roadmap 22.6) comes back with <see cref="ApiCaller.WrongAddress"/> set, and the call isn't counted.
    /// </summary>
    public async Task<ApiCaller?> AuthenticateAsync(string? token, System.Net.IPAddress? from = null, CancellationToken ct = default)
    {
        if (token is null || !token.StartsWith(Prefix, StringComparison.Ordinal) || token.Length is < 20 or > 100) return null;
        var hash = Hash(token);
        var now = time.GetUtcNow();
        await using var db = await dbs.CreateAsync(ct);
        var t = await db.ApiTokens.FirstOrDefaultAsync(x => x.Hash == hash, ct);
        if (t is null || t.RevokedAtUtc is not null || t.ExpiresAtUtc <= now)
        {
            Operations.TideMeters.TokenUse.Add(1, new KeyValuePair<string, object?>("outcome", "refused"));
            return null;
        }
        var caller = new ApiCaller(t.Id, t.Name, ApiScopes.Parse(t.Scopes), t.MaxTlp) { Addresses = TokenLimits.Addresses(t.AllowedAddresses), Teams = TokenLimits.Teams(t.TeamIds) };
        if (!TokenLimits.Allows(caller.Addresses, from))
        {
            // Not a use: a refused call mustn't keep the token off the unused list or make it look in use for the expiry warnings.
            Operations.TideMeters.TokenUse.Add(1, new("outcome", "refused"), new("token", t.Name));
            return caller with { WrongAddress = true };
        }
        Operations.TideMeters.TokenUse.Add(1, new("outcome", "ok"), new("token", t.Name));
        // Counted without touching the audit columns: a call isn't a change to the token.
        await db.ApiTokens.Where(x => x.Id == t.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Calls, x => x.Calls + 1).SetProperty(x => x.LastUsedAtUtc, now), ct);
        return caller;
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private void RequireAdmin()
    {
        if (!user.Has(Permission.Administer)) throw new ForbiddenException("Only an administrator manages API access.");
    }
}
