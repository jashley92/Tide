using System.Security.Cryptography;
using System.Text;
using Tide.Domain.Common;
using Tide.Domain.Enums;
using Tide.Domain.Observables;

namespace Tide.Domain.Entities;

/// <summary>
/// One analyst write-up of a news item or intel report: the bottom line, the bullets, screenshots, and how it's tagged
/// (Threat or Informational, scorecard tags, ATT&amp;CK techniques, indicators, CVEs). Briefs are built from these.
/// <para>
/// TLP is set on the article and can be raised on a bullet or screenshot (a part never counts lower than its article),
/// so one article can show in the public edition with its restricted parts left out.
/// </para>
/// </summary>
public class Article : AuditableEntity
{
    public const int MaxScreenshots = 10;
    public const int MaxBullets = 30;

    public string Title { get; set; } = string.Empty;

    /// <summary>Where it came from, as the analyst names it ("BleepingComputer", "FS-ISAC").</summary>
    public string? SourceName { get; set; }

    private string? _sourceUrl;

    /// <summary>The article's address: a citation, kept live (an indicator is never put here).</summary>
    public string? SourceUrl
    {
        get => _sourceUrl;
        set { _sourceUrl = value; SourceUrlHash = UrlCanonicalizer.HashOf(value); }
    }

    /// <summary>
    /// The <see cref="UrlCanonicalizer.Hash"/> of <see cref="SourceUrl"/>'s canonical form; null when it has none. Stored
    /// and indexed, so triage's "already covered" finds the articles at an item's address without reading every recent
    /// one's; it follows <see cref="SourceUrl"/> whenever that's set.
    /// </summary>
    public string? SourceUrlHash { get; private set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }

    public TlpLevel Tlp { get; set; } = TlpLevel.Clear;
    public Classification Classification { get; set; } = Classification.Informational;

    /// <summary>Set for a <see cref="Classification.Threat"/>; null for an informational article.</summary>
    public Priority? Priority { get; set; }

    /// <summary>Bottom line up front: one sentence on what happened and why it matters.</summary>
    public string Bluf { get; set; } = string.Empty;

    /// <summary>"Why it matters to us": the organization's own angle (Markdown).</summary>
    public string? WhyItMatters { get; set; }

    /// <summary>The TLP of <see cref="WhyItMatters"/>: it often holds internal context, so it can be raised above the
    /// article's like a bullet can.</summary>
    public TlpLevel WhyItMattersTlp { get; set; } = TlpLevel.Clear;

    /// <summary>
    /// "Keep it": someone looked at "Why it matters" going to the company-wide edition and meant it to. It changes no
    /// marking and no edition; it only answers the warning, and only while the paragraph and the marking it counts as are
    /// what was kept (<see cref="WhyItMattersKept"/>). The marking kept, a fingerprint of that marking and the text
    /// (<see cref="WhyItMattersFingerprint"/>), who and when.
    /// </summary>
    public TlpLevel? WhyItMattersKeptTlp { get; set; }

    /// <inheritdoc cref="WhyItMattersKeptTlp"/>
    public string? WhyItMattersKeptHash { get; set; }

    /// <inheritdoc cref="WhyItMattersKeptTlp"/>
    public string? WhyItMattersKeptById { get; set; }

    /// <inheritdoc cref="WhyItMattersKeptTlp"/>
    public string? WhyItMattersKeptByName { get; set; }

    /// <inheritdoc cref="WhyItMattersKeptTlp"/>
    public DateTimeOffset? WhyItMattersKeptAtUtc { get; set; }

    /// <summary>Whether "Why it matters" is kept as it is now: the text and the marking it counts as haven't changed since.</summary>
    public bool WhyItMattersKept =>
        WhyItMattersKeptHash is { } kept && kept == WhyItMattersFingerprint(WhyItMatters, Effective(WhyItMattersTlp));

    /// <summary>A fingerprint of "Why it matters" at <paramref name="marking"/>: SHA-256 of both, in hex.</summary>
    public static string WhyItMattersFingerprint(string? text, TlpLevel marking) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{marking}\n{text}")));

    /// <summary>Keeps "Why it matters" as it is now, for <paramref name="byId"/> at <paramref name="at"/>. Returns the
    /// marking it counts as, which is the one kept. Nothing else changes.</summary>
    public TlpLevel KeepWhyItMatters(string byId, string byName, DateTimeOffset at)
    {
        var marking = Effective(WhyItMattersTlp);
        WhyItMattersKeptTlp = marking;
        WhyItMattersKeptHash = WhyItMattersFingerprint(WhyItMatters, marking);
        WhyItMattersKeptById = byId;
        WhyItMattersKeptByName = byName;
        WhyItMattersKeptAtUtc = at;
        return marking;
    }

    /// <summary>Clears a keep that no longer holds (the text or its marking changed), so the record says what is kept
    /// and keeping it again records the marking afresh.</summary>
    public void ForgetLapsedKeep()
    {
        if (WhyItMattersKeptHash is null || WhyItMattersKept) return;
        WhyItMattersKeptTlp = null;
        WhyItMattersKeptHash = WhyItMattersKeptById = WhyItMattersKeptByName = null;
        WhyItMattersKeptAtUtc = null;
    }

    /// <summary>How sure we are of the assessment (ICD 203's Low, Moderate or High); null until the analyst sets one. It
    /// counts at the article's own TLP, so it goes wherever the article goes.</summary>
    public Confidence? Confidence { get; set; }

    /// <summary>What the confidence is based on, in a line ("Vendor advisory plus two reports of exploitation"). It can name
    /// a sensitive source, so it carries its own TLP, as "why it matters" does.</summary>
    public string? ConfidenceBasis { get; set; }

    /// <summary>The TLP of <see cref="ConfidenceBasis"/>: it counts at this or the article's, whichever is higher.</summary>
    public TlpLevel ConfidenceBasisTlp { get; set; } = TlpLevel.Clear;

    /// <summary>What the analyst recommends be done (Markdown). Becomes action items once those ship.</summary>
    public string? RecommendedActions { get; set; }

    /// <summary>
    /// The earlier free-text "Threat actors", comma-separated as typed ("Scattered Spider, UNC3944"). Retired in 1.4.0 for
    /// the adversary picker (ArticleAdversary tags): kept, never written from the editor again. Its names a profile goes
    /// by are offered as tags; the rest show as the "Earlier note" until cleared (AdversaryService).
    /// </summary>
    public string? Actors { get; set; }

    /// <summary>Sectors affected, comma-separated as typed.</summary>
    public string? Sectors { get; set; }

    public ArticleStatus Status { get; set; } = ArticleStatus.Draft;

    /// <summary>The threat story it's part of, if any.</summary>
    public Guid? StoryId { get; set; }

    /// <summary>The analyst who wrote it (user id), and their name then.</summary>
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;

    /// <summary>
    /// Who is writing it now (user id), their name then, and since when: the author until it's handed to a colleague
    /// (ADR 0031). The author stays the credit; the writer is whose it is to finish. Empty reads as the author
    /// (<see cref="CurrentWriterId"/>), for a row written some other way.
    /// </summary>
    public string? WriterId { get; set; }

    /// <inheritdoc cref="WriterId"/>
    public string? WriterName { get; set; }

    /// <inheritdoc cref="WriterId"/>
    public DateTimeOffset? WriterSinceUtc { get; set; }

    /// <summary>What the last hand-off asked of the writer ("finish the IOCs"), if anything: shown to them on Today, and
    /// in the history line of the hand-off.</summary>
    public string? HandoffNote { get; set; }

    /// <summary>The longest <see cref="HandoffNote"/> kept.</summary>
    public const int MaxHandoffNote = 300;

    /// <summary>Who is writing it now: the writer, or the author when there's none.</summary>
    public string CurrentWriterId => string.IsNullOrEmpty(WriterId) ? AuthorId : WriterId;

    /// <summary>The name of who is writing it now: the writer's, or the author's when there's none.</summary>
    public string CurrentWriterName => string.IsNullOrEmpty(WriterId) ? AuthorName : WriterName ?? AuthorName;

    /// <summary>Changes on every save; a save made from an older copy is refused.</summary>
    public Guid EditVersion { get; set; } = Guid.NewGuid();

    /// <summary>
    /// When a screenshot was last added to it or removed from it, which leaves <see cref="EditVersion"/> alone. A review
    /// decided on 0.1.0-alpha.9 recorded the edit version, so it's out of date once this is after its decision.
    /// </summary>
    public DateTimeOffset? ScreenshotsChangedAtUtc { get; set; }

    public List<ArticleBullet> Bullets { get; set; } = [];
    public List<ArticleScreenshot> Screenshots { get; set; } = [];
    public List<ArticleTag> Tags { get; set; } = [];

    /// <summary>The products from Our stack the article is about (optional).</summary>
    public List<ArticleProduct> Products { get; set; } = [];
    public List<ArticleTechnique> Techniques { get; set; } = [];
    public List<ArticleIndicator> Indicators { get; set; } = [];
    public List<ArticleCve> Cves { get; set; } = [];

    /// <summary>The text a search matches it by (<see cref="ArticleSearchRow"/>); loaded only by a query that reads it.</summary>
    public ArticleSearchRow? SearchRow { get; set; }

    /// <summary>The TLP a part of this article actually carries: its own, or the article's when that's higher.</summary>
    public TlpLevel Effective(TlpLevel partTlp) => partTlp.Higher(Tlp);

    /// <summary>The highest TLP anything in the article carries: the article's own, or a raised bullet, screenshot or
    /// "why it matters" or "based on" line.</summary>
    public TlpLevel HighestTlp => new[]
        {
            Tlp, string.IsNullOrWhiteSpace(WhyItMatters) ? Tlp : Effective(WhyItMattersTlp),
            string.IsNullOrWhiteSpace(ConfidenceBasis) ? Tlp : Effective(ConfidenceBasisTlp),
        }
        .Concat(Bullets.Select(b => Effective(b.Tlp))).Concat(Screenshots.Select(s => Effective(s.Tlp))).Max();

    /// <summary>The lowest TLP a threat's "why it matters" starts at: on a threat it usually names our own systems and
    /// gaps, which shouldn't reach all-staff unless the writer lowers it on purpose.</summary>
    public const TlpLevel ThreatWhyItMattersFloor = TlpLevel.Amber;

    /// <summary>
    /// The TLP "why it matters" starts at on an article of <paramref name="classification"/> marked
    /// <paramref name="articleTlp"/>: AMBER for a threat, or the article's TLP when that's higher; CLEAR (so the
    /// article's own) for an informational one.
    /// </summary>
    public static TlpLevel DefaultWhyItMattersTlp(Classification classification, TlpLevel articleTlp) =>
        classification != Classification.Threat ? TlpLevel.Clear
        : articleTlp.Higher(ThreatWhyItMattersFloor);

    /// <summary>
    /// The TLP "why it matters" moves to when an article turns from <paramref name="from"/> to <paramref name="to"/>:
    /// the threat default (<see cref="DefaultWhyItMattersTlp"/>) when it turns from informational to threat while
    /// "why it matters" is still empty and below that default; otherwise null, and the saved value stays. It only
    /// ever raises, and never touches a "why it matters" someone has written.
    /// </summary>
    public static TlpLevel? WhyItMattersTlpOnClassify(Classification from, Classification to, string? whyItMatters,
        TlpLevel whyItMattersTlp, TlpLevel articleTlp)
    {
        if (from != Classification.Informational || to != Classification.Threat) return null;
        if (!string.IsNullOrWhiteSpace(whyItMatters)) return null;
        var start = DefaultWhyItMattersTlp(to, articleTlp);
        return whyItMattersTlp.Below(start) ? start : null;
    }

    /// <summary>Sets the classification, starting an empty "why it matters" at the threat default when it turns
    /// informational to threat (<see cref="WhyItMattersTlpOnClassify"/>). Returns whether it moved.</summary>
    public bool Classify(Classification classification)
    {
        var why = WhyItMattersTlpOnClassify(Classification, classification, WhyItMatters, WhyItMattersTlp, Tlp);
        Classification = classification;
        if (why is not { } t) return false;
        WhyItMattersTlp = t;
        return true;
    }
}

/// <summary>One bullet of an article (Markdown, a line or a short paragraph), in order.</summary>
public class ArticleBullet : Entity
{
    public Guid ArticleId { get; set; }
    public int SortOrder { get; set; }
    public string Text { get; set; } = string.Empty;
    public TlpLevel Tlp { get; set; } = TlpLevel.Clear;
}

/// <summary>A screenshot on an article, in order, with a caption and its own TLP.</summary>
public class ArticleScreenshot : Entity
{
    public Guid ArticleId { get; set; }
    public Guid FileId { get; set; }
    public StoredFile? File { get; set; }
    public int SortOrder { get; set; }
    public string? Caption { get; set; }
    public TlpLevel Tlp { get; set; } = TlpLevel.Clear;

    /// <summary>The lowest TLP a newly added screenshot starts at; the article's, through <see cref="Article.Effective"/>,
    /// when that's higher. A screenshot is often a capture of our own systems, so it goes to the company-wide edition
    /// only once someone lowers its marking on purpose.</summary>
    public const TlpLevel NewFloor = TlpLevel.Amber;
}

/// <summary>A scorecard tag on an article.</summary>
public class ArticleTag
{
    public Guid ArticleId { get; set; }
    public Guid TagId { get; set; }
    public ScorecardTag? Tag { get; set; }
}

/// <summary>An ATT&amp;CK technique on an article, by catalog id ("T1566.001").</summary>
public class ArticleTechnique
{
    public Guid ArticleId { get; set; }
    public string TechniqueId { get; set; } = string.Empty;
}

/// <summary>An indicator on an article, stored live (refanged, canonical) and shown defanged.</summary>
public class ArticleIndicator : Entity, IKeyedIndicator
{
    private IndicatorType _type;
    private string _value = string.Empty;

    public Guid ArticleId { get; set; }

    public IndicatorType Type
    {
        get => _type;
        set { _type = value; HostRev = IndicatorKey.HostRevOf(value, _value); }
    }

    public string Value
    {
        get => _value;
        set { _value = value; ValueKey = IndicatorKey.ValueOf(value); HostRev = IndicatorKey.HostRevOf(_type, value); }
    }

    public string? Note { get; set; }

    /// <summary>
    /// <see cref="IndicatorKey.ValueOf"/> of <see cref="Value"/>: stored and indexed, so an exact lookup seeks. It follows
    /// <see cref="Value"/> whenever that's set; null only on a row saved before it was kept, until the background fill
    /// (<c>IndicatorKeyFill</c>) reaches it.
    /// </summary>
    public string? ValueKey { get; private set; }

    /// <summary>The host it names, reversed by label (<see cref="IndicatorKey.HostRevOf(IndicatorType, string)"/>): stored and
    /// indexed, so "the same host or under it" is a range. Null when it names none.</summary>
    public string? HostRev { get; private set; }
}

/// <summary>
/// Another report of what an article covers (a follow-up, another outlet), added from triage so its link isn't lost
/// when the item is set aside. The article's own source stays <see cref="Article.SourceUrl"/>.
/// </summary>
public class ArticleLink : Entity
{
    /// <summary>The longest title kept; a longer one is cut, ending in "…".</summary>
    public const int MaxTitle = 500;

    private string _url = string.Empty;

    public Guid ArticleId { get; set; }

    public string Url
    {
        get => _url;
        set { _url = value; UrlHash = UrlCanonicalizer.HashOf(value); }
    }

    /// <summary>The <see cref="UrlCanonicalizer.Hash"/> of <see cref="Url"/>'s canonical form; null when it has none. Stored
    /// and indexed, as <see cref="Article.SourceUrlHash"/> is; it follows <see cref="Url"/> whenever that's set.</summary>
    public string? UrlHash { get; private set; }

    public string Title { get; set; } = string.Empty;
    public string? SourceName { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public DateTimeOffset AddedAtUtc { get; set; }
    public string AddedByName { get; set; } = string.Empty;
}

/// <summary>A CVE an article is about ("CVE-2026-12345"). Enrichment (CVSS, EPSS, KEV) comes later.</summary>
public class ArticleCve
{
    public Guid ArticleId { get; set; }
    public string CveId { get; set; } = string.Empty;
}

/// <summary>
/// The text a search matches an article by: every part it searches (title, summary, the why and the actions, actors,
/// sectors, source, bullets, indicators and their notes, CVEs, techniques, captions) in one column, so a search is one
/// LIKE per spelling over one table rather than one over seven columns and six child tables. Kept beside the article,
/// not on it, so the article's row, edit version and history are untouched. A save that changes a part marks the row
/// <see cref="Dirty"/> in the same transaction; a background job rebuilds it. Until it has, and for a row
/// built by an older <see cref="Builder"/> (or an article added outside the app, with none), a search matches that article the
/// old way, so it's never wrong. Every article gets a row: its migration adds a marked one for each already there, and a
/// save adds one with each new article.
/// </summary>
public class ArticleSearchRow
{
    /// <summary>What separates the parts in <see cref="Text"/>: a control character no search term holds, so a term can't
    /// match across two parts.</summary>
    public const char Separator = '\u001F';

    public Guid ArticleId { get; set; }

    /// <summary>The searched parts, as stored (a LIKE matches them as it matched each part), joined by <see cref="Separator"/>.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The version of the code that built <see cref="Text"/>; a row built by another is rebuilt.</summary>
    public int Builder { get; set; }

    /// <summary>A save has changed a part since <see cref="Text"/> was built.</summary>
    public bool Dirty { get; set; }

    /// <summary>New with every change marked: a rebuild is written only if no save marked the row again meanwhile.</summary>
    public Guid Stamp { get; set; }
}
