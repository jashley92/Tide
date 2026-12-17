using AwesomeAssertions;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

/// <summary>
/// A flash's reason (ADR 0032) in the flash itself: free analyst text, counted at the article's TLP or a marking written in
/// it, whichever is higher, and shown only where the edition's marking already covers that. These are leak tests: a reason
/// above an edition's ceiling never appears in it, in the email, its text or the web copy.
/// </summary>
public class FlashReasonTests
{
    private static readonly DateOnly Day = new(2026, 12, 10);

    // A CLEAR threat with a CLEAR and an AMBER bullet: the company-wide edition (GREEN) is marked CLEAR, the team
    // edition (AMBER) AMBER.
    private static Article Flashable()
    {
        var a = new Article { Title = "Edge VPN zero-day", Tlp = TlpLevel.Clear, Bluf = "Patch the edge VPN now." };
        a.Bullets.Add(new ArticleBullet { Text = "public bullet", Tlp = TlpLevel.Clear, SortOrder = 0 });
        a.Bullets.Add(new ArticleBullet { Text = "ISAC-only bullet", Tlp = TlpLevel.Amber, SortOrder = 1 });
        return a;
    }

    private static BriefEdition Flash(Edition edition, string? reason, Article? article = null) =>
        BriefEditions.WithFlashReason(BriefEditions.Flash(article ?? Flashable(), Day, "Analyst", edition,
            edition == Edition.Public ? TlpLevel.Green : TlpLevel.Amber), reason);

    private static readonly BriefRenderer Renderer = new(new MarkdownService());

    private static readonly BriefRenderContext Context = new("CTI", null, "https://tide.example.org", img => "cid:" + img.ContentId);

    [Fact]
    public void AnUnmarkedReason_CountsAtTheArticlesTlp_AndShowsInEveryEditionTheArticleIsIn()
    {
        Flash(Edition.Public, "Exploited since this morning.").FlashReason.Should().Be("Exploited since this morning.");
        Flash(Edition.Team, "Exploited since this morning.").FlashReason.Should().Be("Exploited since this morning.");

        var amber = Flashable();
        amber.Tlp = TlpLevel.Amber;
        Flash(Edition.Team, "Exploited since this morning.", amber).FlashReason.Should().Be("Exploited since this morning.");
    }

    [Theory]
    [InlineData("TLP:AMBER partner says it hit them.", Edition.Public)]
    [InlineData("[TLP-RED] the victim is named.", Edition.Public)]
    [InlineData("[TLP-RED] the victim is named.", Edition.Team)]
    public void AReasonMarkedAboveTheEdition_IsLeftOut(string reason, Edition edition)
    {
        var cut = Flash(edition, reason);

        cut.FlashReason.Should().BeNull();
        cut.FlashReasonLeftOut.Should().BeTrue();
        var rendered = Renderer.Render(cut, Context);
        foreach (var output in new[] { rendered.EmailHtml, rendered.Text, rendered.WebHtml, rendered.Subject })
            output.Should().NotContain(reason).And.NotContain(BriefRenderer.FlashReasonHeading);
    }

    [Fact]
    public void AReasonMarkedWithinTheEditionsMarking_Shows_AndNeverRaisesIt()
    {
        var team = Flash(Edition.Team, "TLP:AMBER partner says it hit them.");
        team.FlashReason.Should().Be("TLP:AMBER partner says it hit them.");
        team.Marking.Should().Be(TlpLevel.Amber);

        // GREEN is within the company-wide ceiling, but the edition the sender confirmed is CLEAR: the reason would raise
        // what they checked, so it's left out rather than changing the marking under them.
        var pub = Flash(Edition.Public, "TLP:GREEN sector peers are seeing it.");
        pub.FlashReason.Should().BeNull();
        pub.Marking.Should().Be(TlpLevel.Clear);
    }

    [Fact]
    public void TheReason_IsTrimmedAndCut_AndABlankOneIsNone()
    {
        Flash(Edition.Team, "  Exploited.  \n").FlashReason.Should().Be("Exploited.");
        Flash(Edition.Team, new string('x', BriefSend.MaxFlashReason + 50)).FlashReason!.Length.Should().BeLessThanOrEqualTo(BriefSend.MaxFlashReason);
        var blank = Flash(Edition.Team, "   ");
        blank.FlashReason.Should().BeNull();
        blank.FlashReasonLeftOut.Should().BeFalse();
        BriefEditions.WithFlashReason(BriefEditions.Build(new Brief { BriefDate = Day }, Edition.Team, TlpLevel.Amber), "Exploited.")
            .FlashReason.Should().BeNull("only a flash carries a reason");
    }

    [Fact]
    public void TheEmailTextAndWebCopy_ShowTheReason_UnderItsHeading_Encoded_ItsLinesKept()
    {
        var rendered = Renderer.Render(Flash(Edition.Public, "Exploited <script>alert(1)</script> & spreading.\nPatch tonight."), Context);

        rendered.EmailHtml.Should().Contain(BriefRenderer.FlashReasonHeading)
            .And.Contain("Exploited &lt;script&gt;alert(1)&lt;/script&gt; &amp; spreading.<br>Patch tonight.")
            .And.NotContain("<script>");
        rendered.WebHtml.Should().Contain(BriefRenderer.FlashReasonHeading)
            .And.Contain("Exploited &lt;script&gt;alert(1)&lt;/script&gt; &amp; spreading.<br>Patch tonight.")
            .And.NotContain("<script>");
        rendered.Text.Should().Contain(BriefRenderer.FlashReasonHeading).And.Contain("Exploited <script>alert(1)</script> & spreading.");
        rendered.EmailHtml.IndexOf(BriefRenderer.FlashReasonHeading, StringComparison.Ordinal)
            .Should().BeLessThan(rendered.EmailHtml.IndexOf("Patch the edge VPN now.", StringComparison.Ordinal), "readers see why before the article");
    }

    [Fact]
    public void AFlashWithNoReason_RendersAsBefore()
    {
        var rendered = Renderer.Render(Flash(Edition.Team, null), Context);

        rendered.EmailHtml.Should().NotContain(BriefRenderer.FlashReasonHeading);
        rendered.WebHtml.Should().NotContain(BriefRenderer.FlashReasonHeading);
    }
}
