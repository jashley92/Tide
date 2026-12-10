using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Assist;
using Tide.Domain.Enums;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>
/// Epic 17.2: each provider has its own ceiling below <c>Ai:MaxTlp</c> and a stated locality, so AMBER can go to our own
/// host while only GREEN goes to the cloud; AMBER+STRICT only to a provider on our network.
/// </summary>
[Trait(Areas.Trait, Areas.Articles)]
public sealed class ProviderCeilingTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static readonly AssistRequest Request = new("Say something.", "MATERIAL", "tide_test", """{"type":"object"}""");

    private static SuggestionSpec<string> Spec(TlpLevel tlp) =>
        new(AiDraftKind.TitleLine, Request, 1, json => new(json, 1), tlp, "probe") { Subject = "probe" };

    private readonly FakeAssistant _azure = new() { Name = AiOptions.AzureName, OnOurNetwork = false, MaxTlp = TlpLevel.Green, Json = "\"azure\"" };
    private readonly FakeAssistant _local = new() { Provider = AiOptions.Local, Name = AiOptions.Local, SearchesWeb = false, Json = "\"local\"" };

    private SuggestionPipeline Pipeline(TlpLevel max = TlpLevel.Amber) =>
        new(_db, [_azure, _local], new StaticOptionsMonitor<AiOptions>(new AiOptions { Provider = AiOptions.AzureOpenAI, MaxTlp = max }));

    [Fact]
    public async Task LocalAtAmber_AzureAtGreen_AnAmberDraftGoesToLocal_AndSaysWhere()
    {
        var recorded = await Pipeline().AskAsync(Spec(TlpLevel.Amber), default);

        recorded.Value.Should().Be("\"local\"");
        recorded.SentTo.Should().Be("Sent to Local (on our network) at AMBER");
        _azure.Asked.Should().BeEmpty("Azure's own ceiling is GREEN");
        await using var ctx = _db.Context();
        (await ctx.AiDrafts.SingleAsync()).Provider.Should().Be(AiOptions.Local);
    }

    [Fact]
    public async Task AGreenDraft_GoesToThePreferredProvider()
    {
        var recorded = await Pipeline().AskAsync(Spec(TlpLevel.Green), default);

        recorded.Value.Should().Be("\"azure\"");
        recorded.SentTo.Should().Be("Sent to Azure OpenAI (outside our network) at GREEN");
        _local.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenNoProviderTakesIt_NothingIsSentOrRecorded_AndThePersonIsToldToCopyAPrompt()
    {
        _local.Configured = false;

        await FluentActions.Awaiting(() => Pipeline().AskAsync(Spec(TlpLevel.Amber), default)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("This material is TLP:AMBER, above what any AI provider here is sent (Azure OpenAI (outside our network) up to GREEN). Copy a prompt*");
        _azure.Asked.Should().BeEmpty();
        Pipeline().Prompt(Spec(TlpLevel.Amber)).Should().NotBeEmpty("a copied prompt is held to Ai:MaxTlp alone");
        await using var ctx = _db.Context();
        (await ctx.AiDrafts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AProvidersCeiling_NeverRaisesTheGlobalOne()
    {
        _local.MaxTlp = TlpLevel.AmberStrict;

        await FluentActions.Awaiting(() => Pipeline(max: TlpLevel.Green).AskAsync(Spec(TlpLevel.Amber), default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*above the GREEN ceiling*");
        _local.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData(TlpLevel.Green, null, false, TlpLevel.Green)]
    [InlineData(TlpLevel.Amber, TlpLevel.Green, false, TlpLevel.Green)]
    [InlineData(TlpLevel.Green, TlpLevel.Amber, true, TlpLevel.Green)]
    [InlineData(TlpLevel.AmberStrict, null, false, TlpLevel.Amber)]
    [InlineData(TlpLevel.AmberStrict, TlpLevel.AmberStrict, false, TlpLevel.Amber)]
    [InlineData(TlpLevel.AmberStrict, null, true, TlpLevel.AmberStrict)]
    [InlineData(TlpLevel.Red, TlpLevel.Red, true, TlpLevel.AmberStrict)]
    public void TheCeiling_IsTheLowerOfTheGlobalAndTheProvidersOwn_AndAmberStrictOnlyOnOurNetwork(TlpLevel max, TlpLevel? own, bool ours, TlpLevel used) =>
        new AiOptions { MaxTlp = max }.Ceiling(own, ours).Should().Be(used);

    [Fact]
    public void Locality_IsTheAdministratorsStatement_ButOnlyForAHostThatIsOurs()
    {
        new LocalModelSettings { BaseUrl = "https://gpu01.corp.example/v1", OnOurNetwork = true }.Local.Should().BeFalse("the host isn't listed as internal");
        new LocalModelSettings { BaseUrl = "https://gpu01.corp.example/v1", OnOurNetwork = true, InternalHosts = ["gpu01.corp.example"] }.Local.Should().BeTrue();
        new LocalModelSettings { BaseUrl = "http://localhost:11434/v1", OnOurNetwork = true }.Local.Should().BeTrue();
        new LocalModelSettings { BaseUrl = "http://localhost:11434/v1" }.Local.Should().BeFalse("it's not stated");
    }

    [Fact]
    public void Diagnostics_ShowsEachProvidersCeiling_AndASettingThatIsntTheOneUsed()
    {
        var ai = new AiOptions
        {
            Provider = AiOptions.Local, MaxTlp = TlpLevel.AmberStrict,
            Providers =
            {
                Azure = { Endpoint = "https://x.openai.azure.com", Deployment = "d", ApiKey = "k", MaxTlp = TlpLevel.AmberStrict },
                Local = { BaseUrl = "http://gpu01:11434/v1", Model = "qwen", Name = "gpu01", OnOurNetwork = true, InternalHosts = ["gpu01"] },
            },
        };

        SystemDiagnostics.AiChecks(ai).Should().Equal(
            new HealthItem("AI limit", CheckLevel.Attention, "Ai:Providers:Azure:MaxTlp AMBER+STRICT goes only to a provider on our network; using AMBER.", "admin/system/server"),
            new HealthItem("AI providers", CheckLevel.Ok, "Azure OpenAI (outside our network) up to AMBER; gpu01 (on our network) up to AMBER+STRICT."));

        ai.Providers.Local.InternalHosts = [];
        ai.Providers.Local.BaseUrl = "https://gpu01.example.com/v1";
        SystemDiagnostics.AiChecks(ai).Select(c => c.Detail).Should().Contain(d => d.Contains("treated as outside our network"))
            .And.Contain("Ai:Providers:Azure:MaxTlp AMBER+STRICT goes only to a provider on our network; using AMBER.")
            .And.Contain("Ai:MaxTlp is AMBER+STRICT, but AMBER+STRICT goes only to a provider on our network; gpu01 is sent up to AMBER.");
    }
}
