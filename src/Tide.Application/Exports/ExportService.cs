using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Application.Content;
using Tide.Application.Security;
using Tide.Domain.Common;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Domain.Observables;

namespace Tide.Application.Exports;

/// <summary>What can be exported: one article, a day's brief, a story's articles, or the articles an indicator or CVE
/// lookup lists as its own (keyed by <see cref="ExportService.LookupKey"/>).</summary>
public enum ExportScope
{
    Article = 0,
    Brief = 1,
    Story = 2,
    Lookup = 3,
}

/// <summary>The articles going into an export, with their indicators, CVEs and techniques, and the briefs each was on.</summary>
public sealed record ExportSet(string FileStem, IReadOnlyList<Article> Articles, IReadOnlyDictionary<Guid, IReadOnlyList<DateOnly>> BriefDates)
{
    /// <summary>An article's indicators, CVEs and techniques in the order every export writes them.</summary>
    public static IEnumerable<ArticleIndicator> Indicators(Article a) =>
        a.Indicators.OrderBy(i => i.Type).ThenBy(i => i.Value, StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<string> Cves(Article a) => a.Cves.Select(c => c.CveId).Order(StringComparer.Ordinal);

    public static IEnumerable<string> Techniques(Article a) => a.Techniques.Select(t => t.TechniqueId).Order(StringComparer.Ordinal);
}

/// <summary>
/// Gathers an article, a brief, a story or a lookup for export as indicators (CSV, STIX 2.1). An export carries the TLP
/// of the articles in it, so it takes a ceiling: articles marked above it are left out whole, as the editions leave them
/// out. It's open to whoever reads the team edition, which shows every article at every TLP: an export holds nothing
/// its reader couldn't open, and the ceiling only ever narrows it.
/// </summary>
public sealed class ExportService(IAppDbContextFactory dbs, ICurrentUser user)
{
    public async Task<ExportSet?> GatherAsync(ExportScope scope, string key, TlpLevel ceiling, CancellationToken ct = default)
    {
        if (!user.Has(Permission.ReadTeamEdition)) throw new ForbiddenException("Exports are open to the team.");
        await using var db = await dbs.CreateAsync(ct);
        var articles = db.Articles.AsNoTracking().Include(a => a.Indicators).Include(a => a.Cves).Include(a => a.Techniques).AsSplitQuery();
        string stem;
        List<Article> rows;
        switch (scope)
        {
            case ExportScope.Article when Guid.TryParse(key, out var id):
                rows = await articles.Where(a => a.Id == id).ToListAsync(ct);
                if (rows.Count == 0) return null;
                stem = "article-" + Slug(rows[0].Title);
                break;
            case ExportScope.Brief when DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day):
                var order = await db.Briefs.AsNoTracking().Where(b => b.BriefDate == day)
                    .Select(b => b.Items.OrderBy(i => i.SortOrder).Select(i => i.ArticleId).ToList()).FirstOrDefaultAsync(ct);
                if (order is null) return null;
                var byId = (await articles.Where(a => order.Contains(a.Id)).ToListAsync(ct)).ToDictionary(a => a.Id);
                rows = order.Where(byId.ContainsKey).Select(i => byId[i]).ToList();
                stem = $"brief-{day:yyyy-MM-dd}";
                break;
            case ExportScope.Story when Guid.TryParse(key, out var id):
                var name = await db.Stories.AsNoTracking().Where(s => s.Id == id).Select(s => s.Name).FirstOrDefaultAsync(ct);
                if (name is null) return null;
                rows = await articles.Where(a => a.StoryId == id).OrderBy(a => a.CreatedAtUtc).ToListAsync(ct);
                stem = "story-" + Slug(name);
                break;
            case ExportScope.Lookup when Term(key) is { } term && Search.Lookups.ArticlesOf(db, term) is { } on:
                // The articles Search lists as the lookup's own, every one (not just the page of them it shows), newest
                // first as it lists them; with each comes everything else on it: what the value travels with.
                rows = await articles.Where(a => on.Contains(a.Id)).OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Id).ToListAsync(ct);
                stem = "lookup-" + Slug(term);
                break;
            case ExportScope.Lookup when Hashed(key) is { } hashed:
                rows = await articles.Where(a => Search.Lookups.Carrying(db, hashed.Type, hashed.ValueKey).Any(i => i.ArticleId == a.Id))
                    .OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Id).ToListAsync(ct);
                // Named for the value as the articles have it: the key holds only its hash.
                stem = "lookup-" + Slug(rows.SelectMany(a => a.Indicators).FirstOrDefault(i => i.ValueKey == hashed.ValueKey)?.Value ?? hashed.Type.ToString());
                break;
            default:
                return null;
        }

        var kept = rows.Where(a => Tlp.Within(a.Tlp, ceiling)).ToList();
        return new ExportSet(stem, kept, await Search.Lookups.BriefDatesAsync(db, kept.Select(a => a.Id).ToList(), ct));
    }

    /// <summary>
    /// A search's words as a lookup export's key: base64url of their UTF-8, so a URL, a path or a Windows file name (with
    /// its slashes, dots and question marks) is one segment of the export's address and comes back as it was typed. An
    /// indicator too long for that (<see cref="MaxTypedKey"/>) is keyed by its type and the hash its rows are found by.
    /// </summary>
    public static string LookupKey(string query)
    {
        var typed = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(query));
        return typed.Length > MaxTypedKey && Search.SearchText.OnlyTerm(query) is { } term && Search.Lookups.IndicatorOf(term) is { } looked
            ? $"{looked.Type}~{IndicatorKey.ValueOf(looked.Value)}"
            : typed;
    }

    // IIS (HTTP.sys) refuses an address with a segment over 260 characters, before TIDE sees it.
    private const int MaxTypedKey = 250;

    // The indicator a long lookup's key holds, or null when it's no such key ('~' is never in base64url).
    private static (IndicatorType Type, string ValueKey)? Hashed(string key) =>
        key.Split('~') is [var type, { Length: 64 } hash] && EnumNames.TryParse<IndicatorType>(type, out var t) ? (t, hash) : null;

    // The words a lookup export's key holds, or null when it's no key LookupKey wrote.
    private static string? Term(string key)
    {
        try { return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(key)); }
        catch (FormatException) { return null; }
    }

    /// <summary>A title as a short file-name part: lower-case letters and digits joined by hyphens, at most 40.</summary>
    public static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 40) break;
        }
        return sb.ToString().Trim('-') is { Length: > 0 } s ? s : "export";
    }
}

/// <summary>Indicators as CSV, one row per indicator per article, with the article's context.</summary>
public static class IndicatorCsv
{
    public static string Write(ExportSet set, string? baseUrl)
    {
        var root = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.TrimEnd('/');
        var sb = new StringBuilder("type,value,defanged,note,tlp,article,article_url,source_url,written_utc,briefed,cves,techniques\r\n");
        foreach (var a in set.Articles)
        {
            var cves = string.Join(' ', ExportSet.Cves(a));
            var techniques = string.Join(' ', ExportSet.Techniques(a));
            var briefed = string.Join(' ', (set.BriefDates.GetValueOrDefault(a.Id) ?? []).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            foreach (var i in ExportSet.Indicators(a))
            {
                sb.AppendJoin(',',
                    Csv.Cell(Stix.TypeKey(i.Type)), Csv.Cell(i.Value), Csv.Cell(IocObservable.Defang(i.Type, i.Value)), Csv.Cell(i.Note),
                    Csv.Cell(Tlp.Label(a.Tlp)), Csv.Cell(a.Title), Csv.Cell(root is null ? null : $"{root}/articles/{a.Id}"),
                    Csv.Cell(a.SourceUrl), a.CreatedAtUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    briefed, cves, techniques);
                sb.Append("\r\n");
            }
        }
        return sb.ToString();
    }
}
