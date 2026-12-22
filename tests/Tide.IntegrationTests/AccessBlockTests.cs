using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Abstractions;
using Tide.Application.Admin;
using Tide.Application.Preferences;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Infrastructure.Security;
using Tide.Web.Security;

namespace Tide.IntegrationTests;

/// <summary>AD as a test sets it: each account's state, "not found" unless named, or no answer at all.</summary>
internal sealed class FakeAccounts : IDirectoryAccounts
{
    public Dictionary<string, DirectoryAccount> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Down { get; set; }
    public List<string> Asked { get; } = [];

    /// <summary>How many calls go unanswered before it answers.</summary>
    public int Slow { get; set; }

    public void Set(string account, DirectoryState state, string? sid = null) => Accounts[account] = new(state, account, sid);

    public Task<DirectoryAccount> LookAsync(string account, string? sid = null)
    {
        lock (Asked) Asked.Add(account);
        return Task.FromResult(Down || Slow-- > 0 ? new(DirectoryState.NoAnswer) : Accounts.GetValueOrDefault(account) ?? new(DirectoryState.NotFound));
    }
}

/// <summary>A test database with the real role directory over it, and the services that block and unblock (ADR 0034).</summary>
internal sealed class BlockBench : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);
    public const string Pat = @"CORP\pat", PatSid = "S-1-5-21-1000-2000-3000-1105";

    public TestDb Db { get; }
    public TestClock Clock { get; } = new(Start);
    public FakeAccounts Ad { get; } = new();
    public FlakyDbs Dbs { get; }
    public ServiceProvider Services { get; }
    public RoleDirectory Directory { get; }

    /// <summary>Run once, as the directory's next load starts: after it took its place in line, before it reads the tables.</summary>
    public Action? DuringNextLoad { get; set; }

    public BlockBench(string provider = TestDb.Sqlite)
    {
        Db = new TestDb(connectionPerContext: true, provider: provider);
        Db.User.Roles = new HashSet<AppRole> { AppRole.Admin };
        Db.User.UserId = @"CORP\admin";
        Dbs = new FlakyDbs(Db);
        Services = new ServiceCollection()
            .AddScoped(_ =>
            {
                var db = (AppDbContext)Dbs.CreateAsync().GetAwaiter().GetResult();
                if (DuringNextLoad is { } during)
                {
                    DuringNextLoad = null;
                    during();
                }
                return db;
            })
            .AddSingleton<IAppDbContextFactory>(Db).AddSingleton<TimeProvider>(Clock)
            .AddSingleton<IAccessBlocks>(_ => Directory!)
            .AddScoped<AccessBlockUpkeep>()
            .BuildServiceProvider();
        Directory = new RoleDirectory(Services.GetRequiredService<IServiceScopeFactory>(), time: Clock);
        Directory.Invalidate();
    }

    public AccessBlockService Service(bool ad = false, ICurrentUser? user = null) => new(Db, user ?? Db.User, Directory, Clock, ad ? Ad : null);

    public AccessBlockUpkeep Upkeep => new(Db, Directory, Clock);

    public static AccessBlock ARow(string userId = Pat) =>
        new() { UserId = userId, DisplayName = userId, Reason = "why", BlockedAtUtc = Start, BlockedBy = "dba" };

    public async Task Seen(string userId, string name)
    {
        await using var db = Db.PlainContext();
        db.Users.Add(new AppUser { Sid = userId, DisplayName = name, Email = name.ToLowerInvariant() + "@example.org", RolesCsv = "Analyst", LastSeenUtc = Start });
        await db.SaveChangesAsync();
    }

    public async Task<List<AccessBlock>> Rows()
    {
        await using var db = Db.PlainContext();
        return await db.AccessBlocks.AsNoTracking().ToListAsync();
    }

    /// <summary>A sign-in shaped as Windows makes it: a name and a SID, with no NameIdentifier.</summary>
    public static ClaimsPrincipal SignIn(string name = Pat, string? sid = PatSid, params string[] groups)
    {
        var principal = DirectoryEmailTests.WindowsSignIn(name, "pat@example.org", groups);
        if (sid is not null) ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(ClaimTypes.PrimarySid, sid));
        return principal;
    }

    public void Dispose()
    {
        Dbs.Down = false;
        Services.Dispose();
        Db.Dispose();
    }
}

/// <summary>Setting, matching, ending and recording blocks.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AccessBlockServiceTests
{
    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ABlock_AppliesAtOnce_IsAuditedAndRecorded_AndLiftingItLetsThemBackIn(string provider)
    {
        using var b = new BlockBench(provider);
        await b.Seen(BlockBench.Pat, "Pat");

        var block = await b.Service().BlockAsync(@"corp\PAT", "Left the company");

        block.UserId.Should().Be(BlockBench.Pat, "the id TIDE knows them by, whatever case was typed");
        b.Directory.On(BlockBench.SignIn()).Should().NotBeNull();
        b.Db.SecurityEventSink.Of(SecurityEventKind.UserBlocked).Should().ContainSingle().Which.What.Should().Contain("Pat").And.Contain("Left the company");

        await b.Service().LiftAsync(block.Id);
        b.Directory.On(BlockBench.SignIn()).Should().BeNull();
        b.Db.SecurityEventSink.Of(SecurityEventKind.UserUnblocked).Should().ContainSingle();
        (await b.Rows()).Should().ContainSingle().Which.LiftedBy.Should().Be(b.Db.User.UserId, "a lifted block is kept");
        await using var db = b.Db.PlainContext();
        (await db.AuditLog.CountAsync(a => a.EntityType == nameof(AccessBlock))).Should().Be(2, "both are in the audit log");
    }

    [Fact]
    public async Task ALateAnswerFromAd_NamesTheAccountAsASignInDoes_AndNeverBlocksWhoeverMadeIt()
    {
        using var b = new BlockBench();
        await b.Seen(BlockBench.Pat, "Pat");
        b.Ad.Accounts[@"corp.example\pat"] = new(DirectoryState.Enabled, BlockBench.Pat, BlockBench.PatSid);
        b.Ad.Slow = 1;
        var block = await b.Service(ad: true).BlockAsync(@"corp.example\pat", "why", confirmed: true);
        (block.UserId, block.DisplayName, block.WindowsSid).Should().Be((BlockBench.Pat, "Pat", BlockBench.PatSid));

        var admin = new CurrentUser(new HttpContextAccessor { HttpContext = new DefaultHttpContext
            { User = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, @"CORP\boss"), new(ClaimTypes.PrimarySid, "S-1-5-21-1-2-3-9"),
                new(AppClaimTypes.Permission, nameof(Permission.Administer))], "Negotiate", ClaimTypes.Name, ClaimTypes.Role)) } }, new ServerAuthenticationStateProvider(), blocks: b.Directory);
        b.Ad.Accounts[@"corp.example\boss"] = new(DirectoryState.Enabled, @"CORP\boss", "S-1-5-21-1-2-3-9");
        b.Ad.Slow = 1;
        await b.Service(ad: true, user: admin).Invoking(x => x.BlockAsync(@"corp.example\boss", "why", confirmed: true))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*can't block yourself*");
        admin.IsBlocked.Should().BeFalse();
    }

    [Fact]
    public async Task ABlock_FollowsTheAccount_NotItsName()
    {
        using var b = new BlockBench();
        b.Ad.Set(BlockBench.Pat, DirectoryState.Enabled, BlockBench.PatSid);
        (await b.Service(ad: true).BlockAsync(BlockBench.Pat, "why")).WindowsSid.Should().Be(BlockBench.PatSid);

        b.Directory.On(BlockBench.SignIn(@"CORP\pat.renamed")).Should().NotBeNull("the same account, renamed");
        b.Directory.On(BlockBench.SignIn(BlockBench.Pat, "S-1-5-21-1000-2000-3000-9999")).Should().BeNull("someone else, given the old name");
        b.Directory.On(BlockBench.SignIn(BlockBench.Pat, null)).Should().NotBeNull("by name where the sign-in has no SID");
    }

    [Fact]
    public async Task ABlockByNameAlone_Applies_AndLearnsTheSid()
    {
        using var b = new BlockBench();
        await b.Seen(BlockBench.Pat, "Pat");
        b.Ad.Down = true;
        var block = await b.Service(ad: true).BlockAsync(BlockBench.Pat, "why");
        block.WindowsSid.Should().BeNull();
        b.Directory.On(BlockBench.SignIn()).Should().NotBeNull("someone TIDE knows is blocked without AD");

        await b.Upkeep.FillSidAsync(block.Id, BlockBench.PatSid);
        b.Directory.On(BlockBench.SignIn(@"CORP\renamed")).Should().NotBeNull();
    }

    [Fact]
    public async Task AnAccountNobodyKnows_NeedsConfirming()
    {
        using var b = new BlockBench();
        var typo = () => b.Service(ad: true).BlockAsync(@"CORP\tpyo", "why");
        (await typo.Should().ThrowAsync<UnknownAccountException>()).Which.Message.Should().Contain("no such account");
        b.Ad.Down = true;
        (await typo.Should().ThrowAsync<UnknownAccountException>()).Which.Message.Should().Contain("didn't answer");
        (await b.Rows()).Should().BeEmpty();

        await b.Service(ad: true).BlockAsync(@"CORP\tpyo", "why", confirmed: true);
        (await b.Rows()).Should().ContainSingle();
    }

    [Fact]
    public async Task NobodyBlocksThemselves_OrWithoutBeingAnAdministrator_OrTwice()
    {
        using var b = new BlockBench();
        await b.Service().Invoking(s => s.BlockAsync(@"corp\ADMIN", "why")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*yourself*");
        await b.Service().Invoking(s => s.BlockAsync(BlockBench.Pat, " ")).Should().ThrowAsync<ArgumentException>();
        await b.Service(user: new FakeUser(AppRole.Analyst)).Invoking(s => s.BlockAsync(BlockBench.Pat, "why")).Should().ThrowAsync<ForbiddenException>();

        await b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        await b.Service().Invoking(s => s.BlockAsync(BlockBench.Pat, "again", confirmed: true)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*already*");
    }

    [Fact]
    public async Task OfTwoAdministratorsBlockingEachOther_TheSecondIsRefused_AndCantLiftTheirOwn()
    {
        using var b = new BlockBench();
        var other = new FakeUser(AppRole.Admin) { UserId = @"CORP\rogue" };
        var block = await b.Service().BlockAsync(other.UserId, "why", confirmed: true);

        // This user still holds the permission, as a request already past its check would.
        await b.Service(user: other).Invoking(s => s.BlockAsync(b.Db.User.UserId, "revenge", confirmed: true)).Should().ThrowAsync<ForbiddenException>();
        await b.Service(user: other).Invoking(s => s.LiftAsync(block.Id)).Should().ThrowAsync<ForbiddenException>();
        (await b.Rows()).Should().ContainSingle().Which.LiftedAtUtc.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
    public async Task ABlockWithAnExpiry_EndsOnTime_AndItsEndIsRecorded(string provider)
    {
        using var b = new BlockBench(provider);
        await b.Service().BlockAsync(BlockBench.Pat, "why", TimeSpan.FromDays(1), confirmed: true);
        b.Clock.Now += TimeSpan.FromHours(23);
        await b.Upkeep.CloseExpiredAsync();
        b.Directory.On(BlockBench.SignIn()).Should().NotBeNull();

        b.Clock.Now += TimeSpan.FromHours(1);
        b.Directory.On(BlockBench.SignIn()).Should().BeNull("it ends on time, whenever the upkeep runs");
        await b.Upkeep.CloseExpiredAsync();
        (await b.Rows()).Should().ContainSingle().Which.LiftedBy.Should().Be(AccessBlock.ByExpiry);
        b.Db.SecurityEventSink.Of(SecurityEventKind.UserUnblocked).Should().ContainSingle().Which.What.Should().Contain("expired");
    }

    [Fact]
    public void ABlock_Holds_WhenAnOlderLoadLandsAfterIt_AndWhenTheReloadFails()
    {
        using var b = new BlockBench();
        // Made while a load is under way, which won't have read it.
        b.DuringNextLoad = () =>
        {
            b.Dbs.Down = true;   // so the block's own reload doesn't answer for it either
            b.Directory.Enforce(BlockBench.ARow());
        };
        b.Directory.Refresh();
        b.Directory.On(BlockBench.SignIn()).Should().NotBeNull();
        b.Directory.IsCurrent.Should().BeFalse();
    }

    [Fact]
    public async Task ARowPutInOnTheServer_IsPickedUp_AndARestartKeepsBlocks()
    {
        using var b = new BlockBench();
        await using (var db = b.Db.PlainContext())
        {
            db.AccessBlocks.Add(BlockBench.ARow());
            await db.SaveChangesAsync();
        }
        b.Directory.On(BlockBench.SignIn()).Should().BeNull();
        b.Directory.Refresh();
        b.Directory.On(BlockBench.SignIn()).Should().NotBeNull();

        var restarted = new RoleDirectory(b.Services.GetRequiredService<IServiceScopeFactory>(), time: b.Clock);
        restarted.Invalidate();
        restarted.On(BlockBench.SignIn()).Should().NotBeNull();
    }

    [Fact]
    public async Task SomeoneBlocked_IsNoLongerEmailedOrOfferedAsAWriter()
    {
        const string sam = @"CORP\sam";
        using var b = new BlockBench();
        await b.Seen(BlockBench.Pat, "Pat");
        await b.Seen(sam, "Sam");
        await b.Service().BlockAsync(BlockBench.Pat, "why");

        await using var db = b.Db.PlainContext();
        (await StoredRoles.WritersAsync(db, default)).Select(u => u.DisplayName).Should().Equal("Sam");
        (await RecipientResolver.AddressesAsync(db, [BlockBench.Pat, sam], default)).Keys.Should().Equal(sam);
        (await RecipientResolver.ResolveAsync(db, null, [BlockBench.Pat, sam], default)).Reachable().Should().Equal("sam@example.org");
    }
}

/// <summary>What a block does to a sign-in and an open session.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AccessBlockSessionTests
{
    private const string AdminSid = "S-1-5-21-1000-2000-3000-500";

    private static async Task<BlockBench> BenchAsync()
    {
        var b = new BlockBench();
        await using (var db = b.Db.PlainContext())
        {
            db.RoleMappings.Add(new AdGroupRoleMapping { AdGroup = AdminSid, RoleName = "Admin", UpdatedBy = "t", UpdatedAtUtc = BlockBench.Start });
            await db.SaveChangesAsync();
        }
        b.Directory.Invalidate();
        return b;
    }

    private static bool Administers(ClaimsPrincipal p) => p.HasClaim(AppClaimTypes.Permission, nameof(Permission.Administer));

    private static Task<ClaimsPrincipal> SignInAsync(BlockBench b, WindowsNames? names = null) =>
        new RoleClaimsTransformer(b.Directory, sids: DirectoryEmailTests.NoSidNames(), names: names ?? DirectoryEmailTests.Ad("Pat", null), blocks: b.Directory)
            .TransformAsync(BlockBench.SignIn(groups: AdminSid));

    [Fact]
    public async Task ABlockedSignIn_IsGrantedNothing_AndAdIsntAsked()
    {
        using var b = await BenchAsync();
        Administers(await SignInAsync(b)).Should().BeTrue();

        await b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        var asked = false;
        var names = new WindowsNames(_ => { asked = true; return new DirectoryPerson("Pat", null); }, TimeSpan.FromSeconds(5));
        Administers(await SignInAsync(b, names)).Should().BeFalse();
        asked.Should().BeFalse();
    }

    [Fact]
    public async Task AnOpenSession_LosesEverythingAtOnce_EvenWhileAdDoesntAnswer()
    {
        using var b = await BenchAsync();
        var signedIn = await SignInAsync(b);
        using var release = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        // A DC that hangs, then fails: on a partial answer a session keeps the roles it has.
        var down = new SidNames(_ =>
        {
            asked.Set();
            release.Wait(TimeSpan.FromSeconds(15));
            throw new InvalidOperationException("the DC is down");
        }, TimeSpan.FromSeconds(20));
        using var provider = Session(b, signedIn, down);
        Holds(provider).Should().BeTrue();

        // A re-check waiting on AD as the block is made mustn't leave the old permissions in place.
        var tick = Task.Run(provider.RevalidateAsync);
        (await Poll.Until(() => asked.IsSet)).Should().BeTrue();
        await b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        release.Set();
        await tick;
        (await Poll.Until(() => !Holds(provider))).Should().BeTrue("the clock never moved: no tick was waited for");
    }

    [Fact]
    public async Task AnOpenSession_GetsItsAccessBack_WhenTheBlockIsLifted()
    {
        using var b = await BenchAsync();
        using var provider = Session(b, await SignInAsync(b), new SidNames(sids => sids.ToDictionary(s => s, _ => @"CORP\SOC-Admins"), TimeSpan.FromSeconds(5)));
        var block = await b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        (await Poll.Until(() => !Holds(provider))).Should().BeTrue();

        await b.Service().LiftAsync(block.Id);
        (await Poll.Until(() => Holds(provider))).Should().BeTrue();
    }

    private static PermissionRevalidatingAuthStateProvider Session(BlockBench b, ClaimsPrincipal signedIn, SidNames sids)
    {
        var refresher = new SessionPermissionRefresher(() => b.Directory, windowsMode: true, sids, DirectoryEmailTests.Ad("Pat", null), b.Directory);
        var provider = new PermissionRevalidatingAuthStateProvider(refresher, NullLogger<PermissionRevalidatingAuthStateProvider>.Instance, new ManualClock(), b.Directory);
        provider.SetAuthenticationState(Task.FromResult(new AuthenticationState(signedIn)));
        return provider;
    }

    private static bool Holds(PermissionRevalidatingAuthStateProvider session) =>
        Administers(session.GetAuthenticationStateAsync().GetAwaiter().GetResult().User);

    [Fact]
    public async Task TheCurrentUser_HoldsNothing_FromTheMomentTheyAreBlocked()
    {
        using var b = await BenchAsync();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = await SignInAsync(b) } };
        var user = new CurrentUser(http, new ServerAuthenticationStateProvider(), blocks: b.Directory);
        user.Has(Permission.Administer).Should().BeTrue();

        await b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        user.Has(Permission.Administer).Should().BeFalse();
        user.Permissions.Should().BeEmpty();
        user.Roles.Should().BeEmpty();
        user.UserId.Should().Be(BlockBench.Pat, "what they still do is recorded as theirs");
    }

    [Fact]
    public async Task AnApiToken_IsNeverBlocked()
    {
        using var b = await BenchAsync();
        await b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        b.Directory.On(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, BlockBench.Pat)], ApiTokenAuthenticationHandler.SchemeName))).Should().BeNull();
    }
}
