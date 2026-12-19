using Microsoft.AspNetCore.Components;

namespace Tide.Web.Components.Shared;

/// <summary>
/// Which item a ListInspector page shows, from its address: none (the pinned row: what applies to every item), a new
/// one (?item=new), or one item by its key (?item={id}). Read as text: a key that names nothing shows the pinned row, as
/// the page decides. A render with the address unchanged (after a save, say) isn't a new choice, so what's typed stays.
/// <code>
/// [SupplyParameterFromQuery(Name = ListSelection.Parameter)] public string? ItemParam { get; set; }
/// private readonly ListSelection _chosen = new("admin/teams");
/// protected override void OnParametersSet() { if (_chosen.Read(ItemParam)) Show(_chosen.Id); }
/// </code>
/// </summary>
public sealed class ListSelection(string baseHref)
{
    /// <summary>The address parameter that holds the choice.</summary>
    public const string Parameter = "item";

    /// <summary>The choice that opens a new item's inspector.</summary>
    public const string New = "new";

    private bool _read;
    private string? _last;

    /// <summary>The page's own address, no item chosen: the pinned row, and Back to the list.</summary>
    public string BaseHref => baseHref;

    /// <summary>A new item is chosen.</summary>
    public bool IsNew { get; private set; }

    /// <summary>The chosen item's key as the address gives it; null for none or a new one.</summary>
    public string? Key { get; private set; }

    /// <summary>The chosen item's key as an id; null for none, a new one, or a key that isn't an id.</summary>
    public Guid? Id => FilterValues.Id(Key);

    /// <summary>The address that chooses <paramref name="item"/>.</summary>
    public string Href(string item) => $"{baseHref}?{Parameter}={Uri.EscapeDataString(item)}";

    /// <inheritdoc cref="Href(string)"/>
    public string Href(Guid id) => Href(id.ToString());

    /// <summary>The address that opens a new item's inspector.</summary>
    public string NewHref => Href(New);

    /// <summary>A link to <paramref name="id"/> on the page as it is now, its choice kept: a jump within the inspector
    /// (the defaults' sections) that doesn't change what's chosen.</summary>
    public string Here(NavigationManager nav, string id) => nav.Uri.Split('#')[0] + "#" + id;

    /// <summary>How many choices have been read: 0 before the page has read its address, 1 for the one it opened on, more
    /// once another is chosen.</summary>
    public int Reads { get; private set; }

    /// <summary>Takes the address's choice; true if it's changed since the last one read (always, the first time).</summary>
    public bool Read(string? item)
    {
        if (_read && item == _last) return false;
        (_read, _last) = (true, item);
        Reads++;
        IsNew = item == New;
        Key = IsNew || string.IsNullOrEmpty(item) ? null : item;
        return true;
    }
}
