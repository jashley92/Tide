using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Briefs;

/// <summary>An action raised on an article, as an edition lists it. <see cref="Id"/>, <see cref="TeamId"/> and the
/// assignee are for the meeting, which can hand it to someone; a preview leaves them out. <see cref="Recommendation"/> is
/// the recommended line it was raised from, if any (<see cref="ActionItem.RecommendationLine"/>): the slide shows it there.
/// An external team's carries its ticket, which names it where nobody in TIDE holds it (<see cref="Actions.HolderLabel"/>).</summary>
public sealed record EditionAction(int Number, string Title, string TeamName, DateOnly? DueDate, ActionStatus Status,
    Guid Id = default, Guid TeamId = default, string? AssigneeId = null, string? AssigneeName = null, string? Recommendation = null,
    bool TeamExternal = false, string? TicketRef = null, string? TicketUrl = null)
{
    /// <summary>Who has it, in words; <paramref name="nobody"/> on an internal team's nobody holds.</summary>
    public Actions.HolderLabel Holder(string nobody) =>
        Actions.HolderLabel.Of(AssigneeId, AssigneeName, TeamExternal, TeamName, TicketRef, TicketUrl, nobody);
}

/// <summary>
/// An article as an edition shows it: the parts the edition's ceiling lets through. <see cref="ShowWhy"/> is false when
/// "why it matters" is above the ceiling (or empty), <see cref="ShowBasis"/> when the confidence's "based on" line is.
/// The confidence itself counts at the article's TLP, so it shows wherever the article does. Indicators and actions are
/// on the team edition only.
/// </summary>
public sealed record EditionArticle(
    Article Article,
    IReadOnlyList<ArticleBullet> Bullets,
    IReadOnlyList<ArticleScreenshot> Screenshots,
    int WithheldParts,
    bool ShowWhy = false,
    IReadOnlyList<ArticleIndicator>? Indicators = null,
    IReadOnlyList<EditionAction>? Actions = null,
    bool ShowBasis = false)
{
    public IReadOnlyList<ArticleIndicator> Indicators { get; init; } = Indicators ?? [];
    public IReadOnlyList<EditionAction> Actions { get; init; } = Actions ?? [];

    /// <summary>The "based on" line when the edition carries it, otherwise null: every rendering reads it through this.</summary>
    public string? Basis => ShowBasis ? Article.ConfidenceBasis : null;

    /// <summary>The highest marking of what this edition shows of the article.</summary>
    public TlpLevel Marking => new[]
        {
            Article.Tlp, ShowWhy ? Article.Effective(Article.WhyItMattersTlp) : Article.Tlp,
            ShowBasis ? Article.Effective(Article.ConfidenceBasisTlp) : Article.Tlp,
        }
        .Concat(Bullets.Select(b => Article.Effective(b.Tlp)))
        .Concat(Screenshots.Select(s => Article.Effective(s.Tlp)))
        .Max();
}

/// <summary>
/// A brief cut for one audience. <see cref="WithheldArticles"/> counts the articles left out entirely; <see cref="ShowIntro"/>
/// is false when the title slide line is above the ceiling (or empty).
/// </summary>
public sealed record BriefEdition(
    Edition Edition,
    TlpLevel Ceiling,
    Brief Brief,
    IReadOnlyList<EditionArticle> Articles,
    int WithheldArticles,
    bool ShowIntro = false)
{
    /// <summary>The open actions the team edition lists (the email's "Still open from earlier briefs", the meeting's
    /// "Actions that need review"), when the cut carries them:
    /// each at its article's TLP, so they count in <see cref="Marking"/>.</summary>
    public Actions.OpenActionsReview? Open { get; init; }

    /// <summary>A flash (ADR 0032): one article cut as an edition would cut it, on a brief made for the send alone
    /// (<see cref="BriefEditions.Flash"/>), never the day's. Rendered as a flash, not as the daily brief.</summary>
    public bool IsFlash { get; init; }

    /// <summary>A flash's reason (why it couldn't wait for the next brief) when this edition carries it, otherwise null:
    /// set by <see cref="BriefEditions.WithFlashReason"/>, and every rendering reads it through this.</summary>
    public string? FlashReason { get; internal init; }

    /// <summary>Whether the flash was given a reason this edition leaves out (<see cref="BriefEditions.WithFlashReason"/>).</summary>
    public bool FlashReasonLeftOut { get; internal init; }

    /// <summary>Whether this edition carries the team's opening note (<see cref="Brief.TeamNote"/>): the team edition,
    /// when the note isn't blank. The company-wide edition never does, whatever its ceiling. Everything that shows the
    /// note (the slide, the email, the preview) asks this, so nothing reads the note past an edition that leaves it out.</summary>
    public bool ShowTeamNote => Edition == Edition.Team && !string.IsNullOrWhiteSpace(Brief.TeamNote);

    /// <summary>The team's opening note when this edition carries it, otherwise null.</summary>
    public string? TeamNote => ShowTeamNote ? Brief.TeamNote : null;

    /// <summary>The highest marking anything in this edition carries: what the edition is marked as.</summary>
    public TlpLevel Marking => Articles.Select(a => a.Marking).Append(ShowIntro ? Brief.IntroTlp : TlpLevel.Clear)
        .Append(Open?.Marking ?? TlpLevel.Clear).Max();
}

/// <summary>
/// Cuts a brief down to what one audience may see. A part (bullet, screenshot, "why it matters") counts at its article's
/// TLP or its own, whichever is higher, so marking a whole article AMBER can't be undone by leaving a bullet at CLEAR.
/// Nothing above the ceiling is in the result: not the article, its bullets, its screenshots or their captions, nor the
/// brief's opening note. The team
/// edition also carries each article's indicators and the actions raised from it; the company-wide one never does.
/// </summary>
public static class BriefEditions
{
    /// <summary>The actions raised from the brief's articles, for the team edition: cancelled ones left out.</summary>
    public static async Task<ILookup<Guid, EditionAction>> ActionsAsync(IAppDbContext db, Brief brief, CancellationToken ct = default)
    {
        var ids = brief.Items.Select(i => i.ArticleId).ToList();
        var rows = await db.Actions.AsNoTracking()
            .Where(a => a.ArticleId != null && ids.Contains(a.ArticleId.Value) && a.Status != ActionStatus.Cancelled)
            .OrderBy(a => a.Number)
            .Select(a => new { ArticleId = a.ArticleId!.Value, Row = new EditionAction(a.Number, a.Title, a.Team!.Name, a.DueDate, a.Status, a.Id, a.TeamId, a.AssigneeId, a.AssigneeName, a.RecommendationLine,
                a.Team!.IsExternal, a.TicketRef, a.TicketUrl) })
            .ToListAsync(ct);
        return rows.ToLookup(r => r.ArticleId, r => r.Row);
    }

    /// <summary>
    /// The edition of <paramref name="brief"/> (its items, their articles and the articles' bullets, screenshots and
    /// indicators loaded) that <paramref name="ceiling"/> allows, in the brief's order. <paramref name="actions"/>, by
    /// article id, are listed on the team edition.
    /// </summary>
    public static BriefEdition Build(Brief brief, Edition edition, TlpLevel ceiling, ILookup<Guid, EditionAction>? actions = null)
    {
        var shown = new List<EditionArticle>();
        var withheld = 0;
        foreach (var item in brief.Items.OrderBy(i => i.SortOrder))
        {
            if (item.Article is not { } article) continue;
            if (BuildArticle(article, edition, ceiling, actions?[article.Id].ToList()) is { } cut) shown.Add(cut);
            else withheld++;
        }
        var showIntro = !string.IsNullOrWhiteSpace(brief.Intro) && Tlp.Within(brief.IntroTlp, ceiling);
        return new BriefEdition(edition, ceiling, brief, shown, withheld, showIntro);
    }

    /// <summary>
    /// A flash of <paramref name="article"/> (ADR 0032): <see cref="Build"/> run over a brief that holds that article alone,
    /// dated <paramref name="day"/> and sent by <paramref name="sender"/>, so a flash is cut by the same code as a brief and
    /// can't carry more than the edition would. It has no title slide line, team note or overdue list.
    /// </summary>
    public static BriefEdition Flash(Article article, DateOnly day, string sender, Edition edition, TlpLevel ceiling,
        ILookup<Guid, EditionAction>? actions = null)
    {
        var brief = new Brief
        {
            Id = Guid.Empty, BriefDate = day, AnalystName = sender,
            Items = [new BriefItem { ArticleId = article.Id, Article = article }],
        };
        return Build(brief, edition, ceiling, actions) with { IsFlash = true };
    }

    /// <summary>
    /// <paramref name="flash"/> with the analyst's <paramref name="reason"/> for it, trimmed and cut as analyst text is,
    /// where the edition may carry it. The reason is free text with no marking of its own, so it counts as text given to the
    /// assistant does (<see cref="Assist.TlpMarkings"/>): at the article's TLP or the highest marking written in it,
    /// whichever is higher. It's shown only when that's within the edition's marking, which is within its ceiling: never
    /// above the ceiling, and never raising the marking the sender confirmed. Otherwise it's left out
    /// (<see cref="BriefEdition.FlashReasonLeftOut"/>). A brief (not a flash) carries none.
    /// </summary>
    public static BriefEdition WithFlashReason(BriefEdition flash, string? reason)
    {
        var text = Articles.ArticleService.TidyOrNull(reason, multiline: true) is { } t ? Content.Words.Ellipsis(t, BriefSend.MaxFlashReason) : null;
        if (!flash.IsFlash || text is null || flash.Articles.Count == 0) return flash with { FlashReason = null, FlashReasonLeftOut = false };
        return ReasonTlp(flash.Articles[0].Article.Tlp, text) is { } level && Tlp.Within(level, flash.Marking)
            ? flash with { FlashReason = text, FlashReasonLeftOut = false }
            : flash with { FlashReason = null, FlashReasonLeftOut = true };
    }

    // The TLP free text counts at: its article's, or the highest marking written in it. Null when it can't be read in time,
    // so it's never passed as unmarked.
    private static TlpLevel? ReasonTlp(TlpLevel article, string text)
    {
        try { return Assist.TlpMarkings.Highest(text) is { } m ? Tlp.Higher(article, m.Level) : article; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>
    /// <paramref name="article"/> (its bullets, screenshots and indicators loaded) as <paramref name="edition"/> shows it
    /// under <paramref name="ceiling"/>, or null when the article itself is above the ceiling and is left out whole. This
    /// is the one cut: <see cref="Build"/> makes every edition with it, and the editor's preview runs it on an unsaved
    /// draft (<see cref="Articles.ArticleForm.ToPreview"/>). <paramref name="actions"/>, the ones raised from the
    /// article, are listed on the team edition only.
    /// </summary>
    public static EditionArticle? BuildArticle(Article article, Edition edition, TlpLevel ceiling, IReadOnlyList<EditionAction>? actions = null)
    {
        if (Tlp.Above(article.Tlp, ceiling)) return null;
        var team = edition == Edition.Team;
        var bullets = article.Bullets.OrderBy(b => b.SortOrder).ToList();
        var shots = article.Screenshots.OrderBy(s => s.SortOrder).ToList();
        var keptBullets = bullets.Where(b => article.Effective(b.Tlp).Within(ceiling)).ToList();
        var keptShots = shots.Where(s => article.Effective(s.Tlp).Within(ceiling)).ToList();
        var hasWhy = !string.IsNullOrWhiteSpace(article.WhyItMatters);
        var showWhy = hasWhy && article.Effective(article.WhyItMattersTlp).Within(ceiling);
        var hasBasis = !string.IsNullOrWhiteSpace(article.ConfidenceBasis);
        var showBasis = hasBasis && article.Effective(article.ConfidenceBasisTlp).Within(ceiling);
        return new EditionArticle(article, keptBullets, keptShots,
            bullets.Count - keptBullets.Count + shots.Count - keptShots.Count + (hasWhy && !showWhy ? 1 : 0) + (hasBasis && !showBasis ? 1 : 0), showWhy,
            team ? article.Indicators.OrderBy(i => i.Type).ThenBy(i => i.Value, StringComparer.OrdinalIgnoreCase).ToList() : null,
            team ? actions : null, showBasis);
    }
}
