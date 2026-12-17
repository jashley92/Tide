using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Articles;
using Tide.Application.History;
using Tide.Application.Intake;
using Tide.Application.Security;
using Tide.Domain.Common;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// An article's confidence and its "based on" line (epic 02): saved with the article and in its history under the usual
/// stale-save rule, suggested from the sources' reliability grades without ever overwriting a value, set in one click
/// from the running order, and carried by the API and the SharePoint copy only as far as the "based on" line's marking
/// allows.
/// </summary>
public class ConfidenceTests : IDisposable
{
    private readonly TestDb _db = new();
    private static readonly DateOnly Monday = new(2026, 10, 26);
    private const string Basis = "Vendor advisory plus two reports of exploitation";
    private const string SecretBasis = "A partner incident report naming our gateway";

    public ConfidenceTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };

    public void Dispose() => _db.Dispose();

    private async Task<ArticleForm> Form(Guid id) => ArticleForm.From((await _db.Articles().GetAsync(id))!);

    // A P1 threat, complete but for its confidence.
    private async Task<Guid> Threat(string title = "Edge VPN zero-day", TlpLevel tlp = TlpLevel.Clear)
    {
        var id = await _db.Articles().CreateAsync(title, "Vendor", null, tlp);
        var form = await Form(id);
        form.Classification = Classification.Threat;
        form.Priority = Priority.P1;
        form.Bluf = "Exploited for initial access.";
        form.Bullets.Add(new BulletForm { Text = "Patch the gateways.", Tlp = tlp });
        form.RecommendedActions = "Patch.";
        await _db.Articles().SaveAsync(form);
        return id;
    }

    [Fact]
    public async Task AConfidenceAndItsBasis_SaveWithTheArticle_AndShowInItsHistory()
    {
        var id = await Threat();
        var form = await Form(id);
        form.Confidence = Confidence.Moderate;
        form.ConfidenceBasis = "  " + Basis + "  ";
        form.ConfidenceBasisTlp = TlpLevel.Amber;

        await _db.Articles().SaveAsync(form);

        var saved = (await _db.Articles().GetAsync(id))!;
        saved.Confidence.Should().Be(Confidence.Moderate);
        saved.ConfidenceBasis.Should().Be(Basis, "trimmed, as a save stores text");
        saved.ConfidenceBasisTlp.Should().Be(TlpLevel.Amber);
        var latest = (await new HistoryService(_db, _db.User).ArticleAsync(id)).Entries[0];
        latest.Changes.Should().Contain(new HistoryChange("Confidence", null, "Moderate"))
            .And.Contain(new HistoryChange("Confidence based on", null, Basis))
            .And.Contain(new HistoryChange("Based on marking", "TLP:CLEAR", "TLP:AMBER"));
    }

    [Fact]
    public async Task WithNoConfidence_ItStillSaves_AndATooLongBasisIsRefused()
    {
        var id = await Threat();
        (await _db.Articles().GetAsync(id))!.Confidence.Should().BeNull();

        var form = await Form(id);
        form.ConfidenceBasis = new string('x', Confidences.MaxBasis + 1);
        await FluentActions.Awaiting(() => _db.Articles().SaveAsync(form)).Should().ThrowAsync<ArgumentException>();
        form.ConfidenceBasis = null;
        form.Confidence = (Confidence)9;
        await FluentActions.Awaiting(() => _db.Articles().SaveAsync(form)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task AColleaguesConfidenceChange_MakesMySaveStale_AndImTold()
    {
        var id = await Threat();
        var mine = await Form(id);
        var theirs = await Form(id);
        theirs.Confidence = Confidence.High;
        await _db.Articles().SaveAsync(theirs);

        mine.Confidence = Confidence.Low;
        await FluentActions.Awaiting(() => _db.Articles().SaveAsync(mine)).Should().ThrowAsync<StaleEditException>()
            .WithMessage("Someone else saved this article*");
        (await _db.Articles().GetAsync(id))!.Confidence.Should().Be(Confidence.High);
    }

    [Fact]
    public async Task OnlyPeopleWhoWriteArticles_SetAConfidence()
    {
        var id = await Threat();
        var form = await Form(id);
        form.Confidence = Confidence.High;
        _db.User.Roles = new HashSet<AppRole> { AppRole.Viewer };

        await FluentActions.Awaiting(() => _db.Articles().SaveAsync(form)).Should().ThrowAsync<ForbiddenException>();
    }

    // ---- 02.2: the suggestion ----

    private async Task<(Guid Source, Guid Item)> Report(SourceReliability grade, string url)
    {
        await using var db = _db.PlainContext();
        var source = new Source { Name = "Feed " + grade + " " + url.Length, Url = "https://feeds.example/" + Guid.NewGuid(), Reliability = grade };
        var item = new FeedItem
        {
            SourceId = source.Id, Url = url, UrlHash = UrlCanonicalizer.HashOf(url)!, Title = "Report at " + url, TitleKey = url,
            FetchedAtUtc = DateTimeOffset.UtcNow,
        };
        db.Sources.Add(source);
        db.FeedItems.Add(item);
        await db.SaveChangesAsync();
        return (source.Id, item.Id);
    }

    [Fact]
    public async Task ABGradedPromotion_PlusAnAGradedReport_SuggestsFromTheBest_AndSaysWhy()
    {
        var intake = _db.Intake();
        var (_, promoted) = await Report(SourceReliability.B, "https://b.example/vpn");
        var (_, attached) = await Report(SourceReliability.A, "https://a.example/vpn");
        var id = await intake.PromoteAsync(promoted);
        await intake.AttachAsync(attached, id);

        var suggested = await _db.Articles().SuggestConfidenceAsync(id);

        suggested.Should().Be(new ConfidenceSuggestion(Confidence.High, "2 sources, best A"));
        (await _db.Articles().GetAsync(id))!.Confidence.Should().BeNull("a suggestion is never saved");
    }

    [Fact]
    public async Task OnlyAnFGradedSource_SuggestsLow_ByTheAdministratorsTable()
    {
        var (_, item) = await Report(SourceReliability.F, "https://f.example/rumour");
        var id = await _db.Intake().PromoteAsync(item);

        (await _db.Articles().SuggestConfidenceAsync(id)).Should().Be(new ConfidenceSuggestion(Confidence.Low, "1 source, graded F (can't be judged)"));
        var table = new IntakeOptions { ConfidenceByGrade = ConfidenceTable.Standard.With(SourceReliability.F, Confidence.Moderate).ToString() };
        (await _db.Articles(table).SuggestConfidenceAsync(id))!.Value.Should().Be(Confidence.Moderate, "the table is a setting");
        (await _db.Articles().SuggestConfidenceAsync(await Threat("Written by hand"))).Should().BeNull("an article from no feed has no grade to go on");
    }

    // ---- 02.3: the running order's one-click picker ----

    [Fact]
    public async Task TheRunningOrdersPicker_SetsAMissingConfidence_FromTheCopyThePageShowed_AndNeverOverwritesOne()
    {
        var id = await Threat();
        var brief = await _db.Briefs().GetOrStartAsync(Monday);
        await _db.Briefs().AddArticleAsync(brief.Id, id);
        var shown = (await _db.Articles().GetAsync(id))!.EditVersion;
        ArticleChecks.For((await _db.Articles().GetAsync(id))!).Should().Contain(c => c.Fix == ArticleFix.PickConfidence);

        (await _db.Articles().SetConfidenceAsync(id, shown, brief.Id, Confidence.High)).Should().BeTrue();

        var saved = (await _db.Articles().GetAsync(id))!;
        saved.Confidence.Should().Be(Confidence.High);
        saved.EditVersion.Should().NotBe(shown, "it's a save like any other");
        ArticleChecks.For(saved).Should().NotContain(c => c.Fix == ArticleFix.PickConfidence);
        await FluentActions.Awaiting(() => _db.Articles().SetConfidenceAsync(id, shown, brief.Id, Confidence.Low))
            .Should().ThrowAsync<StaleEditException>("the page's copy is out of date");
        (await _db.Articles().SetConfidenceAsync(id, saved.EditVersion, brief.Id, Confidence.Low)).Should().BeFalse("one already set is left as it is");
        (await _db.Articles().GetAsync(id))!.Confidence.Should().Be(Confidence.High);

        _db.User.Roles = new HashSet<AppRole> { AppRole.Viewer };
        await FluentActions.Awaiting(() => _db.Articles().SetConfidenceAsync(id, saved.EditVersion, brief.Id, Confidence.Low))
            .Should().ThrowAsync<ForbiddenException>();
    }

    // ---- 02.3: what leaves the app (leak tests) ----

    [Fact]
    public async Task TheApiAndTheSharePointCopy_CarryTheConfidence_ButNeverABasisAboveTheirCeiling()
    {
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        var id = await Threat();
        var form = await Form(id);
        form.Confidence = Confidence.High;
        form.ConfidenceBasis = SecretBasis;
        form.ConfidenceBasisTlp = TlpLevel.Amber;
        await _db.Articles().SaveAsync(form);
        var brief = await _db.Briefs().GetOrStartAsync(Monday);
        await _db.Briefs().AddArticleAsync(brief.Id, id);

        var green = (await _db.Api().BriefAsync(Monday, TlpLevel.Green))!;
        var team = (await _db.Api().BriefAsync(Monday, null))!;
        var sharePoint = await _db.Distribution().SharePointAsync(Monday, f => $"img/{f}");
        var publicPreview = await _db.Distribution().PreviewEmailAsync(Monday, Edition.Public, f => $"img/{f}");

        green.Articles.Single().Confidence.Should().Be("High");
        green.Articles.Single().ConfidenceBasis.Should().BeNull();
        JsonSerializer.Serialize(green).Should().NotContain(SecretBasis);
        team.Articles.Single().ConfidenceBasis.Should().Be(SecretBasis);
        sharePoint.Html.Should().Contain("Confidence: High").And.NotContain(SecretBasis);
        publicPreview.Should().Contain("Confidence: High").And.NotContain(SecretBasis);
        (await _db.Distribution().PreviewEmailAsync(Monday, Edition.Team, f => $"img/{f}")).Should().Contain(SecretBasis);
    }
}
