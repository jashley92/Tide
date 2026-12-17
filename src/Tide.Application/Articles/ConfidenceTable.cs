using Tide.Domain.Common;
using Tide.Domain.Enums;

namespace Tide.Application.Articles;

/// <summary>A suggested confidence and why: "Moderate" because of "2 sources, best B".</summary>
public sealed record ConfidenceSuggestion(Confidence Value, string Reason);

/// <summary>
/// The confidence an article's sources suggest, from their Admiralty reliability grades (A to F): a small table an
/// administrator sets on Sources (<c>Intake:ConfidenceByGrade</c>), read for the best grade among the feeds an article was
/// promoted or attached from. It's only ever a suggestion with its reason; the analyst sets the value.
/// </summary>
public sealed class ConfidenceTable
{
    /// <summary>The table as stored, its default: A High; B and C Moderate; D, E and F Low.</summary>
    public const string Default = "A=High; B=Moderate; C=Moderate; D=Low; E=Low; F=Low";

    private static readonly SourceReliability[] Grades = Enum.GetValues<SourceReliability>();

    private readonly Dictionary<SourceReliability, Confidence> _byGrade;

    private ConfidenceTable(Dictionary<SourceReliability, Confidence> byGrade) => _byGrade = byGrade;

    /// <summary>The default table (<see cref="Default"/>).</summary>
    public static ConfidenceTable Standard { get; } = Parse(Default);

    /// <summary>What <paramref name="grade"/> suggests.</summary>
    public Confidence For(SourceReliability grade) => _byGrade[grade];

    /// <summary>
    /// The suggestion for an article whose sources are graded <paramref name="grades"/> (one per source): what the best
    /// grade maps to, with the reason ("2 sources, best A", "1 source, graded F (can't be judged)"). Null with no source.
    /// </summary>
    public ConfidenceSuggestion? Suggest(IReadOnlyCollection<SourceReliability> grades)
    {
        if (grades.Count == 0) return null;
        var best = grades.Min();
        var reason = grades.Count == 1 ? $"1 source, graded {best}" : $"{grades.Count} sources, best {best}";
        if (best == SourceReliability.F) reason += " (can't be judged)";
        return new ConfidenceSuggestion(For(best), reason);
    }

    /// <summary>The table as stored: each grade, A to F, and its level ("A=High; B=Moderate; …").</summary>
    public override string ToString() => string.Join("; ", Grades.Select(g => $"{g}={_byGrade[g]}"));

    /// <summary>This table with <paramref name="grade"/> mapped to <paramref name="level"/>.</summary>
    public ConfidenceTable With(SourceReliability grade, Confidence level) =>
        new(new Dictionary<SourceReliability, Confidence>(_byGrade) { [grade] = level });

    /// <summary>
    /// The table <paramref name="stored"/> holds, or the default when it's blank or wouldn't pass <see cref="Normalize"/>
    /// (the server's configuration isn't checked).
    /// </summary>
    public static ConfidenceTable Read(string? stored)
    {
        try { return string.IsNullOrWhiteSpace(stored) ? Standard : Parse(stored); }
        catch (ArgumentException) { return Standard; }
    }

    /// <summary>
    /// <paramref name="text"/> as it's stored: every grade A to F once, each with Low, Moderate or High, separated by
    /// semicolons, in grade order. Otherwise an <see cref="ArgumentException"/> saying what's wrong.
    /// </summary>
    public static string Normalize(string text) => Parse(text).ToString();

    private static ConfidenceTable Parse(string text)
    {
        var map = new Dictionary<SourceReliability, Confidence>();
        foreach (var pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !EnumNames.TryParse<SourceReliability>(parts[0], out var grade, ignoreCase: true))
                throw new ArgumentException($"'{pair}' isn't a grade and a level, like A=High.");
            if (!EnumNames.TryParse<Confidence>(parts[1], out var level, ignoreCase: true))
                throw new ArgumentException($"Grade {grade} needs Low, Moderate or High, not '{parts[1]}'.");
            if (!map.TryAdd(grade, level)) throw new ArgumentException($"Grade {grade} is given twice.");
        }
        var missing = Grades.Where(g => !map.ContainsKey(g)).ToList();
        if (missing.Count > 0)
            throw new ArgumentException($"Give every grade, A to F: {string.Join(", ", missing)} {(missing.Count == 1 ? "is" : "are")} missing.");
        return new ConfidenceTable(map);
    }
}
