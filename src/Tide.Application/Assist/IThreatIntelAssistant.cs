using Tide.Domain.Enums;

namespace Tide.Application.Assist;

/// <summary>
/// AI help (config section <c>Ai</c>, ADR 0004). Off until <see cref="Provider"/> is set: with none, nothing is ever sent,
/// and the editor offers only "Copy a prompt" for a tool the organization has approved. Each provider has its own section
/// under <c>Ai:Providers</c> (<see cref="AiProviderSettings"/>). A key is a server secret (an environment variable,
/// protected configuration, or saved encrypted in Administration › Server & secrets), never an in-app setting.
/// </summary>
public sealed class AiOptions
{
    public const string AzureOpenAI = "AzureOpenAI";
    public const string Local = "Local";

    /// <summary>How drafts name Azure OpenAI.</summary>
    public const string AzureName = "Azure OpenAI";

    /// <summary>
    /// The preferred provider, "AzureOpenAI" or "Local"; blank (or anything else) for none, and then no provider is
    /// called. Another provider that's set up answers too, for what the preferred one can't take.
    /// </summary>
    public string Provider { get; set; } = "";

    /// <summary>Each provider's own settings (<c>Ai:Providers:Azure</c>, <c>Ai:Providers:Local</c>).</summary>
    public AiProviderSettings Providers { get; set; } = new();

    /// <summary>Azure's resource before <c>Ai:Providers:Azure</c> (epic 17): read for one release where the new key is blank.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>Azure's deployment before <c>Ai:Providers:Azure</c>: read for one release where the new key is blank.</summary>
    public string Deployment { get; set; } = "";

    /// <summary>Azure's key where <c>Ai:Providers:Azure:ApiKey</c> is blank: the <c>Ai__ApiKey</c> environment variable,
    /// or the key saved in Administration › Server & secrets.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>The most any model is ever sent, whatever <see cref="MaxTlp"/> says: RED never goes.</summary>
    public const TlpLevel Highest = TlpLevel.AmberStrict;

    /// <summary>What's said wherever material above <see cref="Highest"/> is refused: no limit lets it go.</summary>
    public static string NeverSent(TlpLevel level) => $"{Tlp.Label(level)} is never sent to a model.";

    private TlpLevel _maxTlp = TlpLevel.Green;

    /// <summary>
    /// The highest TLP that may be sent. GREEN by default; above it, nothing is sent and the editor says why. Never above
    /// <see cref="Highest"/>: a RED setting is read as AMBER+STRICT, and <see cref="MaxTlpProblem"/> says so.
    /// </summary>
    public TlpLevel MaxTlp
    {
        get => Tlp.Lower(_maxTlp, Highest);
        set => _maxTlp = value;
    }

    /// <summary>Why the configured <see cref="MaxTlp"/> isn't the one used (RED), for System diagnostics; null when it is.</summary>
    public string? MaxTlpProblem => Tlp.Above(_maxTlp, Highest)
        ? $"Ai:MaxTlp {(Enum.IsDefined(_maxTlp) ? TlpMarkings.Bare(_maxTlp) : _maxTlp.ToString())} isn't allowed; using {TlpMarkings.Bare(Highest)}."
        : null;

    /// <summary>
    /// Whether, when TIDE can't fetch an article from a source marked Open, the provider may look it up with its web
    /// search (Azure: Grounding with Bing, billed separately and outside the Azure data boundary). Only the article's
    /// address and title are sent, and only for TLP:CLEAR. Off by default. The local provider has no web search.
    /// </summary>
    public bool WebGrounding { get; set; }

    /// <summary>How long one answer may take, in seconds (15 to 300).</summary>
    public int TimeoutSeconds { get; set; } = 120;

    public bool IsAzure => Named(AzureOpenAI);
    public bool IsLocal => Named(Local);

    /// <summary>Whether AI is on at all: <see cref="Provider"/> names a provider.</summary>
    public bool On => IsAzure || IsLocal;

    private bool Named(string name) => string.Equals(Provider.Trim(), name, StringComparison.OrdinalIgnoreCase);

    public string AzureEndpoint => Or(Providers.Azure.Endpoint, Endpoint);
    public string AzureDeployment => Or(Providers.Azure.Deployment, Deployment);
    public string AzureApiKey => Or(Providers.Azure.ApiKey, ApiKey);

    private static string Or(string value, string legacy) => (string.IsNullOrWhiteSpace(value) ? legacy : value).Trim();

    /// <summary>Whether Azure OpenAI is set up enough to call: AI on, an https resource, a deployment and a key.</summary>
    public bool AzureConfigured => On && Uri.TryCreate(AzureEndpoint, UriKind.Absolute, out var u) && u.Scheme == "https"
        && AzureDeployment.Length > 0 && AzureApiKey.Length > 0;

    /// <summary>Whether the local provider is set up enough to call: AI on, and its settings complete with no
    /// <see cref="LocalModelSettings.Problem"/>.</summary>
    public bool LocalConfigured => On && Providers.Local.Ready;

    /// <summary>
    /// The highest TLP one provider is sent: <see cref="MaxTlp"/>, lowered by the provider's own ceiling
    /// (<paramref name="own"/>), and AMBER at most for a provider not on our network: AMBER+STRICT goes only to one that is.
    /// A provider's ceiling never raises the global one.
    /// </summary>
    public TlpLevel Ceiling(TlpLevel? own, bool onOurNetwork) =>
        Tlp.Lower(Tlp.Lower(MaxTlp, own ?? Highest), onOurNetwork ? Highest : TlpLevel.Amber);

    /// <summary>Why a provider's configured ceiling (<paramref name="key"/>) isn't the one used, for System diagnostics;
    /// null when it is.</summary>
    public string? CeilingProblem(string key, string name, TlpLevel? own, bool onOurNetwork)
    {
        if (own is not { } set) return Tlp.Above(MaxTlp, TlpLevel.Amber) && !onOurNetwork
            ? $"Ai:MaxTlp is {TlpMarkings.Bare(MaxTlp)}, but AMBER+STRICT goes only to a provider on our network; {name} is sent up to AMBER." : null;
        var used = Ceiling(own, onOurNetwork);
        return used == set ? null
            : Tlp.Above(set, MaxTlp) ? $"{key} {Bare(set)} is above Ai:MaxTlp; using {TlpMarkings.Bare(used)}."
            : $"{key} {Bare(set)} goes only to a provider on our network; using {TlpMarkings.Bare(used)}.";
    }

    private static string Bare(TlpLevel level) => Enum.IsDefined(level) ? TlpMarkings.Bare(level) : level.ToString();
}

/// <summary>The providers' own settings (<c>Ai:Providers</c>).</summary>
public sealed class AiProviderSettings
{
    /// <summary>Azure OpenAI (<c>Ai:Providers:Azure</c>).</summary>
    public AzureOpenAiSettings Azure { get; set; } = new();

    /// <summary>An OpenAI-compatible server (<c>Ai:Providers:Local</c>).</summary>
    public LocalModelSettings Local { get; set; } = new();
}

/// <summary>Azure OpenAI's settings (<c>Ai:Providers:Azure</c>). Where one is blank, the key it replaced is read
/// (<c>Ai:Endpoint</c>, <c>Ai:Deployment</c>, <c>Ai:ApiKey</c>): see <see cref="AiOptions.AzureEndpoint"/>.</summary>
public sealed class AzureOpenAiSettings
{
    /// <summary>The Azure OpenAI resource ("https://contoso-ai.openai.azure.com"); the v1 API is reached under it.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>The model deployment's name ("gpt-5-mini").</summary>
    public string Deployment { get; set; } = "";

    public string ApiKey { get; set; } = "";

    /// <summary>Its own ceiling, below <c>Ai:MaxTlp</c>; blank for that one. Azure is never sent above AMBER.</summary>
    public TlpLevel? MaxTlp { get; set; }
}

/// <summary>
/// An OpenAI-compatible server (Ollama, vLLM, llama.cpp's server, LM Studio) answering Chat Completions under
/// <see cref="BaseUrl"/> (<c>Ai:Providers:Local</c>). Its address goes through the outbound address rule: loopback only
/// when <see cref="BaseUrl"/> names it, and a private address only for a host listed in <see cref="InternalHosts"/>.
/// Plain http is allowed only to such a host; anywhere else it must be https.
/// </summary>
public sealed class LocalModelSettings
{
    /// <summary>The API's base address, the part before <c>/chat/completions</c> ("http://gpu01.corp.example:11434/v1").</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>The model's name as the server knows it ("qwen2.5:14b-instruct").</summary>
    public string Model { get; set; } = "";

    /// <summary>Sent as a bearer token when set; most local servers need none.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Host names the administrator states are on our own network: the server may be reached at a private
    /// address there, and over plain http.</summary>
    public string[] InternalHosts { get; set; } = [];

    /// <summary>How drafts name it ("gpu01"); blank for "Local".</summary>
    public string Name { get; set; } = "";

    /// <summary>The administrator's statement that the server is on our own network. It counts only for a host that is
    /// (<see cref="Internal"/>), and only then may the provider take AMBER+STRICT.</summary>
    public bool OnOurNetwork { get; set; }

    /// <summary>Its own ceiling, below <c>Ai:MaxTlp</c>; blank for that one.</summary>
    public TlpLevel? MaxTlp { get; set; }

    /// <summary>The name drafts show.</summary>
    public string Shown => string.IsNullOrWhiteSpace(Name) ? AiOptions.Local : Name.Trim();

    /// <summary>Whether it counts as on our network: stated, and its host is this machine or a listed internal one.</summary>
    public bool Local => OnOurNetwork && Internal;

    /// <summary>Whether any of it is set: then a <see cref="Problem"/> is worth saying.</summary>
    public bool IsSet => !string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Model);

    /// <summary>The base address, when it's an absolute http or https one.</summary>
    public Uri? Address => Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u : null;

    /// <summary>Whether <paramref name="host"/> is this machine: "localhost" or a loopback address.</summary>
    public static bool IsLoopback(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && System.Net.IPAddress.IsLoopback(ip));

    /// <summary>Whether <paramref name="host"/> is in <see cref="InternalHosts"/>.</summary>
    public bool Listed(string host) => InternalHosts.Any(h => string.Equals(h?.Trim(), host, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the base address is this machine or a listed internal host.</summary>
    public bool Internal => Address is { } u && (IsLoopback(u.Host) || Listed(u.Host));

    /// <summary>Why the settings can't be used (System diagnostics says it), or null when they can or aren't set.</summary>
    public string? Problem =>
        !IsSet ? null
        : Address is not { } u ? "Ai:Providers:Local:BaseUrl isn't an http or https address."
        : !string.IsNullOrEmpty(u.UserInfo) ? "Ai:Providers:Local:BaseUrl carries a user name or password; set Ai:Providers:Local:ApiKey instead."
        : string.IsNullOrWhiteSpace(Model) ? "Ai:Providers:Local:Model is blank."
        : u.Scheme == "http" && !Internal
            ? $"Ai:Providers:Local:BaseUrl is plain http to {u.Host}, which is neither this machine nor listed in Ai:Providers:Local:InternalHosts. Use https, or list the host if it's ours."
        : null;

    /// <summary>Whether it's complete and usable.</summary>
    public bool Ready => IsSet && Problem is null;
}

/// <summary>A request for one structured answer: the instructions, the material, and the JSON schema the answer must fit.</summary>
public sealed record AssistRequest(string Instructions, string Input, string SchemaName, string Schema);

/// <summary>The answer's JSON, or why there isn't one (safe to show).</summary>
public sealed record AssistAnswer(string? Json, string? Error = null);

/// <summary>An article's text the provider found on the web, or why it didn't (safe to show).</summary>
public sealed record FoundArticle(string? Text, string? Error = null);

/// <summary>
/// An AI provider behind the drafting help: Azure OpenAI, or an OpenAI-compatible server of our own. Each is registered
/// as this interface, and only <see cref="SuggestionPipeline"/> calls one. Implementations never throw for a failure the
/// provider caused; the result says what went wrong.
/// </summary>
public interface IThreatIntelAssistant
{
    /// <summary>"AzureOpenAI" or "Local": what <see cref="AiOptions.Provider"/> names it, and what drafts record.</summary>
    string Provider { get; }

    /// <summary>The model or deployment that answers.</summary>
    string Model { get; }

    /// <summary>Whether it's set up enough to call (<see cref="AiOptions.AzureConfigured"/>, <see cref="AiOptions.LocalConfigured"/>).</summary>
    bool Configured { get; }

    /// <summary>Whether it can look an article up on the web (<see cref="FindArticleAsync"/>).</summary>
    bool SearchesWeb { get; }

    /// <summary>How a draft names it ("Azure OpenAI", "gpu01").</summary>
    string Name { get; }

    /// <summary>Whether it's on our own network, as the administrator states it (<see cref="LocalModelSettings.Local"/>).
    /// Only such a provider may take AMBER+STRICT.</summary>
    bool OnOurNetwork { get; }

    /// <summary>Its own ceiling, which lowers <c>Ai:MaxTlp</c> for it (<see cref="AiOptions.Ceiling"/>); null for none.</summary>
    TlpLevel? MaxTlp { get; }

    /// <summary>One structured answer to <paramref name="request"/>, with no tools: it can't reach the web.</summary>
    Task<AssistAnswer> AnswerAsync(AssistRequest request, CancellationToken ct = default);

    /// <summary>
    /// The text of the article at <paramref name="url"/>, looked up with the provider's web search limited to that site.
    /// It's sent the address and title only, and the text is returned only when the provider cites that same address.
    /// A provider with no web search (<see cref="SearchesWeb"/> false) says so and sends nothing.
    /// </summary>
    Task<FoundArticle> FindArticleAsync(string url, string? title, CancellationToken ct = default);
}
