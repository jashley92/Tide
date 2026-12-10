using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tide.Application.Assist;
using Tide.Domain.Enums;
using Tide.Infrastructure.Notifications;

namespace Tide.Infrastructure.Assist;

/// <summary>
/// An OpenAI-compatible server of our own (<c>Ai:Providers:Local</c>: Ollama, vLLM, llama.cpp's server, LM Studio)
/// through Chat Completions (<c>{BaseUrl}/chat/completions</c>). A draft is one request with a strict JSON schema
/// (<c>response_format</c>) and no tools; there's no web search, so <see cref="FindArticleAsync"/> sends nothing. The key,
/// when there is one, goes as a bearer token. The connection goes through the outbound address rule
/// (<see cref="AddressGuard"/>) with one exception, the configured host itself: loopback only when the base address names
/// this machine, a private address only for a host in <c>InternalHosts</c>. No proxy and no redirects. Never throws for a
/// failure the server caused.
/// </summary>
public sealed class LocalModelAssistant : IThreatIntelAssistant, IDisposable
{
    /// <summary>What the analyst is told when the server doesn't answer in time.</summary>
    public const string NoAnswer = "The local model didn't answer; copy a prompt instead.";

    private readonly HttpClient _client;
    private readonly IOptionsMonitor<AiOptions> _options;
    private readonly ILogger<LocalModelAssistant> _log;

    public LocalModelAssistant(IOptionsMonitor<AiOptions> options, ILogger<LocalModelAssistant> log)
        : this(options, log, Handler(options))
    {
    }

    /// <summary>With another handler (tests answer for the server).</summary>
    internal LocalModelAssistant(IOptionsMonitor<AiOptions> options, ILogger<LocalModelAssistant> log, HttpMessageHandler handler)
    {
        _options = options;
        _log = log;
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // Direct, never through a proxy (the server is ours), and no redirects: the key mustn't follow one elsewhere. Every
    // connection is checked on the address it reaches.
    internal static SocketsHttpHandler Handler(IOptionsMonitor<AiOptions> options) => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = (context, ct) => AddressGuard.ConnectAsync(context, Refusal(options.CurrentValue.Providers.Local), ct),
    };

    /// <summary>
    /// The address rule for the server: <see cref="AddressPolicy"/> as for any outbound call, except that a loopback
    /// address is allowed when the base address names this machine, and a private one when its host is listed as internal.
    /// Link-local, cloud metadata and reserved addresses are refused whatever is listed.
    /// </summary>
    internal static Func<IPAddress, string?> Refusal(LocalModelSettings local)
    {
        var host = local.Address?.Host ?? "";
        var loopback = LocalModelSettings.IsLoopback(host);
        var listed = local.Listed(host);
        return ip => loopback && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip) ? null : AddressPolicy.Refusal(ip, listed);
    }

    public string Provider => AiOptions.Local;
    public string Model => _options.CurrentValue.Providers.Local.Model.Trim();
    public bool Configured => _options.CurrentValue.LocalConfigured;
    public bool SearchesWeb => false;
    public string Name => _options.CurrentValue.Providers.Local.Shown;
    public bool OnOurNetwork => _options.CurrentValue.Providers.Local.Local;
    public TlpLevel? MaxTlp => _options.CurrentValue.Providers.Local.MaxTlp;

    public async Task<AssistAnswer> AnswerAsync(AssistRequest request, CancellationToken ct = default)
    {
        var o = _options.CurrentValue;
        if (!o.LocalConfigured) return new(null, "No AI provider is set up.");
        var local = o.Providers.Local;
        var body = new JsonObject
        {
            ["model"] = Model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.Instructions },
                new JsonObject { ["role"] = "user", ["content"] = request.Input }),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = request.SchemaName,
                    ["schema"] = JsonNode.Parse(request.Schema),
                    ["strict"] = true,
                },
            },
            ["stream"] = false,
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(o.TimeoutSeconds, 15, 300)));
        using var message = new HttpRequestMessage(HttpMethod.Post, local.BaseUrl.Trim().TrimEnd('/') + "/chat/completions")
        {
            // With its length, not chunked: some of these servers don't read a chunked request.
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(local.ApiKey)) message.Headers.Authorization = new("Bearer", local.ApiKey.Trim());
        try
        {
            using var response = await _client.SendAsync(message, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _log.LogWarning("The local model answered HTTP {Status}.", (int)response.StatusCode);
                return new(null, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The local model refused the key (Ai:Providers:Local:ApiKey).",
                    HttpStatusCode.NotFound => "The local model's server has no such model or address (Ai:Providers:Local:Model, BaseUrl).",
                    HttpStatusCode.BadRequest => "The local model refused the request. It may not support a strict JSON schema.",
                    _ => $"The local model answered HTTP {(int)response.StatusCode}.",
                });
            }
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            return Answer(doc.RootElement);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(null, NoAnswer);
        }
        catch (Exception ex) when (AddressGuard.Refused(ex) is { } refused)
        {
            return new(null, $"Refused: {refused.Host} is {refused.Why}. List it in Ai:Providers:Local:InternalHosts if it's ours.");
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning("The local model couldn't be reached: {Error}.", ex.HttpRequestError);
            return new(null, $"The local model couldn't be reached ({ex.HttpRequestError}); copy a prompt instead.");
        }
        catch (JsonException)
        {
            return new(null, "The local model's answer couldn't be read.");
        }
    }

    // The first choice's message: its text, or its refusal, or why it stopped.
    internal static AssistAnswer Answer(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
            || !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            return new(null, "The local model's answer had no text.");
        if (message.TryGetProperty("refusal", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 } refusal)
            return new(null, "The model declined to answer: " + refusal);
        if (choices[0].TryGetProperty("finish_reason", out var f) && f.GetString() is "length" or "content_filter")
            return new(null, "The local model stopped before finishing (the answer was too long or filtered).");
        return message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } text
            ? new(text)
            : new(null, "The local model's answer had no text.");
    }

    public Task<FoundArticle> FindArticleAsync(string url, string? title, CancellationToken ct = default) =>
        Task.FromResult(new FoundArticle(null, "the local model has no web search"));

    public void Dispose() => _client.Dispose();
}
