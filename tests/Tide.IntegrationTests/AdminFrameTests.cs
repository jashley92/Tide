using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Files;
using Tide.Application.Operations;
using Tide.Application.Settings;
using Tide.Domain.Enums;
using Tide.Web.Components.Layout;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>The administration frame: the rail of every page, its settings search (in the rail and the command palette),
/// and a settings page's rows and save bar.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public class AdminFrameTests(TideApp app) : IClassFixture<TideApp>
{
    private static readonly DateOnly Day = new(2026, 12, 21);

    [Fact]
    public async Task TheRail_ListsEveryAdminPage_UnderItsGroup_WithTheCurrentOneMarked()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/teams");

        foreach (var page in AdminLayout.Groups.SelectMany(g => g.Items))
            html.Should().Contain($"href=\"{page.Href}\"", $"the rail links to {page.Title}");
        foreach (var group in AdminLayout.Groups.Where(g => g.Items.Length > 1))
            html.Should().Contain($">{System.Net.WebUtility.HtmlEncode(group.Label)}</p>", $"the rail names the {group.Label} group");
        html.Should().Contain("class=\"tide-admin-navlink active\" href=\"admin/teams\" aria-current=\"page\"")
            .And.Contain("<nav aria-label=\"Administration\">")
            .And.NotContain("tide-admin-tabs", "the groups aren't tabs any more");
        var rail = html[html.IndexOf("tide-admin-rail", StringComparison.Ordinal)..html.IndexOf("</nav>", html.IndexOf("tide-admin-rail", StringComparison.Ordinal), StringComparison.Ordinal)];
        rail.Split("aria-current=\"page\"").Length.Should().Be(2, "one page in the rail is the current one");
    }

    [Fact]
    public async Task TheRail_FoldsIntoAMenu_ThatNamesTheCurrentPage()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/organization");

        html.Should().MatchRegex("class=\"btn btn-outline-secondary btn-sm tide-admin-menu\" aria-expanded=\"false\"\\s+aria-controls=\"tide-admin-nav\"");
        html.Should().MatchRegex("tide-admin-menu.*?<span>Organization settings</span>", "the menu button says where you are");
    }

    [Fact]
    public void TheSearch_FindsEverySettingInTheApp_ByItsLabel_LinkedToItsRow()
    {
        foreach (var s in SettingsCatalog.InApp)
            AdminSearch.Find(s.Label).Should().Contain(f => f.Href == AdminLayout.SettingHref(s), $"\"{s.Label}\" is found");
    }

    [Fact]
    public void TheSearch_FindsPagesAndServerSettings_PuttingLabelsThatStartWithWhatsTypedFirst()
    {
        AdminSearch.Find("").Should().BeEmpty();
        AdminSearch.Find("   ").Should().BeEmpty();

        var digest = AdminSearch.Find("digest");
        digest.Should().NotBeEmpty();
        digest[0].Label.Should().StartWith("Digest", "a label that starts with the word comes first");
        digest.Should().OnlyContain(f => f.Label.Contains("digest", StringComparison.OrdinalIgnoreCase)
            || f.Where.Contains("digest", StringComparison.OrdinalIgnoreCase) || f.Words.Contains("digest", StringComparison.OrdinalIgnoreCase));

        AdminSearch.Find("audit log").Should().Contain(f => f.IsPage && f.Href == AdminLayout.AuditHref);
        var server = SettingsCatalog.Server[0];
        AdminSearch.Find(server.Label).Should().Contain(f => f.Href == ServerConfigAdmin.GroupHref(server.Group), "a server setting goes to its group, which shows it");
        AdminSearch.Find("holidays ics").Should().ContainSingle(f => f.Label == "Holidays");
    }

    [Fact]
    public void ASettingsAnchor_IsItsKey_AsAnId()
    {
        SettingField.Anchor("Actions:Sla:Priority:P1").Should().Be("set-actions-sla-priority-p1");
        SettingField.Anchor(OperationalSettings.TeamName).Should().MatchRegex("^set-[a-z0-9-]+$");
    }

    [Fact]
    public void ThePalette_FindsSettings_ForAnAdministratorOnly_OnceSomethingsTyped()
    {
        var admin = new FakeUser(AppRole.Admin);
        PaletteEntries.AdminSettings("", admin).Should().BeEmpty();
        PaletteEntries.AdminSettings("time zone", admin).Should().Contain(e => e.Label == "Time zone" && e.Kind == PaletteKind.Setting
            && e.Href == "admin/organization#" + SettingField.Anchor(OperationalSettings.TimeZone) && e.Detail == "Setting · Organization settings");
        PaletteEntries.AdminSettings("time zone", new FakeUser(AppRole.Analyst)).Should().BeEmpty();
        PaletteEntries.For(admin, Day).Should().NotContain(e => e.Kind == PaletteKind.Setting, "settings wait for something typed");
    }

    [Fact]
    public async Task OrganizationSettings_AreRows_EachWithItsSettingsAnchor_InTheSectionItsLinkNames()
    {
        foreach (var section in SettingsCatalog.InApp.Where(s => s.EditedIn == "admin/organization").GroupBy(s => AdminLayout.SettingHref(s).Split('#')[0]))
        {
            await using var r = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/" + section.Key);
            var html = await r.Html();
            foreach (var s in section)
                html.Should().Contain($"id=\"{SettingField.Anchor(s.Key)}\"", $"\"{s.Label}\" has a row the search can link to, on {section.Key}");
            html.Should().Contain("class=\"tide-setrow\"").And.Contain("class=\"tide-savebar\" hidden", "nothing's changed yet");
        }
    }

    // Every setting the search finds, on the page it links to: a row with the anchor its link ends in.
    [Fact]
    public async Task EverySettingInTheApp_HasARow_WhereTheSearchLinks()
    {
        var client = app.CreateClient();
        foreach (var page in SettingsCatalog.InApp.GroupBy(s => AdminLayout.SettingHref(s).Split('#')[0]))
        {
            var html = await client.GetStringAsync("/" + page.Key);
            foreach (var s in page)
                html.Should().Contain($"id=\"{SettingField.Anchor(s.Key)}\"", $"\"{s.Label}\" has a row on {page.Key} the search can link to");
        }
    }

    // Teams & SLA: its sections share the one save bar, which counts a change in each and discards them together.
    [Fact]
    public async Task TeamsAndSla_CountsChangesInEverySection_AndDiscardsThemTogether()
    {
        await using var r = await ComponentHarness.RenderAsync<TeamsAdmin>(app, "/admin/teams");
        r.Component.ChangedCount.Should().Be(0);
        (await r.Html()).Should().Contain("class=\"tide-savebar\" hidden").And.NotContain("Save reminders").And.NotContain("Save escalation");

        await r.Click(c =>
        {
            c.Zip = c.Zip == ZipDownloads.Always ? ZipDownloads.Never : ZipDownloads.Always;
            c.Escalation.On = !c.Escalation.On;
            return Task.CompletedTask;
        });
        r.Component.ChangedCount.Should().Be(2);
        (await Drawn(r)).Should().Contain("2 changes not saved").And.Contain("tide-setrow tide-setrow-changed");

        await r.Click(c => c.DiscardChanges());
        r.Component.ChangedCount.Should().Be(0);
        (await Drawn(r)).Should().Contain("class=\"tide-savebar\" hidden");
    }

    // Sources: every section counts on the one save bar from the start (its settings are loaded as a whole, not section
    // by section), and Discard puts them back.
    [Fact]
    public async Task Sources_CountsAChangedSetting_ShowsTheSaveBar_AndDiscardsIt()
    {
        await using var r = await ComponentHarness.RenderAsync<SourcesAdmin>(app, "/admin/sources");
        r.Component.ChangedCount.Should().Be(0);
        var original = r.Component.IgnoredWords;

        await r.Click(c => { c.IgnoredWords = "framewordunsaved"; return Task.CompletedTask; });
        r.Component.ChangedCount.Should().Be(1);
        (await Drawn(r)).Should().Contain("1 change not saved").And.Contain("tide-setrow tide-setrow-changed");

        await r.Click(c => { c.DiscardChanges(); return Task.CompletedTask; });
        r.Component.ChangedCount.Should().Be(0);
        r.Component.IgnoredWords.Should().Be(original);
        (await Drawn(r)).Should().Contain("class=\"tide-savebar\" hidden");
    }

    // A cleared time box counts as a change; Discard makes the box afresh, and the render that does so already shows
    // nothing changed (not the old box's count until some later render).
    [Fact]
    public async Task AClearedTimeBox_CountsAsAChange_AndDiscard_ClearsTheBarInTheSameRender()
    {
        await using var r = await ComponentHarness.RenderAsync<TeamsAdmin>(app, "/admin/teams");
        await r.Click(c => c.ReminderBox!.OnChange(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "" }));
        r.Component.ChangedCount.Should().Be(1);
        (await Drawn(r)).Should().Contain("1 change not saved");

        await r.Click(c => c.DiscardChanges());
        (await Drawn(r)).Should().Contain("class=\"tide-savebar\" hidden").And.NotContain("change not saved");
        r.Component.ChangedCount.Should().Be(0);
        r.Component.ReminderBox!.Whole.Should().BeTrue("the box is made afresh, showing the saved time");
    }

    // The page as drawn now: a change made straight, not from a click, doesn't render it again on its own.
    private static async Task<string> Drawn<T>(ComponentHarness.Rendered<T> r) where T : Microsoft.AspNetCore.Components.IComponent
    {
        await r.Renderer.Dispatcher.InvokeAsync(() => typeof(Microsoft.AspNetCore.Components.ComponentBase)
            .GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(r.Component, null));
        return await r.Html();
    }

    [Fact]
    public async Task ChangingASetting_CountsIt_AndTheSaveBar_SavesOrDiscards()
    {
        await using var r = await ComponentHarness.RenderAsync<OrganizationAdmin>(app, "/admin/organization");
        var original = r.Component.GuideLinkDays;
        r.Component.ChangedCount.Should().Be(0);

        // Two changes, then Discard: both go back.
        await r.Click(c => { c.MeetingMinutes = "45"; c.GuideLinkDays = "9"; return Task.CompletedTask; });
        r.Component.ChangedCount.Should().Be(2);
        await r.Click(c => { c.DiscardChanges(); return Task.CompletedTask; });
        r.Component.ChangedCount.Should().Be(0);
        r.Component.GuideLinkDays.Should().Be(original);

        // One change, saved through the bar's Save: saved, and nothing's left changed.
        await r.Click(c => { c.GuideLinkDays = "11"; return Task.CompletedTask; });
        var saved = false;
        await r.Click(async c => saved = await c.SaveAll());
        saved.Should().BeTrue();
        r.Component.ChangedCount.Should().Be(0);
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
            db.Settings.Single(s => s.Key == OperationalSettings.GuideLinkDays).Value.Should().Be("11");

        // Put it back, for the other tests on this app.
        await r.Click(c => { c.GuideLinkDays = original; return Task.CompletedTask; });
        await r.Click(c => c.SaveAll());
    }

    [Fact]
    public async Task TheSaveBar_ShowsWhileThereAreChanges_SayingHowMany()
    {
        Func<Task<bool>> save = () => Task.FromResult(true);
        (await Render<PageSaveBar>(new() { ["Changed"] = 0, ["Save"] = save })).Should().Contain("class=\"tide-savebar\" hidden").And.NotContain("not saved");
        var two = await Render<PageSaveBar>(new() { ["Changed"] = 2, ["Save"] = save });
        two.Should().Contain("class=\"tide-savebar\" role=\"region\" aria-label=\"Unsaved changes\"").And.Contain("2 changes not saved")
            .And.Contain(">Discard</button>").And.Contain(">Save changes</button>");
        (await Render<PageSaveBar>(new() { ["Changed"] = 1, ["Save"] = save })).Should().Contain("1 change not saved");
    }

    [Fact]
    public void EveryPageASettingIsEditedOn_IsInTheRail()
    {
        var pages = AdminLayout.Groups.SelectMany(g => g.Items).Select(p => p.Href).ToHashSet();
        SettingsCatalog.InApp.Should().OnlyContain(s => pages.Contains(s.EditedIn!), "the search links each setting to a page the rail has");
        pages.Should().Contain(AdminLayout.ServerHref);
    }

    [Fact]
    public async Task ASettingField_LabelsItsControl_AndMarksItChanged_FromThePagesDraft()
    {
        var typed = new Dictionary<string, string?> { [OperationalSettings.TeamName] = "SOC" };
        var draft = new SettingsDraft(() => typed);
        draft.Load();
        typed[OperationalSettings.TeamName] = "Renamed";
        draft.IsChanged(OperationalSettings.TeamName).Should().BeTrue();
        draft.Count.Should().Be(1);

        var html = await Render<SettingField>(new()
        {
            ["Label"] = "Team name", ["Id"] = "org-name", ["Help"] = "Shown in the header.", ["Key"] = OperationalSettings.TeamName, ["Draft"] = draft,
        });
        html.Should().Contain($"class=\"tide-setrow tide-setrow-changed\" id=\"{SettingField.Anchor(OperationalSettings.TeamName)}\"")
            .And.Contain("<label class=\"tide-field-label\" for=\"org-name\">Team name</label>")
            .And.Contain("<div class=\"form-text\" id=\"org-name-help\">Shown in the header.</div>")
            .And.Contain(">changed</span>");

        draft.Load();
        (await Render<SettingField>(new() { ["Label"] = "Team name", ["Id"] = "org-name", ["Key"] = OperationalSettings.TeamName, ["Draft"] = draft }))
            .Should().NotContain("tide-setrow-changed", "saved, it's not changed");
    }

    [Theory]
    [InlineData("/admin/source-health", "/admin/sources#source-health")]
    [InlineData("/admin/metric-imports", "/admin/metrics#metric-imports")]
    [InlineData("/admin/ai-quality", "/admin/system?item=ai-quality#ai-quality")]
    [InlineData("/admin/ai-quality?days=30", "/admin/system?item=ai-quality&days=30#ai-quality")]
    [InlineData("/admin/system/sources", "/admin/system/server#setting-sources")]
    [InlineData("/admin/system/secrets", "/admin/system/server#secrets")]
    [InlineData("/Admin/Source-Health", "/admin/sources#source-health")]
    public async Task AMergedPagesOldAddress_GoesToItsSection(string old, string section)
    {
        var res = await app.CreateClient(new() { AllowAutoRedirect = false }).GetAsync(old);
        res.StatusCode.Should().Be(System.Net.HttpStatusCode.Redirect, old);
        var to = new Uri(new Uri("http://localhost/"), res.Headers.Location!);
        (to.PathAndQuery + to.Fragment).Should().Be(section);
    }

    [Fact]
    public async Task EverySectionTheRailNames_IsOnItsPage_AndEachOldAddressIsRoutedThere()
    {
        var client = app.CreateClient();
        var pages = AdminLayout.Groups.SelectMany(g => g.Items).ToList();
        var routes = typeof(AdminRedirects).GetCustomAttributes(typeof(Microsoft.AspNetCore.Components.RouteAttribute), false)
            .Cast<Microsoft.AspNetCore.Components.RouteAttribute>().Select(r => r.Template.TrimStart('/')).ToList();
        foreach (var page in pages.Where(p => p.Finds?.Any(f => f.Section is not null) == true))
        {
            foreach (var find in page.Finds!.Where(f => f.Section is not null))
            {
                var html = await client.GetStringAsync("/" + find.HrefOn(page.Href).Split('#')[0]);
                html.Should().Contain($"id=\"{find.Section}\"", $"{find.Label} is a section of {page.Title}");
                AdminSearch.Find(find.Label).Should().Contain(f => f.Href == find.HrefOn(page.Href), $"the search goes to {find.Label}");
                if (find.Was is { } was)
                {
                    pages.Should().NotContain(p => p.Href == was, $"{was} is a section of {page.Title} now");
                    routes.Should().Contain(was, $"{was} still answers, to send it to its section");
                    AdminLayout.Moved(was).Should().Be(find.HrefOn(page.Href));
                }
            }
        }
        routes.Should().OnlyContain(r => AdminLayout.Moved(r) != null, "each old address the redirect answers is a section's Was");
    }

    private async Task<string> Render<T>(Dictionary<string, object?> parameters) where T : Microsoft.AspNetCore.Components.IComponent
    {
        await using var scope = app.Services.CreateAsyncScope();
        await using var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(scope.ServiceProvider,
            scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<T>(Microsoft.AspNetCore.Components.ParameterView.FromDictionary(parameters))).ToHtmlString());
    }
}
