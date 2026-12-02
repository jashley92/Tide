namespace Tide.Web.Components.Shared;

/// <summary>
/// The placeholders a [data-oi] form offers as "{{" is typed (js/placeholder-editor.js reads its data-oi-names): each
/// one's name, what it becomes, whether a section can be about it, and whether it only starts a block (offered after
/// "{{#" and "{{/", never as a placeholder of its own).
/// </summary>
public static class PlaceholderNames
{
    public static string Json(IEnumerable<(string Name, string Description, bool Section, bool Block)> names) =>
        System.Text.Json.JsonSerializer.Serialize(names.Select(p => p.Block
            ? (object)new { n = p.Name, d = p.Description, s = true, b = true }
            : p.Section ? new { n = p.Name, d = p.Description, s = true }
            : new { n = p.Name, d = p.Description }));
}
