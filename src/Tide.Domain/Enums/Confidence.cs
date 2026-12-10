namespace Tide.Domain.Enums;

/// <summary>
/// How sure the analyst is of an article's assessment, in the words of ICD 203: Low, Moderate or High. It says how sure,
/// where the classification and priority say how bad. Stored as its number; append, never renumber.
/// </summary>
public enum Confidence
{
    Low = 1,
    Moderate = 2,
    High = 3,
}

public static class Confidences
{
    /// <summary>The longest "based on" line kept (<c>Article.ConfidenceBasis</c>).</summary>
    public const int MaxBasis = 300;

    /// <summary>Every level, lowest first: the order a picker offers them in.</summary>
    public static readonly IReadOnlyList<Confidence> All = [Confidence.Low, Confidence.Moderate, Confidence.High];

    /// <summary>
    /// <paramref name="level"/> when it's a real level, or null; otherwise refused, so a crafted form post can't store
    /// a number that isn't one.
    /// </summary>
    public static Confidence? Checked(Confidence? level) =>
        level is not { } c || Enum.IsDefined(c) ? level : throw new ArgumentException("Choose Low, Moderate or High confidence.", nameof(level));

    /// <summary>The level on the STIX 2.1 0 to 100 scale, at the middle of each band its confidence-scale guidance gives
    /// the three words (Low 15, Moderate 50, High 85).</summary>
    public static int Stix(Confidence level) => level switch
    {
        Confidence.Low => 15,
        Confidence.Moderate => 50,
        Confidence.High => 85,
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    /// <summary>What a reader sees beside the bottom line: "Confidence: High".</summary>
    public static string Line(Confidence level) => "Confidence: " + level;
}
