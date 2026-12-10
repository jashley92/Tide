using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Domain.Common;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Assist;

/// <summary>A text read for TLP markings before anything is sent, and where it is (" of the title"; empty when it's the only one).</summary>
public sealed record MarkedText(string? Text, string Where);

/// <summary>A checked answer: what passed the checks, and how many suggestions it offers the person.</summary>
public sealed record Checked<T>(T Value, int Offered);

/// <summary>A recorded suggestion: the stored <see cref="AiDraft"/>, what passed the checks, the TLP it went at (raised by
/// any marking in the material), what it was based on, and the model that answered (empty for a pasted answer).</summary>
public sealed record Recorded<T>(Guid DraftId, T Value, TlpLevel InputTlp, string BasedOn, string Model);

/// <summary>
/// What one AI feature supplies to <see cref="SuggestionPipeline"/>: its material, already cut by the feature to what may
/// be read (<see cref="InputTlp"/> is the highest TLP of it, and <see cref="Cap"/> any ceiling of the feature's own below
/// <c>Ai:MaxTlp</c>), the versioned prompt and JSON schema (<see cref="Request"/>, <see cref="PromptVersion"/>), the
/// deterministic <see cref="Check"/> every answer goes through, and how the draft is recorded (<see cref="Kind"/>,
/// <see cref="ArticleId"/> or <see cref="Subject"/>, <see cref="BasedOn"/>). <see cref="Material"/> is what's read for
/// TLP markings: the people's and sources' text, not TIDE's own instructions.
/// </summary>
public sealed record SuggestionSpec<T>(AiDraftKind Kind, AssistRequest Request, int PromptVersion, Func<string, Checked<T>> Check,
    TlpLevel InputTlp, string BasedOn)
{
    public Guid? ArticleId { get; init; }
    public string? Subject { get; init; }
    public IReadOnlyList<MarkedText> Material { get; init; } = [];
    public TlpLevel? Cap { get; init; }
}

/// <summary>
/// The one route to the AI provider (ADR 0004, epic 16.4). Every AI feature builds a <see cref="SuggestionSpec{T}"/> and
/// goes through here, whether the provider answers, a prompt is copied for an approved tool, or that tool's answer is
/// pasted back; nothing else calls <see cref="IThreatIntelAssistant"/> (an architecture test holds to it). Each route
/// first checks the input's TLP: RED (above <see cref="AiOptions.Highest"/>) is never sent, nothing goes above
/// <c>Ai:MaxTlp</c> or the feature's own cap, and a TLP marking written in the material counts (above the ceiling it's
/// refused, quoted; within it, it raises the TLP recorded). Then the answer goes through the feature's deterministic check
/// and is recorded as an <see cref="AiDraft"/>: a suggestion a person accepts or rejects. Nothing is saved anywhere else.
/// Who may ask is the feature's to check, before it builds the spec: the routes are internal, so a page can't reach them.
/// </summary>
public sealed class SuggestionPipeline(IAppDbContextFactory dbs, IEnumerable<IThreatIntelAssistant> providers, IOptionsMonitor<AiOptions> options)
{
    private readonly IThreatIntelAssistant[] _providers = [.. providers];

    /// <summary>The provider recorded for an answer run in an approved tool and pasted back.</summary>
    public const string Pasted = "Pasted";

    public const string NoProvider = "No AI provider is set up. Copy a prompt to run in an approved tool instead.";

    /// <summary>Whether a provider is set up: without one, only "Copy a prompt" is offered.</summary>
    public bool ProviderReady => Ready.Any();

    /// <summary>The name of the provider that answers ("AzureOpenAI", "Local"), or null when none is set up.</summary>
    public string? Provider => Ready.FirstOrDefault()?.Provider;

    // The providers set up, the preferred one (Ai:Provider) first.
    private IEnumerable<IThreatIntelAssistant> Ready =>
        _providers.Where(p => p.Configured).OrderBy(p => string.Equals(p.Provider, options.CurrentValue.Provider.Trim(), StringComparison.OrdinalIgnoreCase) ? 0 : 1);

    /// <summary>Sends the request to the provider (the preferred one, when more than one is set up), checks the answer and
    /// records it. A provider's failure is thrown with its reason, and nothing is recorded.</summary>
    internal async Task<Recorded<T>> AskAsync<T>(SuggestionSpec<T> spec, CancellationToken ct)
    {
        var tlp = Guard(spec);
        var ai = Ready.FirstOrDefault() ?? throw new InvalidOperationException(NoProvider);
        var answer = await ai.AnswerAsync(spec.Request, ct);
        if (answer.Json is null) throw new InvalidOperationException(answer.Error ?? "The AI provider didn't answer.");
        return await RecordAsync(spec, tlp, ai.Provider, ai.Model, Hash(spec.Request.Instructions + spec.Request.Input), answer.Json, ct);
    }

    /// <summary>The whole prompt for "Copy a prompt", held to the same TLP check as a provider's request.</summary>
    internal string Prompt<T>(SuggestionSpec<T> spec)
    {
        Guard(spec);
        return CopyPrompt(spec.Request);
    }

    /// <summary>Checks an answer pasted back from an approved tool, exactly as a provider's is, and records it.</summary>
    internal async Task<Recorded<T>> PastedAsync<T>(SuggestionSpec<T> spec, string? answer, CancellationToken ct)
    {
        var tlp = Guard(spec);
        if (string.IsNullOrWhiteSpace(answer)) throw new ArgumentException("Paste the tool's answer first.");
        return await RecordAsync(spec, tlp, Pasted, "", Hash(CopyPrompt(spec.Request)), answer, ct);
    }

    /// <summary>
    /// The article's text found by the provider's web search, sent only its address and title, and only for TLP:CLEAR with
    /// <c>Ai:WebGrounding</c> on; null when it may not be asked (no provider with web search, grounding off, or above CLEAR).
    /// </summary>
    internal async Task<FoundArticle?> FindArticleAsync(string url, string? title, TlpLevel inputTlp, CancellationToken ct) =>
        options.CurrentValue.WebGrounding && inputTlp == TlpLevel.Clear && Ready.FirstOrDefault(p => p.SearchesWeb) is { } ai
            ? await ai.FindArticleAsync(url, title, ct) : null;

    /// <summary>The prompt as one text, to run in an approved tool: the instructions, the rules for the answer, the schema
    /// it must fit, and the material.</summary>
    public static string CopyPrompt(AssistRequest request) =>
        request.Instructions + "\n" + AnswerJson.Rules + "\n" + request.Schema + "\n\n" + request.Input;

    /// <summary>The highest TLP marking written in <paramref name="material"/> (the first of that level), with where it is.</summary>
    public static TextMarking? Marked(IEnumerable<MarkedText> material)
    {
        TextMarking? best = null;
        foreach (var m in material)
            if (TlpMarkings.Highest(m.Text) is { } found && (best is null || Tlp.Above(found.Level, best.Marking.Level))) best = new(found, m.Where);
        return best;
    }

    // The TLP the material goes at, or why it can't go: RED never, nothing above the ceiling, and a marking counts.
    private TlpLevel Guard<T>(SuggestionSpec<T> spec)
    {
        var max = options.CurrentValue.MaxTlp;
        if (spec.Cap is { } cap) max = Tlp.Lower(max, cap);
        var tlp = Tlp.Checked(spec.InputTlp);
        if (Tlp.Above(tlp, AiOptions.Highest)) throw new InvalidOperationException($"This material is {Tlp.Label(tlp)}, and {AiOptions.NeverSent(tlp)}");
        if (Tlp.Above(tlp, max)) throw new InvalidOperationException($"This material is {Tlp.Label(tlp)}, above the {TlpMarkings.Bare(max)} ceiling, so nothing is sent.");
        if (Marked(spec.Material) is not { } marked) return tlp;
        if (marked.Refusal(max) is { } refused) throw new InvalidOperationException(refused);
        return Tlp.Higher(tlp, marked.Marking.Level);
    }

    // Checks the answer and stores it as a draft. The source text itself isn't kept, only a hash of what was sent.
    private async Task<Recorded<T>> RecordAsync<T>(SuggestionSpec<T> spec, TlpLevel tlp, string provider, string model, string hash, string answer,
        CancellationToken ct)
    {
        var result = spec.Check(answer);
        var json = JsonSerializer.Serialize(result.Value);
        await using var db = await dbs.CreateAsync(ct);
        var draft = new AiDraft
        {
            Kind = spec.Kind,
            ArticleId = spec.ArticleId,
            Subject = spec.Subject,
            Provider = provider,
            Model = model.Length > 100 ? model[..100] : model,
            PromptVersion = spec.PromptVersion,
            InputHash = hash,
            InputTlp = tlp,
            BasedOn = Content.Words.Ellipsis(spec.BasedOn, AiDraft.MaxBasedOn),
            Suggestions = json.Length > AiDraft.MaxSuggestions ? "{}" : json,
            Offered = result.Offered,
        };
        db.AiDrafts.Add(draft);
        await db.SaveChangesAsync(ct);
        return new(draft.Id, result.Value, tlp, spec.BasedOn, model);
    }

    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
