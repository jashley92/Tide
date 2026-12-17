using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Assist;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// The one route to the AI provider (ADR 0004, epic 16.4): a feature supplies its material cut to the TLP cap, a versioned
/// prompt and schema, a deterministic check and a kind, and gets the TLP guard (RED, the ceiling, markings), the provider
/// call, "Copy a prompt", a pasted answer and the record for free.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public class SuggestionPipelineTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static readonly AssistRequest Request = new("Say something.", "MATERIAL: the material", "tide_test", """{"type":"object"}""");

    // A feature that's never been seen before: its check keeps the answer's length, and offers 2 suggestions.
    private static SuggestionSpec<int> Spec(TlpLevel tlp = TlpLevel.Green, params MarkedText[] material) =>
        new(AiDraftKind.TitleLine, Request, 7, json => new(json.Length, 2), tlp, "the test material") { Subject = "probe", Material = material };

    [Fact]
    public async Task ANewFeature_GetsTheProviderCall_TheCheck_AndTheRecord()
    {
        _db.Ai.Json = """{"x":1}""";

        var recorded = await _db.Pipeline().AskAsync(Spec(), default);

        _db.Ai.Asked.Should().Equal(Request);
        recorded.Value.Should().Be(7, "the feature's check saw the answer");
        recorded.Model.Should().Be("fake-model");
        recorded.InputTlp.Should().Be(TlpLevel.Green);
        await using var ctx = _db.Context();
        var draft = await ctx.AiDrafts.SingleAsync();
        draft.Id.Should().Be(recorded.DraftId);
        (draft.Kind, draft.Subject, draft.PromptVersion, draft.Offered, draft.Suggestions, draft.BasedOn, draft.Provider)
            .Should().Be((AiDraftKind.TitleLine, "probe", 7, 2, "7", "the test material", AiOptions.AzureOpenAI));
        draft.InputHash.Should().Be(SuggestionPipeline.Hash(Request.Instructions + Request.Input));
    }

    [Fact]
    public async Task APastedAnswer_IsCheckedAndRecordedTheSameWay_AgainstTheCopiedPrompt()
    {
        var pipeline = _db.Pipeline();
        var prompt = pipeline.Prompt(Spec());
        prompt.Should().StartWith(Request.Instructions).And.Contain(Request.Schema).And.EndWith(Request.Input);

        var recorded = await pipeline.PastedAsync(Spec(), "12345", default);

        recorded.Value.Should().Be(5);
        recorded.Model.Should().BeEmpty();
        _db.Ai.Asked.Should().BeEmpty();
        await using var ctx = _db.Context();
        var draft = await ctx.AiDrafts.SingleAsync();
        (draft.Provider, draft.InputHash).Should().Be((SuggestionPipeline.Pasted, SuggestionPipeline.Hash(prompt)));
        await FluentActions.Awaiting(() => pipeline.PastedAsync(Spec(), " ", default)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task TheCheckResults_AreRecordedOnTheDraft_ByEitherRoute()
    {
        _db.Ai.Json = """{"x":1}""";
        var counted = Spec() with { Check = json => new(json.Length, 2) { Counts = new(Bullets: 6, UnsupportedBullets: 2, Dropped: 1) } };
        var pipeline = _db.Pipeline();

        await pipeline.AskAsync(counted, default);
        await pipeline.PastedAsync(counted, "12345", default);
        await pipeline.AskAsync(Spec(), default);

        await using var ctx = _db.Context();
        var counts = await ctx.AiDrafts.Select(d => new { d.Provider, d.Bullets, d.UnsupportedBullets, d.Dropped, d.UnknownNumbers }).ToListAsync();
        counts.Count(c => (c.Bullets, c.UnsupportedBullets, c.Dropped, c.UnknownNumbers) == (6, 2, 1, null)).Should().Be(2, "both routes record through one place");
        counts.Should().ContainSingle(c => c.Bullets == null && c.Dropped == null, "a check that counts nothing leaves them null");
    }

    [Theory]
    [InlineData(TlpLevel.Red, TlpLevel.Red, "TLP:RED is never sent to a model")]
    [InlineData(TlpLevel.Amber, TlpLevel.Green, "above the GREEN ceiling")]
    public async Task AboveTheCeiling_OrRed_NothingIsSent_CopiedOrRecorded(TlpLevel tlp, TlpLevel max, string why)
    {
        var pipeline = _db.Pipeline(new AiOptions { MaxTlp = max });

        await FluentActions.Awaiting(() => pipeline.AskAsync(Spec(tlp), default)).Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{why}*");
        FluentActions.Invoking(() => pipeline.Prompt(Spec(tlp))).Should().Throw<InvalidOperationException>().WithMessage($"*{why}*");
        await FluentActions.Awaiting(() => pipeline.PastedAsync(Spec(tlp), "{}", default)).Should().ThrowAsync<InvalidOperationException>();

        _db.Ai.Asked.Should().BeEmpty();
        await using var ctx = _db.Context();
        (await ctx.AiDrafts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public void AFeaturesOwnCap_HoldsBelowTheAiLimit()
    {
        var pipeline = _db.Pipeline(new AiOptions { MaxTlp = TlpLevel.Amber });

        FluentActions.Invoking(() => pipeline.Prompt(Spec(TlpLevel.Amber) with { Cap = TlpLevel.Green }))
            .Should().Throw<InvalidOperationException>().WithMessage("*above the GREEN ceiling*");
        pipeline.Prompt(Spec(TlpLevel.Amber)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task AMarkingInTheMaterial_AboveTheCeiling_IsRefusedAndQuoted_WithinIt_RaisesTheRecordedTlp()
    {
        var marked = new MarkedText("Vendor note\nTLP: AMBER", " of the vendor note");

        FluentActions.Invoking(() => _db.Pipeline().Prompt(Spec(TlpLevel.Clear, marked)))
            .Should().Throw<InvalidOperationException>().WithMessage("This text is marked TLP:AMBER ('…TLP: AMBER…', line 2 of the vendor note), above the GREEN ceiling*");
        _db.Ai.Asked.Should().BeEmpty();

        var recorded = await _db.Pipeline(new AiOptions { MaxTlp = TlpLevel.Amber }).AskAsync(Spec(TlpLevel.Clear, new("plain", ""), marked), default);
        recorded.InputTlp.Should().Be(TlpLevel.Amber);
        await using var ctx = _db.Context();
        (await ctx.AiDrafts.SingleAsync()).InputTlp.Should().Be(TlpLevel.Amber);
    }

    [Fact]
    public async Task WithNoProvider_OnlyThePromptIsGiven()
    {
        _db.Ai.Configured = false;
        var pipeline = _db.Pipeline();

        await FluentActions.Awaiting(() => pipeline.AskAsync(Spec(), default)).Should().ThrowAsync<InvalidOperationException>().WithMessage(SuggestionPipeline.NoProvider);
        pipeline.Prompt(Spec()).Should().NotBeEmpty();
        _db.Ai.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData(TlpLevel.Clear, true, true)]
    [InlineData(TlpLevel.Green, true, false)]
    [InlineData(TlpLevel.Clear, false, false)]
    public async Task TheWebLookup_IsAskedOnlyForClear_WithGroundingOn(TlpLevel tlp, bool grounding, bool asked)
    {
        _db.Ai.Found = "text";

        var found = await _db.Pipeline(new AiOptions { WebGrounding = grounding }).FindArticleAsync("https://news.example.com/a", "A", tlp, default);

        (found is not null).Should().Be(asked);
        _db.Ai.LookedUp.Should().HaveCount(asked ? 1 : 0);
    }
}
