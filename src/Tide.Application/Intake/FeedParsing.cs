using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Tide.Application.Indicators;

namespace Tide.Application.Intake;

/// <summary>An item as a feed gives it, before it's stored.</summary>
public sealed record ParsedItem(string Title, string Url, DateTimeOffset? PublishedAtUtc, string? Summary, IReadOnlyList<string> Cves)
{
    /// <summary>The feed's own tags on the item (RSS &lt;category&gt;, Atom category, RSS 1.0 dc:subject), as plain text.</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>Who the feed says wrote the item (RSS &lt;author&gt; or dc:creator, Atom author name), as plain text, or null.
    /// A sponsored item often says so here ("Sponsored by …").</summary>
    public string? Author { get; init; }

    /// <summary>The feed an RSS item says it came from (&lt;source&gt;), as plain text, or null.</summary>
    public string? Origin { get; init; }
}

/// <summary>Spotting the same story under two headlines: titles reduced to their significant words, then compared.</summary>
public static partial class TitleMatch
{
    /// <summary>How alike two titles' words must be (Jaccard similarity) to call them the same story.</summary>
    public const double Threshold = 0.75;

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "with", "by", "at", "from", "as", "is", "are", "was", "were",
        "be", "its", "it", "this", "that", "new", "via", "after", "over", "into", "about", "how", "why", "what",
    };

    [GeneratedRegex(@"[^\p{L}\p{N}-]+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NonWord();

    /// <summary>The title's significant words, lower-cased, sorted, space-separated.</summary>
    public static string Key(string title) => string.Join(' ', NonWord().Split(title.ToLowerInvariant())
        .Where(w => w.Length > 1 && !Stop.Contains(w)).Distinct().Order(StringComparer.Ordinal));

    public static double Similarity(string keyA, string keyB)
    {
        var a = keyA.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var b = keyB.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (a.Count < 3 || b.Count < 3) return a.SetEquals(b) && a.Count > 0 ? 1 : 0;
        return (double)a.Intersect(b).Count() / a.Union(b).Count();
    }
}

/// <summary>
/// Reads RSS 2.0, RSS 1.0 (RDF) and Atom, and the CISA KEV catalog's JSON. The XML reader skips a DTD unread and resolves
/// no external entities, so a hostile feed can't read files or expand itself into gigabytes: an entity a DTD would have
/// declared is undeclared, and refuses the feed. Summaries come back as plain
/// text: feed HTML is never rendered anywhere in TIDE.
/// </summary>
public static partial class FeedParser
{
    /// <summary>The most items taken from one fetch.</summary>
    public const int MaxItems = 200;

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Rss1 = "http://purl.org/rss/1.0/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";

    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Tag();

    [GeneratedRegex(@"<script\b[^>]*>.*?</script\s*>|<style\b[^>]*>.*?</style\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScriptOrStyle();

    // Runs of space, and the control characters a feed can carry as references ("&#x1B;").
    [GeneratedRegex(@"[\s\p{Cc}]+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Space();

    // "The post <title> appeared first on <site>." as the whole text or its last sentence: after the start or a sentence's
    // end, a title of up to 300 characters, a site name (a dot only inside one, as in "example.com"), and nothing after it.
    [GeneratedRegex(@"(?:^|(?<=[.!?…\]]))\s*The post \S.{0,299}? appeared first on [^\s.!?](?:[^.!?]|\.(?=\S)){0,79}\.?\s*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Footer();

    /// <summary>
    /// The deepest element nesting a feed may have. Reading an element's text (<see cref="XElement.Value"/>) walks its
    /// children recursively, so a document nested tens of thousands deep would overflow the stack, which no catch can
    /// stop; a real feed is a few levels deep, an entry's XHTML content a few dozen.
    /// </summary>
    public const int MaxDepth = 256;

    /// <summary>Parses a feed document. Throws <see cref="FormatException"/> when it isn't RSS or Atom, or is nested
    /// deeper than <see cref="MaxDepth"/>. An item's relative link ("/posts/1", which Atom allows) is resolved against the
    /// feed's own xml:base, else <paramref name="address"/>, where the feed was fetched from.</summary>
    public static IReadOnlyList<ParsedItem> ParseFeed(Stream content, string? address = null)
    {
        XDocument doc;
        try
        {
            // A control character XML doesn't allow, pasted into one post from Word or a terminal, would refuse the whole
            // feed on every poll: as a byte it's made a space before reading, and as a reference ("&#x1B;") the reader lets
            // it through (CheckCharacters off) and PlainText drops it. A DOCTYPE is skipped rather than refused, since some
            // publishers' feeds start with one (MSRC's, Google's); nothing it declares is used.
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 20_000_000, IgnoreComments = true,
                CheckCharacters = false,
            };
            // The depth is checked on a first pass with the reader alone (which reads without recursing) before anything
            // builds a tree, so an over-deep document is refused rather than loaded.
            content = WithoutControlBytes(content);
            var start = content.Position;
            using (var probe = XmlReader.Create(content, settings))
                while (probe.Read())
                    if (probe.Depth > MaxDepth) throw new FormatException($"The feed is nested more than {MaxDepth} elements deep.");
            content.Position = start;
            using var reader = XmlReader.Create(content, settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FormatException("The feed isn't well-formed XML (" + ex.Message + ").", ex);
        }
        var root = doc.Root ?? throw new FormatException("The feed is empty.");
        IEnumerable<ParsedItem?> items = root.Name.LocalName switch
        {
            "rss" => root.Element("channel")?.Elements("item").Select(Rss2) ?? [],
            "feed" when root.Name.Namespace == Atom => root.Elements(Atom + "entry").Select(AtomEntry),
            "RDF" when root.Name.Namespace == Rdf => root.Elements(Rss1 + "item").Select(Rss10),
            _ => throw new FormatException("That isn't an RSS or Atom feed."),
        };
        var from = BaseOf(root, address);
        return items.OfType<ParsedItem>().Take(MaxItems).Select(i => i with { Url = Absolute(i.Url, from) }).ToList();
    }

    private static bool IsWeb(Uri u) => u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps;

    // What a relative link in the feed is relative to: the root's xml:base (itself perhaps relative to the feed's address),
    // else the feed's address; null when neither is a web address.
    private static Uri? BaseOf(XElement root, string? address)
    {
        var fetched = Uri.TryCreate(address, UriKind.Absolute, out var a) && IsWeb(a) ? a : null;
        if ((string?)root.Attribute(XNamespace.Xml + "base") is not { Length: > 0 } declared) return fetched;
        if (Uri.TryCreate(declared, UriKind.Absolute, out var b) && IsWeb(b)) return b;
        return fetched is not null && Uri.TryCreate(fetched, declared, out var joined) && IsWeb(joined) ? joined : fetched;
    }

    // A link as a web address: itself when it is one, resolved against the feed's base when it's relative, and unchanged
    // (to be dropped where items are stored) when it's neither.
    private static string Absolute(string link, Uri? from)
    {
        if (Uri.TryCreate(link, UriKind.Absolute, out var own) && IsWeb(own)) return link;
        return from is not null && Uri.TryCreate(from, link, out var joined) && IsWeb(joined) ? joined.AbsoluteUri : link;
    }

    // The feed as a copy the reader can go through twice, each control byte XML forbids (all below 0x20 but tab, line
    // feed and carriage return) made a space. On the bytes, that's safe for UTF-8 and the single-byte encodings, where
    // such a byte is never part of another character; a UTF-16 or UTF-32 feed (a mark, or a zero byte in its first two)
    // is copied as it is, and so is one whose declaration names a stateful ISO-2022 encoding (Japanese, Korean or Chinese),
    // which switches character sets with ESC, SO and SI.
    private static MemoryStream WithoutControlBytes(Stream content)
    {
        var copy = new MemoryStream();
        content.CopyTo(copy);
        var bytes = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        var wide = bytes.Length >= 2 && (bytes[0] == 0 || bytes[1] == 0 || (bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF));
        var head = Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length, 100)]);
        var stateful = head.StartsWith("<?xml", StringComparison.Ordinal) && head.IndexOf("?>", StringComparison.Ordinal) is var shut and > 0
            && head[..shut].Contains("iso-2022", StringComparison.OrdinalIgnoreCase);
        if (!wide && !stateful)
            foreach (ref var b in bytes)
                if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r')) b = (byte)' ';
        copy.Position = 0;
        return copy;
    }

    private static ParsedItem? Rss2(XElement e)
    {
        // An empty <link/> is no link, as a missing one is: the guid stands in when it's an address.
        var link = (string?)e.Element("link") is { } own && !string.IsNullOrWhiteSpace(own) ? own
            : (string?)e.Element("guid") is { } g && g.TrimStart().StartsWith("http", StringComparison.OrdinalIgnoreCase) ? g : null;
        var summary = (string?)e.Element(Content + "encoded") is { Length: > 0 } full && ((string?)e.Element("description") ?? "").Length < 40
            ? full : (string?)e.Element("description");
        return Item((string?)e.Element("title"), link, Date((string?)e.Element("pubDate") ?? (string?)e.Element(Dc + "date")), summary,
            e.Elements("category").Select(c => (string?)c).Concat(e.Elements(Dc + "subject").Select(c => (string?)c)),
            e.Elements(Dc + "creator").Concat(e.Elements("author")).Select(a => (string?)a), (string?)e.Element("source"));
    }

    private static ParsedItem? Rss10(XElement e) =>
        Item((string?)e.Element(Rss1 + "title"), (string?)e.Element(Rss1 + "link"), Date((string?)e.Element(Dc + "date")), (string?)e.Element(Rss1 + "description"),
            e.Elements(Dc + "subject").Select(c => (string?)c), e.Elements(Dc + "creator").Select(a => (string?)a));

    private static ParsedItem? AtomEntry(XElement e)
    {
        var links = e.Elements(Atom + "link").ToList();
        var link = links.FirstOrDefault(l => ((string?)l.Attribute("rel") ?? "alternate") == "alternate") ?? links.FirstOrDefault();
        return Item((string?)e.Element(Atom + "title"), (string?)link?.Attribute("href"),
            Date((string?)e.Element(Atom + "published") ?? (string?)e.Element(Atom + "updated")),
            (string?)e.Element(Atom + "summary") ?? (string?)e.Element(Atom + "content"),
            e.Elements(Atom + "category").Select(c => (string?)c.Attribute("label") ?? (string?)c.Attribute("term")),
            e.Elements(Atom + "author").Select(a => (string?)a.Element(Atom + "name")));
    }

    /// <summary>The longest author kept, in characters.</summary>
    public const int MaxAuthor = 200;

    private static ParsedItem? Item(string? title, string? link, DateTimeOffset? published, string? summary, IEnumerable<string?> categories,
        IEnumerable<string?>? authors = null, string? origin = null)
    {
        var t = PlainText(title, 500);
        if (t.Length == 0 || string.IsNullOrWhiteSpace(link)) return null;
        var s = Cut(WithoutFooter(PlainText(summary, int.MaxValue)), Domain.Entities.FeedItem.MaxExcerpt);
        return new ParsedItem(t, link.Trim(), published, s.Length == 0 ? null : s, CvesIn(t + " " + s))
        {
            Categories = categories.Select(c => PlainText(c, 100)).Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList(),
            Author = PlainText(string.Join(", ", (authors ?? []).Select(a => PlainText(a, MaxAuthor)).Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(10)), MaxAuthor) is { Length: > 0 } author ? author : null,
            Origin = PlainText(origin, MaxAuthor) is { Length: > 0 } from ? from : null,
        };
    }

    /// <summary>The CVE ids in <paramref name="text"/>, upper-cased, in order, once each.</summary>
    public static IReadOnlyList<string> CvesIn(string? text) =>
        IocExtractor.CveIds(text).Take(50).ToList();

    /// <summary>HTML (or plain text) as one line of plain text: scripts and tags removed, entities decoded, cut short.</summary>
    public static string PlainText(string? html, int max)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = WebUtility.HtmlDecode(Tag().Replace(ScriptOrStyle().Replace(html, " "), " "));
        return Cut(Space().Replace(text, " ").Trim(), max);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    /// <summary>
    /// A summary without the footer WordPress feeds end with ("The post Some title appeared first on SecurityWeek."), so
    /// the excerpt is the story. Only a last sentence of exactly that shape goes; a "[…]" before it stays.
    /// </summary>
    public static string WithoutFooter(string text)
    {
        var m = Footer().Match(text);
        return m.Success ? text[..m.Index].TrimEnd() : text;
    }

    /// <summary>
    /// The earliest date taken as a post's own. A feed that has no date for an item often writes the Unix epoch
    /// (1 January 1970) or the year 1 instead; read as given, every such item was older than the retention cutoff and
    /// silently dropped, so it's read as no date at all.
    /// </summary>
    public static readonly DateTimeOffset EarliestDate = new(1995, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // RFC 822 with a named zone ("GMT", "EST") that .NET doesn't parse.
    private static readonly Dictionary<string, string> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GMT"] = "+0000", ["UT"] = "+0000", ["UTC"] = "+0000", ["EST"] = "-0500", ["EDT"] = "-0400",
        ["CST"] = "-0600", ["CDT"] = "-0500", ["MST"] = "-0700", ["MDT"] = "-0600", ["PST"] = "-0800", ["PDT"] = "-0700",
    };

    // The day name an RFC 822 date may start with ("Mon, ").
    [GeneratedRegex(@"^[A-Za-z]{3,9},\s*", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DayName();

    private static DateTimeOffset? Date(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        // .NET refuses a date whose day name isn't that date's weekday ("Mon, 07 Nov 2026", a Saturday), which hand-made
        // and templated feeds often write: the item then had no date, and an old one came in as new. The day name says
        // nothing the date doesn't, so it's tried without it.
        var d = Parse(t) ?? (DayName().Match(t) is { Success: true } day ? Parse(t[day.Length..]) : null);
        return d is { } at && at >= EarliestDate ? at : null;
    }

    private static DateTimeOffset? Parse(string t)
    {
        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) return d.ToUniversalTime();
        foreach (var (name, offset) in Zones)
            if (t.EndsWith(" " + name, StringComparison.OrdinalIgnoreCase)
                && DateTimeOffset.TryParse(t[..^name.Length] + offset, CultureInfo.InvariantCulture, DateTimeStyles.None, out var z))
                return z.ToUniversalTime();
        return null;
    }

    // --- CISA KEV ----------------------------------------------------------------------------------------------

    /// <summary>One entry of the KEV catalog.</summary>
    public sealed record KevEntry(string CveId, string Vendor, string Product, string Name, string? Description, DateOnly? Added, DateOnly? Due,
        bool Ransomware);

    /// <summary>Reads the KEV catalog's JSON (<c>vulnerabilities[]</c>). Throws <see cref="FormatException"/> when it isn't one.</summary>
    public static IReadOnlyList<KevEntry> ParseKev(Stream content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("vulnerabilities", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new FormatException("That isn't the KEV catalog: there's no vulnerabilities list.");
            var entries = new List<KevEntry>();
            foreach (var v in list.EnumerateArray())
            {
                // Only a value that is wholly a CVE id: it becomes the CVE record's key.
                var id = IocExtractor.NormalizeCve(Str(v, "cveID"));
                if (id is null) continue;
                entries.Add(new KevEntry(id, Str(v, "vendorProject") ?? "", Str(v, "product") ?? "", Str(v, "vulnerabilityName") ?? id,
                    Str(v, "shortDescription"), Day(Str(v, "dateAdded")), Day(Str(v, "dueDate")),
                    string.Equals(Str(v, "knownRansomwareCampaignUse"), "Known", StringComparison.OrdinalIgnoreCase)));
            }
            return entries;
        }
        catch (JsonException ex)
        {
            throw new FormatException("The KEV catalog isn't valid JSON.", ex);
        }
    }

    /// <summary>The KEV entries a poll takes in, newest first: the ones <see cref="KevItems"/> makes items of.</summary>
    public static IEnumerable<KevEntry> NewestKev(IEnumerable<KevEntry> entries) => entries.OrderByDescending(e => e.Added).Take(MaxItems);

    /// <summary>KEV entries as triage items, newest first: one per CVE, linked to its NVD page. The catalog gives only
    /// the day an entry was added, so the item is dated at the end of that day (UTC), which intake brings back to when it
    /// was fetched if that is sooner. Dated at the day's start, an entry listed after a meeting held that day read as
    /// older than the meeting and never counted as "since the last brief" (the filter and the KEV round-up).</summary>
    public static IReadOnlyList<ParsedItem> KevItems(IEnumerable<KevEntry> entries) => NewestKev(entries)
        .Select(e => new ParsedItem(
            PlainText($"{e.CveId}: {e.Vendor} {e.Product}: {e.Name}", 500),
            "https://nvd.nist.gov/vuln/detail/" + e.CveId,
            e.Added is { } a ? new DateTimeOffset(a.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(1).AddSeconds(-1) : null,
            PlainText($"Added to CISA KEV{(e.Due is { } due ? $"; federal due date {due:yyyy-MM-dd}" : "")}.{(e.Ransomware ? " Known ransomware use." : "")} {e.Description}",
                Domain.Entities.FeedItem.MaxExcerpt),
            [e.CveId]))
        .ToList();

    // An entry that isn't an object (a stray number in the list) reads as having nothing, not as a crash.
    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static DateOnly? Day(string? s) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
