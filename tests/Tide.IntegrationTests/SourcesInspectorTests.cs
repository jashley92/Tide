using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Intake;
using Tide.Application.Operations;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Sources as a list beside an inspector (ListInspector): with no source chosen the pinned "Defaults for every source"
/// row is the one shown, with every setting's row and Source health; ?item= chooses a source, marked in the list, with
/// its own form, last poll and health; leaving it with its fields changed and not saved asks first; the chips and the
/// filter narrow the list; and Add source takes a starter source in a click.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class SourcesInspectorTests(TideApp app) : IClassFixture<TideApp>
{

    private async Task<Guid> NewSource(string name, bool enabled = false, string? url = null, SourceKind kind = SourceKind.Feed)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        return await scope.ServiceProvider.GetRequiredService<IntakeService>().SaveSourceAsync(new SourceForm
        {
            Name = name, Kind = kind, Url = url ?? $"https://{Guid.NewGuid():N}.example.org/feed.xml", PollMinutes = 60, Enabled = enabled,
        });
    }

    [Fact]
    public async Task NoSourceChosen_ShowsTheDefaults_WithEverySettingsRow_AndSourceHealth()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/sources");

        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/sources\" aria-current=\"true\"", "the defaults are the ones shown")
            .And.Contain("Defaults for every source").And.Contain("<div class=\"tide-li\">").And.NotContain("Back to the list")
            .And.Contain("id=\"source-health\"", "Source health's table is under the defaults, where its old address goes");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
        foreach (var s in SettingsCatalog.InApp.Where(s => s.EditedIn == "admin/sources"))
            html.Should().Contain($"id=\"{SettingField.Anchor(s.Key)}\"", $"\"{s.Label}\" has its row under the defaults");
        html.Should().NotContain("id=\"s-name\"", "no source's form is open");
    }

    [Fact]
    public async Task ASourceChosenByItsAddress_IsMarkedInTheList_WithItsFormAndHealth_AndAWayBack()
    {
        var name = Named("Inspector Wire");
        var id = await NewSource(name, enabled: true);

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/sources?item={id}"));

        html.Should().Contain($"href=\"admin/sources?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/sources\">", "the defaults aren't")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">").And.Contain("<a class=\"tide-li-back\" href=\"admin/sources\">")
            .And.Contain($"Save {name}</button>").And.Contain("id=\"s-name\"").And.Contain("Poll now").And.Contain($"aria-label=\"Retire {name}\"")
            .And.Contain("id=\"src-poll-title\"").And.Contain("id=\"src-health-title\"").And.Contain($"triage?source={id}")
            .And.NotContain("id=\"set-", "the defaults' settings aren't drawn under a source");
    }

    // It's never polled: nothing about polling is said of it, and it isn't "paused".
    [Fact]
    public async Task AnApiSource_SaysNothingOfPolling_AndIsntPaused()
    {
        var name = Named("Playbook cases");
        var id = await NewSource(name, kind: SourceKind.Api);
        async Task<string> Inspector(Guid source)
        {
            var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/sources?item={source}"));
            return html[html.IndexOf("<h2 class=\"tide-li-inspect-name\"", StringComparison.Ordinal)..];
        }

        var html = await Inspector(id);

        html.Should().Contain($"Save {name}</button>").And.Contain("Nothing is polled; retire it to stop taking its proposals.").And.Contain("Healthy")
            .And.Contain("Sent when its articles are read in triage.");
        html.Should().NotContain("id=\"s-en\"").And.NotContain("id=\"s-poll\"").And.NotContain("src-poll-title").And.NotContain("Poll now")
            .And.NotContain("Feed address").And.NotContain("Paused");

        (await Inspector(await NewSource(Named("Quiet Wire")))).Should().Contain("id=\"s-en\"").And.Contain("src-poll-title").And.Contain("Paused", "a feed turned off still is");
    }

    [Fact]
    public async Task AnAddressThatIsntASource_ShowsTheDefaults()
    {
        var html = await app.CreateClient().GetStringAsync("/admin/sources?item=not-a-source");
        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/sources\" aria-current=\"true\"").And.NotContain("Back to the list");
    }

    [Fact]
    public async Task LeavingASourceWithItsFieldsChanged_AsksFirst_StayKeepsThem_DiscardPutsThemBack()
    {
        var name = Named("Inspector Gazette");
        var id = await NewSource(name);
        await using var page = await RenderAsync<SourcesAdmin>(app, $"/admin/sources?item={id}");
        page.Component.Chosen!.Id.Should().Be(id, "the address chose it");
        page.Component.SourceDirty.Should().BeFalse("the form is the source as saved");

        await page.Set(p => { p.Form!.LicenseNote = "Members only"; });
        page.Component.SourceDirty.Should().BeTrue();

        (await page.AskedAndStayed(p => p.SourceGuard!)).Should().Contain($"You've changed {name} and not saved it.")
            .And.Contain(">Save and leave</button>");
        page.Component.Form!.LicenseNote.Should().Be("Members only", "Stay keeps what's typed");

        (await page.AskedAndDiscarded(p => p.SourceGuard!)).Should().BeTrue();
        page.Component.Form!.LicenseNote.Should().BeNull("Discard and leave puts the source as saved back");
        page.Component.SourceDirty.Should().BeFalse();
    }

    [Fact]
    public async Task SavingASource_KeepsItsInspectorOpen_OnTheSourceAsSaved()
    {
        var name = Named("Inspector Ledger");
        var id = await NewSource(name);
        await using var page = await RenderAsync<SourcesAdmin>(app, $"/admin/sources?item={id}");
        await page.Set(p => { p.Form!.PollMinutes = 240; p.Form.SkipTitleWords = "webinar"; });

        var saved = false;
        await page.Click(async p => saved = await p.Save());
        saved.Should().BeTrue();
        page.Component.Chosen!.PollMinutes.Should().Be(240);
        page.Component.SourceDirty.Should().BeFalse("the form is the source as saved, at its new version");

        // Saved again straight after: the form carries the version the save made, so it isn't refused as someone else's.
        await page.Set(p => { p.Form!.PollMinutes = 120; });
        await page.Click(async p => saved = await p.Save());
        saved.Should().BeTrue();
        page.Component.ChangedBy.Should().BeNull();
    }

    [Fact]
    public async Task TheChipsAndTheFilter_NarrowTheList()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var failing = await NewSource(Named($"Chip failing {tag}"), enabled: true);
        var fine = await NewSource(Named($"Chip fine {tag}"), enabled: true);
        var retired = await NewSource(Named($"Chip retired {tag}"), url: $"https://{tag}.retired.example.org/rss");
        var catalog = await NewSource(Named($"Chip catalog {tag}"), kind: SourceKind.CisaKev);
        var api = await NewSource(Named($"Chip api {tag}"), kind: SourceKind.Api);
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            var f = db.Sources.Single(s => s.Id == failing);
            (f.LastError, f.ConsecutiveFailures) = ("HTTP 403", 2);
            // Having had items, it's retired rather than deleted.
            var r = db.Sources.Single(s => s.Id == retired);
            r.LastSuccessAtUtc = DateTimeOffset.UtcNow.AddDays(-3);
            await db.SaveChangesAsync();
        }
        await using (var scope = SignedIn(app, SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<IntakeService>().SetSourceRetiredAsync(retired, true);

        await using var page = await RenderAsync<SourcesAdmin>(app, "/admin/sources");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Select(s => s.Id).Should().BeEquivalentTo([failing, fine, catalog, api], "All is every source in service that the filter's words match");

        await page.Set(p => { p.List.View = "catalogs"; });
        page.Component.List.Listed.Select(s => s.Id).Should().Equal([catalog], "an API source isn't a catalog: it's under All");

        await page.Set(p => { p.List.View = "failing"; });
        page.Component.List.Listed.Select(s => s.Id).Should().Equal(failing);
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain("Feed · failing: HTTP 403").And.Contain("tide-li-dot tide-badge-danger");

        await page.Set(p => { p.List.View = "retired"; });
        page.Component.List.Listed.Select(s => s.Id).Should().Equal(retired);

        await page.Set(p => { p.List.View = "all"; p.List.Filter = $"{tag}.retired"; });
        page.Component.List.Listed.Should().BeEmpty("a retired source is under Retired only, though its address matches");
        await page.Set(p => { p.List.Filter = $"fine {tag} feed"; });
        page.Component.List.Listed.Select(s => s.Id).Should().Equal([fine], "every word, in its name, address or kind");
    }

    // Paused from its inspector under Worth pausing, a source leaves that chip's list: the list shows All then, so its
    // row is still there beside its inspector.
    [Fact]
    public async Task PausingASourceUnderWorthPausing_ShowsItUnderAll()
    {
        var name = Named("Inspector Noise");
        var id = await NewSource(name, enabled: true);
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            db.Sources.Single(s => s.Id == id).CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-120);
            for (var i = 0; i < IntakeService.PauseMinItems + 2; i++)
            {
                var at = DateTimeOffset.UtcNow.AddDays(-1 - i * 3);
                db.FeedItems.Add(new FeedItem
                {
                    SourceId = id, Title = $"Noise {i}", Url = $"https://noise.example.org/{id:N}/{i}", UrlHash = $"noise-{id:N}-{i}",
                    FetchedAtUtc = at, Status = FeedItemStatus.Dismissed, StatusAtUtc = at.AddHours(1),
                });
            }
            await db.SaveChangesAsync();
        }
        await using var page = await RenderAsync<SourcesAdmin>(app, $"/admin/sources?item={id}");
        await page.Set(p => { p.List.View = "pausing"; });
        page.Component.List.Listed.Should().Contain(s => s.Id == id, "nothing from it was used, so it's worth pausing");

        await page.Click(p => p.Pause(page.Component.Chosen!));

        page.Component.Chosen!.Enabled.Should().BeFalse();
        page.Component.List.View.Should().Be("all", "it's no longer worth pausing, being paused");
        page.Component.List.Listed.Should().Contain(s => s.Id == id);
    }

    [Theory]
    [InlineData(30.1, "4.3 a day")]
    [InlineData(0.8, "0.1 a day")]
    [InlineData(0.3, "0.3 a week")]
    [InlineData(0.02, "under 0.1 a week")]
    [InlineData(0, "nothing lately")]
    public void ASourcesVolume_IsByTheDay_OrByTheWeekWhenQuiet(double perWeek, string shown) =>
        SourcesAdmin.Volume(perWeek).Should().Be(shown);

    [Fact]
    public async Task ARetiredSourceChosenByItsAddress_ShowsUnderRetired_WithBringBack()
    {
        var name = Named("Inspector Old Wire");
        var id = await NewSource(name);
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            db.Sources.Single(s => s.Id == id).LastSuccessAtUtc = DateTimeOffset.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        }
        await using (var scope = SignedIn(app, SignIn.Analyst))
            await scope.ServiceProvider.GetRequiredService<IntakeService>().SetSourceRetiredAsync(id, true);

        await using var page = await RenderAsync<SourcesAdmin>(app, $"/admin/sources?item={id}");
        page.Component.List.View.Should().Be("retired", "a source chosen by its address shows under its chip");
        page.Component.List.Listed.Should().Contain(s => s.Id == id);
        WebUtility.HtmlDecode(await page.Html()).Should().Contain($"aria-label=\"Bring back {name}\"").And.NotContain("Poll now</button>", "a retired source isn't polled");
    }

    [Fact]
    public async Task TheStarterSources_TakeOneInOneClick_Paused()
    {
        var starter = StarterSources.All.First(s => !s.Recommended);
        try
        {
            await using var page = await RenderAsync<SourcesAdmin>(app, "/admin/sources?item=starter");
            var html = await page.Html();
            html.Should().Contain("<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">Starter sources")
                .And.Contain($"id=\"{SourcesAdmin.StarterId(starter)}\"");

            await page.Click(p => p.AddStarter(starter.Name));

            page.Component.StarterLeft(false).Should().NotContain(starter.Name);
            await page.Drawn();
            (await page.Html()).Should().NotContain($"id=\"{SourcesAdmin.StarterId(starter)}\"", "it shows as added");
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            db.Sources.Single(s => s.Name == starter.Name).Enabled.Should().BeFalse("a starter source is added paused");
        }
        finally
        {
            await using var scope = app.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            db.Sources.RemoveRange(db.Sources.Where(s => s.Name == starter.Name));
            await db.SaveChangesAsync();
        }
    }
}
