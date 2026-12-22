using Microsoft.AspNetCore.Components;

namespace Tide.Web.Components.Shared;

/// <summary>
/// Which item a ListInspector page shows, from its address: none (the pinned row: what applies to every item), a new
/// one (?item=new, or ?item=new-{kind} for a page that adds more than one kind of thing), or one item by its key
/// (?item={id}). Read as text: a key that names nothing shows the pinned row, as the page decides, and so does a new
/// kind the page doesn't add (newKinds: "" for plain ?item=new, the default; none for a page that adds nothing). A render
/// with the address unchanged (after a save, say) isn't a new choice, so what's typed stays.
/// <code>
/// [SupplyParameterFromQuery(Name = ListSelection.Parameter)] public string? ItemParam { get; set; }
/// private readonly ListSelection _chosen = new("admin/teams");
/// protected override void OnParametersSet() { if (_chosen.Read(ItemParam)) Show(_chosen.Id); }
/// </code>
/// </summary>
public sealed class ListSelection(string baseHref, IReadOnlyCollection<string>? newKinds = null)
{
    // The new kinds the page adds: plain ?item=new unless it says otherwise.
    private readonly IReadOnlyCollection<string> _newKinds = newKinds ?? [""];

    /// <summary>The address parameter that holds the choice.</summary>
    public const string Parameter = Tide.Application.Operations.AdminItem.Parameter;

    /// <summary>The choice that opens a new item's inspector.</summary>
    public const string New = "new";

    private bool _read;
    private string? _last;

    /// <summary>The page's own address, no item chosen: the pinned row, and Back to the list.</summary>
    public string BaseHref => baseHref;

    /// <summary>A new item is chosen, of any kind.</summary>
    public bool IsNew => NewKind is not null;

    /// <summary>The kind of new item chosen: "" for ?item=new, "token" for ?item=new-token; null for none.</summary>
    public string? NewKind { get; private set; }

    /// <summary>The chosen item's key as the address gives it; null for none or a new one.</summary>
    public string? Key { get; private set; }

    /// <summary>The chosen item's key as an id; null for none, a new one, or a key that isn't an id.</summary>
    public Guid? Id => FilterValues.Id(Key);

    /// <summary>The address that chooses <paramref name="item"/>.</summary>
    public string Href(string item) => HrefOf(baseHref, item);

    /// <summary>The address of <paramref name="item"/> on the page at <paramref name="pageHref"/>; the page itself for none.</summary>
    public static string HrefOf(string pageHref, string? item) => item is null ? pageHref : Tide.Application.Operations.AdminItem.Href(pageHref, item);

    /// <inheritdoc cref="Href(string)"/>
    public string Href(Guid id) => Href(id.ToString());

    /// <summary>The address that opens a new item's inspector.</summary>
    public string NewHref => Href(New);

    /// <summary>The address that opens a new <paramref name="kind"/>'s inspector (?item=new-token).</summary>
    public string NewKindHref(string kind) => Href($"{New}-{kind}");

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
        var kind = item == New ? "" : item?.StartsWith(New + "-", StringComparison.Ordinal) == true ? item[(New.Length + 1)..] : null;
        NewKind = kind is not null && _newKinds.Contains(kind) ? kind : null;
        Key = kind is not null || string.IsNullOrEmpty(item) ? null : item;
        return true;
    }
}

/// <summary>One section of a page laid out as a list beside an inspector (Organization settings, Access &amp; distribution,
/// Diagnostics): its item key, its row's title, and its icon.</summary>
public sealed record ListPart(string Key, string Title, string Icon);
