using System.Text.RegularExpressions;
using Tide.Domain.Enums;

namespace Tide.Application.Assist;

/// <summary>A TLP marking found in source text: its level, the marking as written, and the line it's on (from 1).</summary>
public sealed record TlpMarking(TlpLevel Level, string Text, int Line);

/// <summary>A marking found in a draft's material, and where (" of Vendor PDF"; empty when there's only the one text).</summary>
public sealed record TextMarking(TlpMarking Marking, string Where)
{
    private string Quote => $"'…{Marking.Text}…', line {Marking.Line}{Where}";

    /// <summary>Why the material can't be sent under <paramref name="max"/>, quoting the marking; null when it can.</summary>
    public string? Refusal(TlpLevel max) =>
        Marking.Level == TlpLevel.Red ? $"This text is marked {Tlp.Label(Marking.Level)} ({Quote}), and {AssistService.NeverSent}"
        : Marking.Level > max ? $"This text is marked {Tlp.Label(Marking.Level)} ({Quote}), above the {TlpMarkings.Bare(max)} ceiling, so nothing is sent."
        : null;

    /// <summary>The marking and where it is, for the editor ("TLP:AMBER ('…TLP:AMBER…', line 3)").</summary>
    public override string ToString() => $"{Tlp.Label(Marking.Level)} ({Quote})";
}

/// <summary>
/// The TLP markings written in text given to the assistant (pasted, fetched or read in triage): a marked report goes at
/// its marking at least, so a vendor PDF marked TLP:AMBER, pasted into a CLEAR article, isn't sent under a GREEN limit
/// (ADR 0004). Only the marking forms count, in any case: "TLP", then up to three of whitespace, ':', '_', '/' or '-'
/// ("TLP:AMBER", "TLP: AMBER", "TLP AMBER", "[TLP-AMBER]", "TLP_AMBER", "TLP/AMBER"), then the level. AMBER+STRICT may be
/// joined by up to three of whitespace, '+', '_' or '-', or by nothing ("AMBER+STRICT", "AMBER + STRICT", "AMBER-STRICT",
/// "AMBERSTRICT", or a line wrap or non-breaking space between). WHITE is TLP 1.0's CLEAR. A sentence that only mentions
/// TLP doesn't count. The match is quoted, so a person can see what was read.
/// </summary>
public static partial class TlpMarkings
{
    /// <summary>The marking's name without its "TLP:" ("AMBER+STRICT").</summary>
    public static string Bare(TlpLevel level) => Tlp.Label(level)["TLP:".Length..];

    /// <summary>
    /// The highest marking in <paramref name="text"/> (the first of that level), or null when there's none. Text that
    /// can't be read in time is refused (<see cref="InvalidOperationException"/>), never passed as unmarked.
    /// </summary>
    public static TlpMarking? Highest(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        (Match Match, TlpLevel Level)? best = null;
        try
        {
            foreach (Match m in Marking().Matches(text))
            {
                var level = Level(m.Groups["level"].Value);
                if (best is { } b && level <= b.Level) continue;
                best = (m, level);
                if (level == TlpLevel.Red) break;   // nothing is higher
            }
        }
        catch (RegexMatchTimeoutException)
        {
            throw new InvalidOperationException("The text couldn't be checked for TLP markings in time, so nothing is sent. Shorten it and try again.");
        }
        return best is { } found ? new(found.Level, Quoted(found.Match.Value), AnswerJson.LineOf(text, found.Match.Index)) : null;
    }

    // The marking as written, with each run of whitespace (a tab, a non-breaking space, a line wrap) as one space.
    private static string Quoted(string matched) => string.Join(' ', matched.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // The level as matched, whatever joins AMBER and STRICT (whitespace of any kind, '+', '_', '-', or nothing).
    private static TlpLevel Level(string matched) => string.Concat(matched.Where(char.IsLetter)).ToUpperInvariant() switch
    {
        "CLEAR" or "WHITE" => TlpLevel.Clear,
        "GREEN" => TlpLevel.Green,
        "AMBER" => TlpLevel.Amber,
        "RED" => TlpLevel.Red,
        _ => TlpLevel.AmberStrict,   // AMBER, a joint, STRICT: the pattern matches nothing else
    };

    // Bounded repeats, so a long run of separators can't make it slow. The level mustn't run on into a word ("REDACTED").
    [GeneratedRegex(@"\bTLP[\s:_/-]{1,3}(?<level>CLEAR|WHITE|GREEN|AMBER(?:[\s+_-]{0,3}STRICT)?|RED)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Marking();
}
