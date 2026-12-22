using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.Channels;

namespace Tide.Web.Security;

/// <summary>A signed-in person, as access blocks name them: the id TIDE knows them by, and their Windows SID.</summary>
public sealed record Person(string UserId, string? WindowsSid)
{
    /// <summary>The person a principal is; null for no one signed in, and for an API token.</summary>
    public static Person? Of(ClaimsPrincipal? principal) =>
        principal?.Identity?.IsAuthenticated == true && !ApiTokenAuthenticationHandler.IsToken(principal) && CurrentUser.IdOf(principal) is { Length: > 0 } id
            ? new Person(id, CurrentUser.SidOf(principal))
            : null;
}

/// <summary>
/// Who has made a request since the last check of people's AD accounts (<see cref="DirectoryCheckHostedService"/>). In this
/// process's memory, as each process checks the people it serves.
/// </summary>
public sealed class ActivePeople
{
    private readonly ConcurrentDictionary<string, Person> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<Person> _arrivals = Channel.CreateBounded<Person>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Each person as they're first seen since the last <see cref="Take"/>.</summary>
    public ChannelReader<Person> Arrivals => _arrivals.Reader;

    /// <summary>Notes a request's sender. Cheap: on every request.</summary>
    public void Seen(ClaimsPrincipal principal)
    {
        if (Person.Of(principal) is { } who && _seen.TryAdd(who.UserId, who)) _arrivals.Writer.TryWrite(who);
    }

    /// <summary>Everyone seen since the last call, and forgets them.</summary>
    public IReadOnlyList<Person> Take()
    {
        var taken = new List<Person>();
        foreach (var id in _seen.Keys)
            if (_seen.TryRemove(id, out var who)) taken.Add(who);
        return taken;
    }
}
