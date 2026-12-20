using Tide.Application.Operations;
using Tide.Web.Components.Shared;

namespace Tide.Web.Components.Layout;

/// <summary>One thing the administration search finds: what it's called, where it is (the page, or the group a page is
/// in), the link to it (a setting's goes to its row on the page) and words it's also found by.</summary>
public sealed record AdminFind(string Label, string Where, string Href, string Icon, string Words, bool IsPage = false);

/// <summary>
/// The administration search, in the rail's box and the command palette: every admin page, the things on it that aren't
/// one setting and its sections (AdminLayout.Groups, with each page's Finds), every setting an administrator
/// changes in the app (SettingsCatalog.InApp, each linked to its row, a SettingField with its key, on the page that edits
/// it), and every server setting (read-only, on the server page).
/// </summary>
public static class AdminSearch
{
    private static readonly Lazy<IReadOnlyList<AdminFind>> All = new(Build);

    /// <summary>Everything the search can find, pages first.</summary>
    public static IReadOnlyList<AdminFind> Everything => All.Value;

    private static IReadOnlyList<AdminFind> Build()
    {
        var pages = AdminLayout.Groups.SelectMany(g => g.Items.Select(p => (Group: g.Label, Page: p))).ToList();
        var byHref = pages.ToDictionary(x => x.Page.Href, x => x.Page);
        AdminFind On(string label, string href, string words, string? anchor = null)
        {
            var page = byHref[href];
            return new(label, page.Title, anchor is null ? href : href + "#" + anchor, page.Icon, words);
        }

        return
        [
            .. pages.Select(x => new AdminFind(x.Page.Title, x.Group, x.Page.Href, x.Page.Icon, x.Page.About, IsPage: true)),
            .. SettingsCatalog.InApp.Select(s => On(s.Label, s.EditedIn!, s.Group + " " + s.Key) with { Href = AdminLayout.SettingHref(s) }),
            .. pages.SelectMany(x => (x.Page.Finds ?? []).Select(f => On(f.Label, x.Page.Href, f.Words) with { Href = f.HrefOn(x.Page.Href) })),
            .. SettingsCatalog.Server.Select(s => On(s.Label, AdminLayout.ServerHref, s.Group + " " + s.Key + " server read-only") with { Href = Pages.Admin.ServerConfigAdmin.GroupHref(s.Group) }),
        ];
    }

    /// <summary>
    /// What matches <paramref name="query"/>: everything with each of its words in its label, where it is, or its other
    /// words, those whose label starts with what's typed first, then those whose label has every word, then the rest,
    /// each in the index's order (pages, then settings). At most <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<AdminFind> Find(string? query, int max = 50)
    {
        var words = PaletteEntries.Words(query);
        if (words.Length == 0) return [];
        var q = query!.Trim();
        return Everything
            .Where(f => PaletteEntries.HasEvery(words, f.Label, f.Where, f.Words))
            .OrderBy(f => f.Label.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : PaletteEntries.HasEvery(words, f.Label) ? 1 : 2)
            .Take(max)
            .ToList();
    }
}
