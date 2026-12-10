using Tide.Domain.Common;
using Tide.Domain.Enums;

namespace Tide.Domain.Entities;

/// <summary>
/// One AI draft (ADR 0004): of an article, a report section's assessment or a brief's title slide line (<see cref="Kind"/>).
/// Who asked, which provider and model, the prompt version, a hash of what was sent and its TLP, what it was based on,
/// and the suggestions that passed the checks. How many the person accepted and rejected is counted as they decide. The
/// source text itself is never kept.
/// </summary>
public class AiDraft : AuditableEntity
{
    public const int MaxBasedOn = 1000;
    public const int MaxSuggestions = 60_000;
    public const int MaxSubject = 64;

    public AiDraftKind Kind { get; set; } = AiDraftKind.Article;

    /// <summary>The article drafted; null for a draft of something else (<see cref="Kind"/>).</summary>
    public Guid? ArticleId { get; set; }

    /// <summary>What a draft of something other than an article was for: the report section ("2026-10/headlines") or the
    /// brief (its id). Null for an article's.</summary>
    public string? Subject { get; set; }

    /// <summary>"AzureOpenAI", or "Pasted" for an answer run in an approved tool and pasted back.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>The model or deployment that answered; empty for a pasted answer.</summary>
    public string Model { get; set; } = string.Empty;

    public int PromptVersion { get; set; }

    /// <summary>SHA-256 of the prompt as sent, in hex.</summary>
    public string InputHash { get; set; } = string.Empty;

    /// <summary>The highest TLP of what was sent.</summary>
    public TlpLevel InputTlp { get; set; }

    /// <summary>Whether the provider counted as on our network when it answered (the administrator's statement, honoured
    /// only for a host that is ours); null for a pasted answer, and for drafts made before epic 17.</summary>
    public bool? OnOurNetwork { get; set; }

    /// <summary>The highest TLP the provider was allowed then (<c>AiOptions.Ceiling</c>); null for a pasted answer, and
    /// for drafts made before epic 17.</summary>
    public TlpLevel? Ceiling { get; set; }

    /// <summary>What the draft was based on, as the editor showed it ("article text, 4,120 chars (fetched by TIDE) · …").</summary>
    public string BasedOn { get; set; } = string.Empty;

    /// <summary>The suggestions that passed the checks, as JSON.</summary>
    public string Suggestions { get; set; } = string.Empty;

    public int Offered { get; set; }
    public int Accepted { get; set; }
    public int Rejected { get; set; }
}
