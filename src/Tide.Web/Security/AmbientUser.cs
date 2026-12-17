using Microsoft.AspNetCore.Components.Server.Circuits;
using Tide.Application.Abstractions;
using Tide.Application.Security;

namespace Tide.Web.Security;

/// <summary>
/// The signed-in user of the work in progress, and the host's access and error logs, for code with no scope to ask (both
/// are written from a static helper the pages call). They follow the async flow: set around each HTTP request
/// (<see cref="UserMirrorMiddleware"/>) and each inbound circuit activity (an event, a JS interop call:
/// <see cref="AmbientUserCircuitHandler"/>), so a service refused during either is logged with who asked, to the logger
/// of the host that's serving them. Nothing host-owned is kept in a static: several hosts run in one test process, and a
/// logger held past its host's disposal throws.
/// </summary>
public static class AmbientUser
{
    /// <summary>The access log's category.</summary>
    public const string AccessLogCategory = "Tide.Access";

    /// <summary>The category of the errors a person is shown only as "Something went wrong".</summary>
    public const string ErrorLogCategory = "Tide.Errors";

    private static readonly AsyncLocal<(ICurrentUser? User, ILogger? AccessLog, ILogger? ErrorLog, SecurityEventLog? Events)> Ambient = new();

    /// <summary>The current user of this async flow, or null outside a request or circuit activity.</summary>
    public static ICurrentUser? Current => Ambient.Value.User;

    /// <summary>The serving host's access log, or null outside a request or circuit activity.</summary>
    public static ILogger? AccessLog => Ambient.Value.AccessLog;

    /// <summary>The serving host's error log, or null outside a request or circuit activity.</summary>
    public static ILogger? ErrorLog => Ambient.Value.ErrorLog;

    /// <summary>The serving host's security events (roadmap 22.3), or null outside a request or circuit activity.</summary>
    public static SecurityEventLog? Events => Ambient.Value.Events;

    /// <summary>Makes <paramref name="user"/> and the logs the ambient ones until the returned scope is disposed.</summary>
    public static IDisposable Begin(ICurrentUser? user, ILogger? accessLog = null, ILogger? errorLog = null, SecurityEventLog? events = null)
    {
        var previous = Ambient.Value;
        Ambient.Value = (user, accessLog, errorLog, events);
        return new Scope(previous);
    }

    /// <summary>
    /// Clears the user until the returned scope is disposed, keeping the host's logs: work begun for someone else (a
    /// subscriber called on a publisher's thread) isn't logged as the person whose flow it's on, but is still logged.
    /// </summary>
    public static IDisposable WithoutUser()
    {
        var previous = Ambient.Value;
        Ambient.Value = previous with { User = null };
        return new Scope(previous);
    }

    private sealed class Scope((ICurrentUser? User, ILogger? AccessLog, ILogger? ErrorLog, SecurityEventLog? Events) previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}

/// <summary>Makes the circuit's user and its host's logs ambient for each inbound activity (a button click, a form
/// submit, a JS callback).</summary>
public sealed class AmbientUserCircuitHandler(ICurrentUser user, ILoggerFactory loggers, SecurityEventLog? events = null) : CircuitHandler
{
    private readonly ILogger _accessLog = loggers.CreateLogger(AmbientUser.AccessLogCategory);
    private readonly ILogger _errorLog = loggers.CreateLogger(AmbientUser.ErrorLogCategory);

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(Func<CircuitInboundActivityContext, Task> next) =>
        async context =>
        {
            using (AmbientUser.Begin(user, _accessLog, _errorLog, events)) await next(context);
        };
}
