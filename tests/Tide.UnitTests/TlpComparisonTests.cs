using System.Text.RegularExpressions;
using AwesomeAssertions;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

/// <summary>
/// One way to compare TLP markings: <see cref="Tlp.Within(TlpLevel, TlpLevel)"/> and its siblings. Every exit asks the
/// same question the same way, so none depends on the enum's order or on remembering what an unmarked part means.
/// </summary>
public partial class TlpComparisonTests
{
    private static readonly TlpLevel[] All = Enum.GetValues<TlpLevel>();

    [Fact]
    public void Within_is_at_or_below_the_ceiling_and_Above_is_its_opposite()
    {
        foreach (var m in All)
        foreach (var c in All)
        {
            Tlp.Within(m, c).Should().Be((int)m <= (int)c, $"{m} under {c}");
            Tlp.Above(m, c).Should().Be(!Tlp.Within(m, c));
            Tlp.Below(m, c).Should().Be((int)m < (int)c);
            Tlp.AtLeast(m, c).Should().Be(!Tlp.Below(m, c));
            Tlp.Higher(m, c).Should().Be((TlpLevel)Math.Max((int)m, (int)c));
            Tlp.Lower(m, c).Should().Be((TlpLevel)Math.Min((int)m, (int)c));
        }
        Tlp.Within(TlpLevel.Red, TlpLevel.AmberStrict).Should().BeFalse();
        Tlp.Within(TlpLevel.AmberStrict, TlpLevel.Amber).Should().BeFalse("AMBER+STRICT is narrower than AMBER");
    }

    [Fact]
    public void An_unmarked_part_is_within_every_ceiling_and_above_none()
    {
        foreach (var c in All)
        {
            Tlp.Within((TlpLevel?)null, c).Should().BeTrue();
            Tlp.Above((TlpLevel?)null, c).Should().BeFalse();
        }
        foreach (var m in All)
        foreach (var c in All)
        {
            Tlp.Within((TlpLevel?)m, c).Should().Be(Tlp.Within(m, c));
            Tlp.Above((TlpLevel?)m, c).Should().Be(Tlp.Above(m, c));
        }
    }

    // What a TLP marking is called where it's compared: a name ending in Tlp, Marking or Ceiling, an edition's
    // max (a.Tlp, IntroTlp, send.Marking, teamMax, ceiling, tlp; a bare max is usually a length, so it isn't), a part's effective marking, or a named level. A name is matched, not a type,
    // so a new spelling needs adding here; the cases below pin what's caught.
    private const string Marking = @"(?:(?:[\w!]+\??\.)*(?:\w*(?:Tlp|Marking|Ceiling)|(?:[Tt]eam|[Pp]ublic|[Cc]ompany|[Cc]aller)Max|tlp|marking|ceiling)\b(?![(.])|(?:\w+\.)?Effective\([^()]*\)|TlpLevel\.\w+)";

    /// <summary>
    /// A relational operator, spaced or not, with a marking on either side. Not <c>=&gt;</c>, a generic
    /// (<c>Max&lt;T&gt;</c>), or markup (<c>&lt;TlpBadge</c>, <c>Tlp&lt;/td&gt;</c>, <c>span&gt;Ceiling</c>).
    /// </summary>
    [GeneratedRegex(@"(?<![\w.!?])" + Marking + @"\s*(?:<=|>=|<(?![/<]|\w+>)|>)|(?<![=\-<>\w""'])(?:<=|>=|<|>)\s*" + Marking)]
    private static partial Regex RawComparison();

    [Theory]
    [InlineData("if (article.Tlp > ceiling) return null;", true)]
    [InlineData("rows.Where(a => a.Tlp <= ceiling)", true)]
    [InlineData("var risk = tlp < row.DefaultTlp", true)]
    [InlineData("@if (Article.Marking > a.Tlp)", true)]
    [InlineData("private bool CanMention => WhyTlp >= TlpLevel.Amber;", true)]
    [InlineData("q.OrderBy(a => a.Tlp)", false)]
    [InlineData("(ArticleSort.Tlp, false) => q.OrderBy(a => a.Tlp),", false)]
    [InlineData("<TlpSelect Value=\"s.Tlp\" Floor=\"_form.Tlp\" />", false)]
    [InlineData("if (Tlp.Above(article.Tlp, ceiling)) return null;", false)]
    [InlineData("Expression<Func<Article, TlpLevel>> marking", false)]
    [InlineData("if (article.Effective(b.Tlp) <= ceiling)", true)]
    [InlineData("tlpOf(r) is not { } t || t <= ceiling", true)]
    [InlineData("var ceiling = current < send.Ceiling ? current : send.Ceiling;", true)]
    [InlineData("if (SectionMarking <= cut)", true)]
    [InlineData("return cut > 0 && trimmed.Length > 2;", false)]
    [InlineData("if (a.Tlp<=ceiling) return;", true)]
    [InlineData("    <= ceiling)", true)]
    [InlineData("var c = callerCeiling is { } c && c < teamMax ? c : teamMax;", true)]
    [InlineData("return max < team ? max : team;", false)]  // a bare max is a length far more often; this one was converted by hand
    [InlineData("if (t.Length > max) throw;", false)]
    [InlineData("if (has && tlp > marking) marking = tlp;", true)]
    [InlineData("if (publicMax > teamMax) throw;", true)]
    [InlineData("<td>@a.Tlp</td>", false)]
    [InlineData("var top = rows.Max<TlpLevel>();", false)]
    [InlineData("a.Effective(a.WhyItMattersTlp) >= TlpLevel.Amber", true)]
    [InlineData("<span>Ceiling</span> <TlpBadge Level=\"ea.Marking\" />", false)]
    [InlineData("if (count > 0 && x.Tlp.Within(ceiling))", false)]
    public void The_scan_finds_a_raw_comparison_and_nothing_else(string line, bool raw) =>
        RawComparison().IsMatch(line).Should().Be(raw, line);

    [Fact]
    public void No_TLP_marking_is_compared_with_a_raw_operator_outside_the_helper()
    {
        var src = Path.Combine(DeployScriptTests.RepoRoot(), "src");
        var helper = Path.Combine(src, "Tide.Domain", "Enums", "TlpLevel.cs");
        var offenders = DeployScriptTests.SourceFiles(".cs", ".razor")
            .Where(f => f != helper)
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, line, i)))
            .Where(x => !x.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && RawComparison().IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(src, x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        string.Join(Environment.NewLine, offenders).Should().BeEmpty("TLP markings are compared with Tlp.Within, Above, Below, AtLeast, Higher or Lower (Tide.Domain/Enums/TlpLevel.cs)");
    }
}
