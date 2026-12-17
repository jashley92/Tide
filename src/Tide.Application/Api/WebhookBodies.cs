using System.Text.Json;
using Tide.Domain.Enums;

namespace Tide.Application.Api;

/// <summary>
/// One event as a webhook posts it, whatever the format: <paramref name="Data"/> for TIDE's JSON, and for a channel the
/// one line a person reads (<paramref name="Summary"/>), the link back to TIDE and the marking. Both are already held
/// to the hook's ceiling, so no format can carry more than another. The link names a record (an action's number, a
/// brief's day), never its content.
/// </summary>
internal sealed record Notice(object Data, string Summary, string Link, string? Marking);

/// <summary>A webhook's body in its format (<see cref="WebhookFormat"/>).</summary>
internal static class WebhookBodies
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string Open = "Open in TIDE";

    public static string Of(WebhookFormat format, string id, string name, DateTimeOffset at, Notice n) => JsonSerializer.Serialize(format switch
    {
        WebhookFormat.Teams => Teams(n),
        WebhookFormat.Slack => Slack(n),
        _ => new { id, @event = name, sentAtUtc = at, summary = n.Summary, data = n.Data },
    }, Json);

    // A message with one Adaptive Card, as a Teams Workflows "When a Teams webhook request is received" flow posts it to
    // a channel: the line, the marking under it, and a button back to TIDE.
    private static object Teams(Notice n)
    {
        var body = new List<object> { new { type = "TextBlock", text = Markdown(n.Summary), wrap = true, weight = "Bolder" } };
        if (n.Marking is { } marking) body.Add(new { type = "TextBlock", text = Markdown(marking), wrap = true, isSubtle = true, size = "Small" });
        return new Dictionary<string, object?>
        {
            ["type"] = "message",
            ["attachments"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["contentUrl"] = null,
                    ["content"] = new Dictionary<string, object?>
                    {
                        ["$schema"] = "https://adaptivecards.io/schemas/adaptive-card.json",
                        ["type"] = "AdaptiveCard",
                        ["version"] = "1.4",
                        ["body"] = body,
                        ["actions"] = new[] { new { type = "Action.OpenUrl", title = Open, url = n.Link } },
                    },
                },
            },
        };
    }

    // Slack blocks, as an incoming webhook takes them: the line, the marking, and a button back to TIDE. text is the
    // notification's fallback. Slack reads &, < and > as markup, so they're escaped as it asks.
    private static object Slack(Notice n)
    {
        var line = Escape(n.Summary);
        var blocks = new List<object> { new { type = "section", text = new { type = "mrkdwn", text = line } } };
        if (n.Marking is { } marking) blocks.Add(new { type = "context", elements = new[] { new { type = "mrkdwn", text = Escape(marking) } } });
        blocks.Add(new { type = "actions", elements = new[] { new { type = "button", text = new { type = "plain_text", text = Open }, url = n.Link } } });
        return new { text = line, blocks };
    }

    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // A TextBlock reads a little Markdown (links, bold, italic): a title with [ ] * _ in it is shown as written, not as a
    // link or emphasis. A backslash escapes each, and itself.
    private static string Markdown(string text)
    {
        var b = new System.Text.StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c is '\\' or '[' or ']' or '*' or '_') b.Append('\\');
            b.Append(c);
        }
        return b.ToString();
    }
}
