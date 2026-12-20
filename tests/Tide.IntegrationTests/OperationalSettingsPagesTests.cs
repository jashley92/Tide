using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Intake;
using Tide.Application.Operations;
using Tide.Application.Org;
using Tide.Application.Settings;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;

namespace Tide.IntegrationTests;

/// <summary>The settings forms, rendered in the real app: each shows the setting in force and saves it.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class OperationalSettingsPagesTests(TideApp app) : IClassFixture<TideApp>
{
    private async Task<string?> Saved(string key)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
        return db.Settings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefault();
    }

    [Fact]
    public async Task OrganizationSettings_ListTheHolidays_WithWaysToAddThem()
    {
        // A day far ahead, so no other test's brief day or deadline meets it; removed again afterwards.
        var day = new DateOnly(2031, 3, 4);
        var clock = app.Services.GetRequiredService<OrgClock>();
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            db.Holidays.Add(new Tide.Domain.Entities.Holiday { Date = day, Name = "Founders' Day" });
            await db.SaveChangesAsync();
            await HolidayService.LoadAsync(db, clock);
        }
        try
        {
            await using var r = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization?item=holidays");
            var html = await r.Html();
            html.Should().Contain("id=\"holidays-title\"").And.Contain("Tue Mar 4, 2031").And.Contain("Founders&#x27; Day")
                .And.Contain("id=\"holiday-date\"").And.Contain("id=\"holiday-ics\"").And.Contain("Add holiday");
        }
        finally
        {
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            db.Holidays.Remove(db.Holidays.Single(h => h.Date == day));
            await db.SaveChangesAsync();
            await HolidayService.LoadAsync(db, clock);
        }
    }

    [Fact]
    public async Task OrganizationSettings_ShowTheZoneInForce_AndAskBeforeChangingIt()
    {
        await using var r = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization");
        var html = await r.Html();
        html.Should().Contain("<h1 class=\"tide-admin-title\">Organization settings</h1>")
            .And.Contain("id=\"org-zone\"").And.Contain("America/New York (UTC")
            .And.Contain("value=\"Cyber Threat Intelligence\"").And.NotContain("id=\"org-meeting\"", "the meeting is a section of its own");

        // The same zone saves without asking; nothing was changed, so nothing is written.
        await r.Click(c => c.Save());
        (await Saved(OperationalSettings.TimeZone)).Should().BeNull();

        r.Component.Zone = "Asia/Tokyo";
        await r.Press(c => c.Save());
        var asked = await r.HtmlOnce("Change the time zone to Asia/Tokyo?");
        asked.Should().Contain("Change the time zone to Asia/Tokyo?").And.Contain("reminder");
        (await Saved(OperationalSettings.TimeZone)).Should().NotBe("Asia/Tokyo", "nothing changes until it's confirmed");
        app.Services.GetRequiredService<OrgClock>().Zone.Id.Should().NotBe("Asia/Tokyo");
    }

    // Two administrators with the page open from before either saved: each save sends only what was changed on its page.
    [Fact]
    public async Task OrganizationSettings_TwoAdministratorsChangingDifferentSettings_BothChangesStand()
    {
        await using var first = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization");
        await using var second = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization");

        first.Component.StaleOpen = "7";
        await first.Click(c => c.Save());
        second.Component.StaleBlocked = "9";
        await second.Click(c => c.Save());

        (await Saved(OperationalSettings.StaleOpenDays)).Should().Be("7", "the second page didn't change it, so it doesn't put back what it showed");
        (await Saved(OperationalSettings.StaleBlockedDays)).Should().Be("9");
        Toasts(second).Select(t => t.Message).Should().Equal("Saved.");
    }

    [Fact]
    public async Task OrganizationSettings_TwoAdministratorsChangingTheSameSetting_TheSecondIsToldToReload()
    {
        await using var first = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization");
        await using var second = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization");

        first.Component.GuideLinkDays = "20";
        await first.Click(c => c.Save());
        second.Component.GuideLinkDays = "30";
        await second.Click(c => c.Save());

        (await Saved(OperationalSettings.GuideLinkDays)).Should().Be("20", "the first change isn't overwritten");
        Toasts(second).Should().ContainSingle(t => t.Message.StartsWith("Someone else changed a setting you changed here"));
    }

    private static IReadOnlyList<Tide.Web.Services.ToastService.Toast> Toasts<T>(ComponentHarness.Rendered<T> r) where T : Microsoft.AspNetCore.Components.IComponent =>
        r.Scope.ServiceProvider.GetRequiredService<Tide.Web.Services.ToastService>().Toasts;

    [Fact]
    public async Task TeamsAndSla_EditsTheReminders()
    {
        await using var r = await ComponentHarness.RenderAsync<TeamsAdmin>(app, "/admin/teams");
        var html = await r.Html();
        html.Should().Contain("id=\"rem-time\"").And.Contain("id=\"rem-on-DueSoon\"").And.Contain("id=\"rem-digest-day\"")
            .And.Contain("id=\"rem-bnr-to\"").And.Contain($"id=\"{Tide.Web.Components.Shared.SettingField.Anchor(OperationalSettings.ReminderTime)}\"").And.Contain("Run now");
        await r.Click(c => c.SaveAll());
        // Saved as the form showed it: nothing was changed, so the server's values stand and nothing is written.
        (await Saved(OperationalSettings.ReminderTime)).Should().BeNull();
        (await Saved(OperationalSettings.DigestDay)).Should().BeNull();
        (await Saved(OperationalSettings.DueSoon)).Should().BeNull();
    }

    [Fact]
    public async Task TeamsAndSla_NewExternalTeamsCanStartWithRemindersOff_AndExternalTeamsAddFormStartsSo()
    {
        await using var r = await ComponentHarness.RenderAsync<TeamsAdmin>(app, "/admin/teams");
        var html = await r.Html();
        html.Should().Contain("id=\"rem-ext-new\"").And.Contain("New external teams start with their reminders on");
        var form = typeof(TeamsAdmin).GetField("_rem", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var on = form.GetValue(r.Component)!.GetType().GetProperty("NewExternalTeamsOn")!;
        on.GetValue(form.GetValue(r.Component)).Should().Be(true, "on until an administrator turns it off");
        try
        {
            await r.Renderer.Dispatcher.InvokeAsync(() => on.SetValue(form.GetValue(r.Component), false));
            await r.Click(c => c.SaveAll());
            (await Saved(OperationalSettings.ExternalRemindersNewTeams)).Should().Be("false");
            on.GetValue(form.GetValue(r.Component)).Should().Be(false, "the form shows what was just saved");

            await using var page = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.ExternalTeams>(app, "/teams/external");
            page.Component.NewForm.RemindersOn.Should().BeFalse("a new team starts as the setting says, at once");
        }
        finally
        {
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            db.Settings.RemoveRange(db.Settings.Where(s => s.Key == OperationalSettings.ExternalRemindersNewTeams));
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<SavedSettings>().RefreshAsync(scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>());
        }
        await using var after = await ComponentHarness.RenderAsync<Tide.Web.Components.Pages.ExternalTeams>(app, "/teams/external");
        after.Component.NewForm.RemindersOn.Should().BeTrue("back to the server's value once the saved one is gone");
    }

    [Fact]
    public async Task TeamsAndSla_AChangedReminderTime_IsSaved_AndStaysOnTheForm()
    {
        await using var r = await ComponentHarness.RenderAsync<TeamsAdmin>(app, "/admin/teams");
        var form = typeof(TeamsAdmin).GetField("_rem", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        object Rem() => form.GetValue(r.Component)!;
        void Set(string name, object value) => Rem().GetType().GetProperty(name)!.SetValue(Rem(), value);
        TimeOnly Get(string name) => (TimeOnly)Rem().GetType().GetProperty(name)!.GetValue(Rem())!;

        await r.Renderer.Dispatcher.InvokeAsync(() =>
        {
            Set("ReminderTime", new TimeOnly(9, 30));
            Set("DigestTime", new TimeOnly(14, 15));
            Set("BriefNotReadyTime", new TimeOnly(9, 45));
        });
        await r.Click(c => c.SaveAll());

        (await Saved(OperationalSettings.ReminderTime)).Should().Be("09:30");
        (await Saved(OperationalSettings.DigestTime)).Should().Be("14:15");
        (await Saved(OperationalSettings.BriefNotReadyTime)).Should().Be("09:45");
        Get("ReminderTime").Should().Be(new TimeOnly(9, 30), "the form shows what was just saved, not the value before it");
        Get("DigestTime").Should().Be(new TimeOnly(14, 15));
        Get("BriefNotReadyTime").Should().Be(new TimeOnly(9, 45));
    }

    [Fact]
    public async Task Sources_EditsPollingAndCveEnrichment()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
        var html = await r.Html();
        html.Should().Contain("id=\"intake-on\"").And.Contain("id=\"intake-keep\"").And.Contain("id=\"intake-min\"").And.Contain("id=\"intake-read\"")
            .And.Contain("id=\"cve-on\"").And.Contain("id=\"cve-hours\"").And.NotContain("Intake:Enabled");
        await r.Click(c => c.SaveAll());
        // Saved as shown, unchanged: the server's values stand, and nothing is written over them.
        (await Saved(OperationalSettings.RetentionDays)).Should().BeNull();
        (await Saved(OperationalSettings.ReadSeconds)).Should().BeNull();
        (await Saved(OperationalSettings.CveRefreshHours)).Should().BeNull();
    }

    // The last run's error read as part of its summary: "2 from NVD, 0 from CVE.org.NVD: services.nvd.nist.gov didn't answer…".
    [Fact]
    public async Task Sources_TheLastCveRun_SetsItsErrorApartFromItsSummary()
    {
        var log = app.Services.GetRequiredService<CveRunLog>();
        var before = log.Last;
        log.Last = new CveRun(DateTimeOffset.UtcNow, 1781, 0, 2, "NVD: services.nvd.nist.gov didn't answer within 60 seconds.");
        try
        {
            await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
            (await r.Html()).Should().Contain("2 from NVD, 0 from CVE.org. <span class=\"text-danger\">NVD: services.nvd.nist.gov");
        }
        finally { log.Last = before; }
    }

    [Fact]
    public async Task Sources_ARefreshUnderWay_SaysSo()
    {
        var log = app.Services.GetRequiredService<CveRunLog>();
        var at = DateTimeOffset.UtcNow.AddMinutes(-16);
        log.TryStart(at).Should().BeTrue();
        try
        {
            await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
            (await r.Html()).Should().Contain($"Refreshing now (started {Tide.Web.Components.Shared.Ui.When(app.Services.GetRequiredService<OrgClock>(), at)}).");
        }
        finally { log.Finished(); }
    }

    [Fact]
    public async Task Sources_TheStarterList_AddsOneInAClick_OrEveryRecommendedOne_Paused()
    {
        await using (var defaults = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources"))
            (await defaults.Html()).Should().NotContain("id=\"starter\"", "it's its own item")
                .And.Contain("href=\"admin/sources?item=starter\"", "the list's row goes to it");
        await using (var added = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources?item=new"))
            (await added.Html()).Should().NotContain("id=\"starter\"").And.Contain("href=\"admin/sources?item=starter\"", "Add source points to it");
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources?item=starter");
        var html = await r.Html();
        html.Should().Contain("id=\"starter\"").And.Contain("<details").And.Contain("More sources (")
            .And.Contain("id=\"starter-TheRecord\"").And.Contain("id=\"starter-TheHackerNews\"");
        var recommended = StarterSources.All.Where(s => s.Recommended).Select(s => s.Name).ToList();
        r.Component.StarterLeft(true).Should().BeEquivalentTo(recommended);
        html.Should().Contain($"Add all {recommended.Count} recommended");

        try
        {
            var first = recommended[0];
            await r.Click(c => c.AddStarter(first));
            r.Component.StarterLeft(true).Should().NotContain(first, "one click adds it");
            await r.Drawn();
            (await r.Html()).Should().NotContain($"id=\"{SourcesAdmin.StarterId(StarterSources.All.First(s => s.Name == first))}\"", "it shows as added");

            await r.Click(c => c.AddRecommended());
            r.Component.StarterLeft(true).Should().BeEmpty("each is here now");
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            var added = db.Sources.Where(s => recommended.Contains(s.Name)).ToList();
            added.Should().HaveCount(recommended.Count).And.OnlyContain(s => !s.Enabled);
            await r.Drawn();
            (await r.Html()).Should().Contain("Added").And.NotContain("Add all");
        }
        finally
        {
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            db.Sources.RemoveRange(db.Sources.Where(s => recommended.Contains(s.Name)));
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Sources_EditsTheSponsoredItems_AndTestsAPhraseAgainstTheListsAsTyped()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
        var html = await r.Html();
        html.Should().Contain("id=\"sponsored-on\"").And.Contain("role=\"switch\"").And.Contain("Skip sponsored items")
            .And.Contain("id=\"sponsored-markers\"").And.Contain("Sponsored by").And.Contain("id=\"sponsored-exceptions\"").And.Contain("state-sponsored")
            .And.Contain("id=\"sponsored-test\"").And.NotContain("Intake:SkipSponsored");
        var at = html.IndexOf("id=\"sponsored-on\"", StringComparison.Ordinal);
        html[html.LastIndexOf('<', at)..html.IndexOf('>', at)].Should().Contain("checked", "it's on by default");

        html.Should().Contain("Uses the lists as typed");

        r.Component.Probe = "Sponsored by TryHackMe";
        r.Component.Verdict().Marker.Should().Be("Sponsored by");
        r.Component.Probe = "State-sponsored hackers breach telecom giants";
        r.Component.Verdict().Should().Be(new SponsoredCheck(null, "state-sponsored"));
        r.Component.Probe = "[Partner] How MDR cuts dwell time";
        r.Component.Verdict().Sponsored.Should().BeFalse();
        r.Component.Markers += "\n[Partner]";
        r.Component.Verdict().Marker.Should().Be("[Partner]", "the Test box uses the lists as typed");

        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.SkipSponsored)).Should().BeNull("the switch wasn't changed, so it isn't written");
        (await Saved(OperationalSettings.SponsoredMarkers)).Should().EndWith("; Advertorial; [Partner]");
        (await Saved(OperationalSettings.SponsoredExceptions)).Should().BeNull("nor are the exceptions, left as they were");
    }

    [Fact]
    public async Task Sources_ChoosesTheUserAgent_AndRefusesACustomOneThatCouldSplitAHeader()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
        (await r.Html()).Should().Contain("id=\"agent-choice\"").And.Contain("Sends: <span class=\"tide-data text-break\">TIDE/")
            .And.NotContain("Intake:UserAgent");

        r.Component.GlobalAgent = UserAgentChoice.Custom;
        r.Component.CustomAgent = "evil/1.0\r\nX-Injected: yes";
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.CustomUserAgent)).Should().BeNull("a custom string with a line break isn't saved");
        (await r.Html()).Should().Contain("id=\"agent-error\"");

        r.Component.CustomAgent = " Acme-CTI/2.0 ";
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.UserAgent)).Should().Be("Custom");
        (await Saved(OperationalSettings.CustomUserAgent)).Should().Be("Acme-CTI/2.0");

        r.Component.GlobalAgent = UserAgentChoice.Browser;
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.UserAgent)).Should().Be("Browser");
        (await r.Html()).Should().Contain(Tide.Application.Intake.UserAgents.Browser);

        r.Component.GlobalAgent = UserAgentChoice.Tide;   // as the other tests expect
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.UserAgent)).Should().Be("Tide");
    }

    [Fact]
    public async Task Sources_ASourcesRefusedUserAgent_IsMarkedOnItsBox_AndNothingIsSaved()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources?item=new");
        r.Component.Form = new SourceForm { Name = "Tabbed agent", Url = "https://tabbed.example.org/feed.xml", PollMinutes = 60, Enabled = false,
            UserAgent = UserAgentChoice.Custom, CustomUserAgent = "Reader/1.0\tcafé" };
        await r.Click(c => c.Save());

        r.Component.SourceAgentProblem.Should().NotBeNull();
        (await r.Html()).Should().Contain("id=\"s-ua-error\"").And.Contain("aria-invalid=\"true\"");
        r.Component.Form.Should().NotBeNull("the form stays open to fix");
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
            db.Sources.Any(s => s.Name == "Tabbed agent").Should().BeFalse("a refused source isn't saved");

        r.Component.Form!.CustomUserAgent = "Reader/1.0";
        r.Component.Form = r.Component.Form;   // as reopening it does: the refusal goes
        r.Component.SourceAgentProblem.Should().BeNull();
    }

    [Fact]
    public async Task Sources_EditsTheAdvertLists_AndRefusesASelectorThatIsntOne()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
        (await r.Html()).Should().Contain("id=\"ad-selectors\"").And.Contain("ins.adsbygoogle").And.Contain("id=\"ad-labels\"")
            .And.Contain("Story continues below*").And.NotContain("Intake:AdSelectors");

        r.Component.AdSelectors += "\n.promo-inline";
        r.Component.AdLabels = "Advertisement\nRead more*";
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.AdSelectors)).Should().EndWith("; amp-sticky-ad; .promo-inline");
        (await Saved(OperationalSettings.AdLabels)).Should().Be("Advertisement; Read more*");

        r.Component.AdSelectors = "div[";
        await r.Click(c => c.SaveAll());
        (await Saved(OperationalSettings.AdSelectors)).Should().EndWith(".promo-inline", "a selector the parser refuses isn't saved");
    }

    // The sections save together, all or none: one refused value saves none of them, and what's typed in every section
    // stays, to put right and save again.
    [Fact]
    public async Task Sources_ARefusedSave_SavesNoSection_AndKeepsWhatsTypedInEvery()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
        r.Component.Markers += "\nUnsaved marker phrase";
        r.Component.IgnoredWords = "unsavedgroupword";
        r.Component.AdSelectors = "div[";

        var saved = true;
        await r.Click(async c => saved = await c.SaveAll());

        saved.Should().BeFalse("a selector the parser refuses refuses the lot");
        (await Saved(OperationalSettings.SponsoredMarkers) ?? "").Should().NotContain("Unsaved marker phrase", "nothing was saved");
        (await Saved(OperationalSettings.GroupIgnoredWords) ?? "").Should().NotContain("unsavedgroupword");
        r.Component.Markers.Should().EndWith("Unsaved marker phrase", "what's typed stays, to save again");
        r.Component.IgnoredWords.Should().Be("unsavedgroupword");
        r.Component.ChangedCount.Should().Be(3, "the save bar stays, with every change");
    }

    [Fact]
    public async Task MetricImports_TurnsTheDropFolderOnAndOff()
    {
        await using var r = await ComponentHarness.RenderAsync<MetricImportsPanel>(app, "/admin/metrics");
        (await r.Html()).Should().Contain("id=\"drop-on\"").And.Contain("id=\"drop-every\"").And.NotContain("Metrics:Import:DropFolderEnabled");
        await r.Click(c => c.SaveDropFolder());
        (await Saved(OperationalSettings.DropFolderPollMinutes)).Should().BeNull("nothing was changed, so nothing is written");
    }

    [Fact]
    public async Task Updates_SetsTheCheckInterval()
    {
        await using var r = await ComponentHarness.RenderAsync<UpdatesAdmin>(app, "/admin/system/updates");
        (await r.Html()).Should().Contain("id=\"upd-hours\"").And.Contain("min=\"6\"").And.Contain("max=\"168\"");
        await r.Click(c => c.SaveInterval());
        (await Saved(OperationalSettings.UpdateIntervalHours)).Should().BeNull("nothing was changed, so nothing is written");
    }

    [Fact]
    public async Task ServerConfiguration_NoLongerListsTheMovedSettings_AndSaysWhyTheRestStay()
    {
        await using var r = await ComponentHarness.RenderAsync<ServerConfigAdmin>(app, "/admin/system/server");
        // The server's settings, a group a row: the settings moved into the app are under "Changed in the app" instead.
        var keys = r.Component.List.All.SelectMany(g => g.Rows).Select(row => row.Info.Key).ToList();
        foreach (var key in OperationalSettings.Keys) keys.Should().NotContain(key);
        keys.Should().Contain("Intake:Proxy").And.Contain("Email:SmtpHost").And.Contain("Updates:Repository");
        var html = System.Net.WebUtility.HtmlDecode(await r.Html());
        html.Should().Contain("The server's settings control sign-in").And.Contain("id=\"server-configuration\"")
            .And.Contain("id=\"setting-sources\"").And.Contain("id=\"secrets\"");

        var email = SettingsCatalog.Server.Single(s => s.Key == "Email:SmtpHost").Group;
        await using var group = await ComponentHarness.RenderAsync<ServerConfigAdmin>(app, "/" + ServerConfigAdmin.GroupHref(email));
        group.Component.Group!.Name.Should().Be(email);
        (await group.Html()).Should().Contain(">Email:SmtpHost<").And.NotContain("id=\"secrets\"", "a group shows its settings alone");
    }

    [Fact]
    public async Task SettingSources_ListTheMovedSettings_WithWhereToChangeThem()
    {
        await using var r = await ComponentHarness.RenderAsync<SettingSourcesPanel>(app, "/admin/system/server");
        var html = await r.Html();
        html.Should().Contain(">Org:TimeZone<").And.Contain($"href=\"admin/organization#{Tide.Web.Components.Shared.SettingField.Anchor(OperationalSettings.TimeZone)}\"")
            .And.Contain(">Notifications:Digest:Day<").And.Contain(">Metrics:Import:PollMinutes<");
        SettingsCatalog.InApp.Should().Contain(s => s.Key == OperationalSettings.IntakeEnabled && s.EditedIn == "admin/sources");
    }
}
