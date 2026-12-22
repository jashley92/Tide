using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Abstractions;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;

namespace Tide.Infrastructure.Security;

/// <summary>
/// The file-based AD security-group → role mapping (config section "RoleMapping"). Keys are role names; values are the
/// AD groups (or SIDs) that grant them. Used only to seed the database on first run; at runtime mappings come from the
/// database through <see cref="RoleDirectory"/>.
/// </summary>
public sealed class RoleMappingOptions
{
    public Dictionary<string, string[]> Groups { get; set; } = new();
}

/// <summary>
/// Singleton cache of the AD-group→role mappings and the access blocks (<see cref="IAccessBlocks"/>), loaded together. Reads the database on <see cref="Invalidate"/> and
/// answers sign-in lookups from memory, so resolving a user's permissions never costs a query per request. Roles and
/// their permissions are fixed in code (<see cref="RoleDefinitions"/>). Empty until the first <see cref="Invalidate"/>, which
/// startup makes once the schema is in place.
/// </summary>
public sealed class RoleDirectory : IRoleDirectory, IAccessBlocks
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RoleDirectory> _logger;
    private readonly TimeProvider _time;
    private volatile Snapshot _snapshot = new(new Dictionary<string, IReadOnlySet<string>>(), []);
    // Blocks put in force before a load had read them, each with the number of the last load begun by then: a load begun
    // later has it (or has seen it lifted), and an earlier one still running mustn't drop it.
    private readonly Dictionary<Guid, (AccessBlock Block, long After)> _enforced = [];
    private bool _refreshFailing;
    private readonly object _reload = new();
    private Timer? _retry;
    // Each load is numbered when it starts; a read that finishes after a newer one was stored is dropped, so a slow
    // reload can't put back a mapping a later change removed.
    private long _requested;
    private long _applied;

    /// <summary>How often a failed reload is tried again. Tests only set it, per instance, so a short one never reaches
    /// another test's directory.</summary>
    internal TimeSpan RetryEvery { get; init; } = TimeSpan.FromSeconds(30);

    private sealed record Snapshot(IReadOnlyDictionary<string, IReadOnlySet<string>> GroupRoles, IReadOnlyList<AccessBlock> Blocks);

    public RoleDirectory(IServiceScopeFactory scopes, ILogger<RoleDirectory>? logger = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _scopes = scopes;
        _logger = logger ?? NullLogger<RoleDirectory>.Instance;
        // Nothing is read here: on a first run the schema isn't there until the startup migration, and reading it would
        // log a failed query. DatabaseInitializer calls Invalidate once the schema is in place.
    }

    public bool IsCurrent => _retry is null;

    public void Invalidate()
    {
        if (TryLoad(out var error))
        {
            ClearRetryIfCurrent();
            return;
        }
        // The change is saved, but sign-ins still resolve the previous mappings, so a revoked grant would stay in force
        // with nothing said. Say so, and keep trying until it takes.
        _logger.LogCritical(error, "The role directory couldn't reload from the database: role mapping changes aren't in " +
            "effect yet. Retrying every {Seconds} s.", RetryEvery.TotalSeconds);
        lock (_reload) _retry ??= new Timer(_ => Retry(), null, RetryEvery, RetryEvery);
    }

    private void Retry()
    {
        if (!TryLoad(out _)) return;
        if (ClearRetryIfCurrent()) _logger.LogWarning("The role directory reloaded: role mapping changes are in effect.");
    }

    private bool ClearRetryIfCurrent()
    {
        lock (_reload)
        {
            if (_retry is null || _applied != Interlocked.Read(ref _requested)) return false;
            _retry.Dispose();
            _retry = null;
            return true;
        }
    }

    private bool TryLoad(out Exception? error)
    {
        error = null;
        var blocksChanged = false;
        var generation = Interlocked.Increment(ref _requested);
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var maps = db.RoleMappings.AsNoTracking().ToList();
            var groupRoles = maps
                .Where(m => RoleDefinitions.TryParseRole(m.RoleName, out _))
                .GroupBy(m => m.AdGroup, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key,
                    g => (IReadOnlySet<string>)g.Select(x => x.RoleName).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
            var blocks = db.AccessBlocks.AsNoTracking().Where(b => b.LiftedAtUtc == null).ToList();
            lock (_reload)
            {
                if (generation > _applied)
                {
                    foreach (var id in _enforced.Where(e => e.Value.After < generation).Select(e => e.Key).ToList()) _enforced.Remove(id);
                    var read = blocks.Select(b => b.Id).ToHashSet();
                    blocks.AddRange(_enforced.Values.Select(e => e.Block).Where(b => !read.Contains(b.Id)));
                    blocksChanged = !blocks.Select(Key).ToHashSet().SetEquals(_snapshot.Blocks.Select(Key));
                    _snapshot = new(groupRoles, blocks);
                    _applied = generation;
                }
            }
            if (blocksChanged) RaiseChanged();
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    // What makes two loads' blocks the same to whoever they're on.
    private static (Guid, string?, DateTimeOffset?) Key(AccessBlock b) => (b.Id, b.WindowsSid, b.ExpiresAtUtc);

    public event Action? Changed;

    public AccessBlock? Find(string? userId, string? windowsSid)
    {
        var blocks = _snapshot.Blocks;
        if (blocks.Count == 0) return null;   // nearly always, and asked on every permission check
        var now = _time.GetUtcNow();
        return blocks.FirstOrDefault(b => b.IsOf(userId, windowsSid) && b.IsLive(now));
    }

    public void Enforce(AccessBlock block)
    {
        lock (_reload)
        {
            _enforced[block.Id] = (block, Interlocked.Read(ref _requested));
            _snapshot = _snapshot with { Blocks = [.. _snapshot.Blocks.Where(b => b.Id != block.Id), block] };
        }
        RaiseChanged();
        Invalidate();
    }

    void IAccessBlocks.Reload() => Invalidate();

    /// <summary>
    /// The periodic reload, for what this process wasn't told of: another process's change, or a row changed on the server
    /// (the break-glass). Nobody is waiting on a change of theirs, so a failure is a warning, said once.
    /// </summary>
    public void Refresh()
    {
        if (!TryLoad(out var error))
        {
            if (!_refreshFailing) _logger.LogWarning(error, "Couldn't reload the role mappings and access blocks: those in memory stay in force, and it's tried again shortly.");
            _refreshFailing = true;
            return;
        }
        if (_refreshFailing) _logger.LogInformation("The role mappings and access blocks reload again.");
        _refreshFailing = false;
        ClearRetryIfCurrent();
    }

    // Each subscriber re-checks someone else's session, so none runs on the flow of whoever made the change (their
    // HttpContext would answer for the other person), and one that fails doesn't keep the rest from hearing.
    private void RaiseChanged()
    {
        if (Changed is not { } changed) return;
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            foreach (var handler in changed.GetInvocationList().Cast<Action>())
            {
                try { handler(); }
                catch (Exception ex) { _logger.LogWarning(ex, "A session couldn't be told that the access blocks changed; its own re-check will find it."); }
            }
        }, null);
    }

    public IReadOnlySet<Permission> PermissionsForRoles(IEnumerable<string> roleNames) =>
        RoleDefinitions.PermissionsForRoleNames(roleNames);

    public bool IsRole(string name) => RoleDefinitions.TryParseRole(name, out _);

    public IReadOnlySet<string> RolesMappedByName =>
        _snapshot.GroupRoles.Where(g => !g.Key.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            .SelectMany(g => g.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> RolesForGroups(IEnumerable<string> adGroups)
    {
        var snap = _snapshot.GroupRoles;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in adGroups)
            if (snap.TryGetValue(group, out var roles))
                set.UnionWith(roles);
        return set;
    }
}
