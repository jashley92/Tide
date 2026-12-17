using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tide.Application.Assist;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

// The offline AI evaluation (epic 18.3). It lives in the test project, so it never ships: nothing in the app can run it,
// and in the app only SuggestionPipeline reaches a provider. AiEvaluationRun is its script; AiEvaluationTests score it
// with a fake provider.

/// <summary>One article of the evaluation set: TLP:CLEAR, with the bullets approved as a good draft of it.</summary>
internal sealed record EvaluationCase(string Id, string Title, string Source, TlpLevel Tlp, string Text, IReadOnlyList<string> Approved);

/// <summary>
/// The offline evaluation set: a fixed set of TLP:CLEAR articles, each with approved bullets, and the scorecard tags its
/// prompts offer. Nothing above TLP:CLEAR is ever in it: a case marked higher, or whose title, source, text or tags carry
/// a higher marking, is refused as the set is read, and again before anything is sent.
/// </summary>
internal sealed record EvaluationSet(IReadOnlyList<string> Tags, IReadOnlyList<EvaluationCase> Cases)
{
    private static readonly JsonSerializerOptions Read = new(JsonSerializerDefaults.Web);

    private sealed record File(List<string>? Tags, List<Case>? Cases);

    private sealed record Case(string? Id, string? Title, string? Source, string? Tlp, string? Text, List<string>? Approved);

    /// <summary>The set in <paramref name="json"/>; refused (<see cref="ArgumentException"/>) when a case is incomplete,
    /// repeated, or anything but TLP:CLEAR.</summary>
    public static EvaluationSet Parse(string json)
    {
        var file = JsonSerializer.Deserialize<File>(json, Read) ?? throw new ArgumentException("The evaluation set is empty.");
        var cases = new List<EvaluationCase>();
        foreach (var c in file.Cases ?? [])
        {
            var id = c.Id ?? "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(c.Title) || string.IsNullOrWhiteSpace(c.Text) || c.Approved is not { Count: > 0 })
                throw new ArgumentException($"Case “{id}” needs an id, a title, its text and its approved bullets.");
            if (cases.Exists(x => x.Id == id)) throw new ArgumentException($"Case “{id}” is in the set twice.");
            var tlp = Tlp.Parse(c.Tlp) ?? throw new ArgumentException($"Case “{id}” has no TLP; the set holds TLP:CLEAR only.");
            var evaluationCase = new EvaluationCase(id, c.Title.Trim(), c.Source ?? "", tlp, c.Text.Trim(), c.Approved);
            if (AboveClear(evaluationCase) is { } why) throw new ArgumentException($"Case “{id}” is {why}; the set holds TLP:CLEAR only.");
            cases.Add(evaluationCase);
        }
        var set = new EvaluationSet(file.Tags ?? [], cases);
        if (set.TagsAboveClear() is { } tags) throw new ArgumentException($"The set's tags are {tags}; the set holds TLP:CLEAR only.");
        return set;
    }

    /// <summary>Why <paramref name="c"/> may not be sent ("marked TLP:AMBER"), or null when it's TLP:CLEAR throughout.</summary>
    public static string? AboveClear(EvaluationCase c)
    {
        if (c.Tlp.Above(TlpLevel.Clear)) return "marked " + Tlp.Label(c.Tlp);
        return MarkedAbove(c.Title, c.Source, c.Text) is { } level ? "marked " + Tlp.Label(level) + " in its text" : null;
    }

    /// <summary>Why the set's tags may not be sent, or null when none carries a marking above TLP:CLEAR.</summary>
    public string? TagsAboveClear() => MarkedAbove([.. Tags]) is { } level ? "marked " + Tlp.Label(level) : null;

    private static TlpLevel? MarkedAbove(params string[] texts) =>
        TlpMarkings.Highest(string.Join("\n", texts)) is { } m && m.Level.Above(TlpLevel.Clear) ? m.Level : null;
}

/// <summary>How a provider did on one case: why it failed (null when it answered), the bullets it drafted and how many
/// passed the quote check, the items the checks dropped, and how many of the approved bullets it matched.</summary>
internal sealed record CaseResult(string Id, string? Error, int Bullets, int Supported, int Dropped, int Approved, int Matched, double Overlap);

/// <summary>A provider's evaluation: who answered, with which prompt, and how it did on each case and over the set.</summary>
internal sealed record EvaluationResult(string Provider, string Model, int PromptVersion, DateTimeOffset RanAtUtc, IReadOnlyList<CaseResult> Cases)
{
    private IEnumerable<CaseResult> Answers => Cases.Where(c => c.Error is null);

    public int Answered => Answers.Count();

    public int Failed => Cases.Count - Answered;

    /// <summary>The share of drafted bullets that cite a source and quote it correctly, in percent.</summary>
    public double? QuotePassRate => AiQualityFigures.Percent(Answers.Sum(c => c.Supported), Answers.Sum(c => c.Bullets));

    /// <summary>Items the checks dropped, over the set.</summary>
    public int Dropped => Answers.Sum(c => c.Dropped);

    /// <summary>The share of approved bullets a drafted bullet matched (<see cref="AiEvaluation.MatchAt"/> or more of its
    /// words), over every case: a case that failed matched none.</summary>
    public double? ApprovedCovered => AiQualityFigures.Percent(Cases.Sum(c => c.Matched), Cases.Sum(c => c.Approved));

    /// <summary>Of each approved bullet, the most of its words any drafted bullet has, averaged over the answered cases, in percent.</summary>
    public double? MeanOverlap => Answered == 0 ? null : Math.Round(100 * Answers.Average(c => c.Overlap), 1);

    /// <summary>The results as Markdown: the totals, then each case.</summary>
    public string ToMarkdown()
    {
        static string Pc(double? p) => p is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "n/a";
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# AI evaluation: {Provider} {Model}, prompt v{PromptVersion}\n\n");
        sb.Append(CultureInfo.InvariantCulture, $"Run {RanAtUtc:yyyy-MM-dd HH:mm} UTC over {Cases.Count} cases.\n\n");
        sb.Append("| Measure | Result |\n|---|---|\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Answered | {Answered} of {Cases.Count} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Quote check passed | {Pc(QuotePassRate)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Items dropped | {Dropped} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Approved bullets matched | {Pc(ApprovedCovered)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Mean overlap with approved bullets | {Pc(MeanOverlap)} |\n\n");
        sb.Append("| Case | Bullets | Quote check passed | Dropped | Approved matched | Overlap | Error |\n|---|---:|---:|---:|---:|---:|---|\n");
        foreach (var c in Cases)
            sb.Append(CultureInfo.InvariantCulture,
                $"| {c.Id} | {c.Bullets} | {c.Supported} | {c.Dropped} | {c.Matched} of {c.Approved} | {Pc(Math.Round(100 * c.Overlap, 1))} | {c.Error?.Replace('|', '/')} |\n");
        return sb.ToString();
    }
}

/// <summary>
/// Scores a provider on the <see cref="EvaluationSet"/>: each case is drafted with the editor's own prompt
/// (<see cref="DraftPrompt"/>) and checked by <see cref="DraftChecks"/>, so a prompt or model change is judged as the
/// editor would use it. Sends nothing but the set's TLP:CLEAR text and records nothing. <see cref="Refusal"/> is checked
/// by the script (<see cref="AiEvaluationRun"/>) before it builds a real provider; the tests use a fake one.
/// </summary>
internal static partial class AiEvaluation
{
    /// <summary>The share of an approved bullet's words a drafted bullet must have to match it.</summary>
    public const double MatchAt = 0.5;

    /// <summary>
    /// Why the evaluation may not run here, or null on a developer's machine: never in CI (<c>CI</c>, <c>GITHUB_ACTIONS</c>
    /// or <c>TF_BUILD</c> set), and only where the environment, as ASP.NET Core reads it (<c>ASPNETCORE_ENVIRONMENT</c>,
    /// else <c>DOTNET_ENVIRONMENT</c>, else Production), is Development: a server's is Production.
    /// </summary>
    public static string? Refusal(Func<string, string?> env)
    {
        foreach (var ci in (string[])["CI", "GITHUB_ACTIONS", "TF_BUILD"])
            if (env(ci) is { Length: > 0 } v && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase))
                return $"{ci} is set: the AI evaluation runs on a developer's machine, never in CI.";
        var environment = env("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } a ? a : env("DOTNET_ENVIRONMENT") is { Length: > 0 } d ? d : "Production";
        return string.Equals(environment, "Development", StringComparison.OrdinalIgnoreCase) ? null
            : $"The environment is {environment}: the AI evaluation never runs on a server. On your own machine, set ASPNETCORE_ENVIRONMENT=Development.";
    }

    /// <summary>Drafts every case of <paramref name="set"/> with <paramref name="ai"/>, one at a time, and scores each.</summary>
    public static async Task<EvaluationResult> RunAsync(IThreatIntelAssistant ai, EvaluationSet set, TimeProvider? time = null, CancellationToken ct = default)
    {
        if (!ai.Configured) throw new InvalidOperationException("The AI provider isn't set up (Ai:Provider and its settings).");
        if (set.Cases.FirstOrDefault(c => EvaluationSet.AboveClear(c) is not null) is { } above)
            throw new InvalidOperationException($"Case “{above.Id}” is above TLP:CLEAR, so nothing is sent.");
        if (set.TagsAboveClear() is { } tags) throw new InvalidOperationException($"The set's tags are {tags}, so nothing is sent.");
        var ran = (time ?? TimeProvider.System).GetUtcNow();
        // What every case's answer is checked against but its sources: the set's tags, and an article with nothing yet.
        var context = new DraftContext([], false, set.Tags.Select(t => (Guid.NewGuid(), t)).ToList(),
            new HashSet<string>(), new HashSet<Guid>(), new HashSet<string>(), new HashSet<string>());
        var results = new List<CaseResult>();
        foreach (var c in set.Cases)
            results.Add(await ScoreAsync(ai, c, set.Tags, context, ct));
        return new(ai.Provider, ai.Model, DraftPrompt.Version, ran, results);
    }

    private static async Task<CaseResult> ScoreAsync(IThreatIntelAssistant ai, EvaluationCase c, IReadOnlyList<string> tagNames, DraftContext context,
        CancellationToken ct)
    {
        var input = new DraftInput(c.Title, [new DraftSource(c.Source.Length > 0 ? c.Source : "the article", c.Text, "evaluation set")], null, [], [], tagNames);
        var answer = await ai.AnswerAsync(DraftPrompt.For(input), ct);
        if (answer.Json is null) return Failed(c, answer.Error ?? "The provider didn't answer.");
        Suggestions drafted;
        try
        {
            drafted = DraftChecks.Check(answer.Json, context with { Sources = DraftPrompt.Numbered(input).Select(s => s.Text).ToList() });
        }
        catch (ArgumentException ex) { return Failed(c, ex.Message); }

        var bullets = drafted.Bullets.Select(b => Words(b.Text)).ToList();
        var best = c.Approved.Select(a => Words(a) is var want && want.Count > 0 ? bullets.Select(have => Share(want, have)).DefaultIfEmpty(0).Max() : 0).ToList();
        return new(c.Id, null, drafted.Bullets.Count, drafted.Bullets.Count - drafted.UnsupportedBullets, drafted.Dropped, c.Approved.Count,
            best.Count(o => o >= MatchAt), best.DefaultIfEmpty(0).Average());
    }

    private static CaseResult Failed(EvaluationCase c, string error) => new(c.Id, error, 0, 0, 0, c.Approved.Count, 0, 0);

    /// <summary>The share of <paramref name="approved"/>'s words (three letters or more, common ones aside, any case) that
    /// <paramref name="suggested"/> has.</summary>
    public static double Overlap(string approved, string suggested)
    {
        var want = Words(approved);
        return want.Count == 0 ? 0 : Share(want, Words(suggested));
    }

    private static double Share(HashSet<string> want, HashSet<string> have) => (double)want.Count(have.Contains) / want.Count;

    private static HashSet<string> Words(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length >= 3 && !Common.Contains(w)).ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "that", "this", "from", "its", "was", "were", "has", "have", "are", "been", "into", "but", "not", "they", "their",
    };

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}.\-]*[\p{L}\p{N}]|[\p{L}\p{N}]", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
