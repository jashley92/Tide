using System.Collections.Concurrent;
using System.Security.Claims;
using Tide.Application.Abstractions;
using Tide.Application.Admin;
using Tide.Application.Security;
using Tide.Domain.Entities;

namespace Tide.Web.Security;

/// <summary>Finding the access block on a signed-in principal (ADR 0034).</summary>
public static class AccessBlockChecks
{
    /// <summary>The block in force on this person, or null. An API token is never blocked: it isn't a person, and it's
    /// stopped by revoking it.</summary>
    public static AccessBlock? On(this IAccessBlocks? blocks, ClaimsPrincipal principal) =>
        blocks is not { Any: true } || principal.Identity?.IsAuthenticated != true || ApiTokenAuthenticationHandler.IsToken(principal)
            ? null
            : blocks.Find(CurrentUser.IdOf(principal), CurrentUser.SidOf(principal));
}

/// <summary>
/// Answers every request of a blocked person with a 403 (ADR 0034), the circuit's connection (<c>/_blazor</c>) included, so a
/// session that was cut can't come back. A page's 403 becomes the ordinary no-access page, which is the one thing let
/// through: nothing tells them they were blocked. Runs just after authentication; it also notes who's active, for the
/// check of their AD accounts (<see cref="DirectoryCheck"/>).
/// </summary>
public sealed class BlockedAccessMiddleware(RequestDelegate next, IAccessBlocks blocks, ActivePeople active, OpenConnections connections,
    SecurityEventLog events, IServiceScopeFactory scopes, ILogger<BlockedAccessMiddleware> log)
{
    /// <summary>Marks a refused request, so the record of the refusal says why.</summary>
    public const string RefusedItem = "Tide.Blocked";

    private readonly ConcurrentDictionary<Guid, bool> _learning = new();

    public Task InvokeAsync(HttpContext context)
    {
        active.Seen(context.User);
        if (blocks.On(context.User) is not { } block) return next(context);
        if (block.WindowsSid is null && CurrentUser.SidOf(context.User) is { } sid) Learn(block.Id, sid);

        var path = context.Request.Path;
        if (path.StartsWithSegments("/access-denied"))
        {
            // As someone with no TIDE role sees it, whatever the sign-in itself granted.
            context.User = SessionPermissionRefresher.WithoutGrants(context.User);
            return next(context);
        }
        // A connection already open has a moment left (OpenConnections.Grace) to bring its page the no-access page; without
        // WebSockets that comes over requests of its own. One that isn't open is refused here or as it connects.
        if (path == "/_blazor" && context.Request.Query.ContainsKey("id") && connections.Has(Person.Of(context.User))) return next(context);
        // Leaving for that page, the old one says its circuit can go: that ends a session, and opens none.
        if (path == "/_blazor/disconnect") return next(context);
        context.Items[RefusedItem] = true;
        // A page's or an endpoint's refusal is recorded with every other 403 (Program.cs), which leaves the circuit's out.
        if (path.StartsWithSegments("/_blazor"))
            events.Record(SecurityEventKind.AccessDenied, CurrentUser.IdOf(context.User) ?? "", "Refused a circuit: the person is blocked.");
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    // A block made by name alone (AD hadn't answered) learns the SID, so renaming the account doesn't end it. On a flow of
    // its own: it's the system's change, not the blocked person's.
    private void Learn(Guid block, string sid)
    {
        if (!_learning.TryAdd(block, true)) return;
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<AccessBlockUpkeep>().FillSidAsync(block, sid);
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Couldn't keep a blocked person's SID; it's tried again at their next request");
                    _learning.TryRemove(block, out _);
                }
            });
    }
}
