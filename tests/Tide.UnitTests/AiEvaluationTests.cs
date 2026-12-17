using System.Text.Json;
using AwesomeAssertions;
using Tide.Application.Assist;
using Tide.Domain.Enums;

namespace Tide.UnitTests;

/// <summary>
/// The offline evaluation set (epic 18.3): a fixed set of TLP:CLEAR articles with approved bullets, and the scoring of a
/// provider's drafts of them through the same prompt and checks the editor uses. No test here calls a real model: the
/// provider is a fake that answers from what it's given.
/// </summary>
public class AiEvaluationTests
{
    private static EvaluationSet TheSet => AiEvaluationRun.ReadTheSet();

    [Fact]
    public void TheSet_HasAboutThirtyClearArticles_EachWithApprovedBullets_AndNothingMarkedAboveClear()
    {
        var set = TheSet;
        set.Cases.Count.Should().BeInRange(28, 40);
        set.Cases.Select(c => c.Id).Should().OnlyHaveUniqueItems();
        set.Cases.Should().OnlyContain(c => c.Tlp == TlpLevel.Clear && c.Approved.Count >= 3 && c.Text.Length > 200);
        set.Cases.Should().OnlyContain(c => EvaluationSet.AboveClear(c) == null);
        set.Tags.Should().NotBeEmpty();
        set.TagsAboveClear().Should().BeNull();
    }

    [Theory]
    [InlineData("TLP:AMBER blog", "Ransomware")]
    [InlineData("A blog", "TLP:RED Ransomware")]
    public void AMarkingAboveClear_InTheSourceOrTheTags_IsRefusedToo(string source, string tag)
    {
        var json = JsonSerializer.Serialize(new
        {
            version = 1, tags = new[] { tag },
            cases = new[] { new { id = "x", title = "A report", source, tlp = "CLEAR", text = new string('a', 300), approved = new[] { "a", "b", "c" } } },
        });

        FluentActions.Invoking(() => EvaluationSet.Parse(json)).Should().Throw<ArgumentException>().WithMessage("*CLEAR only*");
    }

    [Fact]
    public async Task ACaseWithNoApprovedBullets_ScoresZero_RatherThanThrowing()
    {
        var set = new EvaluationSet(["Ransomware"], [TheSet.Cases[0] with { Approved = [] }]);

        var result = await AiEvaluation.RunAsync(new EchoingAssistant(TheSet, misquote: false), set);

        result.Cases.Single().Should().Match<CaseResult>(c => c.Error == null && c.Overlap == 0 && c.Matched == 0);
    }

    [Theory]
    [InlineData("GREEN", "TLP:CLEAR")]
    [InlineData("CLEAR", "TLP:AMBER")]
    public void ACaseAboveClear_IsRefused_ByItsTlpOrAMarkingInItsText(string tlp, string marking)
    {
        var json = JsonSerializer.Serialize(new
        {
            version = 1, tags = new[] { "Ransomware" },
            cases = new[] { new { id = "x", title = "A report", source = "A blog", tlp, text = marking + "\n" + new string('a', 300), approved = new[] { "a", "b", "c" } } },
        });

        FluentActions.Invoking(() => EvaluationSet.Parse(json)).Should().Throw<ArgumentException>().WithMessage("*x*CLEAR*");
    }

    [Fact]
    public async Task AProviderThatDraftsTheApprovedBullets_QuotingItsSource_ScoresFull()
    {
        var set = TheSet;
        var ai = new EchoingAssistant(set, misquote: false);

        var result = await AiEvaluation.RunAsync(ai, set);

        result.Provider.Should().Be("Fake");
        result.PromptVersion.Should().Be(DraftPrompt.Version);
        ai.Asked.Should().HaveCount(set.Cases.Count);
        ai.Asked.Should().OnlyContain(r => r.Instructions == DraftPrompt.Instructions, "the editor's own prompt is scored");
        (result.Answered, result.Failed).Should().Be((set.Cases.Count, 0));
        result.QuotePassRate.Should().Be(100);
        result.Dropped.Should().Be(set.Cases.Count, "each answer suggests one technique that isn't in the catalog");
        result.ApprovedCovered.Should().Be(100);
        result.MeanOverlap.Should().Be(100);
    }

    [Fact]
    public async Task Misquotes_FailedAnswers_AndOtherWords_AreCountedAgainstIt()
    {
        var set = TheSet;
        var ai = new EchoingAssistant(set, misquote: true) { FailFirst = true };

        var result = await AiEvaluation.RunAsync(ai, set);

        (result.Answered, result.Failed).Should().Be((set.Cases.Count - 1, 1));
        result.Cases[0].Error.Should().Be("The provider failed.");
        result.QuotePassRate.Should().Be(0, "every quote is reworded");
        result.ApprovedCovered.Should().BeLessThan(100);
        result.ToMarkdown().Should().Contain("| Quote check passed | 0% |").And.Contain("Fake").And.Contain(set.Cases[0].Id);
    }

    [Fact]
    public void Overlap_IsTheShareOfTheApprovedBulletsWordsTheSuggestionHas()
    {
        AiEvaluation.Overlap("The vendor patched the gateway flaw on Tuesday", "Fabrikam patched its gateway flaw Tuesday").Should().BeApproximately(0.8, 0.001);
        AiEvaluation.Overlap("Patch now", "Something else entirely").Should().Be(0);
    }

    [Theory]
    [InlineData("CI", "true", "Development")]
    [InlineData("GITHUB_ACTIONS", "true", "Development")]
    [InlineData("TF_BUILD", "True", "Development")]
    [InlineData(null, null, "Production")]
    [InlineData(null, null, "Staging")]
    [InlineData(null, null, null)]
    public void TheRun_IsRefused_InCi_OrWhereTheEnvironmentIsntDevelopment(string? ci, string? value, string? environment)
    {
        var env = new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = environment };
        if (ci is not null) env[ci] = value;

        AiEvaluation.Refusal(n => env.GetValueOrDefault(n)).Should().NotBeNull();
    }

    [Fact]
    public void TheRun_IsAllowed_OnADevelopersMachine()
    {
        var env = new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Development", ["CI"] = "false" };
        AiEvaluation.Refusal(n => env.GetValueOrDefault(n)).Should().BeNull();
    }

    /// <summary>
    /// Answers each article's prompt with its approved bullets, each citing source 1 and quoting the article's first
    /// sentence (reworded when <c>misquote</c>), and one technique that isn't in the catalog.
    /// </summary>
    private sealed class EchoingAssistant(EvaluationSet set, bool misquote) : IThreatIntelAssistant
    {
        public string Provider => "Fake";
        public string Model => "echo";
        public bool Configured => true;
        public bool SearchesWeb => false;
        public string Name => "Echo";
        public bool OnOurNetwork => true;
        public TlpLevel? MaxTlp => null;
        public bool FailFirst { get; init; }
        public List<AssistRequest> Asked { get; } = [];

        public Task<AssistAnswer> AnswerAsync(AssistRequest request, CancellationToken ct = default)
        {
            Asked.Add(request);
            if (FailFirst && Asked.Count == 1) return Task.FromResult(new AssistAnswer(null, "The provider failed."));
            var c = set.Cases.Single(x => request.Input.Split('\n')[0].TrimEnd('\r') == "TITLE: " + x.Title);
            var first = c.Text.Split('\n').First(l => l.Length > 40).Split(". ")[0];
            var quote = misquote ? "Reworded: " + first : first;
            var bullets = c.Approved.Select(b => new { text = misquote ? "Something else was said about it." : b, sources = new[] { 1 }, quote });
            return Task.FromResult(new AssistAnswer(JsonSerializer.Serialize(new { bottomLine = c.Title, bullets, techniques = new[] { new { id = "T0000", reason = "none" } } })));
        }

        public Task<FoundArticle> FindArticleAsync(string url, string? title, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
