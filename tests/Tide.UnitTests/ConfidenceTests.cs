using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Application.Exports;
using Tide.Application.History;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

/// <summary>
/// An article's confidence (ICD 203's Low, Moderate or High) and its "based on" line: the suggestion from the sources'
/// grades, the readiness check, and how each edition, rendering and export carries them. The "based on" line has its own
/// TLP, so these are leak tests too: a line above an edition's ceiling never appears in it.
/// </summary>
public class ConfidenceTests
{
    private const string SecretBasis = "A partner incident report on our VPN";

    // A GREEN threat with High confidence, based on a partner's report marked AMBER.
    private static Article Confident(TlpLevel basisTlp = TlpLevel.Amber)
    {
        var a = new Article
        {
            Title = "Edge VPN zero-day", Tlp = TlpLevel.Green, Bluf = "Exploited for initial access.",
            Classification = Classification.Threat, Priority = Priority.P1,
            Confidence = Confidence.High, ConfidenceBasis = SecretBasis, ConfidenceBasisTlp = basisTlp,
        };
        a.Bullets.Add(new ArticleBullet { Text = "Patch now.", Tlp = TlpLevel.Clear });
        return a;
    }

    private static Brief BriefWith(Article a)
    {
        var brief = new Brief { BriefDate = new DateOnly(2026, 12, 10), AnalystName = "Analyst" };
        brief.Items.Add(new BriefItem { Article = a, ArticleId = a.Id, SortOrder = 0 });
        return brief;
    }

    // ---- 02.2: the suggestion from the sources' grades ----

    [Fact]
    public void TheSuggestion_IsWhatTheBestGradeMapsTo_WithItsReason()
    {
        var s = ConfidenceTable.Standard.Suggest([SourceReliability.B, SourceReliability.A]);

        s.Should().Be(new ConfidenceSuggestion(Confidence.High, "2 sources, best A"));
    }

    [Fact]
    public void OnlyAnUngradableSource_SuggestsLow_AndSaysSo()
    {
        var s = ConfidenceTable.Standard.Suggest([SourceReliability.F]);

        s!.Value.Should().Be(Confidence.Low);
        s.Reason.Should().Be("1 source, graded F (can't be judged)");
    }

    [Fact]
    public void NoSource_SuggestsNothing() => ConfidenceTable.Standard.Suggest([]).Should().BeNull();

    [Fact]
    public void TheTable_IsASetting_EveryGradeOnce_StoredInGradeOrder()
    {
        ConfidenceTable.Normalize("f=low; e=Low;D=Low; C=moderate; B=High; A=High").Should().Be("A=High; B=High; C=Moderate; D=Low; E=Low; F=Low");
        ConfidenceTable.Read("A=High; B=High; C=Moderate; D=Low; E=Low; F=Low").Suggest([SourceReliability.B])!.Value.Should().Be(Confidence.High);

        FluentActions.Invoking(() => ConfidenceTable.Normalize("A=High; B=Moderate")).Should().Throw<ArgumentException>().WithMessage("*C, D, E, F are missing*");
        FluentActions.Invoking(() => ConfidenceTable.Normalize(ConfidenceTable.Default + "; A=Low")).Should().Throw<ArgumentException>().WithMessage("*A is given twice*");
        FluentActions.Invoking(() => ConfidenceTable.Normalize("A=Certain; B=Low; C=Low; D=Low; E=Low; F=Low")).Should().Throw<ArgumentException>().WithMessage("*Low, Moderate or High*");
        ConfidenceTable.Read("nonsense").ToString().Should().Be(ConfidenceTable.Default, "a bad server value falls back to the default");
        ConfidenceTable.Standard.With(SourceReliability.F, Confidence.Moderate).For(SourceReliability.F).Should().Be(Confidence.Moderate);
    }

    // ---- 02.1: the field, its marking and its history ----

    [Fact]
    public void RaisingTheArticlesTlp_PullsTheBasisUp_AndALevelThatIsntOneIsRefused()
    {
        var form = ArticleForm.From(Confident(basisTlp: TlpLevel.Clear));
        form.ConfidenceBasisTlp.Should().Be(TlpLevel.Green, "a part stored below its article loads at the article's TLP");

        form.SetTlp(TlpLevel.Amber).Should().Be(2, "the bullet and the based-on line");
        form.ConfidenceBasisTlp.Should().Be(TlpLevel.Amber);

        form.Confidence = (Confidence)7;
        FluentActions.Invoking(form.ToPreview).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TheBasis_CountsInTheArticlesHighestTlp_AndItsMarkingWaitsForAnExplicitSave()
    {
        Confident().HighestTlp.Should().Be(TlpLevel.Amber);

        var before = ArticleForm.From(Confident()).ToPreview();
        var lowered = ArticleForm.From(Confident());
        lowered.ConfidenceBasisTlp = TlpLevel.Green;
        ArticleService.NeedsExplicitSave(before, lowered.ToPreview(), TlpLevel.Green).Should().BeTrue("a marking changed");

        var noBasis = Confident();
        noBasis.ConfidenceBasis = null;
        noBasis.ConfidenceBasisTlp = TlpLevel.Green;
        var written = ArticleForm.From(noBasis);
        written.ConfidenceBasis = "Vendor advisory";
        ArticleService.NeedsExplicitSave(ArticleForm.From(noBasis).ToPreview(), written.ToPreview(), TlpLevel.Green)
            .Should().BeTrue("a based-on line written for the first time reaches everyone");

        var picked = ArticleForm.From(noBasis);
        picked.Confidence = Confidence.Low;
        ArticleService.NeedsExplicitSave(ArticleForm.From(noBasis).ToPreview(), picked.ToPreview(), TlpLevel.Green).Should().BeFalse("a level is a choice, not new text");
    }

    [Fact]
    public void TheHistory_NamesTheFields()
    {
        var entry = HistoryFormatter.Entry(new AuditLogEntry
        {
            AtUtc = DateTimeOffset.UtcNow, UserName = "Robin", Action = "Modified", EntityType = "Article", EntityKey = "a",
            ChangesJson = """{"ConfidenceBasisTlp":["Clear","Amber"],"Confidence":[null,"High"],"ConfidenceBasis":[null,"Vendor advisory plus two reports of exploitation"]}""",
        });

        entry!.Changes.Select(c => $"{c.Field}: {c.Before ?? "(none)"} → {c.After}").Should().Equal(
            "Confidence: (none) → High",
            "Confidence based on: (none) → Vendor advisory plus two reports of exploitation",
            "Based on marking: TLP:CLEAR → TLP:AMBER");
    }

    // ---- 02.3: the readiness check ----

    [Theory]
    [InlineData(Priority.P1, true)]
    [InlineData(Priority.P2, true)]
    [InlineData(Priority.P3, false)]
    public void APOneOrPTwoThreat_WithNoConfidence_IsWarned_WithAPicker(Priority priority, bool warned)
    {
        var a = Confident();
        a.Priority = priority;
        a.Confidence = null;

        var check = ArticleChecks.For(a).SingleOrDefault(c => c.Message == ArticleChecks.NoConfidence);

        if (!warned) { check.Should().BeNull(); return; }
        check!.Blocking.Should().BeFalse("confidence is optional; the check only flags it");
        check.Fix.Should().Be(ArticleFix.PickConfidence);
        check.Need.Should().Be("Confidence");
        check.Part.Should().Be(ArticlePart.Assessment);
    }

    [Fact]
    public void AnInformationalArticle_OrOneWithAConfidence_IsntWarned()
    {
        var info = Confident();
        info.Confidence = null;
        info.Classification = Classification.Informational;
        info.Priority = null;
        ArticleChecks.For(info).Should().NotContain(c => c.Message == ArticleChecks.NoConfidence);
        ArticleChecks.For(Confident()).Should().NotContain(c => c.Message == ArticleChecks.NoConfidence);
    }

    // ---- 02.3: the edition cut and every rendering (leak tests) ----

    [Fact]
    public void TheCut_LeavesOutABasisAboveTheCeiling_CountsIt_AndKeepsTheConfidence()
    {
        var a = Confident();

        var pub = BriefEditions.Build(BriefWith(a), Edition.Public, TlpLevel.Green).Articles.Single();
        var team = BriefEditions.Build(BriefWith(a), Edition.Team, TlpLevel.AmberStrict).Articles.Single();

        pub.ShowBasis.Should().BeFalse();
        pub.Basis.Should().BeNull();
        pub.WithheldParts.Should().Be(1);
        pub.Marking.Should().Be(TlpLevel.Green, "the AMBER line it leaves out doesn't count");
        team.Basis.Should().Be(SecretBasis);
        team.Marking.Should().Be(TlpLevel.Amber);
    }

    [Fact]
    public void TheEmailAndSharePointCopy_ShowTheConfidence_AndNeverABasisAboveTheCeiling()
    {
        var renderer = new BriefRenderer(new MarkdownService());
        var ctx = new BriefRenderContext("CTI", null, "https://tide.example.org", img => "cid:" + img.ContentId);

        var pub = renderer.Render(BriefEditions.Build(BriefWith(Confident()), Edition.Public, TlpLevel.Green), ctx);
        var team = renderer.Render(BriefEditions.Build(BriefWith(Confident()), Edition.Team, TlpLevel.AmberStrict), ctx);

        foreach (var output in new[] { pub.EmailHtml, pub.Text, pub.WebHtml, pub.Subject })
            output.Should().NotContain(SecretBasis).And.NotContain("Based on");
        pub.EmailHtml.Should().Contain("Confidence: High");
        pub.WebHtml.Should().Contain("<strong>Confidence: High</strong>");
        team.EmailHtml.Should().Contain("Confidence: High").And.Contain(SecretBasis).And.Contain("TLP:AMBER");
        team.WebHtml.Should().Contain($"<p>Based on: {SecretBasis} (TLP:AMBER)</p>");
        team.EmailHtml.IndexOf("Confidence: High", StringComparison.Ordinal)
            .Should().BeGreaterThan(team.EmailHtml.IndexOf("Exploited for initial access.", StringComparison.Ordinal), "it sits under the bottom line");

        var open = renderer.Render(BriefEditions.Build(BriefWith(Confident(basisTlp: TlpLevel.Green)), Edition.Public, TlpLevel.Green), ctx);
        open.WebHtml.Should().Contain($"<p>Based on: {SecretBasis}</p>", "a line within the ceiling goes, unmarked when it's at the article's TLP");
    }

    [Fact]
    public void AnArticleWithNoConfidence_RendersAsBefore()
    {
        var renderer = new BriefRenderer(new MarkdownService());
        var ctx = new BriefRenderContext("CTI", null, null, img => "cid:" + img.ContentId);
        var a = Confident();
        a.Confidence = null;
        a.ConfidenceBasis = null;

        var r = renderer.Render(BriefEditions.Build(BriefWith(a), Edition.Team, TlpLevel.AmberStrict), ctx);

        r.EmailHtml.Should().NotContain("Confidence:");
        r.WebHtml.Should().NotContain("Confidence:");
    }

    [Fact]
    public void AStixReport_CarriesTheConfidence_OnTheStixScale()
    {
        Confidences.Stix(Confidence.Low).Should().Be(15);
        Confidences.Stix(Confidence.Moderate).Should().Be(50);
        Confidences.Stix(Confidence.High).Should().Be(85);

        var a = Confident();
        a.Indicators.Add(new ArticleIndicator { Type = IndicatorType.IpAddress, Value = "203.0.113.45" });
        var unset = Confident();
        unset.Confidence = null;
        unset.Indicators.Add(new ArticleIndicator { Type = IndicatorType.Domain, Value = "evil.example" });
        using var doc = JsonDocument.Parse(Stix.Write(new ExportSet("t", [a, unset], new Dictionary<Guid, IReadOnlyList<DateOnly>>()), "CTI"));

        var reports = doc.RootElement.GetProperty("objects").EnumerateArray().Where(o => o.GetProperty("type").GetString() == "report").ToList();
        reports.Single(r => r.GetProperty("id").GetString() == "report--" + a.Id).GetProperty("confidence").GetInt32().Should().Be(85);
        reports.Single(r => r.GetProperty("id").GetString() == "report--" + unset.Id).TryGetProperty("confidence", out _).Should().BeFalse();
        Encoding.UTF8.GetString(Stix.Write(new ExportSet("t", [a], new Dictionary<Guid, IReadOnlyList<DateOnly>>()), "CTI"))
            .Should().NotContain(SecretBasis, "a STIX report carries the level, never the based-on line");
    }
}
