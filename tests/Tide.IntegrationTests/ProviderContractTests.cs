using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Assist;
using Tide.Application.Intake;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Assist;

namespace Tide.IntegrationTests;

/// <summary>
/// Epic 17.3: one contract every AI provider passes. Each implementation of <see cref="IThreatIntelAssistant"/> is run,
/// through its real request and answer handling, against a fake endpoint that answers with the same draft, and must give
/// the same checked suggestions as <see cref="FakeAssistant"/> does, recorded under its own name; a failure is said, not
/// thrown. A provider added without a case here fails <see cref="EveryProvider_HasAContractCase"/>.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public sealed class ProviderContractTests : IAsyncDisposable
{
    private readonly TestDb _db = new();
    private readonly FakeChatServer _chat = new();

    public ProviderContractTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public async ValueTask DisposeAsync()
    {
        await _chat.DisposeAsync();
        _db.Dispose();
    }

    private const string Link = "https://news.example.com/ivanti-flaws";

    // The draft every provider's endpoint answers with: some of it passes the checks, some doesn't.
    private const string Draft = """
        { "bottomLine": "Attackers chain two Ivanti flaws.", "bullets": ["Exploited since Oct 24."], "whyItMatters": "", "recommendedActions": "- Patch",
          "techniques": [{ "id": "T1190", "reason": "VPN" }, { "id": "T0000", "reason": "no" }], "tags": ["Edge devices"],
          "indicators": [{ "type": "IpAddress", "value": "185.220.101[.]47" }], "cves": ["CVE-2026-1281"] }
        """;

    /// <summary>Each provider, by its class's name, answering <c>answer</c> (or failing with <c>status</c>) from a fake endpoint.</summary>
    private static readonly Dictionary<string, Func<ProviderContractTests, string, HttpStatusCode, IThreatIntelAssistant>> Cases = new()
    {
        [nameof(AzureOpenAiAssistant)] = (_, answer, status) => new AzureOpenAiAssistant(
            new StaticOptionsMonitor<AiOptions>(new AiOptions
            {
                Provider = AiOptions.AzureOpenAI,
                Providers = { Azure = { Endpoint = "https://contoso.openai.azure.com", Deployment = "gpt-test", ApiKey = "k" } },
            }),
            NullLogger<AzureOpenAiAssistant>.Instance,
            new Answering(status, JsonSerializer.Serialize(new
            {
                status = "completed",
                output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = answer } } } },
            }))),
        [nameof(LocalModelAssistant)] = (t, answer, status) =>
        {
            (t._chat.Content, t._chat.Status) = (answer, (int)status);
            return new LocalModelAssistant(new StaticOptionsMonitor<AiOptions>(new AiOptions
            {
                Provider = AiOptions.Local,
                Providers = { Local = { BaseUrl = t._chat.BaseUrl, Model = "qwen-test" } },
            }), NullLogger<LocalModelAssistant>.Instance);
        },
    };

    public static TheoryData<string> Providers() => [.. Cases.Keys];

    [Fact]
    public void EveryProvider_HasAContractCase()
    {
        var implementations = typeof(AzureOpenAiAssistant).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IThreatIntelAssistant).IsAssignableFrom(t))
            .Select(t => t.Name);

        Cases.Keys.Should().BeEquivalentTo(implementations, "a provider can't skip the contract: add its case here");
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EachProvider_GivesTheSameCheckedDraft_AsTheReferenceFake_RecordedUnderItsOwnName(string provider)
    {
        var (article, form) = await Article();
        _db.Ai.Json = Draft;
        var reference = await _db.Assist().DraftAsync(article, form, "Pasted text naming 185.220.101.47.", null);

        var ai = Cases[provider](this, Draft, HttpStatusCode.OK);
        var draft = await _db.Assist(provider: ai).DraftAsync(article, form, "Pasted text naming 185.220.101.47.", null);

        JsonSerializer.Serialize(draft.Suggestions).Should().Be(JsonSerializer.Serialize(reference.Suggestions));
        draft.Suggestions.Bluf.Should().Be("Attackers chain two Ivanti flaws.");
        draft.Suggestions.DroppedTechniques.Should().Be(1, "the same deterministic check ran");
        draft.Model.Should().Be(ai.Model).And.NotBeEmpty();
        draft.SentTo.Should().StartWith($"Sent to {ai.Name} (");
        await using var ctx = _db.Context();
        var stored = await ctx.AiDrafts.Where(d => d.Id == draft.DraftId).SingleAsync();
        (stored.Provider, stored.Model, stored.Offered).Should().Be((ai.Provider, ai.Model, (await ctx.AiDrafts.SingleAsync(d => d.Id == reference.DraftId)).Offered));
        ((IDisposable)ai).Dispose();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EachProvider_SaysAFailure_NeverThrows_AndNothingIsRecorded(string provider)
    {
        var (article, form) = await Article();
        var ai = Cases[provider](this, Draft, HttpStatusCode.InternalServerError);

        (await ai.AnswerAsync(new AssistRequest("i", "m", "s", "{}"))).Should().Match<AssistAnswer>(a => a.Json == null && a.Error!.Contains("HTTP 500"));
        await FluentActions.Awaiting(() => _db.Assist(provider: ai).DraftAsync(article, form, "Text.", null)).Should().ThrowAsync<InvalidOperationException>();
        await using var ctx = _db.Context();
        (await ctx.AiDrafts.CountAsync()).Should().Be(0);
        ((IDisposable)ai).Dispose();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EachProvider_SendsNoWebLookup_UnlessItHasWebSearch(string provider)
    {
        var ai = Cases[provider](this, "The article.", HttpStatusCode.OK);
        var found = await ai.FindArticleAsync(Link, "Ivanti");

        if (!ai.SearchesWeb)
        {
            found.Text.Should().BeNull();
            _chat.Requests.Should().BeEmpty();
        }
        else found.Error.Should().NotBeNull("the fake cites nothing, so nothing is taken");
        ((IDisposable)ai).Dispose();
    }

    private async Task<(Guid, ArticleForm)> Article()
    {
        var category = await _db.Scorecard().AddCategoryAsync("Threats", null);
        await _db.Scorecard().AddTagAsync(category, "Edge devices", null);
        var source = await _db.Intake().SaveSourceAsync(new SourceForm { Name = "News", Url = "https://news.example.com/feed.xml", PollMinutes = 30 });
        var article = await _db.Articles().CreateAsync("Ivanti flaws chained", "News", Link, TlpLevel.Clear);
        await using (var ctx = _db.Context())
        {
            ctx.FeedItems.Add(new FeedItem
            {
                SourceId = source, Title = "Ivanti flaws chained", Url = Link, UrlHash = "h", ArticleId = article, Excerpt = "Two Ivanti flaws are being chained.",
                FetchedAtUtc = DateTimeOffset.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }
        return (article, ArticleForm.From((await _db.Articles().GetAsync(article))!));
    }

    private sealed class Answering(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
