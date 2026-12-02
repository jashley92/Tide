using System.Text;
using System.Text.Json;

namespace Tide.Application.Assist;

/// <summary>
/// Why a pasted answer isn't valid JSON, and where: <see cref="Index"/> and <see cref="Length"/> in the text as pasted
/// (-1 when there's no place to show), with its line and column counted from 1, and the line around it split at the trouble
/// for showing it marked. When the trouble is quote marks or line breaks written raw inside a text, which TIDE can
/// escape with certainty, <see cref="Repaired"/> is the whole answer with them escaped (it parses) and
/// <see cref="Escaped"/> where each one was.
/// </summary>
public sealed record AnswerJsonFault(
    string Message,
    int Index,
    int Length,
    int Line,
    int Column,
    string Before,
    string Marked,
    string After,
    string? Repaired = null,
    IReadOnlyList<int>? Escaped = null,
    string? RepairNote = null)
{
    public IReadOnlyList<int> Escaped { get; init; } = Escaped ?? [];
}

/// <summary>A pasted answer that isn't valid JSON, with where and why (<see cref="AnswerJsonFault"/>).</summary>
public sealed class AnswerJsonException(AnswerJsonFault fault) : ArgumentException(fault.Message)
{
    public AnswerJsonFault Fault { get; } = fault;
}

/// <summary>
/// Reads an AI tool's pasted answer as JSON. The answer may come in a Markdown code fence or after a line of chat, so the
/// object is read from its first <c>{</c> to its last <c>}</c>. An answer that isn't valid JSON is refused with the line and
/// column where it breaks, in words an analyst can act on, and, for the commonest fault (a quote mark inside a text that
/// wasn't written <c>\"</c>, which ends the text early), a repair to offer.
/// </summary>
public static class AnswerJson
{
    /// <summary>What a copied prompt asks of the answer's form, before its schema.</summary>
    public const string Rules =
        "Answer with a single JSON object and nothing else: no code fence, no comments, no text before or after it. " +
        "Inside a JSON string, write a double quote as \\\" and a line break as \\n, never as themselves " +
        "(for example \"He said \\\"patch now\\\".\"). It must fit this JSON schema:";

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true };

    // How much of the line either side of the trouble is shown.
    private const int Around = 50;

    /// <summary>The answer's JSON object, parsed; an answer that isn't valid JSON throws <see cref="AnswerJsonException"/>.</summary>
    public static JsonDocument Parse(string answer)
    {
        var (start, end) = Bounds(answer);
        if (start < 0)
            throw new AnswerJsonException(new("The answer isn't the JSON TIDE asked for: there's no { in it. Run the prompt again, or check it was pasted whole.",
                -1, 0, 0, 0, "", "", ""));
        var body = answer[start..end];
        try { return JsonDocument.Parse(body, Options); }
        catch (JsonException ex) { throw new AnswerJsonException(Diagnose(answer, start, end, body, ex)); }
    }

    // The answer's JSON object: from its first { to its last }, or nothing to read.
    private static (int Start, int End) Bounds(string answer)
    {
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        return start >= 0 && end > start ? (start, end + 1) : start >= 0 ? (start, answer.Length) : (-1, -1);
    }

    private static AnswerJsonFault Diagnose(string answer, int start, int end, string body, JsonException ex)
    {
        var at = start + CharIndex(body, (int)(ex.LineNumber ?? 0), (int)(ex.BytePositionInLine ?? 0));

        // Quote marks or line breaks written raw inside a text: if escaping them makes it parse, that was the trouble.
        var (fixedBody, quotes, breaks) = Repair(body);
        if (quotes.Count + breaks.Count > 0 && Parses(fixedBody))
        {
            var spots = quotes.Concat(breaks).Select(p => start + p).Order().ToList();
            var first = spots.LastOrDefault(p => p <= at, spots[0]);
            var isQuote = quotes.Contains(first - start);
            var what = isQuote
                ? "a quote mark inside a text ends the text early; inside JSON text it must be written \\\""
                : "a line break inside a text; inside JSON text it must be written \\n";
            var others = spots.Count - 1;
            var offer = $"TIDE can escape {(others == 0 ? "it" : $"all {Both(quotes.Count, breaks.Count)}")} for you.";
            var lines = spots.Select(p => 1 + answer.AsSpan(0, p).Count('\n')).Distinct().Order().ToList();
            var note = $"Escaped {Both(quotes.Count, breaks.Count)}, on {(lines.Count == 1 ? "line" : "lines")} {string.Join(", ", lines)}. Check the answer again.";
            return Fault(answer, first, 1, $"{what}. {offer}") with { Repaired = answer[..start] + fixedBody + answer[end..], Escaped = spots, RepairNote = note };
        }

        if (at >= end || ex.Message.Contains("end of data", StringComparison.Ordinal) || ex.Message.Contains("depth to be zero", StringComparison.Ordinal))
            return Fault(answer, Math.Max(start, end - 1), 1,
                "the answer stops before its JSON is finished. Check it was pasted whole, or run the prompt again.");
        return Fault(answer, at, at < answer.Length ? 1 : 0, Reason(ex.Message));
    }

    private static AnswerJsonFault Fault(string answer, int index, int length, string why)
    {
        index = Math.Clamp(index, 0, Math.Max(0, answer.Length - 1));
        length = Math.Min(length, answer.Length - index);
        var lineStart = index == 0 ? 0 : answer.LastIndexOf('\n', index - 1) + 1;
        var lineEnd = answer.IndexOf('\n', index + length);
        if (lineEnd < 0) lineEnd = answer.Length;
        var line = 1 + answer.AsSpan(0, lineStart).Count('\n');
        var column = index - lineStart + 1;
        var from = Math.Max(lineStart, index - Around);
        var to = Math.Min(lineEnd, index + length + Around);
        var before = (from > lineStart ? "…" : "") + answer[from..index].TrimStart();
        var after = answer[(index + length)..Math.Max(index + length, to)].TrimEnd('\r') + (to < lineEnd ? "…" : "");
        return new($"The answer isn't valid JSON. Line {line}, column {column}: {why}", index, length, line, column,
            before, answer.Substring(index, length), after);
    }

    // The .NET reader's reason, in an analyst's words where it's a common one; otherwise its own, without the path.
    private static string Reason(string message)
    {
        if (message.Contains("is invalid after a value", StringComparison.Ordinal) || message.Contains("Expected either ','", StringComparison.Ordinal))
            return "something follows a value where a comma or a closing bracket should be. Is a comma missing, or a quote mark unescaped?";
        if (message.Contains("invalid start of a property name", StringComparison.Ordinal))
            return "a name here should be in double quotes, as in \"bullets\".";
        if (message.Contains("invalid start of a value", StringComparison.Ordinal))
            return "this isn't a JSON value: text needs double quotes round it, and true, false and null are written in lower case.";
        if (message.Contains("is invalid within a JSON string", StringComparison.Ordinal))
            return "a character that must be escaped is written raw inside a text.";
        var cut = message.IndexOf(" Path:", StringComparison.Ordinal);
        if (cut < 0) cut = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
        return (cut < 0 ? message : message[..cut]).Trim();
    }

    // The character index of a reader position: its line (from 0, counting \n) and its UTF-8 byte in that line.
    private static int CharIndex(string body, int line, int bytePosition)
    {
        var i = 0;
        for (var l = 0; l < line && i < body.Length; l++)
        {
            var nl = body.IndexOf('\n', i);
            if (nl < 0) return body.Length;
            i = nl + 1;
        }
        var bytes = 0;
        while (i < body.Length && bytes < bytePosition)
        {
            var width = char.IsHighSurrogate(body[i]) && i + 1 < body.Length ? 2 : 1;
            bytes += Encoding.UTF8.GetByteCount(body.AsSpan(i, width));
            i += width;
        }
        return i;
    }

    private static bool Parses(string json)
    {
        try { using var _ = JsonDocument.Parse(json, Options); return true; }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// The JSON with the quote marks and line breaks written raw inside its texts escaped, and where each was. A quote
    /// mark inside a text ends it only when what follows can follow a string: a comma or colon then something that starts
    /// a JSON value or name, a closing bracket, another string, or the end. Any other quote mark is part of the text.
    /// </summary>
    internal static (string Json, List<int> Quotes, List<int> Breaks) Repair(string json)
    {
        var sb = new StringBuilder(json.Length + 16);
        List<int> quotes = [], breaks = [];
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (!inString)
            {
                if (c == '"') inString = true;
                sb.Append(c);
                continue;
            }
            switch (c)
            {
                case '\\':
                    sb.Append(c);
                    if (i + 1 < json.Length) sb.Append(json[++i]);
                    break;
                case '\n':
                    sb.Append("\\n"); breaks.Add(i);
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '"' when Closes(json, i + 1):
                    inString = false; sb.Append(c);
                    break;
                case '"':
                    sb.Append("\\\""); quotes.Add(i);
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return (sb.ToString(), quotes, breaks);
    }

    // Whether what follows a quote mark (from i) is what can follow the end of a string.
    private static bool Closes(string json, int i)
    {
        var k = Skip(json, i);
        if (k >= json.Length) return true;
        switch (json[k])
        {
            case '}' or ']' or '"':
                return true;
            case ',' or ':':
                var v = Skip(json, k + 1);
                if (v >= json.Length) return true;
                var n = json[v];
                return n is '"' or '{' or '[' or '-' or '}' or ']' || char.IsAsciiDigit(n)
                    || json.AsSpan(v).StartsWith("true") || json.AsSpan(v).StartsWith("false") || json.AsSpan(v).StartsWith("null");
            default:
                return false;
        }
    }

    private static int Skip(string json, int i)
    {
        while (i < json.Length && json[i] is ' ' or '\t' or '\r' or '\n') i++;
        return i;
    }

    private static string Words(int n, string what) => n == 0 ? "" : n == 1 ? $"1 {what}" : $"{n} {what}s";

    // "3 quote marks and 1 line break", "1 quote mark".
    private static string Both(int quotes, int breaks) =>
        string.Join(" and ", new[] { Words(quotes, "quote mark"), Words(breaks, "line break") }.Where(w => w.Length > 0));
}
