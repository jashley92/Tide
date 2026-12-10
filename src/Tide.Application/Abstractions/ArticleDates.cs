using Microsoft.EntityFrameworkCore;
using Tide.Domain.Enums;

namespace Tide.Application.Abstractions;

/// <summary>An article and a day it went out: a brief it was on, or a flash of it.</summary>
internal sealed class ArticleDay
{
    public Guid ArticleId { get; init; }
    public DateOnly Day { get; init; }
}

/// <summary>When articles were briefed, as the histories and reports count them (no permission check).</summary>
internal static class ArticleDates
{
    /// <summary>
    /// Every day an article went out (ADR 0013, amended by ADR 0032): each brief it was on, and each flash of it the relay
    /// took. The earliest is the day it counts on. Each half starts from the article's own rows (brief items, and flashes
    /// by their article), both indexed by article.
    /// </summary>
    public static IQueryable<ArticleDay> SentDays(IAppDbContext db) =>
        BriefedDays(db).Concat(FlashedDays(db));

    /// <summary>Each brief an article was on, by its day.</summary>
    public static IQueryable<ArticleDay> BriefedDays(IAppDbContext db) =>
        db.BriefItems.Join(db.Briefs, i => i.BriefId, b => b.Id, (i, b) => new ArticleDay { ArticleId = i.ArticleId, Day = b.BriefDate });

    /// <summary>Each flash of an article the relay took (not a test), by its day: what counts as the article going out.</summary>
    public static IQueryable<ArticleDay> FlashedDays(IAppDbContext db) =>
        SentFlashes(db).Select(s => new ArticleDay { ArticleId = s.FlashArticleId!.Value, Day = s.BriefDate });

    /// <summary>The flashes the relay took (ADR 0032), tests aside.</summary>
    public static IQueryable<Tide.Domain.Entities.BriefSend> SentFlashes(IAppDbContext db) =>
        db.BriefSends.Where(s => s.FlashArticleId != null && !s.IsTest && s.Status == SendStatus.Sent);

    /// <summary>The day each article was first on a brief or flashed, for those that have been: every article's, or only
    /// those in <paramref name="articleIds"/>.</summary>
    public static async Task<Dictionary<Guid, DateOnly>> FirstBriefedAsync(IAppDbContext db, CancellationToken ct,
        IReadOnlyCollection<Guid>? articleIds = null)
    {
        var days = SentDays(db);
        if (articleIds is not null) days = days.Where(d => articleIds.Contains(d.ArticleId));
        return (await days.ToListAsync(ct)).GroupBy(x => x.ArticleId).ToDictionary(g => g.Key, g => g.Min(x => x.Day));
    }
}
