using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tide.IntegrationTests;

/// <summary>
/// A small OpenAI-compatible server on loopback, standing in for a local model host (no GPU or model is needed): it
/// answers <c>POST /v1/chat/completions</c> with <see cref="Content"/> as the message, and <c>GET /v1/models</c> with
/// <see cref="ModelName"/>. Every request is recorded with its headers and body. <see cref="Status"/> other than 200 is
/// answered with an empty body.
/// </summary>
public sealed class FakeChatServer : IAsyncDisposable
{
    // Loopback only: a test listening on every address sets off Windows Firewall's prompt for testhost.exe.
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    public FakeChatServer()
    {
        _listener.Start();
        _serving = ServeAsync();
    }

    public sealed record Received(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

    /// <summary>The base address to configure ("http://127.0.0.1:port/v1").</summary>
    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";

    /// <summary>The message the model answers with.</summary>
    public string Content { get; set; } = "{}";

    public string ModelName { get; set; } = "qwen-test";
    public int Status { get; set; } = 200;

    public List<Received> Requests { get; } = [];

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8);
                var start = (await reader.ReadLineAsync())?.Split(' ') ?? ["GET", "/"];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var line = await reader.ReadLineAsync(); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync())
                    if (line.IndexOf(':') is var i and > 0) headers[line[..i].Trim()] = line[(i + 1)..].Trim();
                var body = new char[headers.TryGetValue("Content-Length", out var l) ? int.Parse(l, System.Globalization.CultureInfo.InvariantCulture) : 0];
                var read = 0;
                while (read < body.Length && await reader.ReadAsync(body.AsMemory(read)) is var n and > 0) read += n;
                lock (Requests) Requests.Add(new(start[0], start[1], headers, new string(body, 0, read)));
                var json = Status != 200 ? ""
                    : start[1].EndsWith("/models", StringComparison.Ordinal) ? $$"""{"object":"list","data":[{"id":"{{ModelName}}","object":"model"}]}"""
                    : System.Text.Json.JsonSerializer.Serialize(new
                    {
                        id = "chatcmpl-1", @object = "chat.completion", model = ModelName,
                        choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = Content } } },
                    });
                var bytes = Encoding.UTF8.GetBytes(json);
                var head = $"HTTP/1.1 {Status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _serving; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
