using System.Net;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Application.Metrics;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

/// <summary>
/// The three copies a send makes of one edition (the email, its plain text and the web copy, which the previews and the
/// published page show) say the same things: over every kind of edition, each fact that's in one is in all three, and
/// each left out of one is left out of all three.
/// </summary>
public partial class RenderedCopiesAgreeTests
{
    private readonly BriefRenderer _renderer = new(new MarkdownService());

    private const string Reason = "Exploited at a partner this morning.";

    private static Article Open(bool confidence)
    {
        var a = new Article
        {
            Title = "Gateway flaw exploited", Tlp = TlpLevel.Clear, Bluf = "Patch the gateway today.", Classification = Classification.Threat,
            Priority = Priority.P1, WhyItMatters = "We run the gateway.", WhyItMattersTlp = TlpLevel.Amber, RecommendedActions = "Apply the fix.",
        };
        if (confidence)
        {
            a.Confidence = Confidence.High;
            a.ConfidenceBasis = "A partner incident report";
            a.ConfidenceBasisTlp = TlpLevel.Amber;
        }
        a.Bullets.Add(new ArticleBullet { Text = "Everyone may read this", Tlp = TlpLevel.Clear, SortOrder = 0 });
        a.Bullets.Add(new ArticleBullet { Text = "Partner detail", Tlp = TlpLevel.Amber, SortOrder = 1 });
        return a;
    }

    private static Article Restricted() => new() { Title = "Partner-only story", Tlp = TlpLevel.Amber, Bluf = "Shared by a partner only." };

    private static MetricDay Metrics()
    {
        var group = new MetricGroup { Name = "Alert queue" };
        var tile = new MetricTile(new MetricDefinition { Name = "Older than 24 hours" }, 7m, "A note the copies leave out",
            new MetricComparison(new DateOnly(2026, 10, 23), 4m, 3m, MetricTrend.Worse), MetricLevel.Warn, [2m, 4m, 7m]);
        return new MetricDay(new DateOnly(2026, 10, 26), [new MetricGroupDay(group, [tile])]);
    }

    private static OpenActionsReview Overdue()
    {
        var row = new ActionRow(Guid.NewGuid(), 41, "Rotate the VPN keys", ActionKind.PatchRemediate, Priority.P2, Guid.NewGuid(), "Network",
            null, null, new DateOnly(2026, 10, 20), ActionStatus.Tracking, ActionOutcome.None, null, null, null, null, 0, DateTimeOffset.UtcNow);
        return new OpenActionsReview([new(row, 4, false)], 3);
    }

    public static TheoryData<Edition, bool, bool, bool, bool> Matrix()
    {
        var data = new TheoryData<Edition, bool, bool, bool, bool>();
        foreach (var edition in new[] { Edition.Team, Edition.Public })
        foreach (var flash in new[] { false, true })
        foreach (var metrics in new[] { false, true })
        foreach (var confidence in new[] { false, true })
        foreach (var reason in flash ? new[] { false, true } : [false])
            data.Add(edition, flash, metrics, confidence, reason);
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void TheEmail_ItsText_AndTheWebCopy_CarryTheSameThings(Edition edition, bool flash, bool metrics, bool confidence, bool reason)
    {
        var article = Open(confidence);
        // The team edition goes up to AMBER+STRICT, the company-wide one to GREEN: each leaves out what's above it.
        var ceiling = edition == Edition.Team ? TlpLevel.AmberStrict : TlpLevel.Green;
        BriefEdition cut;
        if (flash)
        {
            cut = BriefEditions.Flash(article, new DateOnly(2026, 10, 26), "Robin Analyst", edition, ceiling);
            if (reason) cut = BriefEditions.WithFlashReason(cut, Reason);
        }
        else
        {
            var brief = new Brief { BriefDate = new DateOnly(2026, 10, 26), AnalystName = "Sam Presenter", TeamNote = "Invoice lures are up." };
            var restricted = Restricted();
            brief.Items.Add(new BriefItem { Article = article, ArticleId = article.Id, SortOrder = 0 });
            brief.Items.Add(new BriefItem { Article = restricted, ArticleId = restricted.Id, SortOrder = 1 });
            cut = BriefEditions.Build(brief, edition, ceiling);
        }
        var ctx = new BriefRenderContext("CTI", metrics ? Metrics() : null, "https://tide.example.org", img => "cid:" + img.ContentId,
            Open: metrics ? Overdue() : null);

        var r = _renderer.Render(cut, ctx);
        var copies = new[] { ("email", Visible(r.EmailHtml)), ("text", Normal(r.Text)), ("web copy", Visible(r.WebHtml)) };

        // Every fact any kind of edition can carry, those this one leaves out among them.
        string[] facts =
        [
            $"CTI {BriefRenderer.What(cut)}", BriefRenderer.DayText(cut.Brief.BriefDate), BriefRenderer.From(cut),
            "Invoice lures are up.", BriefRenderer.TeamNoteHeading,
            BriefRenderer.FlashReasonHeading, Reason,
            "The day's numbers", "Alert queue", "Older than 24 hours", "vs Fri", "warning",
            "Still open from earlier briefs", "Rotate the VPN keys", "A-41", "4 days late", "3 overdue in all",
            "1. Gateway flaw exploited", "Patch the gateway today.", "Everyone may read this", "Partner detail",
            "We run the gateway.", "Apply the fix.", "Confidence: High", "Based on: A partner incident report",
            "Partner-only story", "Shared by a partner only.",
            "TLP:CLEAR", "TLP:GREEN", "TLP:AMBER", "TLP:AMBER+STRICT",
            "restricted part was left out", "restricted parts were left out", "restricted item was briefed",
            "A note the copies leave out",
        ];
        foreach (var fact in facts)
        {
            var carried = copies.Where(c => c.Item2.Contains(Normal(fact), StringComparison.OrdinalIgnoreCase)).Select(c => c.Item1).ToList();
            carried.Count.Should().BeOneOf([0, copies.Length],
                $"\"{fact}\" is in all three copies or none of them, not just the {string.Join(" and ", carried)}");
        }

        // And what each kind must say, so the test can't pass by every copy saying nothing.
        var all = copies[0].Item2;
        all.Should().Contain($"CTI {(flash ? "flash" : "daily brief")}").And.Contain(Normal(BriefRenderer.From(cut)))
            .And.Contain("Gateway flaw exploited").And.Contain("Patch the gateway today.").And.Contain("Everyone may read this")
            .And.Contain(Tlp.Label(cut.Marking)).And.NotContain("A note the copies leave out", "a day's note stays in TIDE");
        if (confidence) all.Should().Contain("Confidence: High");
        if (reason) all.Should().Contain(Reason);
        if (edition == Edition.Team && metrics) all.Should().Contain("Older than 24 hours").And.Contain("Rotate the VPN keys");
        if (edition == Edition.Public) all.Should().NotContain("Partner detail").And.NotContain("Older than 24 hours").And.NotContain("Rotate the VPN keys");
    }

    // The words a reader sees in an HTML copy: no head, no tags, entities decoded, whitespace as single spaces.
    private static string Visible(string html) =>
        Normal(WebUtility.HtmlDecode(Tag().Replace(Head().Replace(html, " "), " ")));

    private static string Normal(string text) => Space().Replace(text, " ").Trim();

    [GeneratedRegex(@"<head\b.*?</head>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Head();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
