using Tide.Application.Content;
using Tide.Domain.Common;
using Tide.Domain.Enums;

namespace Tide.Application.Articles;

/// <summary>
/// The confidence settings an administrator changes in the app (Organization settings), laid over the server's
/// <c>Confidence</c> section (<see cref="Settings.OperationalSettings"/>): what each level is called and what it means.
/// Unset, ICD 203's words hold (<see cref="ConfidenceLabels.Standard"/>).
/// </summary>
public sealed class ConfidenceOptions
{
    /// <summary>Each level's label, as stored: "Low=Unlikely; Moderate=Roughly even; High=Almost certain".</summary>
    public string? Labels { get; set; }

    public string? LowDescription { get; set; }
    public string? ModerateDescription { get; set; }
    public string? HighDescription { get; set; }
}

/// <summary>
/// What each confidence level is called and what it means, as everything that shows one reads it: the editor, the
/// article's reader view, the slide, both editions' emails and web copies, the readiness check's picker and the monthly
/// report. The level itself is stored and exported (STIX, the API) by its number and name, so renaming a label changes
/// only the words. Labels are distinct, ignoring case, so a reader can tell the levels apart.
/// </summary>
public sealed class ConfidenceLabels
{
    public const string LabelsKey = "Confidence:Labels";

    /// <summary>What an article with no confidence shows (the monthly report's line for them): never a level's label.</summary>
    public const string NotSet = "Not set";

    /// <summary>The longest label kept.</summary>
    public const int MaxLabel = 30;

    /// <summary>The longest description kept.</summary>
    public const int MaxDescription = 300;

    private static readonly Dictionary<Confidence, string> Descriptions = new()
    {
        [Confidence.Low] = "The information's credibility or plausibility is questionable, it's too fragmented or poorly corroborated to "
                           + "support solid inferences, or its sources have significant problems.",
        [Confidence.Moderate] = "The information is credibly sourced and plausible, but not of enough quality or corroborated enough to "
                                + "warrant a higher level.",
        [Confidence.High] = "The judgment rests on high-quality information from several sources, or the nature of the issue makes a solid "
                            + "judgment possible. It isn't a fact or a certainty, and may still be wrong.",
    };

    /// <summary>ICD 203's words: Low, Moderate and High, with what each means. In force until an administrator saves others.</summary>
    public static ConfidenceLabels Standard { get; } = new(Confidences.All.ToDictionary(c => c, c => c.ToString()), Descriptions);

    private readonly IReadOnlyDictionary<Confidence, string> _labels;
    private readonly IReadOnlyDictionary<Confidence, string> _descriptions;

    private ConfidenceLabels(IReadOnlyDictionary<Confidence, string> labels, IReadOnlyDictionary<Confidence, string> descriptions) =>
        (_labels, _descriptions) = (labels, descriptions);

    /// <summary>The setting that holds <paramref name="level"/>'s description: "Confidence:LowDescription".</summary>
    public static string DescriptionKey(Confidence level) => $"Confidence:{level}Description";

    /// <summary>What <paramref name="level"/> is called: "High", or the label an administrator gave it.</summary>
    public string Label(Confidence level) => _labels[level];

    /// <summary>What <paramref name="level"/> means.</summary>
    public string Description(Confidence level) => _descriptions[level];

    /// <summary>What a reader sees beside the bottom line: "Confidence: High".</summary>
    public string Line(Confidence level) => "Confidence: " + Label(level);

    // The labels last read from the options, with the options they were read from: the monitor hands back the same
    // instance until a setting changes, so they're parsed once per change, not once per page or article.
    private sealed record Read(ConfidenceOptions Options, ConfidenceLabels Labels);
    private static Read? _last;

    /// <summary>The labels in force: <see cref="From"/> the monitor's current options, read again only when they change.</summary>
    public static ConfidenceLabels Of(Microsoft.Extensions.Options.IOptionsMonitor<ConfidenceOptions> monitor)
    {
        var options = monitor.CurrentValue;
        if (Volatile.Read(ref _last) is { } last && ReferenceEquals(last.Options, options)) return last.Labels;
        var labels = From(options);
        Volatile.Write(ref _last, new Read(options, labels));
        return labels;
    }

    /// <summary>
    /// The labels and descriptions <paramref name="o"/> holds, each that's set and passes its check; the rest are
    /// <see cref="Standard"/>'s (the server's configuration isn't checked, so a bad value there doesn't stop the app).
    /// </summary>
    public static ConfidenceLabels From(ConfidenceOptions o)
    {
        var labels = Standard._labels;
        if (!string.IsNullOrWhiteSpace(o.Labels))
        {
            try { labels = ParseLabels(o.Labels); }
            catch (ArgumentException) { /* the defaults hold */ }
        }
        var descriptions = Confidences.All.ToDictionary(c => c, c => Valid(DescriptionOf(o, c)) ?? Standard._descriptions[c]);
        return new ConfidenceLabels(labels, descriptions);

        static string? Valid(string? text)
        {
            try { return string.IsNullOrWhiteSpace(text) ? null : NormalizeDescription(text); }
            catch (ArgumentException) { return null; }
        }
    }

    private static string? DescriptionOf(ConfidenceOptions o, Confidence level) => level switch
    {
        Confidence.Low => o.LowDescription,
        Confidence.Moderate => o.ModerateDescription,
        _ => o.HighDescription,
    };

    /// <summary>Sets <paramref name="level"/>'s description on <paramref name="o"/> (the saved value laid over the server's).</summary>
    internal static void SetDescription(ConfidenceOptions o, Confidence level, string value)
    {
        switch (level)
        {
            case Confidence.Low: o.LowDescription = value; break;
            case Confidence.Moderate: o.ModerateDescription = value; break;
            default: o.HighDescription = value; break;
        }
    }

    /// <summary>The labels as stored, in level order: "Low=Low; Moderate=Moderate; High=High".</summary>
    public string LabelsValue => Text(_labels);

    /// <summary>The labels as they're stored, low to high, for a page that edits them one box each.</summary>
    public static string LabelsText(IReadOnlyDictionary<Confidence, string> labels) => Text(labels);

    /// <summary>
    /// <paramref name="text"/> as it's stored: each level once, Low, Moderate and High, each with a label of 1 to
    /// <see cref="MaxLabel"/> characters on one line, no two the same ignoring case. Otherwise an
    /// <see cref="ArgumentException"/> saying what's wrong.
    /// </summary>
    public static string NormalizeLabels(string text) => Text(ParseLabels(text));

    /// <summary><paramref name="text"/> as a description is stored: on one line, 1 to <see cref="MaxDescription"/> characters.</summary>
    public static string NormalizeDescription(string text)
    {
        var t = MarkdownService.OneLine(text.Trim());
        return t.Length switch
        {
            0 => throw new ArgumentException("Describe what the level means; it can't be blank."),
            > MaxDescription => throw new ArgumentException($"A description is at most {MaxDescription} characters."),
            _ => t,
        };
    }

    private static string Text(IReadOnlyDictionary<Confidence, string> labels) =>
        string.Join("; ", Confidences.All.Select(c => $"{c}={labels.GetValueOrDefault(c)?.Trim()}"));

    private static Dictionary<Confidence, string> ParseLabels(string text)
    {
        var map = new Dictionary<Confidence, string>();
        foreach (var pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !EnumNames.TryParse<Confidence>(parts[0], out var level, ignoreCase: true))
                throw new ArgumentException($"'{pair}' isn't a level and its label, like High=Almost certain. The levels are Low, Moderate and High; a label can't hold ; or =.");
            var label = MarkdownService.OneLine(parts[1]);
            if (label.Length == 0) throw new ArgumentException($"Give {level} a label; it can't be blank.");
            if (string.Equals(label, NotSet, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'{label}' is what an article with no confidence shows, so it can't be {level}'s label.");
            if (label.Length > MaxLabel) throw new ArgumentException($"{level}'s label is at most {MaxLabel} characters.");
            if (!map.TryAdd(level, label)) throw new ArgumentException($"{level} is given twice.");
        }
        var missing = Confidences.All.Where(c => !map.ContainsKey(c)).ToList();
        if (missing.Count > 0) throw new ArgumentException($"Give every level a label: {string.Join(" and ", missing)} {(missing.Count == 1 ? "is" : "are")} missing.");
        if (map.Values.GroupBy(l => l, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } same)
            throw new ArgumentException($"The labels must differ, so readers can tell the levels apart: '{same.Key}' is used twice.");
        return map;
    }
}
