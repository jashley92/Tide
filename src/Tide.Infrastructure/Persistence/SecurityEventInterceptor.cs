using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tide.Application.Abstractions;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;

namespace Tide.Infrastructure.Persistence;

/// <summary>
/// Writes the security events a save makes (roadmap 22.3) once it has saved, whichever path made it: a role mapping
/// added or removed (the Role mappings page, a configuration bundle), a person blocked or let back in (by an administrator,
/// or by TIDE itself) and an edition's TLP ceiling changed (Editions, a bundle). Read before the save, as a deleted row is gone from the tracker after it, and forgotten if the save fails.
/// </summary>
public sealed class SecurityEventInterceptor(SecurityEventLog events, ICurrentUser user) : SaveChangesInterceptor
{
    private static readonly HashSet<string> CeilingKeys = [DistributionSettings.PublicMaxTlpKey, DistributionSettings.TeamMaxTlpKey];

    private readonly ConditionalWeakTable<DbContext, List<(SecurityEventKind Kind, string What)>> _pending = [];

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Write(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Write(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } ctx) _pending.Remove(ctx);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }

    /// <summary>The security event a changed row makes, if any: what happened, in words.</summary>
    internal static (SecurityEventKind Kind, string What)? EventOf(EntityEntry e) => e.Entity switch
    {
        AdGroupRoleMapping m when e.State is EntityState.Added => (SecurityEventKind.RoleMappingChanged, $"The AD group {m.AdGroup} was given the role {m.RoleName}."),
        AdGroupRoleMapping m when e.State is EntityState.Deleted => (SecurityEventKind.RoleMappingChanged, $"The AD group {m.AdGroup} lost the role {m.RoleName}."),
        AdGroupRoleMapping m when e.State is EntityState.Modified =>
            (SecurityEventKind.RoleMappingChanged, $"A role mapping changed: {e.Property(nameof(m.AdGroup)).OriginalValue} as {e.Property(nameof(m.RoleName)).OriginalValue} is now {m.AdGroup} as {m.RoleName}."),
        AccessBlock b when e.State is EntityState.Added => (SecurityEventKind.UserBlocked,
            $"{b.DisplayName} ({b.UserId}) was blocked from TIDE{(b.ExpiresAtUtc is { } until ? $" until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "")}: {b.Reason}"),
        AccessBlock b when e.State is EntityState.Modified && e.Property(nameof(b.LiftedAtUtc)) is { OriginalValue: null, CurrentValue: not null } =>
            (SecurityEventKind.UserUnblocked, $"The block on {b.DisplayName} ({b.UserId}) {b.LiftedBy switch
            {
                AccessBlock.ByExpiry => "expired",
                AccessBlock.BySystem => "was lifted: the AD account is enabled again",
                _ => "was lifted",
            }}."),
        AppSetting s when CeilingKeys.Contains(s.Key) && e.State is EntityState.Added or EntityState.Deleted or EntityState.Modified
            && !(e.State is EntityState.Modified && Equals(e.Property(nameof(s.Value)).OriginalValue, s.Value)) =>
            (SecurityEventKind.CeilingChanged, e.State switch
            {
                EntityState.Added => $"{s.Key} was set to {s.Value}.",
                EntityState.Deleted => $"{s.Key} ({s.Value}) was removed: the server's value applies.",
                _ => $"{s.Key} changed from {e.Property(nameof(s.Value)).OriginalValue} to {s.Value}.",
            }),
        _ => null,
    };

    private void Collect(DbContext? ctx)
    {
        if (ctx is null) return;
        var found = ctx.ChangeTracker.Entries().Select(EventOf).OfType<(SecurityEventKind, string)>().ToList();
        if (found.Count > 0) _pending.AddOrUpdate(ctx, found);
        else _pending.Remove(ctx);
    }

    private void Write(DbContext? ctx)
    {
        if (ctx is null || !_pending.TryGetValue(ctx, out var found)) return;
        _pending.Remove(ctx);
        var who = user.IsAuthenticated ? $"{user.DisplayName} ({user.UserId})" : "system";
        foreach (var (kind, what) in found) events.Record(kind, who, what);
    }
}
