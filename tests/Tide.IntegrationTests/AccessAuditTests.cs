using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tide.Application.Actions;
using Tide.Application.Api;
using Tide.Application.Articles;
using Tide.Application.History;
using Tide.Application.Operations;
using Tide.Application.Preferences;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Application.Trends;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Security;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>Downloads over HTTP leave a record: an export above TLP:GREEN, a period's report or articles, every file, the
/// configuration bundle and the audit log's CSV are in the audit log, as the Download kind and the downloaded action.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class DownloadAuditTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task<T> As<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await work(scope.ServiceProvider);
    }

    // The audit log's downloads of one record, newest first, as the page reads them.
    private Task<IReadOnlyList<AuditRow>> Downloads(string key) => As(async sp =>
        (await sp.GetRequiredService<AuditLogService>().PageAsync(new AuditFilter { Kind = DownloadAudit.EntityType, Key = key })).Rows);

    private async Task<(int Number, Guid FileId)> ActionWithFile(string name, byte[] bytes) => await As(async sp =>
    {
        var team = (await sp.GetRequiredService<TeamService>().ListAsync())[0].Id;
        var actions = sp.GetRequiredService<ActionService>();
        var number = await actions.CreateAsync(new ActionForm { Title = "download-audit " + name, TeamId = team });
        var id = (await actions.GetAsync(number))!.Action.Id;
        var file = (await sp.GetRequiredService<ActionFileService>().AddAsync(id, [new ActionFileUpload(name, bytes)])).Single();
        return (number, file.FileId);
    });

    private Task SetZip(Application.Files.ZipDownloads mode) => As(async sp =>
    {
        await sp.GetRequiredService<OperationalSettingsService>().SaveAsync(new Dictionary<string, string?> { [OperationalSettings.ZipDownloads] = mode.ToString() });
        return true;
    });

    [Fact]
    public async Task AnExport_IsAudited_OnlyAboveGreen_WithItsCeilingAndSize()
    {
        var article = await As(sp => sp.GetRequiredService<ArticleService>().CreateAsync("Download audit export", "Vendor", null, TlpLevel.Amber));
        var key = $"article/{article}";

        (await app.CreateClient().GetAsync($"/exports/article/{article}?tlp=green")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Downloads(key)).Should().BeEmpty("an export held to TLP:GREEN is in the access log only");

        var amber = await app.CreateClient().GetAsync($"/exports/article/{article}?format=csv&tlp=amber");
        amber.StatusCode.Should().Be(HttpStatusCode.OK);
        var size = (await amber.Content.ReadAsByteArrayAsync()).Length;
        (await app.CreateClient().GetAsync($"/exports/article/{article}")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "no ceiling is refused, not every level");
        (await app.CreateClient().GetAsync($"/exports/article/{article}?tlp=red")).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await Downloads(key);
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.Action == AuditAction.Downloaded && r.Kind == "Download" && r.What == "downloaded");
        var csv = rows.Single(r => r.Record.EndsWith(".csv", StringComparison.Ordinal));
        csv.Record.Should().Be("tide-article-download-audit-export-amber.csv");
        csv.Changes.Should().Contain(c => c.Field == "TLP ceiling" && c.After == "TLP:AMBER");
        csv.Changes.Should().Contain(c => c.Field == "Route" && c.After == "/exports/{scope}/{key}");
        csv.Changes.Should().Contain(c => c.Field == "Bytes" && c.After == size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        rows.Single(r => r != csv).Changes.Should().Contain(c => c.Field == "TLP ceiling" && c.After == "TLP:RED");
    }

    [Fact]
    public async Task ThePeriodsArticlesCsv_IsAudited_WithTheHighestTlpInIt()
    {
        const string route = "/trends/articles.csv";
        await As(async sp =>
        {
            var id = await sp.GetRequiredService<ArticleService>().CreateAsync("Download audit trends", "Vendor", null, TlpLevel.Red);
            await using var db = await sp.GetRequiredService<Application.Abstractions.IAppDbContextFactory>().CreateAsync();
            // Trends counts no drafts.
            return await db.Articles.Where(a => a.Id == id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, ArticleStatus.Ready));
        });
        var month = await As(sp => Task.FromResult(sp.GetRequiredService<Application.Org.OrgClock>().Today.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)));

        var res = await app.CreateClient().GetAsync($"{route}?p={month}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadAsStringAsync()).Should().Contain("Download audit trends");
        (await app.CreateClient().GetAsync($"{route}?p={month}&line=nothing:here")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        // A month with nothing in it is still a download, with no marking to give.
        (await app.CreateClient().GetAsync($"{route}?p=2001-01")).StatusCode.Should().Be(HttpStatusCode.OK);

        var full = (await Downloads($"articles/{month}")).Should().ContainSingle("a line that isn't there sends nothing").Which;
        full.Record.Should().Be($"tide-articles-{month}.csv");
        full.What.Should().Be("downloaded");
        full.Changes.Should().Contain(c => c.Field == "TLP ceiling" && c.After == "TLP:RED");
        (await Downloads("articles/2001-01")).Should().ContainSingle().Which.Changes.Should().NotContain(c => c.Field == "TLP ceiling");
    }

    [Fact]
    public async Task ThePeriodsReportCsv_IsAudited_WithTheHighestTlpInIt()
    {
        const string route = "/reports/export.csv";
        (await app.CreateClient().GetAsync($"{route}?p=2025-06")).StatusCode.Should().Be(HttpStatusCode.OK);
        await As(sp => sp.GetRequiredService<ReportService>()
            .SaveAssessmentAsync(new Period(PeriodKind.Month, 2025, 6), "teams", "Patching lagged", TlpLevel.Red, null));
        (await app.CreateClient().GetAsync($"{route}?p=2025-06")).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await Downloads("report/2025-06");
        rows.Should().HaveCount(2).And.OnlyContain(r => r.What == "downloaded");
        rows.Single(r => r.Record == "tide-report-2025-06-amber.csv").Changes.Should().Contain(c => c.Field == "TLP ceiling" && c.After == "TLP:AMBER");
        rows.Single(r => r.Record == "tide-report-2025-06-red.csv").Changes.Should().Contain(c => c.Field == "TLP ceiling" && c.After == "TLP:RED");
        app.SecurityEvents.Of(SecurityEventKind.ExportAboveGreen).Should().ContainSingle(e => e.What.Contains("report/2025-06") && e.What.Contains("TLP:RED"), "the event says which period's report went");
    }

    [Fact]
    public async Task EveryFileDownload_PlainOrZipped_IsAudited()
    {
        var (_, fileId) = await ActionWithFile("audited.log", Samples.Text("one line"));
        (await app.CreateClient().GetAsync($"/files/{fileId}/download")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.CreateClient().GetAsync($"/files/{fileId}/zip")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.CreateClient().GetAsync($"/files/{Guid.NewGuid()}/download")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var rows = await Downloads(fileId.ToString());
        rows.Select(r => r.Record).Should().BeEquivalentTo(["audited.log", "audited.log.zip"]);
        rows.Should().OnlyContain(r => r.Changes.Any(c => c.Field == "Bytes" && c.After == "8"), "the zip's record gives the file's own size");
        rows.Select(r => r.Changes.Single(c => c.Field == "Route").After).Should().BeEquivalentTo(["/files/{id:guid}/download", "/files/{id:guid}/zip"]);
    }

    [Fact]
    public async Task TheConfigurationBundle_AndTheAuditCsv_AreAudited_AndTheLogFindsThemByActionAndKind()
    {
        (await app.CreateClient().GetAsync("/admin/system/config-bundle.json")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.CreateClient().GetAsync("/admin/system/tide.config.psd1")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.CreateClient().GetAsync("/admin/system/audit.csv")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Downloads("/admin/system/config-bundle.json")).Should().ContainSingle().Which.Record.Should().StartWith("tide-config-bundle-");
        (await Downloads("/admin/system/tide.config.psd1")).Should().ContainSingle();
        (await Downloads("/admin/system/audit.csv")).Should().ContainSingle().Which.Record.Should().StartWith("tide-audit-log-");

        var byAction = await As(async sp => (await sp.GetRequiredService<AuditLogService>().PageAsync(new AuditFilter { Action = AuditAction.Downloaded })).Rows);
        byAction.Should().NotBeEmpty().And.OnlyContain(r => r.EntityType == DownloadAudit.EntityType);
        AuditKinds.All.Should().Contain(k => k.Type == DownloadAudit.EntityType && k.Name == "Download");

        var csv = await (await app.CreateClient().GetAsync("/admin/system/audit.csv?kind=Download")).Content.ReadAsStringAsync();
        csv.Should().Contain(",downloaded,Download,");
    }

    // The dev sign-in the HTTP client is signed in as, and a pass minted for it.
    private string Me => app.Services.GetRequiredService<IOptions<DevAuthOptions>>().Value.UserId;

    private string Pass(Guid fileId, string? userId = null, DateTimeOffset? expires = null)
    {
        var passes = app.Services.GetRequiredService<PlainDownloads>();
        var pass = expires is { } at ? passes.Mint(fileId, userId ?? Me, at) : passes.Mint(fileId, userId ?? Me);
        return Uri.EscapeDataString(pass);
    }

    [Fact]
    public async Task ARiskyFilesPlainDownload_GoesToTheZip_UnlessItCarriesAValidPass_AndUnderAlwaysIsRefused()
    {
        var (_, risky) = await ActionWithFile("dropper.exe", Samples.FakeProgram);
        var (_, calm) = await ActionWithFile("calm.txt", Samples.Text("calm"));
        var (_, other) = await ActionWithFile("other.exe", Samples.FakeProgram);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        async Task ShouldGoToTheZip(string query, string because)
        {
            var res = await client.GetAsync($"/files/{risky}/download{query}");
            res.StatusCode.Should().Be(HttpStatusCode.Redirect, because);
            res.Headers.Location!.OriginalString.Should().EndWith($"/files/{risky}/zip");
        }

        await SetZip(Application.Files.ZipDownloads.RiskyOnly);
        await ShouldGoToTheZip("", "a bare link (one in a comment, say) doesn't send a file that can run");
        await ShouldGoToTheZip("?plain=1", "a link written by hand can't say it was chosen as is");
        await ShouldGoToTheZip("?plain=" + Uri.EscapeDataString("CfDJ8forged-pass"), "a forged pass");
        await ShouldGoToTheZip("?plain=" + Pass(other), "a pass for another file");
        await ShouldGoToTheZip("?plain=" + Pass(risky, "dev:someone-else"), "a pass minted for someone else");
        await ShouldGoToTheZip("?plain=" + Pass(risky, expires: DateTimeOffset.UtcNow.AddMinutes(-1)), "an expired pass");

        var asIs = await client.GetAsync($"/files/{risky}/download?plain={Pass(risky)}");
        asIs.StatusCode.Should().Be(HttpStatusCode.OK, "the Files list's \"as is\" pass, for this file and this person");
        (await asIs.Content.ReadAsByteArrayAsync()).Should().Equal(Samples.FakeProgram);
        (await client.GetAsync($"/files/{calm}/download")).StatusCode.Should().Be(HttpStatusCode.OK, "a file that can't run isn't zipped first");
        (await Downloads(risky.ToString())).Should().ContainSingle("the redirects sent nothing");
        PlainDownloads.Lifetime.Should().Be(TimeSpan.FromMinutes(10));

        try
        {
            await SetZip(Application.Files.ZipDownloads.Always);
            (await client.GetAsync($"/files/{calm}/download")).StatusCode.Should().Be(HttpStatusCode.Redirect);
            var refused = await client.GetAsync($"/files/{risky}/download?plain={Pass(risky)}");
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "under Always not even a valid pass gets the plain file");
            (await refused.Content.ReadAsStringAsync()).Should().Contain("zip");
            (await client.GetAsync($"/files/{calm}/download?plain=1")).StatusCode.Should().Be(HttpStatusCode.Redirect);
            (await client.GetAsync($"/files/{calm}/zip")).StatusCode.Should().Be(HttpStatusCode.OK);

            await SetZip(Application.Files.ZipDownloads.Never);
            (await client.GetAsync($"/files/{risky}/download")).StatusCode.Should().Be(HttpStatusCode.OK, "under Never every file is sent as it is");
        }
        finally { await SetZip(Application.Files.ZipDownloads.RiskyOnly); }
    }

    [Fact]
    public async Task TheApi_ZipsEveryFile_UnderAlways_WhateverZipSays()
    {
        var (number, fileId) = await ActionWithFile("api-calm.txt", Samples.Text("calm"));
        var token = await As(async sp => (await sp.GetRequiredService<ApiTokenService>().IssueAsync("zip always", [ApiScopes.ActionsRead], TlpLevel.Amber, 1)).Token);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var url = $"/api/v1/actions/{number}/files/{fileId}";

        (await client.GetAsync(url)).Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream", "RiskyOnly: the caller chooses");
        try
        {
            await SetZip(Application.Files.ZipDownloads.Always);
            (await client.GetAsync(url)).Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
            (await client.GetAsync(url + "?zip=false")).Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        }
        finally { await SetZip(Application.Files.ZipDownloads.RiskyOnly); }
    }

    [Fact]
    public async Task TheApi_ZipsARiskyFileForAPerson_AsTheAppsOwnDownloadDoes_ButATokenGetsItAsItIs()
    {
        var (number, fileId) = await ActionWithFile("api-dropper.exe", Samples.FakeProgram);
        var (calmNumber, calmId) = await ActionWithFile("api-person-calm.txt", Samples.Text("calm"));
        var token = await As(async sp => (await sp.GetRequiredService<ApiTokenService>().IssueAsync("risky as is", [ApiScopes.ActionsRead], TlpLevel.Amber, 1)).Token);
        var tokenClient = app.CreateClient();
        tokenClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var person = app.CreateClient();
        var url = $"/api/v1/actions/{number}/files/{fileId}";
        await SetZip(Application.Files.ZipDownloads.RiskyOnly);

        var zipped = await person.GetAsync(url);
        zipped.StatusCode.Should().Be(HttpStatusCode.OK);
        zipped.Content.Headers.ContentType!.MediaType.Should().Be("application/zip", "a person who follows a link gets the zip, as the app's own download would send");
        (await person.GetAsync(url + "?zip=false")).Content.Headers.ContentType!.MediaType.Should().Be("application/zip", "?zip can't turn zip first off");
        (await person.GetAsync($"/api/v1/actions/{calmNumber}/files/{calmId}")).Content.Headers.ContentType!.MediaType
            .Should().Be("application/octet-stream", "a file that can't run isn't zipped first");

        var plain = await tokenClient.GetAsync(url);
        plain.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream", "a token chooses, as before");
        (await plain.Content.ReadAsByteArrayAsync()).Should().Equal(Samples.FakeProgram);

        try
        {
            await SetZip(Application.Files.ZipDownloads.Never);
            (await person.GetAsync(url)).Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream", "under Never every file is sent as it is");
        }
        finally { await SetZip(Application.Files.ZipDownloads.RiskyOnly); }
    }

    [Fact]
    public async Task AnActionFile_StoredBeforeItsKindWasRisky_IsListedAndDownloadedZipFirst_ByItsName()
    {
        var (number, fileId) = await ActionWithFile("older-jump.rdp", Samples.Text("full address:s:host.example.org"));
        // As it was stored before .rdp was on the risky list: no risk recorded.
        await As(async sp =>
        {
            await using var db = await sp.GetRequiredService<Tide.Application.Abstractions.IAppDbContextFactory>().CreateAsync();
            var row = await db.ActionFiles.SingleAsync(f => f.FileId == fileId);
            row.RiskReason = null;
            await db.SaveChangesAsync();
            return true;
        });
        await SetZip(Application.Files.ZipDownloads.RiskyOnly);

        var listed = await As(async sp => (await sp.GetRequiredService<ActionService>().GetAsync(number))!.Files.Live.Single());
        listed.RiskReason.Should().NotBeNull("the Files list judges it by its name");
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        var res = await client.GetAsync($"/files/{fileId}/download");
        res.StatusCode.Should().Be(HttpStatusCode.Redirect, "its download goes to the zip, as the list says");
        res.Headers.Location!.OriginalString.Should().EndWith($"/files/{fileId}/zip");
        (await client.GetAsync($"/api/v1/actions/{number}/files/{fileId}")).Content.Headers.ContentType!.MediaType
            .Should().Be("application/zip", "a person's API download is zipped too");
    }
}

/// <summary>Reminders go only to people who still have access: roles (as last seen) that show what the email shows, and a
/// sign-in within Notifications:ActiveWithinDays. A team mailbox is never held to it; the run's note counts who was left out.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class InactiveRecipientTests : IDisposable
{
    private readonly TestDb _db = new();

    public InactiveRecipientTests() => _db.User.Roles = new HashSet<AppRole> { AppRole.Analyst, AppRole.Admin };

    public void Dispose() => _db.Dispose();

    private async Task Person(string sid, string roles, int daysSinceSeen = 0)
    {
        await using var ctx = _db.Context();
        ctx.Users.Add(new AppUser
        {
            Sid = sid, DisplayName = sid, Email = sid.ToLowerInvariant() + "@example.org", RolesCsv = roles,
            LastSeenUtc = DateTimeOffset.UtcNow.AddDays(-daysSinceSeen),
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<Guid> TeamOf(string? mailbox, params string[] members)
    {
        var team = await _db.Teams().AddAsync("Team " + Guid.NewGuid().ToString("N")[..6], null, mailbox);
        foreach (var m in members) await _db.Teams().AddMemberAsync(team, m, m);
        return team;
    }

    private IEnumerable<string> To => _db.Email.Sent.SelectMany(m => m.To);

    [Fact]
    public async Task Overdue_SkipsAMemberWhoHasntSignedInLately_OrHasNoRoleToReadActions_AndSaysHowMany()
    {
        await Person("S-ACTIVE", "ActionOwner");
        await Person("S-STALE", "Analyst", daysSinceSeen: 40);
        await Person("S-READER", "Reader");
        var team = await TeamOf(null, "S-ACTIVE", "S-STALE", "S-READER");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch it", TeamId = team, DueDate = _db.Clock.Today.AddDays(-3) });
        var log = new ReminderLog();

        (await _db.Reminders(log: log).RunAsync(ReminderKind.Overdue)).Should().Be(1);

        To.Should().Equal("s-active@example.org");
        log.Last(ReminderKind.Overdue)!.Note.Should().Be(ReminderService.InactiveNote(2, 30));
    }

    [Fact]
    public async Task AnInactiveAssignee_IsPassedOver_ForTheTeamMailbox_WhichIsNeverHeldToTheRule()
    {
        await Person("S-GONE", "Analyst", daysSinceSeen: 90);
        await Person("S-NOROLE", "");
        var team = await TeamOf("defense@example.org", "S-NOROLE", "S-GONE");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Gone's", TeamId = team, DueDate = _db.Clock.Today, AssigneeId = "S-GONE", AssigneeName = "Gone" });
        var log = new ReminderLog();

        (await _db.Reminders(log: log).RunAsync(ReminderKind.DueSoon)).Should().Be(1);

        To.Should().Equal("defense@example.org");
        log.Last(ReminderKind.DueSoon)!.Note.Should().Be(ReminderService.InactiveNote(1, 30));
    }

    [Fact]
    public async Task TheSetting_SetsHowLatelyCounts()
    {
        await Person("S-STALE", "Analyst", daysSinceSeen: 40);
        var team = await TeamOf(null, "S-STALE");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Patch it", TeamId = team, DueDate = _db.Clock.Today.AddDays(-3) });
        var log = new ReminderLog();

        (await _db.Reminders(new ReminderOptions { ActiveWithinDays = 60 }, log: log).RunAsync(ReminderKind.Overdue)).Should().Be(1);
        To.Should().Equal("s-stale@example.org");
        log.Last(ReminderKind.Overdue)!.Note.Should().BeNull();

        new ReminderOptions().ActiveWithinDays.Should().Be(30, "the default");
        new ReminderOptions { ActiveWithinDays = 0 }.ActiveDays.Should().Be(1);
        OperationalSettings.Normalize(OperationalSettings.ActiveWithinDays, " 45 ").Should().Be("45");
        OperationalSettings.Problem(OperationalSettings.ActiveWithinDays, "0").Should().Be("Days since someone last signed in is a whole number from 1 to 365.");
        OperationalSettings.Problem(OperationalSettings.ActiveWithinDays, "366").Should().NotBeNull();
        SettingsCatalog.InApp.Should().ContainSingle(s => s.Key == "Notifications:ActiveWithinDays" && s.Group == "Reminders" && s.EditedIn == "admin/teams");
    }

    [Fact]
    public async Task TheWeeklyDigest_GoesOnlyToActiveMembers()
    {
        await Person("S-ACTIVE", "Viewer");
        await Person("S-READER", "Reader");
        var team = await TeamOf(null, "S-ACTIVE", "S-READER");
        await _db.Actions().CreateAsync(new ActionForm { Title = "Open one", TeamId = team });
        var log = new ReminderLog();

        (await _db.Reminders(log: log).RunAsync(ReminderKind.Digest)).Should().BeGreaterThan(0);

        To.Should().Contain("s-active@example.org").And.NotContain("s-reader@example.org");
        log.Last(ReminderKind.Digest)!.Note.Should().Be(ReminderService.InactiveNote(1, 30));
    }

    [Fact]
    public async Task APersonalDigest_IsntSentToSomeoneWhoHasntSignedInLately()
    {
        await Person("S-ACTIVE", "ActionOwner");
        await Person("S-STALE", "ActionOwner", daysSinceSeen: 31);
        var team = await TeamOf(null, "S-ACTIVE", "S-STALE");
        await using (var ctx = _db.Context())
        {
            foreach (var who in new[] { "S-ACTIVE", "S-STALE" })
                ctx.UserPreferences.Add(new UserPreference { UserId = who, Name = UserPreferences.NotifyDigest, Value = UserPreferences.Daily, UpdatedAtUtc = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync();
        }
        foreach (var who in new[] { "S-ACTIVE", "S-STALE" })
            await _db.Actions().CreateAsync(new ActionForm { Title = who + "'s", TeamId = team, AssigneeId = who, AssigneeName = who });
        var log = new ReminderLog();

        (await _db.Reminders(log: log).RunAsync(ReminderKind.PersonalDigest)).Should().Be(1);

        To.Should().Equal("s-active@example.org");
        log.Last(ReminderKind.PersonalDigest)!.Note.Should().Be(ReminderService.InactiveNote(1, 30));
    }
}
