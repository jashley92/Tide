using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Assist;
using Tide.Application.Security;
using Tide.Application.Trends;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>AI drafts of a report section's assessment and a brief's title slide line (ADR 0004): drafted from what's at
/// or under the AI limit and the team edition's ceiling, checked (numbers included) whether a provider answered or the
/// answer was pasted, recorded as drafts, and refused to whoever can't write the text.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ProseAssistTests : IDisposable
{
    private static readonly Period Sep = new(PeriodKind.Month, 2026, 9);

    private readonly TestDb _db = new();

    public ProseAssistTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst };

    public void Dispose() => _db.Dispose();

    private static Article Article(string title, string bluf, TlpLevel tlp) => new() { Title = title, Bluf = bluf, Tlp = tlp, Status = ArticleStatus.Ready };

    private async Task<Guid> Brief(DateOnly day, BriefStatus status, params Article[] articles)
    {
        var b = new Brief { BriefDate = day, Status = status };
        foreach (var a in articles) b.Items.Add(new BriefItem { ArticleId = a.Id, SortOrder = b.Items.Count });
        await using var db = _db.Context();
        db.AddRange(articles);
        db.Add(b);
        await db.SaveChangesAsync();
        return b.Id;
    }

    private async Task<Guid> ThreeArticleBrief(BriefStatus status = BriefStatus.Draft) => await Brief(new DateOnly(2026, 9, 8), status,
        Article("Ivanti flaws chained", "Attackers chained 2 flaws to reach 3 gateways.", TlpLevel.Clear),
        Article("Okta phishing kit", "A kit targets help desks.", TlpLevel.Green),
        Article("Our VPN gap", "We still run the old build.", TlpLevel.Amber));

    [Fact]
    public async Task ATitleLine_IsDraftedFromTheArticlesUnderTheLimit_AndTakesTheHighestOfTheirTlps()
    {
        var brief = await ThreeArticleBrief();
        _db.Ai.Json = """{"line": "Edge devices under fire: patch 3 gateways and 7 more."}""";

        var draft = await _db.ProseAssist().DraftTitleLineAsync(brief);

        var sent = _db.Ai.Asked.Single();
        sent.Input.Should().Contain("Ivanti flaws chained").And.Contain("Okta phishing kit").And.NotContain("Our VPN gap", "AMBER is above the default GREEN limit");
        sent.Input.Should().NotContain("old build");
        draft.Text.Should().Be("Edge devices under fire: patch 3 gateways and 7 more.");
        draft.UnknownNumbers.Should().Equal("7");
        draft.InputTlp.Should().Be(TlpLevel.Green);
        draft.BasedOn.Should().Be("2 articles' titles and bottom lines on the brief (at or under TLP:GREEN)");

        await using var ctx = _db.Context();
        var stored = await ctx.AiDrafts.SingleAsync();
        (stored.Kind, stored.Subject, stored.ArticleId, stored.InputTlp, stored.Provider, stored.PromptVersion)
            .Should().Be((AiDraftKind.TitleLine, brief.ToString(), (Guid?)null, TlpLevel.Green, AiOptions.AzureOpenAI, ProsePrompt.TitleLine.Version));
    }

    // Epic 18.2: a prose draft keeps how many of its numbers the material didn't give; it has no bullets to check.
    [Fact]
    public async Task AProseDraft_KeepsHowManyNumbersWereNotFoundInTheMaterial()
    {
        var brief = await ThreeArticleBrief();
        _db.Ai.Json = """{"line": "Patch 3 gateways now; 7 more and 12 others wait."}""";

        await _db.ProseAssist().DraftTitleLineAsync(brief);

        await using var ctx = _db.Context();
        var stored = await ctx.AiDrafts.SingleAsync();
        (stored.UnknownNumbers, stored.Bullets, stored.UnsupportedBullets, stored.Dropped).Should().Be(((int?)2, (int?)null, (int?)null, (int?)null));
    }

    [Fact]
    public async Task TheTeamEditionsCeiling_CutsToo_WhenItsBelowTheAiLimit()
    {
        var brief = await ThreeArticleBrief();
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        await _db.Settings().SaveAsync(TlpLevel.Clear, TlpLevel.Clear);
        _db.Ai.Json = """{"line": "Ivanti."}""";

        await _db.ProseAssist(new AiOptions { MaxTlp = TlpLevel.Amber }).DraftTitleLineAsync(brief);

        _db.Ai.Asked.Single().Input.Should().Contain("Ivanti").And.NotContain("Okta").And.NotContain("Our VPN gap");
    }

    [Fact]
    public async Task ARedAiLimit_NeverSendsARedArticle_EvenUnderARedTeamCeiling()
    {
        var brief = await Brief(new DateOnly(2026, 9, 9), BriefStatus.Draft,
            Article("Ivanti flaws chained", "Attackers chained 2 flaws.", TlpLevel.AmberStrict),
            Article("Named-recipient brief", "Only for the named readers.", TlpLevel.Red));
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Red);
        _db.Ai.Json = """{"line": "Ivanti."}""";

        var draft = await _db.ProseAssist(new AiOptions { MaxTlp = TlpLevel.Red }).DraftTitleLineAsync(brief);

        _db.Ai.Asked.Single().Input.Should().Contain("Ivanti flaws chained").And.NotContain("Named-recipient").And.NotContain("named readers");
        draft.InputTlp.Should().Be(TlpLevel.AmberStrict);
        draft.BasedOn.Should().EndWith("(at or under TLP:AMBER+STRICT)");
        (await _db.ProseAssist(new AiOptions { MaxTlp = TlpLevel.Red }).TitleLinePromptAsync(brief)).Should().NotContain("Named-recipient");
    }

    [Fact]
    public async Task AMarkingWrittenInABottomLine_CountsAsItDoesInTheEditor()
    {
        // Through the suggestion pipeline (epic 16.4): a GREEN article whose bottom line quotes an AMBER marking.
        var brief = await Brief(new DateOnly(2026, 9, 9), BriefStatus.Draft,
            Article("Vendor advisory", "Per the vendor's TLP:AMBER note, 3 gateways are hit.", TlpLevel.Green));
        _db.Ai.Json = """{"line": "Gateways hit."}""";

        var refused = () => _db.ProseAssist().TitleLinePromptAsync(brief);
        await refused.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("This text is marked TLP:AMBER ('…TLP:AMBER…', line 2 of “Vendor advisory”), above the GREEN ceiling*");
        _db.Ai.Asked.Should().BeEmpty();

        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Amber);
        var draft = await _db.ProseAssist(AmberLimit).DraftTitleLineAsync(brief);
        draft.InputTlp.Should().Be(TlpLevel.Amber, "the line takes the marking, as a used line takes the articles' highest TLP");
    }

    [Fact]
    public async Task WithNoProvider_APromptIsCopied_AndThePastedAnswerIsCheckedTheSameWay()
    {
        var brief = await ThreeArticleBrief();
        _db.Ai.Configured = false;
        var assist = _db.ProseAssist();

        assist.ProviderReady.Should().BeFalse();
        var noProvider = () => assist.DraftTitleLineAsync(brief);
        await noProvider.Should().ThrowAsync<InvalidOperationException>().WithMessage("No AI provider*");

        var prompt = await assist.TitleLinePromptAsync(brief);
        prompt.Should().StartWith(ProsePrompt.TitleLine.Instructions).And.Contain("JSON schema").And.Contain("Ivanti flaws chained").And.NotContain("Our VPN gap");

        var pasted = await assist.TitleLineFromPastedAsync(brief, "```json\n{\"line\": \"12 days of edge exploits\"}\n```");
        pasted.Text.Should().Be("12 days of edge exploits");
        pasted.UnknownNumbers.Should().Equal("12");
        await using var ctx = _db.Context();
        (await ctx.AiDrafts.SingleAsync()).Provider.Should().Be(SuggestionPipeline.Pasted);
        _db.Ai.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task ASentBrief_OrOneWithNothingUnderTheLimit_HasNoLineToSuggest()
    {
        var sent = await ThreeArticleBrief(BriefStatus.Sent);
        var amberOnly = await Brief(new DateOnly(2026, 9, 9), BriefStatus.Draft, Article("Our gap", "Internal.", TlpLevel.Amber));

        var onSent = () => _db.ProseAssist().TitleLinePromptAsync(sent);
        await onSent.Should().ThrowAsync<InvalidOperationException>().WithMessage("*sent*");
        var onAmber = () => _db.ProseAssist().TitleLinePromptAsync(amberOnly);
        await onAmber.Should().ThrowAsync<InvalidOperationException>().WithMessage("No article on this brief is at or under TLP:GREEN*");
    }

    [Fact]
    public async Task AReportAssessment_IsDraftedFromTheSectionsNumbers_AndTheCountedArticlesUnderTheLimit()
    {
        await Brief(new DateOnly(2026, 9, 8), BriefStatus.Sent,
            Article("Ivanti flaws chained", "Exploited at scale.", TlpLevel.Clear),
            Article("Our VPN gap", "We still run the old build.", TlpLevel.Red));
        _db.Ai.Json = """{"assessment": "We briefed 2 articles, up 2 on August; 40% were threats."}""";

        var draft = await _db.ProseAssist(AmberLimit).DraftReportAsync(Sep, "headlines");

        var sent = _db.Ai.Asked.Single();
        sent.SchemaName.Should().Be("tide_report_assessment");
        sent.Input.Should().Contain("Monthly report · September 2026, compared with Aug 2026").And.Contain("Headlines")
            .And.Contain("- Articles briefed: 2 (the period before: 0; change +2)")
            .And.Contain("Ivanti flaws chained").And.NotContain("Our VPN gap").And.NotContain("old build");
        draft.UnknownNumbers.Should().Equal("40");
        draft.InputTlp.Should().Be(TlpLevel.Amber, "the numbers are marked AMBER on the page");
        draft.BasedOn.Should().Be("the Headlines numbers · 1 article's title and bottom line (at or under TLP:AMBER)");

        await using var ctx = _db.Context();
        var stored = await ctx.AiDrafts.SingleAsync();
        (stored.Kind, stored.Subject, stored.Offered).Should().Be((AiDraftKind.ReportAssessment, "2026-09/headlines", 1));
    }

    // The report's numbers are AMBER on the page, so drafting from them needs a limit that allows AMBER.
    private static readonly AiOptions AmberLimit = new() { MaxTlp = TlpLevel.Amber };

    [Fact]
    public async Task AReportSectionAboutActionsOrMetrics_IsDraftedFromItsNumbersAlone()
    {
        await Brief(new DateOnly(2026, 9, 8), BriefStatus.Sent, Article("Ivanti flaws chained", "Exploited at scale.", TlpLevel.Clear));

        var prompt = await _db.ProseAssist(AmberLimit).ReportPromptAsync(Sep, "outcomes");

        prompt.Should().Contain("Overdue at period end: 0").And.NotContain("ARTICLES:").And.NotContain("Ivanti");
        var bad = () => _db.ProseAssist(AmberLimit).ReportPromptAsync(Sep, "nonsense");
        await bad.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ReportNumbersMarkedAboveTheLimit_AreNeverSent_ByTheProviderOrACopiedPrompt_AndTheControlSaysWhy()
    {
        await Brief(new DateOnly(2026, 9, 8), BriefStatus.Sent, Article("Ivanti flaws chained", "Exploited at scale.", TlpLevel.Clear));
        var assist = _db.ProseAssist();   // the default limit, GREEN: below the numbers' AMBER

        var why = await assist.ReportBlockedAsync();
        why.Should().Be("The report's numbers are marked TLP:AMBER, above the AI limit (TLP:GREEN), so nothing from the report is sent. "
            + "An administrator can raise the limit (Ai:MaxTlp).");
        var draft = () => assist.DraftReportAsync(Sep, "headlines");
        (await draft.Should().ThrowAsync<InvalidOperationException>()).WithMessage(why);
        var copy = () => assist.ReportPromptAsync(Sep, "outcomes");
        await copy.Should().ThrowAsync<InvalidOperationException>();
        var pasted = () => assist.ReportFromPastedAsync(Sep, "headlines", """{"assessment": "Quiet."}""");
        await pasted.Should().ThrowAsync<InvalidOperationException>();
        _db.Ai.Asked.Should().BeEmpty();
        await using (var ctx = _db.Context())
            (await ctx.AiDrafts.CountAsync()).Should().Be(0);

        // The team edition's ceiling below AMBER blocks it too, whatever the AI limit.
        _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };
        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Green);
        (await _db.ProseAssist(AmberLimit).ReportBlockedAsync()).Should().Contain("above the team edition's ceiling (TLP:GREEN)");
        (await _db.ProseAssist(new AiOptions { MaxTlp = TlpLevel.Red }).ReportBlockedAsync()).Should().NotBeNull();

        await _db.Settings().SaveAsync(TlpLevel.Green, TlpLevel.Amber);
        (await _db.ProseAssist(AmberLimit).ReportBlockedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Decisions_AreCounted_AndOnlyWhoeverCanWriteTheTextMayDraftIt()
    {
        var brief = await ThreeArticleBrief();
        _db.Ai.Json = """{"line": "Edge devices under fire."}""";
        var draft = await _db.ProseAssist().DraftTitleLineAsync(brief);
        await _db.ProseAssist().RecordAsync(draft.DraftId, accepted: true);
        await using (var ctx = _db.Context())
            ((await ctx.AiDrafts.SingleAsync()).Accepted).Should().Be(1);

        _db.User.Roles = new HashSet<AppRole> { AppRole.Manager };
        var line = () => _db.ProseAssist().TitleLinePromptAsync(brief);
        await line.Should().ThrowAsync<ForbiddenException>();
        var report = () => _db.ProseAssist().ReportPromptAsync(Sep, "headlines");
        await report.Should().ThrowAsync<ForbiddenException>("a manager reads the report and doesn't write it");
        var record = () => _db.ProseAssist().RecordAsync(draft.DraftId, accepted: false);
        await record.Should().ThrowAsync<ForbiddenException>();
    }
}
