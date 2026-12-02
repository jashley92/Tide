using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tide.Web.Components.Shared;

/// <summary>
/// The placeholders a [data-oi] form offers as "{{" is typed (js/placeholder-editor.js reads its data-oi-names): each
/// one's name, what it becomes, whether a section can be about it, and whether it only starts a block (offered after
/// "{{#" and "{{/", never as a placeholder of its own). A flag that's false is left out.
/// </summary>
public static class PlaceholderNames
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    public static string Json(IEnumerable<(string Name, string Description, bool Section, bool Block)> names) =>
        JsonSerializer.Serialize(names.Select(p => new Suggestion(p.Name, p.Description, p.Section || p.Block, p.Block)), Options);

    private sealed record Suggestion(
        [property: JsonPropertyName("n")] string N, [property: JsonPropertyName("d")] string D,
        [property: JsonPropertyName("s")] bool S, [property: JsonPropertyName("b")] bool B);
}
