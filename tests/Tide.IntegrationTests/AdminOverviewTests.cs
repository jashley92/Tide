using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Org;
using Tide.Application.Settings;
using Tide.Application.Api;
using Tide.Application.Articles;
using Tide.Application.Intake;
using Tide.Application.Operations;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// The app for the Overview's tests: on a still clock in December (so next year's holidays are asked about), with a
/// backup age set (so a missing backup is a warning), an AI limit that isn't allowed (a Diagnostics warning the Overview
/// has no words of its own for), and the update check answered by a canned release list.
/// </summary>
public class AdminOverviewApp : TideApp
{
    public static readonly DateTimeOffset Now = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    public FakeHttp Http { get; } = new();

    protected override TimeProvider? Time { get; } = new ManualClock(Now);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Backup:StaleAfterHours", "24");
        builder.UseSetting("Ai:MaxTlp", "Red");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<UpdateCheckService>();
            services.AddSingleton(sp => new UpdateCheckService(Http, sp.GetRequiredService<IOptionsMonitor<UpdateOptions>>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateCheckService>.Instance,
                running: ReleaseVersion.Parse("0.1.0-alpha.1"), useBuildVersion: false));
        });
    }
}

[Trait(Areas.Trait, Areas.Administration)]
public class AdminOverviewTests(AdminOverviewApp app) : IClassFixture<AdminOverviewApp>
{
    private async Task<string> OverviewAsync(bool deferred = false)
    {
        await using var r = await RenderAsync<AdminOverview>(app, "/admin");
        if (deferred) await r.Click(c => c.LoadDeferredAsync());
        return WebUtility.HtmlDecode(await r.Html());
    }

    private async Task Db(Func<IAppDbContext, Task> change)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        await change(db);
        await db.SaveChangesAsync();
    }

    // A service as an administrator would call it, in a scope of its own.
    private async Task<TResult> As<TService, TResult>(Func<TService, Task<TResult>> call) where TService : notnull
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await call(scope.ServiceProvider.GetRequiredService<TService>());
    }

    // A source named for the test: its id and its name.
    private async Task<(Guid Id, string Name)> AddSource(string name)
    {
        var named = Named(name);
        var id = await As<IntakeService, Guid>(s => s.SaveSourceAsync(new SourceForm
        {
            Name = named, Url = $"https://{Guid.NewGuid():N}.example.com/feed", PollMinutes = 60,
        }));
        return (id, named);
    }

    // Needs you alone: Recently changed names the sources a test adds too.
    private static string Needs(string html) => Section(html, "ov-needs");

    // The cell of the health strip that links to this section of Diagnostics, in the part (?item=) that has it.
    private static string Cell(string html, string item, string section)
    {
        var at = html.IndexOf($"href=\"admin/system?item={item}#{section}\"", StringComparison.Ordinal);
        at.Should().BeGreaterThan(-1, $"the strip links to #{section} in {item}");
        return html[at..html.IndexOf("</a>", at, StringComparison.Ordinal)];
    }

    [Fact]
    public async Task AFailingSource_NeedsYou_WithItsInspector_AndAPausedOrHealthyOneDoesnt()
    {
        var (failing, failingName) = await AddSource("Overview failing feed");
        var (paused, pausedName) = await AddSource("Overview paused feed");
        var (_, healthyName) = await AddSource("Overview healthy feed");
        await Db(async db =>
        {
            await db.Sources.Where(s => s.Id == failing || s.Id == paused).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, "HTTP 403"));
            await db.Sources.Where(s => s.Id == paused).ExecuteUpdateAsync(u => u.SetProperty(s => s.Enabled, false));
        });

        var html = await OverviewAsync();

        html.Should().Contain($"{failingName} is failing").And.Contain("HTTP 403").And.Contain($"href=\"admin/sources?item={failing}\"")
            .And.Contain($"aria-label=\"Fix: {failingName} is failing\"");
        Needs(html).Should().NotContain(pausedName, "a paused source isn't polled, so its old error needs nobody")
            .And.NotContain(healthyName);

        await Db(db => db.Sources.Where(s => s.Id == failing).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, (string?)null)));
        Needs(await OverviewAsync()).Should().NotContain(failingName, "it answers again");
    }

    [Fact]
    public async Task ASourceNobodyUses_IsWorthPausing_OnceTheChecksAreRead()
    {
        var (unused, unusedName) = await AddSource("Overview unused feed");
        var (used, usedName) = await AddSource("Overview used feed");
        var n = 0;
        await Db(async db =>
        {
            await db.Sources.Where(s => s.Id == unused || s.Id == used).ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedAtUtc, AdminOverviewApp.Now.AddDays(-120)));
            foreach (var (source, status) in new[] { (unused, FeedItemStatus.Dismissed), (used, FeedItemStatus.Promoted) })
                for (var i = 0; i < 12; i++)
                {
                    var at = AdminOverviewApp.Now.AddDays(-1 - i * 4);
                    db.FeedItems.Add(new FeedItem
                    {
                        SourceId = source, Title = $"Overview item {++n}", Url = $"https://items.example.com/{Guid.NewGuid():N}", UrlHash = Guid.NewGuid().ToString("N"),
                        FetchedAtUtc = at, PublishedAtUtc = at, Status = status, StatusAtUtc = at.AddHours(2),
                    });
                }
        });

        (await OverviewAsync()).Should().NotContain("worth pausing", "Source health is read after the page is drawn");
        var html = await OverviewAsync(deferred: true);

        Needs(html).Should().Contain($"href=\"admin/sources?item={unused}\"").And.Contain($"{unusedName} is worth pausing")
            .And.NotContain(usedName, "its items get promoted");
    }

    [Fact]
    public async Task AnUpdate_NeedsYou_OnceTheCheckFindsOne()
    {
        (await OverviewAsync()).Should().NotContain("is out", "the check hasn't found anything");

        app.Http.Set("https://api.github.com/repos/jashley92/Tide/releases",
            """[{"tag_name":"v0.1.0-alpha.3","prerelease":true,"html_url":"https://github.com/jashley92/Tide/releases/tag/v0.1.0-alpha.3"}]""");
        var updates = app.Services.GetRequiredService<UpdateCheckService>();
        updates.Enabled = true;
        try
        {
            (await updates.CheckAsync()).State.Should().Be(UpdateState.Available);
            (await OverviewAsync()).Should().Contain("TIDE 0.1.0-alpha.3 is out").And.Contain("This server runs 0.1.0-alpha.1.")
                .And.Contain("href=\"admin/system/updates\"");
        }
        finally { updates.Enabled = false; }
    }

    [Fact]
    public async Task TheGettingStartedSteps_OpenTheRoles_AndTheRecipients()
    {
        (await OverviewAsync()).Should().Contain("Give the CTI team the Analyst role").And.Contain("href=\"admin/access?item=roles\"")
            .And.Contain("Say who gets each edition").And.Contain("href=\"admin/access?item=recipients\"");
    }

    [Fact]
    public async Task NextYearWithoutHolidays_NeedsYou_InDecember_UntilItHasSome()
    {
        foreach (var h in await As<HolidayService, IReadOnlyList<Holiday>>(s => s.ListAsync()))
            await As<HolidayService, bool>(async s => { await s.RemoveAsync(h.Date); return true; });
        (await OverviewAsync()).Should().NotContain("holidays aren't in yet", "none are kept, so none are missed");

        await As<HolidayService, Holiday>(s => s.AddAsync(new DateOnly(2026, 12, 25), "Christmas Day"));
        (await OverviewAsync()).Should().Contain("2027's holidays aren't in yet").And.Contain("href=\"admin/organization?item=holidays#holidays-title\"");
        (await app.CreateClient().GetStringAsync("/admin/organization?item=holidays")).Should().Contain("id=\"holidays-title\"", "the link opens the holidays themselves");

        await As<HolidayService, Holiday>(s => s.AddAsync(new DateOnly(2027, 1, 1), "New Year's Day"));
        (await OverviewAsync()).Should().Contain("2027's holidays aren't in yet", "a calendar of 2026 often ends on January 1");
        await using (var page = await RenderAsync<OrganizationAdmin>(app, "/admin/organization?item=holidays"))
            (await page.Html()).Should().Contain("Copy 2026 to 2027", "the rest of 2026's can still be copied");

        await As<HolidayService, Holiday>(s => s.AddAsync(new DateOnly(2027, 5, 31), "Memorial Day"));
        (await OverviewAsync()).Should().NotContain("holidays aren't in yet");
        await using (var page = await RenderAsync<OrganizationAdmin>(app, "/admin/organization?item=holidays"))
            (await page.Html()).Should().Contain("Copy 2026 to 2027").And.Contain("Copy 2027 to 2028");
    }

    [Fact]
    public async Task ATokenInUse_ExpiringSoon_NeedsYou_AndOneUnusedOrFarOffDoesnt()
    {
        Task<IssuedToken> Issue(string name, int days) => As<ApiTokenService, IssuedToken>(s => s.IssueAsync(Named(name), [ApiScopes.ActionsRead], TlpLevel.Green, days));
        var soon = await Issue("Overview SOAR", 7);
        var unused = await Issue("Overview idle", 7);
        var later = await Issue("Overview later", 90);
        await Db(db => db.ApiTokens.Where(t => t.Id == soon.Id || t.Id == later.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.LastUsedAtUtc, AdminOverviewApp.Now.AddHours(-1))));
        var names = (await As<ApiTokenService, IReadOnlyList<ApiTokenRow>>(s => s.ListAsync())).ToDictionary(t => t.Id, t => t.Name);

        var html = await OverviewAsync();

        html.Should().Contain($"API token {names[soon.Id]} expires in 7 days").And.Contain($"href=\"admin/api?item={soon.Id}\"");
        html.Should().NotContain(names[unused.Id], "a token nobody uses isn't warned about")
            .And.NotContain(names[later.Id], "it's months off");
        await As<ApiTokenService, bool>(async s => { await s.RevokeAsync(soon.Id); return true; });
        (await OverviewAsync()).Should().NotContain(names[soon.Id], "a revoked token is gone");
    }

    [Fact]
    public async Task OtherDiagnosticsWarnings_NeedYou_WithWhereTheyreFixed()
    {
        var html = await OverviewAsync(deferred: true);
        html.Should().Contain("AI limit").And.Contain("Ai:MaxTlp RED isn't allowed").And.Contain("href=\"admin/system/server\"");
        html.Should().NotContain("<div class=\"fw-semibold\">Database</div>", "the strip says how the database stands");
    }

    [Fact]
    public async Task TheHealthStrip_ComesFromDiagnostics_OnceThePageIsDrawn()
    {
        await Db(db => db.BackupRuns.ExecuteDeleteAsync());
        var first = await OverviewAsync();
        first.Should().Contain("Checking health…").And.NotContain("tide-ov-cell\"", "the checks are read after the page is drawn");

        var html = await OverviewAsync(deferred: true);
        foreach (var label in new[] { "Database", "Background jobs", "Email", "Storage", "Backups" })
            html.Should().Contain($"<span class=\"tide-ov-cell-label\">{label}</span>");
        Cell(html, "server", "diag-db").Should().Contain("OK").And.Contain("Sqlite answers");
        Cell(html, "email", "diag-email").Should().Contain("To a pickup folder");
        Cell(html, "data", "diag-data-backup").Should().Contain("See to it", "Backup:StaleAfterHours is set and no backup is recorded").And.Contain("None recorded");

        await Db(db =>
        {
            db.BackupRuns.Add(new BackupRun { Kind = "full", Succeeded = true, FinishedAtUtc = AdminOverviewApp.Now.AddHours(-3), Machine = "SQL01" });
            return Task.CompletedTask;
        });
        Cell(await OverviewAsync(deferred: true), "data", "diag-data-backup").Should().Contain("OK").And.Contain("Last full Dec 10");
    }

    [Fact]
    public async Task EachCellOfTheHealthStrip_OpensThePartOfDiagnosticsWithItsSection()
    {
        await As<SystemStats, bool>(s => s.TakeAsync());   // the backups are said once a snapshot is taken
        await using var overview = await RenderAsync<AdminOverview>(app, "/admin");
        await overview.Click(c => c.LoadDeferredAsync());
        var html = await overview.Html();
        foreach (var (item, section) in new[] { ("server", "diag-db"), ("jobs", "diag-jobs"), ("email", "diag-email"), ("data", "diag-data-backup") })
        {
            Cell(html, item, section);
            await using var page = await RenderAsync<DiagnosticsAdmin>(app, $"/admin/system?item={item}");
            (await page.HtmlOnce($"id=\"{section}\"")).Should().Contain($"id=\"{section}\"", $"{item} is the part with #{section}");
        }
    }

    [Fact]
    public async Task DiagnosticsList_SaysAFailedRunAndAnEmailProblem_AsItsHealthChecksDo()
    {
        await using var page = await RenderAsync<DiagnosticsAdmin>(app, "/admin/system");
        await page.HtmlOnce("Job lease");
        var ran = page.Component.Report!;
        var jobs = new JobMonitor(new ManualClock(AdminOverviewApp.Now));
        jobs.Scheduled(JobMonitor.Reminders, enabled: true);
        jobs.Failed(JobMonitor.Reminders, "the relay refused an email");
        var lease = new LeaseStatus(LeaseState.Held, "WEB01/100/aaaa", AdminOverviewApp.Now.AddMinutes(3), AdminOverviewApp.Now, AdminOverviewApp.Now, null);
        var health = JobHealth.Evaluate(jobs.States, lease, AdminOverviewApp.Now);
        health.Findings.Should().BeEmpty("one failed run isn't a finding yet, but the check says it");

        async Task<string> Row(string item, DiagnosticsReport report)
        {
            await page.Set(c =>
            {
                c.Report = report;
                typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(c, null);
            });
            var html = WebUtility.HtmlDecode(await page.Html());
            var at = html.IndexOf($"href=\"admin/system?item={item}\"", StringComparison.Ordinal);
            return html[at..html.IndexOf("</a>", at, StringComparison.Ordinal)];
        }

        var failed = await Row("jobs", ran with
        {
            Jobs = jobs.States, Lease = lease, JobHealth = health,
            Checks = [.. ran.Checks.Where(c => c.Part != HealthPart.Jobs), .. SystemDiagnostics.JobChecks(jobs.States, lease, health)],
        });
        failed.Should().Contain("1 job to look at", "as the Overview says it").And.Contain("tide-li-dot tide-badge-warn");

        var unreachable = new LeaseStatus(LeaseState.Unreachable, null, null, null, AdminOverviewApp.Now, "timed out");
        var idle = new JobMonitor(new ManualClock(AdminOverviewApp.Now)).States;
        var none = JobHealth.Evaluate(idle, unreachable, AdminOverviewApp.Now);
        (await Row("jobs", ran with
        {
            Jobs = idle, Lease = unreachable, JobHealth = none,
            Checks = [.. ran.Checks.Where(c => c.Part != HealthPart.Jobs), .. SystemDiagnostics.JobChecks(idle, unreachable, none)],
        })).Should().Contain("Job lease to look at", "the dot is never all there is").And.Contain("tide-li-dot tide-badge-danger");

        (await Row("server", ran with { Checks = [.. ran.Checks, new HealthItem("Data Protection keys", CheckLevel.Attention, "") { Part = HealthPart.Storage }] }))
            .Should().Contain("Data Protection keys to look at", "this server's part has its storage too").And.Contain("tide-li-dot tide-badge-warn");

        DiagnosticsReport Mail(EmailInfo email, CheckLevel level) => ran with
        {
            Email = email, Checks = [.. ran.Checks.Where(c => c.Part != HealthPart.Email), new HealthItem("Email", level, "") { Part = HealthPart.Email }],
        };
        var on = new EmailInfo(true, "relay:25 without TLS", "Without signing in", null, TimeSpan.Zero);
        (await Row("email", Mail(on with { BackedOffFor = TimeSpan.FromMinutes(1) }, CheckLevel.Attention)))
            .Should().Contain("Sending on · relay backed off").And.Contain("tide-li-dot tide-badge-warn");
        (await Row("email", Mail(on with { Problem = "Email:Enabled is on but no relay is set (Email:SmtpHost)." }, CheckLevel.Problem)))
            .Should().Contain("Sending on · not set up").And.NotContain("last send failed", "nothing was ever sent").And.Contain("tide-li-dot tide-badge-danger");
    }

    [Fact]
    public async Task RecentlyChanged_ListsSettingsChanges_WhoAndWhen_NotTheTeamsWork()
    {
        ASecondOn();
        var team = Named("Overview team");
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            await scope.ServiceProvider.GetRequiredService<TeamService>().AddAsync(team, null, null);
            await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync(Named("Overview article"));
        }
        await Db(db =>
        {
            db.Settings.Add(new AppSetting { Key = "Overview:Bookkeeping", Value = "1", UpdatedAtUtc = AdminOverviewApp.Now, UpdatedBy = "Tester" });
            return Task.CompletedTask;
        });

        (await OverviewAsync()).Should().NotContain(team, "the audit log is read after the page is drawn");
        var recent = Section(await OverviewAsync(deferred: true), "ov-recent");

        recent.Should().Contain(team).And.Contain("Team created · Tester · Dec 10")
            .And.Contain("href=\"admin/system/audit?kind=Team&key=").And.Contain("href=\"admin/system/audit\"");
        recent.Should().NotContain("Overview article", "an article is the team's work, not a setting")
            .And.NotContain("Overview:Bookkeeping", "a setting the app keeps for itself isn't one an administrator changes");
    }

    // On a still clock every test's changes are at the same moment: a second on, a test's own are the newest.
    private void ASecondOn() => ((ManualClock)app.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromSeconds(1));

    [Fact]
    public async Task RecentlyChanged_ListsTokens_Secrets_AndTheEmailCopies_ButNotAnExternalTeam()
    {
        ASecondOn();
        var token = Named("Overview recent token");
        var external = Named("Overview partner team");
        await As<ApiTokenService, IssuedToken>(s => s.IssueAsync(token, [ApiScopes.ActionsRead], TlpLevel.Green, 30));
        await As<StoredSecretService, bool>(async s => { await s.SaveAsync("Cve:NvdApiKey", "nvd-secret-value-123"); return true; });
        await As<TeamService, Guid>(s => s.AddExternalAsync(new ExternalTeamForm
        {
            Name = external, ContactName = "Alex", ContactEmail = "partner@example.org",
        }));
        await Db(db =>
        {
            db.Settings.Add(new AppSetting { Key = "EmailCopy:Archive", Value = "archive@example.org", UpdatedAtUtc = AdminOverviewApp.Now, UpdatedBy = "Tester" });
            return Task.CompletedTask;
        });

        var recent = Section(await OverviewAsync(deferred: true), "ov-recent");

        recent.Should().Contain(token).And.Contain("API token created").And.Contain($"href=\"admin/system/audit?kind=ApiToken&key=");
        recent.Should().Contain("NVD API key").And.Contain("Saved secret created").And.NotContain("nvd-secret-value-123", "a secret is never shown");
        recent.Should().Contain("EmailCopy:Archive").And.Contain("archive@example.org", "an add with one value shows the value");
        recent.Should().NotContain(external, "anyone who works actions edits an external team");
    }

    [Fact]
    public async Task NeedsYou_HoldsBothHalves_WhicheverIsReadLast()
    {
        var (_, failing) = await AddSource("Overview both halves feed");
        await Db(db => db.Sources.Where(s => s.Name == failing).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, "HTTP 500")));
        await using var r = await RenderAsync<AdminOverview>(app, "/admin");

        await r.Click(c => c.LoadDeferredAsync());
        await r.Click(c => c.LoadDeferredAsync());

        var needs = await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Needs);
        needs.Should().Contain(n => n.Title == $"{failing} is failing", "what's read with the page stays")
            .And.Contain(n => n.Title == "AI limit", "what's read after it's drawn joins it");
        needs.Select(n => n.Title).Should().OnlyHaveUniqueItems("read again, nothing is listed twice");
        Needs(WebUtility.HtmlDecode(await r.Html())).Should().NotContain("Nothing needs you");
    }

    [Fact]
    public async Task ASectionThatCantBeRead_SaysSo_AndDoesntClaimNothingNeedsYou()
    {
        // An analyst who isn't an administrator: the page's policy keeps them out, but the services refuse too, and each
        // section says what it couldn't read rather than showing nothing or "Nothing needs you".
        await using var r = await RenderAsync<AdminOverview>(app, "/admin", @as: new SignIn("dev:overview-analyst", "Analyst Only", "Analyst"));
        await r.Click(c => c.LoadDeferredAsync());
        var html = WebUtility.HtmlDecode(await r.Html());

        html.Should().Contain("The health checks didn't run.");
        Section(html, "ov-recent").Should().Contain("The audit log couldn't be read.");
        Needs(html).Should().Contain("Couldn't read").And.NotContain("Nothing needs you");
    }

    [Fact]
    public async Task GettingStarted_AndTheIndex_StayOnTheOverview()
    {
        var html = await OverviewAsync();
        html.Should().Contain("<h1 class=\"tide-admin-title\">Overview</h1>").And.Contain("All pages")
            .And.Contain("href=\"admin/teams\"").And.Contain("href=\"admin/system/audit\"");
        foreach (var page in Tide.Web.Components.Layout.AdminLayout.Groups.Skip(1).SelectMany(g => g.Items))
            html.Should().Contain(page.About);
    }
}

/// <summary>An install in June with nothing wrong that the Overview reads: Needs you says so.</summary>
public class QuietOverviewApp : TideApp
{
    protected override TimeProvider? Time { get; } = new ManualClock(new DateTimeOffset(2026, 6, 10, 15, 0, 0, TimeSpan.Zero));
}

[Trait(Areas.Trait, Areas.Administration)]
public class QuietOverviewTests(QuietOverviewApp app) : IClassFixture<QuietOverviewApp>
{
    [Fact]
    public async Task NothingNeedsYou_SaysSo_OnceEverythingIsRead()
    {
        await using var r = await RenderAsync<AdminOverview>(app, "/admin");
        (await r.Html()).Should().NotContain("Nothing needs you", "Diagnostics' warnings aren't read yet");
        await r.Click(c => c.LoadDeferredAsync());
        var needs = await r.Renderer.Dispatcher.InvokeAsync(() => r.Component.Needs);
        needs.Should().BeEmpty();
        (await r.Html()).Should().Contain("Nothing needs you.");
    }
}
