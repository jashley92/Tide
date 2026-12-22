using Microsoft.EntityFrameworkCore;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.Application.Abstractions;

/// <summary>Keeps a secret TIDE must read back (a webhook's signing secret, a secret saved in Administration) encrypted
/// at rest, each under a purpose of its own: a value protected for one purpose never opens under another.</summary>
public interface ISecretProtector
{
    string Protect(string purpose, string secret);

    /// <summary>The secret, or null when it can't be read (the keys changed).</summary>
    string? Unprotect(string purpose, string protectedSecret);
}

/// <summary>The database as the application layer sees it. Implemented by the Infrastructure DbContext.</summary>
public interface IAppDbContext : IAsyncDisposable, IDisposable
{
    DbSet<AppUser> Users { get; }
    DbSet<UserPreference> UserPreferences { get; }
    DbSet<SavedActionView> SavedActionViews { get; }
    DbSet<AdGroupRoleMapping> RoleMappings { get; }
    DbSet<AccessBlock> AccessBlocks { get; }
    DbSet<AuditLogEntry> AuditLog { get; }
    DbSet<AppSetting> Settings { get; }
    DbSet<StoredFile> Files { get; }
    DbSet<ScorecardCategory> ScorecardCategories { get; }
    DbSet<ScorecardTag> ScorecardTags { get; }
    DbSet<Article> Articles { get; }
    DbSet<ArticleBullet> ArticleBullets { get; }
    DbSet<ArticleScreenshot> ArticleScreenshots { get; }
    DbSet<ArticleTag> ArticleTags { get; }
    DbSet<StackProduct> StackProducts { get; }
    DbSet<ArticleProduct> ArticleProducts { get; }
    DbSet<AiDraft> AiDrafts { get; }
    DbSet<ApiToken> ApiTokens { get; }
    DbSet<Adversary> Adversaries { get; }
    DbSet<ArticleAdversary> ArticleAdversaries { get; }
    DbSet<DetectionRule> DetectionRules { get; }
    DbSet<DetectionGap> DetectionGaps { get; }
    DbSet<ArticleReview> ArticleReviews { get; }
    DbSet<ReviewComment> ReviewComments { get; }
    DbSet<Webhook> Webhooks { get; }
    DbSet<StoredSecret> StoredSecrets { get; }
    DbSet<ArticleTechnique> ArticleTechniques { get; }
    DbSet<ArticleIndicator> ArticleIndicators { get; }
    DbSet<ArticleCve> ArticleCves { get; }
    DbSet<ArticleLink> ArticleLinks { get; }
    DbSet<ArticleSearchRow> ArticleSearch { get; }
    DbSet<Brief> Briefs { get; }
    DbSet<BriefItem> BriefItems { get; }
    DbSet<BriefSend> BriefSends { get; }
    DbSet<MeetingAttendee> MeetingAttendees { get; }
    DbSet<MeetingNote> MeetingNotes { get; }
    DbSet<BriefSendImage> BriefSendImages { get; }
    DbSet<BriefCorrection> BriefCorrections { get; }
    DbSet<MetricGroup> MetricGroups { get; }
    DbSet<MetricDefinition> MetricDefinitions { get; }
    DbSet<MetricValue> MetricValues { get; }
    DbSet<MetricImport> MetricImports { get; }
    DbSet<ReportAssessment> ReportAssessments { get; }
    DbSet<Team> Teams { get; }
    DbSet<TeamMember> TeamMembers { get; }
    DbSet<ActionItem> Actions { get; }
    DbSet<ActionComment> ActionComments { get; }
    DbSet<ActionEvent> ActionEvents { get; }
    DbSet<ActionCommentFile> ActionCommentFiles { get; }
    DbSet<ActionFile> ActionFiles { get; }
    DbSet<ActionChecklistItem> ActionChecklistItems { get; }
    DbSet<Playbook> Playbooks { get; }
    DbSet<PlaybookStep> PlaybookSteps { get; }
    DbSet<ActionCardRule> ActionCardRules { get; }
    DbSet<HuntQuery> HuntQueries { get; }
    DbSet<QueryTemplate> QueryTemplates { get; }
    DbSet<SavedQuery> SavedQueries { get; }
    DbSet<ActionIndicator> ActionIndicators { get; }
    DbSet<OutreachTemplate> OutreachTemplates { get; }
    DbSet<OutreachMessage> OutreachMessages { get; }
    DbSet<NotificationMark> NotificationMarks { get; }
    DbSet<Notice> Notices { get; }
    DbSet<Source> Sources { get; }
    DbSet<FeedItem> FeedItems { get; }
    DbSet<FeedItemText> FeedItemTexts { get; }
    DbSet<TriageSplit> TriageSplits { get; }
    DbSet<Story> Stories { get; }
    DbSet<CveRecord> CveRecords { get; }
    DbSet<RotationMember> RotationMembers { get; }
    DbSet<RotationWeek> RotationWeeks { get; }
    DbSet<RotationChange> RotationChanges { get; }
    DbSet<RotationOverride> RotationOverrides { get; }
    DbSet<BriefExcuse> BriefExcuses { get; }
    DbSet<Holiday> Holidays { get; }
    DbSet<JobLease> JobLeases { get; }
    DbSet<JobProcess> JobProcesses { get; }
    DbSet<JobRun> JobRuns { get; }
    DbSet<SystemStat> SystemStats { get; }
    DbSet<BackupRun> BackupRuns { get; }

    /// <summary>The connection's transactions, for a claim that takes several rows or none (a group promote).</summary>
    Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database { get; }

    /// <summary>What the context would write, for a save that writes nothing when nothing changed.</summary>
    Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker ChangeTracker { get; }

    Task<int> SaveChangesAsync(CancellationToken ct = default);
}

/// <summary>
/// Makes a short-lived context per operation. Blazor Server keeps a scope for a whole circuit, so one shared context
/// would be used by overlapping event handlers ("a second operation was started on this context").
/// </summary>
public interface IAppDbContextFactory
{
    Task<IAppDbContext> CreateAsync(CancellationToken ct = default);
}

/// <summary>Running a read-then-write as one serializable transaction.</summary>
public static class SerializedChanges
{
    /// <summary>
    /// Runs <paramref name="change"/>, saves and commits, in one serializable transaction, so a check and the save it
    /// guards can't interleave with a colleague's: the second waits and reads what the first saved. SQLite takes the write
    /// lock at the start; SQL Server holds the rows read and picks a deadlock victim, which the execution strategy retries.
    /// Inside the strategy (a retrying strategy refuses a transaction opened outside it), each try on a context of its
    /// own, so a failed try's changes aren't saved again with the next.
    /// </summary>
    public static async Task<T> SerializedAsync<T>(this IAppDbContextFactory dbs, Func<IAppDbContext, Task<T>> change, CancellationToken ct = default)
    {
        await using var outer = await dbs.CreateAsync(ct);
        return await outer.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var db = await dbs.CreateAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var result = await change(db);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return result;
        });
    }

    /// <summary>Whether a save failed on a row it added, as when a colleague added the same one meanwhile (a unique index
    /// refused it): read again on a fresh context, the save can update theirs.</summary>
    internal static bool AddedMeanwhile(this DbUpdateException ex) =>
        ex is not DbUpdateConcurrencyException && ex.Entries.Any(e => e.State == EntityState.Added);

    /// <inheritdoc cref="SerializedAsync{T}"/>
    public static Task SerializedAsync(this IAppDbContextFactory dbs, Func<IAppDbContext, Task> change, CancellationToken ct = default) =>
        dbs.SerializedAsync(async db => { await change(db); return true; }, ct);
}

/// <summary>The signed-in user, for plain requests and Blazor circuits alike.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>The stable id (the Windows SID, or the dev sign-in's id); "system" when no one is signed in.</summary>
    string UserId { get; }
    string DisplayName { get; }
    string? UserPrincipalName { get; }
    string? Email { get; }
    IReadOnlySet<AppRole> Roles { get; }
    IReadOnlySet<Permission> Permissions { get; }
    bool Has(Permission permission);

    /// <summary>The teams an API token is held to (roadmap 22.6), whose actions it works as a member would; empty for a
    /// person, and for a token held to no team.</summary>
    IReadOnlyCollection<Guid> TokenTeams => [];

    /// <summary>The account's real SID with a Windows sign-in (<see cref="UserId"/> is its name); null otherwise.</summary>
    string? WindowsSid => null;

    /// <summary>An access block is in force on them (ADR 0034): they hold no role and no permission, whatever their
    /// sign-in says.</summary>
    bool IsBlocked => false;
}

/// <summary>
/// An in-memory view of the AD-group→role mappings, used at sign-in to resolve a user's roles and permissions without a
/// query per request. Rebuilt on startup and whenever the mappings change (<see cref="Invalidate"/>).
/// </summary>
public interface IRoleDirectory
{
    /// <summary>The union of permissions granted by the named roles (unknown names ignored).</summary>
    IReadOnlySet<Permission> PermissionsForRoles(IEnumerable<string> roleNames);

    /// <summary>The role names granted to a user in the given AD security groups.</summary>
    IReadOnlySet<string> RolesForGroups(IEnumerable<string> adGroups);

    /// <summary>The roles some mapping by group name (not by SID) grants: those a group whose name didn't come back in
    /// time could still be giving a user.</summary>
    IReadOnlySet<string> RolesMappedByName { get; }

    /// <summary>Rebuilds the cached snapshot from the database (call after any mapping change).</summary>
    void Invalidate();

    /// <summary>False while the last reload failed (it's tried again every 30 seconds), so the snapshot may still hold the
    /// mappings from before the latest change.</summary>
    bool IsCurrent { get; }
}

/// <summary>Mirrors signed-in users into <see cref="AppUser"/> so ids resolve to names.</summary>
public interface IUserDirectory
{
    /// <summary>Records a sign-in. Throttled: a user seen in the last while isn't written again. A
    /// <paramref name="nameIsStandIn"/> name (the bare username, when the directory didn't answer in time) keeps the one
    /// recorded, and is written only for someone with none yet.</summary>
    Task TouchAsync(string userId, string displayName, string? upn, string? email, string rolesCsv, bool nameIsStandIn = false, CancellationToken ct = default);

    /// <summary>Everyone seen, by name: the analyst picker on a brief.</summary>
    Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken ct = default);

    /// <summary>The name recorded for <paramref name="userId"/>, or null when there's none: for a signed-in user whose
    /// directory name is only a stand-in this time (the bare username), so records keep their real name. Cheap: kept in
    /// memory once read.</summary>
    string? RecordedName(string userId) => null;
}

/// <summary>Where uploaded files' bytes are kept (on disk, outside the web root).</summary>
public interface IFileStore
{
    Task WriteAsync(Guid id, Stream content, CancellationToken ct = default);

    /// <summary>The file's bytes, or null when they're missing.</summary>
    Stream? OpenRead(Guid id);

    /// <summary>Deletes the file's bytes; whether they're gone (true when there were none). Never throws: a file in use
    /// stays, and false says so.</summary>
    bool Delete(Guid id);

    /// <summary>Every file the store holds: its id and when it was last written. For the weekly check of stored files.</summary>
    IEnumerable<(Guid Id, DateTimeOffset WrittenAtUtc)> List();

    /// <summary>The folder the files are kept in, resolved as the store resolves Files:RootPath; null for a store with none.</summary>
    string? Root => null;
}
