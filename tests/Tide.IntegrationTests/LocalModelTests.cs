using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tide.Application.Assist;
using Tide.Domain.Enums;
using Tide.Infrastructure.Assist;

namespace Tide.IntegrationTests;

/// <summary>
/// Epic 17.1: an OpenAI-compatible provider of our own (<c>Ai:Providers:Local</c>), tested against an in-process fake
/// server on loopback (no model or GPU needed), through the real handler and the outbound address rule.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public sealed class LocalModelTests : IAsyncDisposable
{
    private readonly FakeChatServer _server = new();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private AiOptions Options(Action<LocalModelSettings>? change = null)
    {
        var o = new AiOptions { Provider = AiOptions.Local, Providers = { Local = { BaseUrl = _server.BaseUrl, Model = "qwen-test", ApiKey = "local-key" } } };
        change?.Invoke(o.Providers.Local);
        return o;
    }

    private static LocalModelAssistant Assistant(AiOptions options)
    {
        var monitor = new StaticOptionsMonitor<AiOptions>(options);
        return new LocalModelAssistant(monitor, NullLogger<LocalModelAssistant>.Instance);
    }

    private static readonly AssistRequest Request = new("Do it.", "Material.", "tide_article_draft", DraftPrompt.Schema);

    [Fact]
    public async Task ADraft_IsOneChatCompletionsRequest_WithAStrictSchema_TheKeyAsABearer_AndNoTools()
    {
        _server.Content = """{"bottomLine":"x"}""";
        using var local = Assistant(Options());

        var answer = await local.AnswerAsync(Request);

        answer.Should().Be(new AssistAnswer("""{"bottomLine":"x"}"""));
        var sent = _server.Requests.Single();
        (sent.Method, sent.Path, sent.Headers["Authorization"]).Should().Be(("POST", "/v1/chat/completions", "Bearer local-key"));
        var json = JsonNode.Parse(sent.Body)!;
        ((string?)json["model"], (string?)json["messages"]![0]!["content"], (string?)json["messages"]![1]!["content"]).Should().Be(("qwen-test", "Do it.", "Material."));
        ((string?)json["response_format"]!["type"], (bool?)json["response_format"]!["json_schema"]!["strict"]).Should().Be(("json_schema", true));
        json["tools"].Should().BeNull("a draft can't reach the web");
        (local.Provider, local.Model, local.Configured, local.SearchesWeb).Should().Be((AiOptions.Local, "qwen-test", true, false));
    }

    [Fact]
    public async Task ItHasNoWebSearch_SoFindingAnArticle_SendsNothing()
    {
        using var local = Assistant(Options());

        (await local.FindArticleAsync("https://news.example.com/a", "A")).Text.Should().BeNull();
        _server.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://gpu01.corp.example:11434/v1", false, "*plain http to gpu01.corp.example*InternalHosts*")]
    [InlineData("http://gpu01.corp.example:11434/v1", true, null)]
    [InlineData("http://localhost:11434/v1", false, null)]
    [InlineData("https://models.example.com/v1", false, null)]
    [InlineData("ftp://gpu01/v1", false, "*isn't an http or https address*")]
    public void PlainHttp_IsAllowedOnlyToThisMachine_OrAListedInternalHost(string baseUrl, bool listed, string? problem)
    {
        var o = Options(l =>
        {
            l.BaseUrl = baseUrl;
            if (listed) l.InternalHosts = ["GPU01.corp.example"];
        });

        if (problem is null) o.Providers.Local.Problem.Should().BeNull();
        else o.Providers.Local.Problem.Should().Match(problem);
        o.LocalConfigured.Should().Be(problem is null);
        Assistant(o).Configured.Should().Be(problem is null);
    }

    [Fact]
    public void AnUnusableLocalModel_IsNotConfigured_AndDiagnosticsSaysWhy()
    {
        var o = Options(l => l.BaseUrl = "http://gpu01.corp.example/v1");

        var item = Tide.Web.Services.SystemDiagnostics.AiChecks(o).Single();

        (item.Label, item.Level).Should().Be(("Local model", Tide.Web.Services.CheckLevel.Attention));
        item.Detail.Should().Contain("neither this machine nor listed in Ai:Providers:Local:InternalHosts").And.EndWith("It isn't used until that's fixed.");
    }

    [Theory]
    [InlineData("http://localhost:1/v1", new string[0], "127.0.0.1", null)]
    [InlineData("http://gpu01.corp.example/v1", new string[0], "127.0.0.1", "a loopback address")]
    [InlineData("http://gpu01.corp.example/v1", new string[0], "10.1.2.3", "a private address")]
    [InlineData("http://gpu01.corp.example/v1", new[] { "gpu01.corp.example" }, "10.1.2.3", null)]
    [InlineData("http://gpu01.corp.example/v1", new[] { "gpu01.corp.example" }, "169.254.169.254", "a link-local address")]
    [InlineData("http://localhost:1/v1", new string[0], "10.1.2.3", "a private address")]
    public void TheAddressRule_IsTheOutboundOne_ExceptForTheConfiguredHost(string baseUrl, string[] listed, string address, string? refused) =>
        LocalModelAssistant.Refusal(new LocalModelSettings { BaseUrl = baseUrl, InternalHosts = listed })(IPAddress.Parse(address)).Should().Be(refused);

    [Fact]
    public async Task AHostThatDoesntAnswer_SaysCopyAPrompt_AndNothingIsRecorded()
    {
        using var db = new TestDb();
        using var local = new LocalModelAssistant(new StaticOptionsMonitor<AiOptions>(Options()), NullLogger<LocalModelAssistant>.Instance, new TimingOut());
        var pipeline = new SuggestionPipeline(db, [local], new StaticOptionsMonitor<AiOptions>(Options()));
        var spec = new SuggestionSpec<int>(AiDraftKind.TitleLine, Request, 1, json => new(json.Length, 1), TlpLevel.Green, "probe") { Subject = "probe" };

        await FluentActions.Awaiting(() => pipeline.AskAsync(spec, default)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The local model didn't answer; copy a prompt instead.");
        await using var ctx = db.Context();
        (await ctx.AiDrafts.CountAsync()).Should().Be(0);
    }

    // As HttpClient reports its time running out.
    private sealed class TimingOut : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
    }

    [Theory]
    [InlineData("""{"choices":[{"finish_reason":"length","message":{"content":"{\"bott"}}]}""", "*stopped before finishing*")]
    [InlineData("""{"choices":[{"finish_reason":"stop","message":{"content":null,"refusal":"No."}}]}""", "The model declined to answer: No.")]
    [InlineData("""{"choices":[]}""", "*had no text*")]
    public void AnAnswerWithoutText_SaysWhy(string body, string error)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        LocalModelAssistant.Answer(doc.RootElement).Error.Should().Match(error);
    }

    [Fact]
    public async Task AFailure_IsSaid_NotThrown()
    {
        _server.Status = 401;
        using var local = Assistant(Options());

        (await local.AnswerAsync(Request)).Error.Should().Be("The local model refused the key (Ai:Providers:Local:ApiKey).");
    }

    [Fact]
    public void TheSettings_BindFromConfiguration_AndAzuresOldKeys_AreReadWhereTheNewOnesAreBlank()
    {
        var o = Bind(new()
        {
            ["Ai:Provider"] = "Local",
            ["Ai:Endpoint"] = "https://old.openai.azure.com",
            ["Ai:Deployment"] = "old-deployment",
            ["Ai:ApiKey"] = "old-key",
            ["Ai:Providers:Azure:Deployment"] = "new-deployment",
            ["Ai:Providers:Local:BaseUrl"] = "http://gpu01:11434/v1",
            ["Ai:Providers:Local:Model"] = "qwen",
            ["Ai:Providers:Local:InternalHosts:0"] = "gpu01",
        });

        (o.AzureEndpoint, o.AzureDeployment, o.AzureApiKey, o.AzureConfigured).Should().Be(("https://old.openai.azure.com", "new-deployment", "old-key", true));
        (o.LocalConfigured, o.Providers.Local.Internal).Should().Be((true, true));
        Bind(new() { ["Ai:Providers:Local:BaseUrl"] = "http://localhost/v1", ["Ai:Providers:Local:Model"] = "qwen" }).LocalConfigured
            .Should().BeFalse("nothing is called until Ai:Provider names a provider");
    }

    private static AiOptions Bind(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var sp = new ServiceCollection().Configure<AiOptions>(config.GetSection("Ai")).BuildServiceProvider();
        return sp.GetRequiredService<IOptions<AiOptions>>().Value;
    }

    [Fact]
    public async Task ThePreferredProvider_Answers_AndAnotherSetUp_AnswersWhenItIsnt()
    {
        using var db = new TestDb();
        var azure = new FakeAssistant { Json = "\"azure\"" };
        var local = new FakeAssistant { Provider = AiOptions.Local, Json = "\"local\"", SearchesWeb = false };
        var spec = new SuggestionSpec<string>(AiDraftKind.TitleLine, Request, 1, json => new(json, 1), TlpLevel.Green, "probe") { Subject = "probe" };
        SuggestionPipeline Pipeline(string preferred) => new(db, [azure, local], new StaticOptionsMonitor<AiOptions>(new AiOptions { Provider = preferred }));

        (await Pipeline(AiOptions.Local).AskAsync(spec, default)).Value.Should().Be("\"local\"");
        (await Pipeline(AiOptions.AzureOpenAI).AskAsync(spec, default)).Value.Should().Be("\"azure\"");
        local.Configured = false;
        (await Pipeline(AiOptions.Local).AskAsync(spec, default)).Value.Should().Be("\"azure\"");

        local.Configured = true;
        azure.Found = "The article.";
        var grounded = new AiOptions { Provider = AiOptions.Local, WebGrounding = true };
        (await new SuggestionPipeline(db, [azure, local], new StaticOptionsMonitor<AiOptions>(grounded)).FindArticleAsync("https://x.example/a", null, TlpLevel.Clear, default))!
            .Text.Should().Be("The article.", "only a provider with web search looks an article up");
        await using var ctx = db.Context();
        (await ctx.AiDrafts.Select(d => d.Provider).ToListAsync()).Should().BeEquivalentTo([AiOptions.Local, AiOptions.AzureOpenAI, AiOptions.AzureOpenAI]);
    }

    // --- 17.4: the host's health line -------------------------------------------------------------------------------

    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACheck_ListsTheServersModels_AndDiagnosticsShowsItsLastAnswerAndModel()
    {
        var health = new AiHostHealth();
        var o = Options();
        using var local = new LocalModelAssistant(new StaticOptionsMonitor<AiOptions>(o), NullLogger<LocalModelAssistant>.Instance, health, new TestClock(Noon));

        await local.ProbeAsync();

        var sent = _server.Requests.Single();
        (sent.Method, sent.Path, sent.Headers["Authorization"]).Should().Be(("GET", "/v1/models", "Bearer local-key"));
        health.Current.Should().BeEquivalentTo(new AiHostHealth.State(Noon, ["qwen-test"], 0, null));
        Tide.Web.Services.SystemDiagnostics.AiChecks(o, health.Current).Last().Should().Be(new Tide.Web.Services.HealthItem(
            "Local model host", Tide.Web.Services.CheckLevel.Ok, "Local (127.0.0.1) last answered 2026-12-10 12:00 UTC; model qwen-test.") { Part = Tide.Web.Services.HealthPart.Ai });
    }

    [Fact]
    public async Task ThreeFailedChecks_AndTheHostIsUnreachable_UntilItAnswersAgain()
    {
        var health = new AiHostHealth();
        var o = Options();
        using var local = new LocalModelAssistant(new StaticOptionsMonitor<AiOptions>(o), NullLogger<LocalModelAssistant>.Instance, health, new TestClock(Noon));
        _server.Status = 503;

        await local.ProbeAsync();
        await local.ProbeAsync();
        Tide.Web.Services.SystemDiagnostics.LocalHostCheck(o.Providers.Local, health.Current).Level.Should().Be(Tide.Web.Services.CheckLevel.Info, "two failures aren't enough");
        await local.ProbeAsync();

        var item = Tide.Web.Services.SystemDiagnostics.LocalHostCheck(o.Providers.Local, health.Current);
        item.Level.Should().Be(Tide.Web.Services.CheckLevel.Problem);
        item.Detail.Should().Be("Local (127.0.0.1) is unreachable: it answered HTTP 503 (3 checks in a row); it hasn't answered since TIDE started. "
            + "Drafts sent to it fail and say why; copy a prompt instead until it answers.");

        _server.Status = 200;
        await local.AnswerAsync(Request);
        health.Current.Failures.Should().Be(0, "a draft it answered counts");
    }

    [Fact]
    public void AModelTheServerDoesntList_IsFlagged()
    {
        var state = new AiHostHealth.State(Noon, ["llama3:8b"], 0, null);

        Tide.Web.Services.SystemDiagnostics.LocalHostCheck(Options().Providers.Local, state).Should().Be(new Tide.Web.Services.HealthItem("Local model host",
            Tide.Web.Services.CheckLevel.Attention, "Local (127.0.0.1) last answered 2026-12-10 12:00 UTC, but doesn't list the model qwen-test (it serves llama3:8b).") { Part = Tide.Web.Services.HealthPart.Ai });
    }

    [Fact]
    public async Task NoCheck_IsMade_WhileTheLocalModelIsntSetUp()
    {
        var health = new AiHostHealth();
        using var local = new LocalModelAssistant(new StaticOptionsMonitor<AiOptions>(new AiOptions()), NullLogger<LocalModelAssistant>.Instance, health);

        await local.ProbeAsync();

        _server.Requests.Should().BeEmpty();
        health.Current.LastAnswerUtc.Should().BeNull();
    }
}
