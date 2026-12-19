using Microsoft.AspNetCore.Components;

namespace Tide.Web.Components.Shared;

/// <summary>A chip over a ListInspector's list: its key, its label, which items it takes in, and what the list says
/// when it takes in none (Empty), or under its rows (Note: where the items it leaves out are kept).</summary>
public sealed record ListChip<T>(string Key, string Label, Func<T, bool> Has, string? Empty = null, RenderFragment? Note = null);

/// <summary>What a ListInspector draws from its page's list, whatever the list is of: the filter box, the chips with
/// their counts, why the list is empty, and the pager.</summary>
public interface IListView
{
    /// <summary>What's typed in the filter box: every word must be in an item's search text.</summary>
    string Filter { get; set; }

    /// <summary>The chip chosen, by its key.</summary>
    string View { get; set; }

    /// <summary>The chips, each with how many items it takes in.</summary>
    IReadOnlyList<TabBarItem> Chips { get; }

    /// <summary>How many items the chip and the filter leave.</summary>
    int Count { get; }

    /// <summary>What the list says when the chip takes in nothing and nothing's typed.</summary>
    string Empty { get; }

    /// <summary>The chip's note under the rows, if it has one.</summary>
    RenderFragment? Note { get; }

    /// <summary>Rows a page, for a list long enough to page; null for one page of everything.</summary>
    int? PageSize { get; }

    /// <summary>The page of rows shown, counting from 1.</summary>
    int Page { get; set; }

    /// <summary>How many pages the items the list shows make.</summary>
    int Pages { get; }

    /// <summary>"1–100 of 4,213 rules", for the pager.</summary>
    string Range { get; }

    /// <summary>What the items are, in the plural ("rules"), for the pager's name.</summary>
    string Many { get; }
}

/// <summary>
/// A ListInspector page's list of things (teams, sources, rules): every item, the chips that narrow it and the filter's
/// words, and so the items the list shows, a page at a time for a long one. The search text and the chips' counts are
/// worked out as the items are loaded, and the items shown once for each chip and filter, not on each render; a new chip
/// or filter goes back to the first page. Reveal puts an item chosen by its address where it can be seen. Where a chip
/// takes an item in by the time (a token in use until it expires), the page gives the clock and when each item's chips
/// may change (changesAt): once the earliest of those has passed, the chips and the list are worked out afresh.
/// <code>
/// private readonly ListView&lt;Team&gt; _list = new([new("internal", "Internal", t => !t.IsExternal), ...], t => t.Name);
/// _list.Load(await TeamSvc.ListAsync());
/// </code>
/// </summary>
public sealed class ListView<T>(IReadOnlyList<ListChip<T>> chips, Func<T, string> searchText, string? fallback = null, int? pageSize = null,
    string one = "item", string many = "items", Func<DateTimeOffset>? now = null, Func<T, DateTimeOffset?>? changesAt = null) : IListView
{
    private (T Item, string Text)[] _items = [];
    // When the chips were last worked out for the time: the earliest moment an item's chips change after that.
    private DateTimeOffset? _until;
    private IReadOnlyList<TabBarItem> _counted = [];
    private List<T>? _listed;
    private string _view = chips[0].Key, _filter = "";

    /// <summary>Every item, loaded.</summary>
    public IReadOnlyList<T> All { get; private set; } = [];

    /// <summary>Takes the items afresh (after each change, as the page reads them again): their search text and the
    /// chips' counts, worked out once.</summary>
    public void Load(IReadOnlyList<T> items)
    {
        All = items;
        _items = [.. items.Select(i => (i, searchText(i)))];
        Recount();
    }

    // The chips' counts, the list to work out again, and when they'll next change by the time.
    private void Recount()
    {
        _counted = [.. chips.Select(c => new TabBarItem(c.Label, "", Key: c.Key, Count: All.Count(c.Has)))];
        _listed = null;
        if (now is null || changesAt is null) return;
        var at = now();
        _until = All.Select(changesAt).Where(t => t > at).Min();
    }

    // Past the time an item's chips change (a token expired): worked out afresh, before they're read.
    private void Fresh()
    {
        if (_until is { } until && now!() >= until) Recount();
    }

    public string View { get => _view; set => (_view, _listed, Page) = (value, null, 1); }

    public string Filter { get => _filter; set => (_filter, _listed, Page) = (value, null, 1); }

    public IReadOnlyList<TabBarItem> Chips
    {
        get
        {
            Fresh();
            return _counted;
        }
    }

    private ListChip<T> Chip => chips.FirstOrDefault(c => c.Key == _view) ?? chips[0];

    /// <summary>The items the chip and the filter leave, in the order loaded.</summary>
    public IReadOnlyList<T> Listed
    {
        get
        {
            Fresh();
            if (_listed is not null) return _listed;
            var chip = Chip;
            var words = TableView.Words(_filter);
            return _listed = [.. _items.Where(x => chip.Has(x.Item) && words.All(w => x.Text.Contains(w, StringComparison.CurrentCultureIgnoreCase))).Select(x => x.Item)];
        }
    }

    public int Count => Listed.Count;

    public string Empty => Chip.Empty ?? "Nothing here yet.";

    public RenderFragment? Note => Chip.Note;

    public int? PageSize => pageSize;

    public int Page { get; set; } = 1;

    public int Pages => pageSize is { } size ? TableView.Pages(Count, size) : 1;

    /// <summary>The rows drawn: the page's, or every one listed.</summary>
    public IReadOnlyList<T> Shown => pageSize is { } size ? TableView.PageOf(Listed, Page, size).Rows : Listed;

    public string Range
    {
        get
        {
            var size = pageSize ?? Math.Max(Count, 1);
            var skipped = (Math.Clamp(Page, 1, Pages) - 1) * size;
            return TableView.Count(skipped + 1, Math.Min(size, Count - skipped), Count, All.Count, _filter.Trim().Length > 0 || Chip != chips[0], one, many);
        }
    }

    public string Many => many;

    /// <summary>
    /// Puts <paramref name="item"/> where it can be seen: under the chip chosen when that takes it in, else under the
    /// fallback chip (All) when that does, else under the first that does; and on the page that holds it (when the filter
    /// leaves it in). For an item chosen by its address, or one a change moves out of the chip's list.
    /// </summary>
    public void Reveal(T item)
    {
        bool Takes(ListChip<T> c) => c.Has(item);
        if (!Takes(Chip))
        {
            var to = chips.FirstOrDefault(c => c.Key == fallback && Takes(c)) ?? chips.FirstOrDefault(Takes);
            if (to is not null) View = to.Key;
        }
        if (pageSize is { } size && Index(item) is var at and >= 0) Page = at / size + 1;
    }

    private int Index(T item)
    {
        var listed = Listed;
        for (var i = 0; i < listed.Count; i++)
            if (EqualityComparer<T>.Default.Equals(listed[i], item)) return i;
        return -1;
    }
}
