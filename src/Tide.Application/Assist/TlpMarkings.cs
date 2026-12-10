using System.Text.RegularExpressions;
using Tide.Domain.Enums;

namespace Tide.Application.Assist;

/// <summary>A TLP marking found in source text: its level, the marking as written, and the line it's on (from 1).</summary>
public sealed record TlpMarking(TlpLevel Level, string Text, int Line);

/// <summary>
/// The TLP markings written in text given to the assistant (pasted, fetched or read in triage): a marked report goes at
/// its marking at least, so a vendor PDF marked TLP:AMBER, pasted into a CLEAR article, isn't sent under a GREEN limit
/// (ADR 0004). Only the marking forms count ("TLP:AMBER", "TLP: AMBER", "TLP AMBER", "TLP:AMBER+STRICT", "TLP:WHITE",
/// any case), not a sentence that mentions TLP; the match is quoted, so a person can see what was read.
/// </summary>
public static partial class TlpMarkings
{
    /// <summary>The marking's name without its "TLP:" ("AMBER+STRICT").</summary>
    public static string Bare(TlpLevel level) => Tlp.Label(level)["TLP:".Length..];

    /// <summary>The highest marking in <paramref name="text"/> (the first of that level), or null when there's none.</summary>
    public static TlpMarking? Highest(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        (Match Match, TlpLevel Level)? best = null;
        foreach (Match m in Marking().Matches(text))
        {
            if (Tlp.Parse(m.Groups["level"].Value) is not { } level || (best is { } b && level <= b.Level)) continue;
            best = (m, level);
            if (level == TlpLevel.Red) break;   // nothing is higher
        }
        return best is { } found ? new(found.Level, found.Match.Value, AnswerJson.LineOf(text, found.Match.Index)) : null;
    }

    // Bounded spaces, so a long run of them can't make it slow.
    [GeneratedRegex(@"\bTLP(?:\s{0,3}:\s{0,3}|\s{1,3})(?<level>CLEAR|WHITE|GREEN|AMBER(?:\s{0,3}\+\s{0,3}STRICT)?|RED)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Marking();
}
