using Tide.Application.Content;
using Tide.Domain.Common;

namespace Tide.Application.Abstractions;

/// <summary>
/// What the lists administrators keep (teams, metrics and their groups, scorecard categories and tags, the rotation's
/// roster, playbooks, card rules) have in common: a name and description on one line, a key made unique, and an order.
/// </summary>
internal static class AdminLists
{
    /// <summary>A name on one line, required, at most 100 characters.</summary>
    public static string Name(string? name)
    {
        var t = Content.MarkdownService.OneLine(name);
        if (t.Length == 0) throw new ArgumentException("A name is needed.");
        if (t.Length > 100) throw new ArgumentException("A name can be at most 100 characters.");
        return t;
    }

    /// <summary>A description on one line, at most 500 characters; null when blank.</summary>
    public static string? Description(string? d)
    {
        var t = Content.MarkdownService.OneLine(d);
        if (t.Length > 500) throw new ArgumentException("A description can be at most 500 characters.");
        return t.Length == 0 ? null : t;
    }

    /// <summary><paramref name="key"/>, or "key-2", "key-3"… the first that isn't <paramref name="taken"/>.</summary>
    public static async Task<string> UniqueKeyAsync(string key, Func<string, Task<bool>> taken)
    {
        var candidate = key;
        for (var n = 2; await taken(candidate); n++) candidate = $"{key}-{n}";
        return candidate;
    }

    /// <summary>
    /// A list in its order: by place, then name, then id. A place is the highest so far plus one when an item is added, so
    /// two added at once can share one; the name, and the id where the names are the same too, then put them in the same
    /// order on every read, and a move numbers the list in the order it was shown. Sorted here, never in the database:
    /// SQL Server and .NET order Guids differently, and a move must see the order the page showed.
    /// </summary>
    public static IOrderedEnumerable<T> InOrder<T>(this IEnumerable<T> items, Func<T, int> place, Func<T, string> name) where T : Entity =>
        items.OrderBy(place).ThenByName(name).ThenBy(x => x.Id);

    /// <summary>
    /// Moves the item at <paramref name="at"/> by <paramref name="by"/> places, stopping at either end, and numbers the
    /// list from 0. An index below 0 (the item is gone) changes nothing.
    /// </summary>
    public static void Move<T>(List<T> items, int at, int by, Action<T, int> setOrder)
    {
        if (at < 0) return;
        var to = Math.Clamp(at + by, 0, items.Count - 1);
        var item = items[at];
        items.RemoveAt(at);
        items.Insert(to, item);
        for (var i = 0; i < items.Count; i++) setOrder(items[i], i);
    }

    /// <summary>
    /// Swaps <paramref name="item"/> with the next one <paramref name="shown"/> that way, <paramref name="by"/> places
    /// away among those shown, and numbers the whole list from 0: a hidden one between them doesn't take a click to pass,
    /// and stays where it was. Nothing changes when the item isn't shown or the move is past either end.
    /// </summary>
    public static void SwapAmong<T>(List<T> all, T? item, int by, Func<T, bool> shown, Action<T, int> setOrder) where T : class
    {
        var offered = all.Where(shown).ToList();
        var at = item is null ? -1 : offered.IndexOf(item);
        if (at < 0 || at + by < 0 || at + by >= offered.Count) return;
        var from = all.IndexOf(item!);
        Swap(all, from, all.IndexOf(offered[at + by]) - from, setOrder);
    }

    /// <summary>
    /// Swaps the item at <paramref name="at"/> with the one <paramref name="by"/> places away and numbers the list from 0.
    /// Nothing changes when either is off the list (a move past the end does nothing).
    /// </summary>
    public static void Swap<T>(List<T> items, int at, int by, Action<T, int> setOrder)
    {
        var to = at + by;
        if (at < 0 || to < 0 || to >= items.Count) return;
        (items[at], items[to]) = (items[to], items[at]);
        for (var i = 0; i < items.Count; i++) setOrder(items[i], i);
    }
}
