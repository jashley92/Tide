using System.Collections.Immutable;
using System.Text.Json;
using Tide.Domain.Enums;

namespace Tide.Application.Mitre;

/// <summary>
/// The embedded MITRE ATT&amp;CK Enterprise catalog (v20.1), loaded once from a generated JSON
/// resource. Backs the technique picker: exact-id lookup (<see cref="Find"/>) and a ranked
/// type-ahead (<see cref="Search"/>). Pure reference data — no DB, no network (the app is
/// on-prem / air-gapped); refresh by regenerating <c>Mitre/attack-techniques.json</c>.
/// </summary>
/// <summary>A revoked or deprecated technique, and the live one that replaced it, if any.</summary>
public sealed record RetiredTechnique(string Id, string Name, AttackTechnique? ReplacedBy);

public static class AttackCatalog
{
    /// <summary>The ATT&amp;CK version the embedded catalog was generated from.</summary>
    public const string Version = "v20.1";

    private static readonly Lazy<ImmutableArray<AttackTechnique>> _all = new(Load);
    private static readonly Lazy<Dictionary<string, RetiredTechnique>> _retired = new(LoadRetired);

    /// <summary>
    /// A technique ATT&amp;CK revoked or deprecated (null for a live or unknown id), with the live technique that replaced
    /// it if any: reporting keeps citing old ids ("T1574.002", merged into T1574.001), so the picker and the editor say
    /// where it went rather than just "not found".
    /// </summary>
    public static RetiredTechnique? Retired(string? techniqueId) =>
        string.IsNullOrWhiteSpace(techniqueId) ? null : _retired.Value.GetValueOrDefault(techniqueId.Trim());

    /// <summary>"T1574.002 (DLL Side-Loading) is no longer in ATT&amp;CK v20.1: it was replaced by T1574.001 DLL.", or that
    /// it was deprecated. The version is the catalogue's, not when the change happened (ATT&amp;CK may have retired it
    /// several versions earlier), and it says "replaced" because a revocation isn't always a merge.</summary>
    public static string RetiredText(RetiredTechnique r) => r.ReplacedBy is { } by
        ? $"{r.Id} ({r.Name}) is no longer in ATT&CK {Version}: it was replaced by {by.Id} {by.Name}."
        : $"{r.Id} ({r.Name}) is no longer in ATT&CK {Version}: it was deprecated with no replacement.";

    /// <summary>Every live (non-revoked, non-deprecated) technique and sub-technique, ordered by id.</summary>
    public static ImmutableArray<AttackTechnique> All => _all.Value;

    /// <summary>
    /// A technique id in its canonical form (" t1059.001 " is T1059.001) when it has an id's shape (T and four digits,
    /// then maybe a dot and three), whether or not the catalog knows it; null for anything else. ASCII digits only:
    /// other scripts' digits (T１０５９) never equal an ATT&amp;CK id.
    /// </summary>
    public static string? ParseId(string? text)
    {
        var id = text?.Trim() ?? "";
        return id.Length is 5 or 9 && id[0] is 'T' or 't' && id[1..5].All(char.IsAsciiDigit)
            && (id.Length == 5 || (id[5] == '.' && id[6..].All(char.IsAsciiDigit)))
            ? id.ToUpperInvariant() : null;
    }

    /// <summary>Exact technique-id lookup (case-insensitive), e.g. <c>t1566.001</c>. Null if not in the catalog.</summary>
    public static AttackTechnique? Find(string? techniqueId)
    {
        if (string.IsNullOrWhiteSpace(techniqueId)) return null;
        var id = techniqueId.Trim();
        foreach (var t in All)
            if (string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))
                return t;
        return null;
    }

    /// <summary>
    /// Type-ahead over the catalog: matches an id prefix or a name substring (case-insensitive),
    /// ranked so the most useful hits come first (exact id → id-prefix → name-prefix → name/id
    /// contains), capped at <paramref name="limit"/>. An empty query returns the top-level techniques.
    /// </summary>
    public static IReadOnlyList<AttackTechnique> Search(string? query, int limit = 20)
    {
        if (limit <= 0) return Array.Empty<AttackTechnique>();
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
            return All.Where(t => !t.IsSubtechnique).Take(limit).ToList();

        var ql = q.ToLowerInvariant();
        return All
            .Select(t => (t, score: MatchScore(t, ql)))
            .Where(x => x.score < int.MaxValue)
            .OrderBy(x => x.score)
            .ThenBy(x => x.t.Id, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(x => x.t)
            .ToList();
    }

    private static int MatchScore(AttackTechnique t, string ql)
    {
        var id = t.Id.ToLowerInvariant();
        var name = t.Name.ToLowerInvariant();
        if (id == ql) return 0;
        if (id.StartsWith(ql, StringComparison.Ordinal)) return 1;
        if (name.StartsWith(ql, StringComparison.Ordinal)) return 2;
        if (name.Contains(ql, StringComparison.Ordinal)) return 3;
        // What's left of a match is the id containing it.
        return Matches(t, ql) ? 4 : int.MaxValue;
    }

    /// <summary>Whether a technique matches <paramref name="filter"/>: its id or name contains it, ignoring case.
    /// Everything matches an empty one. <see cref="Search"/> ranks these; the matrix picker (AttackMatrixView) shows them.</summary>
    public static bool Matches(AttackTechnique t, string filter) =>
        filter.Length == 0
        || t.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static ImmutableArray<AttackTechnique> Load()
    {
        var asm = typeof(AttackCatalog).Assembly;
        var resourceName = Array.Find(asm.GetManifestResourceNames(),
                n => n.EndsWith("attack-techniques.json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Embedded ATT&CK catalog resource not found.");

        using var stream = asm.GetManifestResourceStream(resourceName)!;
        var dtos = JsonSerializer.Deserialize<List<Dto>>(stream, JsonOpts) ?? new List<Dto>();

        return dtos
            .Select(d => new AttackTechnique(
                d.Id,
                d.Name,
                (d.Tactics ?? new List<string>())
                    .Select(ParseTactic)
                    .Where(t => t != MitreTactic.Unspecified)
                    .ToImmutableArray(),
                d.Sub))
            .ToImmutableArray();
    }

    private static Dictionary<string, RetiredTechnique> LoadRetired()
    {
        var asm = typeof(AttackCatalog).Assembly;
        var resourceName = Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith("attack-retired.json", StringComparison.OrdinalIgnoreCase));
        if (resourceName is null) return new(StringComparer.OrdinalIgnoreCase);
        using var stream = asm.GetManifestResourceStream(resourceName)!;
        var dtos = JsonSerializer.Deserialize<List<RetiredDto>>(stream, JsonOpts) ?? [];
        return dtos.ToDictionary(d => d.Id, d => new RetiredTechnique(d.Id, d.Name, Find(d.By)), StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RetiredDto
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? By { get; set; }
    }

    private static MitreTactic ParseTactic(string s) =>
        Enum.TryParse<MitreTactic>(s, ignoreCase: true, out var t) ? t : MitreTactic.Unspecified;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed class Dto
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<string>? Tactics { get; set; }
        public bool Sub { get; set; }
    }
}
