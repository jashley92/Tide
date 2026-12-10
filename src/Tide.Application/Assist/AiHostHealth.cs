namespace Tide.Application.Assist;

/// <summary>
/// How the local model's server has answered (epic 17.4), kept in memory for System diagnostics: when it last answered (a
/// draft or a check), the models it said it serves, and how many checks in a row have failed, with why. A server is
/// unreachable after <see cref="Unreachable"/> failed checks. Singleton.
/// </summary>
public sealed class AiHostHealth
{
    /// <summary>Failed checks in a row before Diagnostics calls the server unreachable.</summary>
    public const int Unreachable = 3;

    /// <summary>The server as last seen. <see cref="Models"/> is null until a check has listed them.</summary>
    public sealed record State(DateTimeOffset? LastAnswerUtc, IReadOnlyList<string>? Models, int Failures, string? LastError);

    private readonly Lock _lock = new();
    private State _state = new(null, null, 0, null);

    public State Current
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>It answered at <paramref name="at"/>; a check also says which <paramref name="models"/> it serves.</summary>
    public void Answered(DateTimeOffset at, IReadOnlyList<string>? models = null)
    {
        lock (_lock) _state = new(at, models ?? _state.Models, 0, null);
    }

    /// <summary>A check failed, for the reason given.</summary>
    public void Failed(string why)
    {
        lock (_lock) _state = _state with { Failures = _state.Failures + 1, LastError = why };
    }
}
