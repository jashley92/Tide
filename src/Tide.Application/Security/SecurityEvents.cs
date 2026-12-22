using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Tide.Application.Security;

/// <summary>
/// The security events TIDE writes for a SOC to collect (roadmap 22.3), each under a fixed event id. The ids are
/// documented in <c>docs/operations/troubleshooting.md</c> (a unit test holds the two together); never renumber one.
/// </summary>
public enum SecurityEventKind
{
    /// <summary>A signed-in person or a token was refused: a page, an endpoint, a scope or a service's check.</summary>
    AccessDenied = 7301,

    /// <summary>A bearer token that isn't valid (unknown, expired or revoked) was presented to the API.</summary>
    TokenSignInFailed = 7302,

    /// <summary>An administrator issued an API token (a renewal too).</summary>
    TokenIssued = 7303,

    /// <summary>An administrator revoked an API token.</summary>
    TokenRevoked = 7304,

    /// <summary>An AD group was given a role, or lost one.</summary>
    RoleMappingChanged = 7305,

    /// <summary>An edition's TLP ceiling changed.</summary>
    CeilingChanged = 7306,

    /// <summary>An export or download held to a ceiling above TLP:GREEN, or a period's report or articles marked above it, was sent.</summary>
    ExportAboveGreen = 7307,

    /// <summary>A stored file (a screenshot, an action's attachment) was downloaded.</summary>
    FileDownloaded = 7308,

    /// <summary>A Blazor circuit request from another site's page was refused.</summary>
    CircuitOriginRefused = 7309,

    /// <summary>A person was blocked from TIDE, by an administrator or because their AD account is disabled.</summary>
    UserBlocked = 7310,

    /// <summary>A block on a person ended: lifted, expired, or their AD account enabled again.</summary>
    UserUnblocked = 7311,
}

/// <summary>One security event: who did it, what, and when; how many like it the line stands for (a burst of failures).
/// Never article content.</summary>
public sealed record SecurityEvent(SecurityEventKind Kind, string Who, string What, DateTimeOffset AtUtc, int Count = 1)
{
    /// <summary>The event as the Windows event log and the log file write it.</summary>
    public string Message => string.Create(CultureInfo.InvariantCulture,
        $"TIDE security event {(int)Kind} {Kind}: {What}\r\nWho: {Who}\r\nWhen: {AtUtc.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}{(Count > 1 ? $"\r\nCount: {Count} like it since the last one written" : "")}");
}

/// <summary>Where security events go beyond the log: the Windows event log (<c>Tide.Web</c>'s sink), when set up.</summary>
public interface ISecurityEventSink
{
    void Write(SecurityEvent e);
}

/// <summary>
/// Writes security events (<see cref="SecurityEventKind"/>) to the log, under <see cref="Category"/> at Information with
/// the kind's event id, and to every <see cref="ISecurityEventSink"/>. A failure kind (<see cref="IsFailure"/>) is held
/// to one event a minute for each burst key (a user, a token's hint, an origin): the first is written at once and the
/// rest in that minute are counted. The count is written with the first failure after the minute, which starts the next
/// one, or, when none comes, as an event of its own at the next event of any kind or <see cref="Flush"/>, which the web
/// app calls every 15 seconds; as it stops it calls <see cref="FlushAll"/>, which writes every held count, its minute
/// over or not (SecurityEventFlushHostedService). Singleton.
/// </summary>
public sealed class SecurityEventLog(TimeProvider time, ILoggerFactory loggers, IEnumerable<ISecurityEventSink> sinks)
{
    /// <summary>The log category security events are written under.</summary>
    public const string Category = "Tide.Security";

    /// <summary>Most bursts tracked at once; past it, a new key shares one burst with every other of its kind, so a flood
    /// of new keys can't grow memory or the event log.</summary>
    public const int MaxBursts = 10_000;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly ILogger _log = loggers.CreateLogger(Category);
    private readonly ISecurityEventSink[] _sinks = [.. sinks];
    private readonly Lock _lock = new();
    private readonly Dictionary<(SecurityEventKind Kind, string Key), (DateTimeOffset Since, SecurityEvent Last, int Held)> _bursts = [];

    /// <summary>Whether the kind is a failure, held to one event a minute for each burst key.</summary>
    public static bool IsFailure(SecurityEventKind kind) =>
        kind is SecurityEventKind.AccessDenied or SecurityEventKind.TokenSignInFailed or SecurityEventKind.CircuitOriginRefused;

    /// <summary>Records an event: <paramref name="who"/> did <paramref name="what"/> (a sentence, never content). A failure's
    /// bursts are told apart by <paramref name="burstKey"/>, else by <paramref name="who"/>.</summary>
    public void Record(SecurityEventKind kind, string who, string what, string? burstKey = null)
    {
        var now = time.GetUtcNow();
        var e = new SecurityEvent(kind, Clip(who), Clip(what), now);
        var written = new List<SecurityEvent>(2);
        lock (_lock)
        {
            if (!IsFailure(kind))
            {
                Expire(now, written, except: null);
                written.Add(e);
            }
            else
            {
                var key = (kind, KeyOf(kind, burstKey ?? who));
                Expire(now, written, except: key);
                if (!_bursts.TryGetValue(key, out var burst))
                {
                    _bursts[key] = (now, e, 0);
                    written.Add(e);
                }
                else if (now - burst.Since < Window) _bursts[key] = burst with { Last = e, Held = burst.Held + 1 };
                else
                {
                    // The minute is over: this failure is written, standing for those held since the last one written too.
                    _bursts[key] = (now, e, 0);
                    written.Add(e with { Count = burst.Held + 1 });
                }
            }
        }
        foreach (var w in written) Write(w);
    }

    /// <summary>Writes the count of each burst whose minute is over, and forgets it.</summary>
    public void Flush()
    {
        var written = new List<SecurityEvent>();
        lock (_lock) Expire(time.GetUtcNow(), written, except: null);
        foreach (var w in written) Write(w);
    }

    /// <summary>Writes the count of every burst, its minute over or not, and forgets them all: for when the app stops,
    /// so a recycle doesn't lose a count still held.</summary>
    public void FlushAll()
    {
        var written = new List<SecurityEvent>();
        lock (_lock) Expire(DateTimeOffset.MaxValue, written, except: null);
        foreach (var w in written) Write(w);
    }

    private string KeyOf(SecurityEventKind kind, string key) =>
        _bursts.Count < MaxBursts || _bursts.ContainsKey((kind, key)) ? key : "*";

    private void Expire(DateTimeOffset now, List<SecurityEvent> written, (SecurityEventKind, string)? except)
    {
        foreach (var (key, burst) in _bursts.Where(b => now - b.Value.Since >= Window && !b.Key.Equals(except)).ToList())
        {
            _bursts.Remove(key);
            if (burst.Held > 0) written.Add(burst.Last with { Count = burst.Held });
        }
    }

    private void Write(SecurityEvent e)
    {
        // Recording an event never fails what it records: a log or a sink that throws is passed over.
        try { _log.LogInformation(new EventId((int)e.Kind, e.Kind.ToString()), "{SecurityEvent}", e.Message); }
        catch (Exception) { /* a logger gone with its host */ }
        foreach (var sink in _sinks)
        {
            try { sink.Write(e); }
            catch (Exception ex)
            {
                try { _log.LogWarning(ex, "Couldn't write security event {EventId} to {Sink}.", (int)e.Kind, sink.GetType().Name); }
                catch (Exception) { /* as above */ }
            }
        }
    }

    // A name or a path from a request is the caller's to choose: kept to a line the event log can hold.
    private static string Clip(string text)
    {
        text = (text ?? "").ReplaceLineEndings(" ");
        return text.Length > 400 ? text[..400] + "…" : text;
    }
}
