using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Files;
using Tide.Domain.Entities;
using Tide.Domain.Enums;

namespace Tide.IntegrationTests;

/// <summary>
/// The removed-file byte purge (<see cref="RemovedFilePurge"/>): off unless set, at least 30 days, and only a file every
/// use of which has been gone that long; the row and hash stay, the action's removed files say so, and it can't be restored.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class RemovedFilePurgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void It_is_off_unless_set_and_never_under_a_month() =>
        (RemovedFilePurge.Days(null), RemovedFilePurge.Days(0), RemovedFilePurge.Days(7), RemovedFilePurge.Days(90))
            .Should().Be(((int?)null, (int?)null, (int?)30, (int?)90));

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task Only_files_gone_everywhere_for_long_enough_lose_their_bytes(string provider)
    {
        using var db = new TestDb(provider: provider);
        var team = new Team { Key = "cd", Name = "Cyber Defense" };
        var live = new ActionItem { Number = 1, Title = "Live", Kind = ActionKind.IocSweep, Team = team };
        var gone = new ActionItem { Number = 2, Title = "Deleted", Kind = ActionKind.IocSweep, Team = team, DeletedAtUtc = Now.AddDays(-40) };
        var article = new Article { Title = "Has a screenshot", AuthorId = "x", AuthorName = "X" };
        var comment = new ActionComment { ActionId = live.Id, Text = "See attached", AuthorId = "x", AuthorName = "X", AtUtc = Now.AddDays(-50) };
        StoredFile Stored() => new() { FileName = "f.png", ContentType = "image/png", SizeBytes = 1, Sha256 = new string('a', 64) };
        var (oldRemoved, newRemoved, alsoScreenshot, onDeleted, commentFile, kept) = (Stored(), Stored(), Stored(), Stored(), Stored(), Stored());
        ActionFile File(ActionItem a, StoredFile f, DateTimeOffset? removed) => new()
        {
            ActionId = a.Id, FileId = f.Id, FileName = "f.png", SizeBytes = 1, Sha256 = f.Sha256, AddedById = "x", AddedByName = "X",
            AddedAtUtc = Now.AddDays(-60), RemovedAtUtc = removed, RemovedById = removed is null ? null : "x", RemovedByName = removed is null ? null : "X",
            RemovedReason = removed is null ? null : "Wrong file",
        };
        await using (var ctx = db.Context())
        {
            ctx.AddRange(team, live, gone, article, comment, oldRemoved, newRemoved, alsoScreenshot, onDeleted, commentFile, kept);
            ctx.ActionFiles.AddRange(File(live, oldRemoved, Now.AddDays(-40)), File(live, newRemoved, Now.AddDays(-10)),
                File(live, alsoScreenshot, Now.AddDays(-40)), File(gone, onDeleted, null), File(live, kept, null));
            ctx.ArticleScreenshots.Add(new ArticleScreenshot { ArticleId = article.Id, FileId = alsoScreenshot.Id });
            ctx.ActionCommentFiles.Add(new ActionCommentFile { CommentId = comment.Id, FileId = commentFile.Id, FileName = "c.png", SizeBytes = 1, RemovedAtUtc = Now.AddDays(-35) });
            await ctx.SaveChangesAsync();
        }
        foreach (var f in new[] { oldRemoved, newRemoved, alsoScreenshot, onDeleted, commentFile, kept }) db.Store.Files[f.Id] = [1];

        await using (var ctx = db.Context()) (await RemovedFilePurge.RunAsync(ctx, db.Store, null, Now)).Purged.Should().Be(0, "off by default");
        await using (var ctx = db.Context()) (await RemovedFilePurge.RunAsync(ctx, db.Store, 30, Now)).Purged.Should().Be(3);

        db.Store.Files.Keys.Should().BeEquivalentTo([newRemoved.Id, alsoScreenshot.Id, kept.Id], "removed too lately, still a screenshot, still live");
        await using (var ctx = db.Context())
        {
            var purged = await ctx.Files.AsNoTracking().Where(f => f.BytesPurgedAtUtc != null).Select(f => f.Id).ToListAsync();
            purged.Should().BeEquivalentTo([oldRemoved.Id, onDeleted.Id, commentFile.Id]);
            (await ctx.Files.CountAsync()).Should().Be(6, "every row stays");
        }
        await using (var ctx = db.Context()) (await RemovedFilePurge.RunAsync(ctx, db.Store, 30, Now)).Purged.Should().Be(0, "nothing twice");

        db.User.Roles = new HashSet<AppRole> { AppRole.Admin, AppRole.Analyst };
        var files = await db.ActionFiles().ListAsync(live.Id);
        files.Removed.Single(f => f.FileId == oldRemoved.Id).BytesPurgedAtUtc.Should().Be(Now);
        await FluentActions.Invoking(() => db.ActionFiles().RestoreAsync(oldRemoved.Id)).Should().ThrowAsync<ArgumentException>().WithMessage("*bytes were purged*");
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task A_file_whose_delete_fails_is_not_marked_purged_and_is_tried_again_next_run(string provider)
    {
        using var db = new TestDb(provider: provider);
        var team = new Team { Key = "cd", Name = "Cyber Defense" };
        var action = new ActionItem { Number = 1, Title = "Live", Kind = ActionKind.IocSweep, Team = team };
        var file = new StoredFile { FileName = "f.png", ContentType = "image/png", SizeBytes = 1, Sha256 = new string('a', 64) };
        await using (var ctx = db.Context())
        {
            ctx.AddRange(team, action, file);
            ctx.ActionFiles.Add(new ActionFile
            {
                ActionId = action.Id, FileId = file.Id, FileName = "f.png", SizeBytes = 1, Sha256 = file.Sha256, AddedById = "x", AddedByName = "X",
                AddedAtUtc = Now.AddDays(-60), RemovedAtUtc = Now.AddDays(-40), RemovedById = "x", RemovedByName = "X", RemovedReason = "Wrong file",
            });
            await ctx.SaveChangesAsync();
        }
        db.Store.Files[file.Id] = [1];
        db.Store.InUse.Add(file.Id);

        await using (var ctx = db.Context())
        {
            var run = await RemovedFilePurge.RunAsync(ctx, db.Store, 30, Now);
            run.Purged.Should().Be(0, "its bytes are still there");
            run.Failed.Should().Equal([file.Id], "the run reports the file it couldn't delete");
        }
        db.Store.Files.Should().ContainKey(file.Id);
        await using (var ctx = db.Context())
            (await ctx.Files.AsNoTracking().SingleAsync(f => f.Id == file.Id)).BytesPurgedAtUtc.Should().BeNull("the bytes weren't purged");

        db.Store.InUse.Clear();
        await using (var ctx = db.Context()) (await RemovedFilePurge.RunAsync(ctx, db.Store, 30, Now)).Purged.Should().Be(1, "tried again");
        db.Store.Files.Should().NotContainKey(file.Id);
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task Restoring_an_action_after_its_files_were_purged_lists_them_as_removed_and_says_so(string provider)
    {
        using var db = new TestDb(provider: provider);
        var team = new Team { Key = "cd", Name = "Cyber Defense" };
        var gone = new ActionItem
        {
            Number = 1, Title = "Deleted", Kind = ActionKind.IocSweep, Team = team, DeletedAtUtc = Now.AddDays(-40),
            DeletedById = "x", DeletedByName = "X", DeleteReason = "A mistake",
        };
        var comment = new ActionComment { ActionId = gone.Id, Text = "See attached", AuthorId = "x", AuthorName = "X", AtUtc = Now.AddDays(-50) };
        StoredFile Stored() => new() { FileName = "f.png", ContentType = "image/png", SizeBytes = 1, Sha256 = new string('a', 64) };
        var (own, shot) = (Stored(), Stored());
        await using (var ctx = db.Context())
        {
            ctx.AddRange(team, gone, comment, own, shot);
            ctx.ActionFiles.Add(new ActionFile
            {
                ActionId = gone.Id, FileId = own.Id, FileName = "f.png", SizeBytes = 1, Sha256 = own.Sha256, IsImage = true,
                AddedById = "x", AddedByName = "X", AddedAtUtc = Now.AddDays(-60),
            });
            ctx.ActionCommentFiles.Add(new ActionCommentFile { CommentId = comment.Id, FileId = shot.Id, FileName = "c.png", SizeBytes = 1, IsImage = true });
            await ctx.SaveChangesAsync();
        }
        foreach (var f in new[] { own, shot }) db.Store.Files[f.Id] = [1];
        await using (var ctx = db.Context()) (await RemovedFilePurge.RunAsync(ctx, db.Store, 30, Now)).Purged.Should().Be(2);

        db.User.Roles = new HashSet<AppRole> { AppRole.Admin, AppRole.Analyst };
        var restored = await db.Actions().RestoreAsync(gone.Id);

        var files = await db.ActionFiles().ListAsync(gone.Id);
        files.Live.Should().BeEmpty("their bytes are gone: nothing to download or show");
        restored.Should().Be(new Tide.Application.Actions.RestoredAction(1, 2));
        files.Removed.Select(f => (f.FileId, f.BytesPurgedAtUtc, f.RemovedReason)).Should().BeEquivalentTo(
            [(own.Id, (DateTimeOffset?)Now, (string?)ActionFile.PurgedWhileDeletedReason), (shot.Id, (DateTimeOffset?)Now, (string?)ActionFile.PurgedWhileDeletedReason)]);
        var page = (await db.Actions().GetAsync(1))!;
        page.Action.Events.Select(e => e.Text).Should().Contain(t => t.StartsWith("Restored it") && t.Contains("2 files' bytes were purged"));
    }

    [Fact]
    public async Task The_job_says_what_it_purged()
    {
        using var db = new TestDb();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Tide.Application.Abstractions.IAppDbContextFactory>(services, db);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var job = new Tide.Web.Services.FilePurgeHostedService(
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(provider),
            db.Store, new Tide.TestSupport.StaticOptionsMonitor<FileStoreOptions>(new FileStoreOptions { PurgeRemovedAfterDays = 30 }),
            new Tide.Application.Operations.JobMonitor(TimeProvider.System), new HeldLease(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Tide.Web.Services.FilePurgeHostedService>.Instance);
        (await job.RunAsync(CancellationToken.None)).Should().Be("nothing removed long enough");
    }
}
