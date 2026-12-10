namespace Tide.Domain.Enums;

/// <summary>
/// Traffic Light Protocol 2.0 (FIRST): how widely information may be shared. Every article, bullet and screenshot
/// carries one; the brief editions are cut by it. CLEAR = no limit; GREEN = the community; AMBER = recipients'
/// organizations on a need-to-know basis; AMBER+STRICT = the recipient's organization only; RED = named recipients only.
/// </summary>
public enum TlpLevel
{
    Clear = 0,
    Green = 1,
    Amber = 2,
    AmberStrict = 3,
    Red = 4
}

/// <remarks>
/// The comparisons below are the only place TLP markings are ordered (a source-scan test enforces it), so no exit depends
/// on remembering the enum's order or what an unmarked part means. Each is also an extension, so a type with its own
/// <c>Tlp</c> property can write <c>b.Tlp.Below(Tlp)</c>. The four predicates (Within, Above, Below, AtLeast) work inside
/// EF queries too: the context rewrites each call into the plain comparison before translation, so the SQL is what a
/// hand-written <c>&lt;=</c> produced. Higher and Lower are for code in memory.
/// </remarks>
public static class Tlp
{
    /// <summary>
    /// Whether <paramref name="marking"/> may go out under <paramref name="ceiling"/>: at or below it. Every exit asks this.
    /// </summary>
    public static bool Within(this TlpLevel marking, TlpLevel ceiling) => marking <= ceiling;

    /// <summary>
    /// As <see cref="Within(TlpLevel, TlpLevel)"/>, for a part that may carry no marking. <b>Unmarked (null) is within</b>:
    /// it's an action or row with no article behind it, so there's nothing to cut. Every call site that compared a
    /// nullable marking did the same before this helper (null never compared above a ceiling).
    /// </summary>
    public static bool Within(this TlpLevel? marking, TlpLevel ceiling) => marking is not { } m || m <= ceiling;

    /// <summary>Whether <paramref name="marking"/> is above <paramref name="ceiling"/>: what an exit leaves out. Unmarked is never above.</summary>
    public static bool Above(this TlpLevel marking, TlpLevel ceiling) => marking > ceiling;

    /// <inheritdoc cref="Above(TlpLevel, TlpLevel)"/>
    public static bool Above(this TlpLevel? marking, TlpLevel ceiling) => marking is { } m && m > ceiling;

    /// <summary>Whether <paramref name="marking"/> is below <paramref name="floor"/>: a part a raised floor must lift.</summary>
    public static bool Below(this TlpLevel marking, TlpLevel floor) => marking < floor;

    /// <summary>Whether <paramref name="marking"/> is at or above <paramref name="floor"/>.</summary>
    public static bool AtLeast(this TlpLevel marking, TlpLevel floor) => marking >= floor;

    /// <summary>The more restrictive of two markings.</summary>
    public static TlpLevel Higher(this TlpLevel a, TlpLevel b) => a > b ? a : b;

    /// <summary>The less restrictive of two markings: two ceilings combined.</summary>
    public static TlpLevel Lower(this TlpLevel a, TlpLevel b) => a < b ? a : b;

    /// <summary>
    /// <paramref name="level"/> when it's a real marking; otherwise refused. An undefined value (a crafted form post) would
    /// compare below every ceiling, so it's never stored.
    /// </summary>
    public static TlpLevel Checked(TlpLevel level) =>
        Enum.IsDefined(level) ? level : throw new ArgumentException("That isn't a TLP marking.", nameof(level));

    /// <summary>The standard marking text, e.g. "TLP:AMBER+STRICT".</summary>
    public static string Label(TlpLevel level) => level switch
    {
        TlpLevel.Clear => "TLP:CLEAR",
        TlpLevel.Green => "TLP:GREEN",
        TlpLevel.Amber => "TLP:AMBER",
        TlpLevel.AmberStrict => "TLP:AMBER+STRICT",
        TlpLevel.Red => "TLP:RED",
        _ => "TLP:AMBER"
    };

    /// <summary>The marking without its "TLP:" prefix, e.g. "AMBER+STRICT".</summary>
    public static string ShortLabel(TlpLevel level) => Label(level)["TLP:".Length..];

    /// <summary>The marking as it's written in an address or file name ("amber-strict"); <see cref="Parse"/> reads it back.</summary>
    public static string Key(TlpLevel level) => level == TlpLevel.AmberStrict ? "amber-strict" : level.ToString().ToLowerInvariant();

    /// <summary>What the marking means for the reader, in one line.</summary>
    public static string Meaning(TlpLevel level) => level switch
    {
        TlpLevel.Clear => "Disclosure is not limited.",
        TlpLevel.Green => "Limited disclosure: may be shared within the community, not publicly.",
        TlpLevel.Amber => "Limited disclosure: recipients may share with their organization and its clients on a need-to-know basis.",
        TlpLevel.AmberStrict => "Limited disclosure: recipients may share only within their own organization, on a need-to-know basis.",
        TlpLevel.Red => "For the eyes and ears of individual recipients only; no further disclosure.",
        _ => ""
    };

    /// <summary>
    /// The marking's standard colour on a black background (TLP 2.0 guidance), as an RGB hex string without '#'.
    /// </summary>
    public static string Color(TlpLevel level) => level switch
    {
        TlpLevel.Clear => "FFFFFF",
        TlpLevel.Green => "33FF00",
        TlpLevel.Red => "FF2B2B",
        _ => "FFC000"   // AMBER and AMBER+STRICT
    };

    /// <summary>
    /// Parses "AMBER", "tlp:amber+strict", "AmberStrict", "WHITE" (the TLP 1.0 name for CLEAR) and the like; null when
    /// blank or unrecognised.
    /// </summary>
    public static TlpLevel? Parse(string? value)
    {
        var v = (value ?? "").Trim().ToUpperInvariant();
        if (v.StartsWith("TLP:", StringComparison.Ordinal)) v = v[4..];
        v = v.Replace(" ", "").Replace("_", "").Replace("-", "");
        return v switch
        {
            "CLEAR" or "WHITE" => TlpLevel.Clear,
            "GREEN" => TlpLevel.Green,
            "AMBER" => TlpLevel.Amber,
            "AMBER+STRICT" or "AMBERSTRICT" => TlpLevel.AmberStrict,
            "RED" => TlpLevel.Red,
            _ => null
        };
    }
}
