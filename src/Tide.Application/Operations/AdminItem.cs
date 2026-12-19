namespace Tide.Application.Operations;

/// <summary>
/// One item on an administration page that lists things beside an inspector (a team, a source, a card rule): the
/// address parameter that chooses it, so a link from elsewhere (the audit log) opens its inspector.
/// </summary>
public static class AdminItem
{
    /// <summary>The address parameter that holds the choice: "admin/teams?item={id}".</summary>
    public const string Parameter = "item";

    /// <summary>The address of <paramref name="id"/>'s inspector on the page at <paramref name="page"/>.</summary>
    public static string Href(string page, Guid id) => $"{page}?{Parameter}={id}";
}
