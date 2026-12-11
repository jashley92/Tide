using AwesomeAssertions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Application.Settings;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

/// <summary>
/// The words for Low, Moderate and High confidence, and what each means: settings an administrator may change
/// (<see cref="ConfidenceLabels"/>), ICD 203's until then. Every rendering reads them; STIX keeps the number by level.
/// </summary>
public class ConfidenceLabelTests
{
    private static readonly ConfidenceLabels Renamed = ConfidenceLabels.From(new ConfidenceOptions
    {
        Labels = "Low=Unlikely; Moderate=Roughly even; High=Almost certain",
        HighDescription = "Corroborated by two vendors.",
    });

    [Fact]
    public void ByDefault_TheLabelsAreIcd203s_WithTheirDescriptions()
    {
        var standard = ConfidenceLabels.Standard;

        Confidences.All.Select(standard.Label).Should().Equal("Low", "Moderate", "High");
        standard.Line(Confidence.High).Should().Be("Confidence: High");
        standard.Description(Confidence.Low).Should().Contain("questionable").And.EndWith(".");
        standard.Description(Confidence.High).Should().Contain("high-quality");
        ConfidenceLabels.From(new ConfidenceOptions()).Should().BeEquivalentTo(standard, "nothing changes until an administrator edits them");
    }

    [Fact]
    public void SavedLabels_AndDescriptions_AreUsed_AndTheRestKeepTheirDefaults()
    {
        Renamed.Label(Confidence.Moderate).Should().Be("Roughly even");
        Renamed.Line(Confidence.High).Should().Be("Confidence: Almost certain");
        Renamed.Description(Confidence.High).Should().Be("Corroborated by two vendors.");
        Renamed.Description(Confidence.Low).Should().Be(ConfidenceLabels.Standard.Description(Confidence.Low));
    }

    [Theory]
    [InlineData("Low=Unlikely; Moderate=unlikely; High=Likely", "differ")]
    [InlineData("Low=; Moderate=Even; High=Likely", "label")]
    [InlineData("Low=Unlikely; High=Likely", "Moderate")]
    [InlineData("Low=Unlikely; Moderate=Even; High=Likely; Low=Again", "twice")]
    [InlineData("Low=Unlikely; Moderate=Even; Severe=Likely", "Severe")]
    [InlineData("Low=Unlikely; Moderate=Even; High=An unusually long label for the word high", "30")]
    [InlineData("Low=not SET; Moderate=Even; High=Likely", "no confidence")]
    public void TheLabels_AreEachGiven_Short_AndDistinct_IgnoringCase(string labels, string why)
    {
        OperationalSettings.Problem(ConfidenceLabels.LabelsKey, labels).Should().Contain(why);
    }

    [Fact]
    public void TheLabels_AreStoredInLevelOrder_Trimmed()
    {
        OperationalSettings.Normalize(ConfidenceLabels.LabelsKey, " High = Likely ;Low=Unlikely;  Moderate=Even ")
            .Should().Be("Low=Unlikely; Moderate=Even; High=Likely");
        ConfidenceLabels.LabelsText(new Dictionary<Confidence, string> { [Confidence.High] = "Likely ", [Confidence.Low] = "Unlikely", [Confidence.Moderate] = "Even" })
            .Should().Be("Low=Unlikely; Moderate=Even; High=Likely");
    }

    [Fact]
    public void ADescription_IsGiven_OnOneLine_AndNotTooLong()
    {
        var key = ConfidenceLabels.DescriptionKey(Confidence.Moderate);
        OperationalSettings.Problem(key, "  ").Should().NotBeNull();
        OperationalSettings.Problem(key, new string('x', ConfidenceLabels.MaxDescription + 1)).Should().Contain(ConfidenceLabels.MaxDescription.ToString(System.Globalization.CultureInfo.InvariantCulture));
        OperationalSettings.Normalize(key, " Two sources\nagree. ").Should().Be("Two sources agree.");
    }

    [Fact]
    public void AStoredValueThatNoLongerPasses_FallsBackToTheDefault()
    {
        ConfidenceLabels.From(new ConfidenceOptions { Labels = "Low=Same; Moderate=same; High=Likely" }).Label(Confidence.Low).Should().Be("Low");
    }

    [Fact]
    public void TheEmailAndWebCopy_ShowTheLabelInForce()
    {
        var a = new Article { Title = "Edge VPN zero-day", Tlp = TlpLevel.Clear, Bluf = "Patch now.", Confidence = Confidence.High };
        var brief = new Brief { BriefDate = new DateOnly(2026, 12, 10), AnalystName = "Analyst" };
        brief.Items.Add(new BriefItem { Article = a, ArticleId = a.Id });
        var renderer = new BriefRenderer(new MarkdownService(), new StaticOptions(new ConfidenceOptions { Labels = "Low=Unlikely; Moderate=Roughly even; High=Almost certain" }));

        var r = renderer.Render(BriefEditions.Build(brief, Edition.Public, TlpLevel.Green), new BriefRenderContext("CTI", null, null, img => "cid:" + img.ContentId));

        r.EmailHtml.Should().Contain("Confidence: Almost certain").And.NotContain("Confidence: High");
        r.WebHtml.Should().Contain("<strong>Confidence: Almost certain</strong>");
        Confidences.Stix(Confidence.High).Should().Be(85, "STIX keeps the number by level, whatever it's called");
    }

    private sealed class StaticOptions(ConfidenceOptions value) : Microsoft.Extensions.Options.IOptionsMonitor<ConfidenceOptions>
    {
        public ConfidenceOptions CurrentValue => value;
        public ConfidenceOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<ConfidenceOptions, string?> listener) => null;
    }
}
