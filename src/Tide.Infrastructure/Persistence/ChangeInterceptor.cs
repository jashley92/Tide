using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;

namespace Tide.Infrastructure.Persistence;

/// <summary>
/// Tells the <see cref="ChangeFeed"/> what a save changed once it has committed, so a colleague's open brief, article,
/// action or numbers form refreshes whichever service made the change. The topics are read before the save (a deleted row is gone from
/// the tracker after it) and published only if it succeeds. A save inside a transaction the caller opened is published
/// when that transaction commits, and forgotten if it rolls back: <c>SerializedAsync</c> opens one for every serialized
/// change, and intake's promote and attach open one around their claim of the reports.
/// </summary>
public sealed class ChangeInterceptor(ChangeFeed feed, ICurrentUser user, ChangeOrigin origin) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    // A scope can save on more than one context at once (overlapping handlers), so the topics are kept per context.
    private readonly ConditionalWeakTable<DbContext, HashSet<string>> _pending = [];

    // Topics of saves made inside a caller's transaction, until it commits or rolls back.
    private readonly ConditionalWeakTable<DbContext, HashSet<string>> _held = [];

    public void TransactionCommitted(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData) => Release(eventData.Context);

    public Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Release(eventData.Context);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData) => Drop(eventData.Context);

    public Task TransactionRolledBackAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Drop(eventData.Context);
        return Task.CompletedTask;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Publish(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        Publish(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Forget(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return Task.CompletedTask;
    }

    /// <summary>What a changed row means to an open page; nothing for rows no page follows.</summary>
    public static IEnumerable<string> TopicsOf(object entity) => entity switch
    {
        // Every save, not only a title or status: the lists debounce. On a story, its page hears it too.
        Article { StoryId: { } story } a => [ChangeFeed.Article(a.Id), ChangeFeed.Articles, ChangeFeed.Story(story)],
        Article a => [ChangeFeed.Article(a.Id), ChangeFeed.Articles],
        ArticleBullet x => [ChangeFeed.Article(x.ArticleId)],
        ArticleScreenshot x => [ChangeFeed.Article(x.ArticleId)],
        ArticleTag x => [ChangeFeed.Article(x.ArticleId)],
        ArticleTechnique x => [ChangeFeed.Article(x.ArticleId), ChangeFeed.ArticleSummary(x.ArticleId)],
        ArticleIndicator x => [ChangeFeed.Article(x.ArticleId)],
        ArticleLink x => [ChangeFeed.Article(x.ArticleId)],
        ArticleCve x => [ChangeFeed.Article(x.ArticleId), ChangeFeed.ArticleSummary(x.ArticleId)],
        // The pickers, the profiles and its story's page: not the editor's form.
        ArticleAdversary x => [ChangeFeed.ArticleTags(x.ArticleId), ChangeFeed.Adversaries, ChangeFeed.ArticleSummary(x.ArticleId)],
        ArticleProduct x => [ChangeFeed.ArticleTags(x.ArticleId)],
        ArticleReview or ReviewComment => [ChangeFeed.Reviews],
        Brief b => [ChangeFeed.Brief(b.Id), ChangeFeed.BriefDay(b.BriefDate)],
        BriefItem x => [ChangeFeed.Brief(x.BriefId)],
        BriefSend { BriefId: { } brief } => [ChangeFeed.Brief(brief)],
        BriefSend { FlashArticleId: { } flashed } => [ChangeFeed.Flashes(flashed)],
        BriefCorrection { BriefId: { } brief } => [ChangeFeed.Brief(brief)],
        // A flash's correction: its send's article isn't on the row, so every flash log hears it.
        BriefCorrection => [ChangeFeed.FlashCorrections],
        MeetingAttendee x => [ChangeFeed.Meeting(x.BriefId)],   // not the brief's own topic: a join or a note isn't an edit to it
        MeetingNote x => [ChangeFeed.Meeting(x.BriefId)],
        ActionItem a => [ChangeFeed.Action(a.Id), ChangeFeed.Actions],
        ActionComment x => [ChangeFeed.Action(x.ActionId)],
        HuntQuery x => [ChangeFeed.Action(x.ActionId)],
        ActionIndicator x => [ChangeFeed.Action(x.ActionId)],
        OutreachMessage x => [ChangeFeed.Action(x.ActionId)],
        RotationChange or RotationOverride or RotationWeek or RotationMember => [ChangeFeed.Rotation],
        Story s => [ChangeFeed.Stories, ChangeFeed.Story(s.Id)],
        ActionChecklistItem x => [ChangeFeed.Action(x.ActionId)],
        ActionEvent x => [ChangeFeed.Action(x.ActionId)],
        // A comment's files are added and removed only with the comment itself, whose save is heard; a description set on
        // one comes with a line in the action's history, which is. An action's own file changes its list rows' paperclip.
        ActionFile x => [ChangeFeed.Action(x.ActionId), ChangeFeed.Actions],
        MetricValue x => [ChangeFeed.MetricsDay(x.BriefDate)],
        MetricDefinition or MetricGroup => [ChangeFeed.Metrics],
        ReportAssessment x => [ChangeFeed.Report(x.PeriodKey)],
        StackProduct => [ChangeFeed.Stack],
        Adversary => [ChangeFeed.Adversaries],
        Team or TeamMember => [ChangeFeed.Teams],
        SavedQuery => [ChangeFeed.SavedQueries],
        OutreachTemplate => [ChangeFeed.OutreachTemplates],
        Playbook or PlaybookStep => [ChangeFeed.Playbooks],   // an edit replaces the steps, and its version moves with them
        Notice x => [ChangeFeed.Notices(x.UserId)],
        TriageSplit => [ChangeFeed.Triage],   // a split or its undo regroups colleagues' inboxes; their triage is announced by the page
        _ => [],
    };

    private void Collect(DbContext? ctx)
    {
        if (ctx is null) return;
        var topics = ctx.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .SelectMany(e => TopicsOf(e.Entity).Concat(StoryLeft(e)).Concat(BackInTriage(e)))
            .ToHashSet(StringComparer.Ordinal);
        if (topics.Count > 0) _pending.AddOrUpdate(ctx, topics);
        else _pending.Remove(ctx);
    }

    // An article taken off a story, or moved to another, is news to the story it left: its row now names the other.
    private static IEnumerable<string> StoryLeft(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry e) =>
        e.Entity is Article && e.State is EntityState.Modified or EntityState.Deleted
            && e.Property(nameof(Article.StoryId)).OriginalValue is Guid left && !Equals(left, e.Property(nameof(Article.StoryId)).CurrentValue)
            ? [ChangeFeed.Story(left)] : [];

    // A report let go by its article (the draft promoted from it was deleted) is back in New: open inboxes and the
    // sidebar's count must hear it, and no Triage page is there to announce it.
    private static IEnumerable<string> BackInTriage(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry e) =>
        e.Entity is FeedItem { ArticleId: null } && e.State is EntityState.Modified
            && e.Property(nameof(FeedItem.ArticleId)).OriginalValue is Guid
            ? [ChangeFeed.Triage] : [];

    private void Publish(DbContext? ctx)
    {
        if (ctx is null || !_pending.TryGetValue(ctx, out var topics)) return;
        _pending.Remove(ctx);
        // Inside a transaction the caller opened, the save isn't committed yet: hold the topics for its commit.
        if (ctx.Database.CurrentTransaction is not null)
        {
            if (_held.TryGetValue(ctx, out var held)) held.UnionWith(topics);
            else _held.AddOrUpdate(ctx, topics);
            return;
        }
        Send(topics);
    }

    private void Send(IEnumerable<string> topics)
    {
        var name = user.IsAuthenticated ? user.DisplayName : "";
        foreach (var topic in topics) feed.Publish(new Change(topic, user.UserId, name, origin.Id));
    }

    private void Release(DbContext? ctx)
    {
        if (ctx is null || !_held.TryGetValue(ctx, out var topics)) return;
        _held.Remove(ctx);
        Send(topics);
    }

    private void Drop(DbContext? ctx)
    {
        if (ctx is not null) _held.Remove(ctx);
    }

    private void Forget(DbContext? ctx)
    {
        if (ctx is not null) _pending.Remove(ctx);
    }
}
