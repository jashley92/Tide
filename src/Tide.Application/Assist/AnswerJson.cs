using System.Text;
using System.Text.Json;
using Tide.Application.Content;

namespace Tide.Application.Assist;

/// <summary>
/// Why a pasted answer isn't valid JSON, and where: <see cref="Index"/> and <see cref="Length"/> in the text as pasted
/// (-1 when there's no place to show), with its line and column counted from 1, and the line around it split at the trouble
/// for showing it marked. When the trouble is something TIDE can put right with certainty (quote marks, line breaks, tabs
/// or backslashes written raw inside a text, or curly quote marks round a name or text), <see cref="Repair"/> says how.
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
    AnswerJsonRepair? Repair = null);

/// <summary>
/// A pasted answer put right: the whole <see cref="Answer"/> (it parses), where each change was in the text as pasted,
/// the <see cref="Note"/> that says what changed, and the <see cref="Label"/> of the button that applies it.
/// </summary>
public sealed record AnswerJsonRepair(string Answer, IReadOnlyList<int> Spots, string Note, string Label);

/// <summary>A pasted answer that isn't valid JSON, with where and why (<see cref="AnswerJsonFault"/>).</summary>
public sealed class AnswerJsonException(AnswerJsonFault fault) : ArgumentException(fault.Message)
{
    public AnswerJsonFault Fault { get; } = fault;
}

/// <summary>
/// Reads an AI tool's pasted answer as JSON. The answer may come in a Markdown code fence or after a line of chat, so the
/// object is read from its first <c>{</c> to its last <c>}</c>; trailing commas and comments, which some tools add despite
/// the prompt, are let pass. An answer that isn't valid JSON is refused with the line and column where it breaks, in words
/// an analyst can act on, and, for the faults TIDE can be sure of (the commonest is a quote mark inside a text that wasn't
/// written <c>\"</c>, which ends the text early), a repair to offer.
/// </summary>
public static class AnswerJson
{
    /// <summary>What a copied prompt asks of the answer's form, before its schema.</summary>
    public const string Rules =
        "Answer with a single JSON object and nothing else: no code fence, no comments, no text before or after it. " +
        "Inside a JSON string, write a double quote as \\\" and a line break as \\n, never as themselves " +
        "(for example \"He said \\\"patch now\\\".\"). It must fit this JSON schema:";

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // How much of the line either side of the trouble is shown.
    private const int Around = 50;

    private const string CurlyWhy = "a curly quote mark can't stand in for JSON's straight \" round a name or text";
    private const string BackslashWhy = "a backslash inside a text starts an escape; a backslash itself must be written \\\\ (as in C:\\\\Windows)";

    /// <summary>What the repair changed at a place.</summary>
    internal enum Change { Quote, Break, Tab, Control, Backslash, Curly }

    // Each change: how it's counted in words, and why it was trouble. In the order they're listed.
    private static readonly (Change Kind, string One, string Many, string Why)[] Changes =
    [
        (Change.Quote, "quote mark", "quote marks", "a quote mark inside a text ends the text early; inside JSON text it must be written \\\""),
        (Change.Break, "line break", "line breaks", "a line break inside a text; inside JSON text it must be written \\n"),
        (Change.Tab, "tab", "tabs", "a tab inside a text; inside JSON text it must be written \\t"),
        (Change.Control, "control character", "control characters", "a control character inside a text; inside JSON text it must be escaped"),
        (Change.Backslash, "backslash", "backslashes", BackslashWhy),
        (Change.Curly, "curly quote mark", "curly quote marks", CurlyWhy),
    ];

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

        // Things written raw inside a text, or curly quote marks for straight ones: if putting them right makes it parse,
        // that was the trouble.
        var (fixedBody, changes) = Repair(body);
        if (changes.Count > 0 && Parses(fixedBody))
            return Repaired(answer, start, end, at, fixedBody, changes);

        var here = at < answer.Length ? answer[at] : '\0';
        if (here is '\u201C' or '\u201D' or '\u2018' or '\u2019')
            return Fault(answer, at, 1, CurlyWhy + ".");
        if (here == '\\' || (at > start && answer[at - 1] == '\\'))
            return Fault(answer, here == '\\' ? at : at - 1, 1, BackslashWhy + ".");
        if (at > start && at < end && Parses(answer[start..at]))
            return Fault(answer, at, 1,
                "the JSON object has already ended here, so this is extra: a closing bracket too many, or a second answer pasted after the first. Paste just one object.");
        if (at >= end || ex.Message.Contains("end of data", StringComparison.Ordinal) || ex.Message.Contains("depth to be zero", StringComparison.Ordinal))
            return Fault(answer, Math.Max(start, end - 1), 1,
                "the answer stops before its JSON is finished. Check it was pasted whole, or run the prompt again.");
        return Fault(answer, at, at < answer.Length ? 1 : 0, Reason(ex.Message));
    }

    // The fault for an answer the repair puts right: the change nearest before where the reader stopped, said in words,
    // with what the repair does to the rest.
    private static AnswerJsonFault Repaired(string answer, int start, int end, int at, string fixedBody, List<(int At, Change Kind)> changes)
    {
        var spots = changes.Select(c => (At: start + c.At, c.Kind)).ToList();
        var first = spots.LastOrDefault(c => c.At <= at, spots[0]);
        var kinds = changes.Select(c => c.Kind).ToHashSet();
        var (verb, done, label) = kinds switch
        {
            _ when kinds.SetEquals([Change.Curly]) => ("straighten", "Straightened", "Straighten the quotes"),
            _ when kinds.Contains(Change.Curly) => ("fix", "Fixed", "Fix the answer"),
            _ when kinds.SetEquals([Change.Quote]) => ("escape", "Escaped", "Fix the quotes"),
            _ => ("escape", "Escaped", "Fix the escaping"),
        };
        var counted = Words.List(Changes.Select(k => (k, n: changes.Count(c => c.Kind == k.Kind))).Where(x => x.n > 0)
            .Select(x => Words.Plural(x.n, x.k.One, x.k.Many)).ToList());
        var offer = $"TIDE can {verb} {(spots.Count == 1 ? "it" : $"all {counted}")} for you.";
        var lines = spots.Select(c => 1 + answer.AsSpan(0, c.At).Count('\n')).Distinct().ToList();
        var note = $"{done} {counted}, on {(lines.Count == 1 ? "line" : "lines")} {string.Join(", ", lines)}. Check the answer again.";
        var why = Changes.First(k => k.Kind == first.Kind).Why;
        return Fault(answer, first.At, 1, $"{why}. {offer}") with
        {
            Repair = new(answer[..start] + fixedBody + answer[end..], spots.Select(c => c.At).ToList(), note, label),
        };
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
    /// The JSON with what's written raw inside its texts escaped (quote marks, line breaks, tabs and other control
    /// characters, and backslashes that don't start an escape) and curly quote marks used round a name or text
    /// straightened, and where each change was, in order. A quote mark inside a text ends it only when what follows can
    /// follow a string: a comma or colon then something that starts a JSON value or name, a closing bracket, another
    /// string, or the end. Any other quote mark is part of the text. In a text with a backslash that starts no escape (a
    /// Windows path), every backslash but those before a quote mark or another backslash is taken as itself, so
    /// <c>C:\path\to</c> keeps its <c>\t</c>.
    /// </summary>
    internal static (string Json, List<(int At, Change Kind)> Changes) Repair(string json)
    {
        var sb = new StringBuilder(json.Length + 16);
        List<(int, Change)> changes = [];
        var inString = false;
        var curlyOpened = false;
        var literalBackslashes = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (!inString)
            {
                if (c is '"' or '\u201C' or '\u201D')
                {
                    inString = true;
                    curlyOpened = c != '"';
                    literalBackslashes = false;
                    sb.Append('"');
                    if (curlyOpened) changes.Add((i, Change.Curly));
                    continue;
                }
                sb.Append(c);
                continue;
            }
            switch (c)
            {
                case '\\':
                    var n = i + 1 < json.Length ? json[i + 1] : '\0';
                    // A quote mark or backslash escaped is kept whatever the text; another escape only in a text that has no
                    // backslash starting no escape.
                    if (n is '"' or '\\' || (IsEscape(json, i) && !literalBackslashes && !StartsNoEscapeAhead(json, i + 2)))
                    {
                        sb.Append(c).Append(n); i++;
                    }
                    else
                    {
                        literalBackslashes = true;
                        sb.Append("\\\\"); changes.Add((i, Change.Backslash));
                    }
                    break;
                case '\n':
                    sb.Append("\\n"); changes.Add((i, Change.Break));
                    break;
                case '\r':
                    sb.Append("\\r");
                    if (i + 1 >= json.Length || json[i + 1] != '\n') changes.Add((i, Change.Break));
                    break;
                case '\t':
                    sb.Append("\\t"); changes.Add((i, Change.Tab));
                    break;
                case < ' ':
                    sb.Append($"\\u{(int)c:x4}"); changes.Add((i, Change.Control));
                    break;
                case '"' when Closes(json, i + 1):
                    inString = false; sb.Append(c);
                    break;
                case '\u201C' or '\u201D' when curlyOpened && Closes(json, i + 1):
                    inString = false; sb.Append('"'); changes.Add((i, Change.Curly));
                    break;
                case '"':
                    sb.Append("\\\""); changes.Add((i, Change.Quote));
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return (sb.ToString(), changes);
    }

    // Whether the backslash at i starts a JSON escape.
    private static bool IsEscape(string json, int i)
    {
        var n = i + 1 < json.Length ? json[i + 1] : '\0';
        return n is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't'
            || (n == 'u' && i + 6 <= json.Length && json.AsSpan(i + 2, 4).IndexOfAnyExcept(HexDigits) < 0);
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    // Whether, later in the same text (up to a quote mark that isn't escaped, or a line's end), a backslash starts no escape.
    private static bool StartsNoEscapeAhead(string json, int i)
    {
        for (; i < json.Length && json[i] is not ('"' or '\n'); i++)
        {
            if (json[i] != '\\') continue;
            if (!IsEscape(json, i)) return true;
            i++;
        }
        return false;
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
                return n is '"' or '{' or '[' or '-' or '}' or ']' or '\u201C' or '\u201D' || char.IsAsciiDigit(n)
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
}
