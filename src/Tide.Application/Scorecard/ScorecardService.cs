using System.Text;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Entities;

namespace Tide.Application.Scorecard;

/// <summary>
/// The board-scorecard taxonomy: categories and the tags under them. Admin-managed; a category or tag something uses is
/// retired, not deleted, so past articles keep their tags and the scorecard's history holds.
/// </summary>
public sealed class ScorecardService(IAppDbContextFactory dbs, ICurrentUser user)
{
    /// <summary>
    /// The starter set a new install gets: generic enough for any organization, and meant to be edited. Each category's
    /// tags follow it.
    /// </summary>
    public static readonly IReadOnlyList<(string Category, string Description, string[] Tags)> StarterSet =
    [
        ("Ransomware & extortion", "Ransomware groups, data-theft extortion, and the access brokers behind them.",
            ["Ransomware", "Data extortion", "Initial access brokers"]),
        ("Vulnerabilities", "Flaws in software the organization runs, and their exploitation.",
            ["Actively exploited", "Zero-day", "Patch released", "Unpatched disclosure"]),
        ("Third-party & supply chain", "Risk that reaches us through vendors, suppliers and their software.",
            ["Vendor breach", "Software supply chain", "Open source", "Cloud / SaaS provider", "PKI & certificate trust"]),
        ("Phishing & fraud", "Social engineering, business email compromise and payment fraud.",
            ["Phishing", "Business email compromise", "Payment fraud"]),
        ("Threat actors", "Who is behind it.", ["Nation-state", "Cybercrime", "Hacktivism", "Insider"]),
        ("Our sector", "Activity aimed at organizations like ours.", ["Financial sector", "Peer organization targeted"]),
        ("Regulatory & policy", "Rules, guidance and enforcement that change what we must do.",
            ["Regulation", "Government advisory"]),
    ];

    /// <summary>Every category with its tags, in order; retired ones too when <paramref name="includeRetired"/>.</summary>
    public async Task<IReadOnlyList<ScorecardCategory>> ListAsync(bool includeRetired = false, CancellationToken ct = default)
    {
        // The tags are read on the article pages (team edition); a Reader has no page that needs them.
        if (!user.Has(Domain.Enums.Permission.ReadTeamEdition)) throw new ForbiddenException("You don't have access to the scorecard tags.");
        await using var db = await dbs.CreateAsync(ct);
        var cats = await db.ScorecardCategories.AsNoTracking().Include(c => c.Tags)
            .Where(c => includeRetired || !c.IsRetired).ToListAsync(ct);
        foreach (var c in cats)
            c.Tags = c.Tags.Where(t => includeRetired || !t.IsRetired).InOrder(t => t.SortOrder, t => t.Name).ToList();
        return cats.InOrder(c => c.SortOrder, c => c.Name).ToList();
    }

    /// <summary>The setting that marks the starter set as offered, saved with it.</summary>
    public const string StarterSetKey = "Data:StarterScorecard";

    /// <summary>Adds the starter set when there are no categories at all, once: an administrator who then deletes every
    /// category doesn't see it come back.</summary>
    public async Task SeedStarterSetAsync(CancellationToken ct = default)
    {
        await using var db = await dbs.CreateAsync(ct);
        if (await db.Settings.AnyAsync(s => s.Key == StarterSetKey, ct)) return;
        db.Settings.Add(new AppSetting { Key = StarterSetKey, Value = "1", UpdatedAtUtc = DateTimeOffset.UtcNow, UpdatedBy = "system" });
        var starters = await db.ScorecardCategories.AnyAsync(ct) ? [] : StarterSet;
        var order = 0;
        foreach (var (name, description, tags) in starters)
        {
            var cat = new ScorecardCategory { Key = KeyFor(name), Name = name, Description = description, SortOrder = order++ };
            var tagOrder = 0;
            foreach (var t in tags) cat.Tags.Add(new ScorecardTag { Key = KeyFor(t), Name = t, SortOrder = tagOrder++ });
            db.ScorecardCategories.Add(cat);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<Guid> AddCategoryAsync(string name, string? description, CancellationToken ct = default)
    {
        RequireAdmin();
        var clean = AdminLists.Name(name);
        await using var db = await dbs.CreateAsync(ct);
        var key = await AdminLists.UniqueKeyAsync(KeyFor(clean), k => db.ScorecardCategories.AnyAsync(c => c.Key == k, ct));
        var order = await db.ScorecardCategories.Select(c => (int?)c.SortOrder).MaxAsync(ct) ?? -1;
        var cat = new ScorecardCategory { Key = key, Name = clean, Description = AdminLists.Description(description), SortOrder = order + 1 };
        db.ScorecardCategories.Add(cat);
        await db.SaveChangesAsync(ct);
        return cat.Id;
    }

    public async Task<Guid> AddTagAsync(Guid categoryId, string name, string? description, CancellationToken ct = default)
    {
        RequireAdmin();
        var clean = AdminLists.Name(name);
        await using var db = await dbs.CreateAsync(ct);
        if (!await db.ScorecardCategories.AnyAsync(c => c.Id == categoryId, ct)) throw new KeyNotFoundException("That category no longer exists.");
        // "none" is the filter's and trend chart's No-scorecard-tag value, so a tag named None takes "none-2".
        var key = await AdminLists.UniqueKeyAsync(KeyFor(clean),
            k => k == ArticleFilter.None ? Task.FromResult(true) : db.ScorecardTags.AnyAsync(t => t.Key == k, ct));
        var order = await db.ScorecardTags.Where(t => t.CategoryId == categoryId).Select(t => (int?)t.SortOrder).MaxAsync(ct) ?? -1;
        var tag = new ScorecardTag { CategoryId = categoryId, Key = key, Name = clean, Description = AdminLists.Description(description), SortOrder = order + 1 };
        db.ScorecardTags.Add(tag);
        await db.SaveChangesAsync(ct);
        return tag.Id;
    }

    /// <summary>Renames a category; its key (and every article's tag history) stays. Returns its name as saved. A page
    /// passes the name and description it opened with as <paramref name="loaded"/>: then only one changed on it is saved,
    /// so another administrator's change to the other stands, and one changed here that someone else has changed since is
    /// refused (<see cref="StaleEditException"/>) rather than put back.</summary>
    public async Task<string> UpdateCategoryAsync(Guid id, string name, string? description, (string Name, string? Description)? loaded = null, CancellationToken ct = default)
    {
        RequireAdmin();
        return await dbs.SerializedAsync(async db =>
        {
            var cat = await db.ScorecardCategories.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("That category no longer exists.");
            (cat.Name, cat.Description) = Merged(name, description, loaded, (cat.Name, cat.Description),
                "Someone else changed this category since you opened it, so it wasn't saved. Discard your changes to see theirs, then make yours again.");
            return cat.Name;
        }, ct);
    }

    /// <summary>Changes a tag's name and description, as <see cref="UpdateCategoryAsync"/> does a category's.</summary>
    public async Task<string> UpdateTagAsync(Guid id, string name, string? description, (string Name, string? Description)? loaded = null, CancellationToken ct = default)
    {
        RequireAdmin();
        return await dbs.SerializedAsync(async db =>
        {
            var tag = await db.ScorecardTags.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new KeyNotFoundException("That tag no longer exists.");
            (tag.Name, tag.Description) = Merged(name, description, loaded, (tag.Name, tag.Description),
                "Someone else changed this tag since you opened it, so it wasn't saved. Cancel and choose Edit again to start from theirs.");
            return tag.Name;
        }, ct);
    }

    // The name and description to save: as typed, or, with what the page loaded, one left alone as it's saved now.
    private static (string Name, string? Description) Merged(string name, string? description, (string Name, string? Description)? loaded,
        (string Name, string? Description) now, string refusal)
    {
        var was = loaded ?? now;
        var stale = false;
        var merged = (StaleMerge.Pick(AdminLists.Name(name), was.Name, now.Name, ref stale),
            StaleMerge.Pick(AdminLists.Description(description), was.Description, now.Description, ref stale));
        return stale ? throw new StaleEditException(refusal) : merged;
    }

    /// <summary>Retires (or brings back) a category. Its tags stay on past articles but can't be chosen while it's retired.
    /// One with no tag an article ever used is deleted instead, with its tags.</summary>
    public async Task SetCategoryRetiredAsync(Guid id, bool retired, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var cat = await db.ScorecardCategories.Include(c => c.Tags).FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("That category no longer exists.");
        if (retired && !await db.ArticleTags.AnyAsync(a => db.ScorecardTags.Any(t => t.Id == a.TagId && t.CategoryId == id), ct))
        {
            db.ScorecardTags.RemoveRange(cat.Tags);
            db.ScorecardCategories.Remove(cat);
        }
        else cat.IsRetired = retired;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Retires (or brings back) a tag. A tag no article ever used is deleted instead of retired.</summary>
    public async Task SetTagRetiredAsync(Guid id, bool retired, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var tag = await db.ScorecardTags.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new KeyNotFoundException("That tag no longer exists.");
        if (retired && !await db.ArticleTags.AnyAsync(a => a.TagId == id, ct)) db.ScorecardTags.Remove(tag);
        else tag.IsRetired = retired;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Moves a category up (negative) or down (positive) one place among those the page shows: past a retired one it
    /// hides (<paramref name="includeRetired"/> false) in one click.
    /// </summary>
    public async Task MoveCategoryAsync(Guid id, int by, bool includeRetired = false, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var all = (await db.ScorecardCategories.ToListAsync(ct)).InOrder(c => c.SortOrder, c => c.Name).ToList();
        AdminLists.SwapAmong(all, all.Find(c => c.Id == id), by, c => includeRetired || !c.IsRetired, (c, i) => c.SortOrder = i);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Moves a tag one place among those the page shows, as <see cref="MoveCategoryAsync"/> does.</summary>
    public async Task MoveTagAsync(Guid id, int by, bool includeRetired = false, CancellationToken ct = default)
    {
        RequireAdmin();
        await using var db = await dbs.CreateAsync(ct);
        var tag = await db.ScorecardTags.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new KeyNotFoundException("That tag no longer exists.");
        var siblings = (await db.ScorecardTags.Where(t => t.CategoryId == tag.CategoryId).ToListAsync(ct)).InOrder(t => t.SortOrder, t => t.Name).ToList();
        AdminLists.SwapAmong(siblings, tag, by, t => includeRetired || !t.IsRetired, (t, i) => t.SortOrder = i);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The starter "Actively exploited" tag's key (<see cref="KeyFor"/> of its name), which outreach's
    /// <c>{{cve.exploited}}</c> counts on an article.</summary>
    public const string ActivelyExploitedKey = "actively-exploited";

    /// <summary>A stable key from a name: lower-case letters and digits joined by hyphens ("Third-party &amp; supply
    /// chain" is "third-party-supply-chain").</summary>
    public static string KeyFor(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var key = sb.ToString().Trim('-');
        return key.Length == 0 ? "tag" : key.Length > 60 ? key[..60].TrimEnd('-') : key;
    }

    private void RequireAdmin()
    {
        if (!user.Has(Domain.Enums.Permission.Administer)) throw new ForbiddenException("Only an administrator can change the scorecard.");
    }
}
