using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Metrics;
using Tide.Application.Operations;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages.Admin;
using Tide.Web.Components.Shared;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Opening metrics as a list of groups beside an inspector (ListInspector): with no group chosen the pinned "Imports and
/// examples" row is the one shown, with the example set and Metric imports' settings; ?item= chooses a group, marked in
/// the list, with its name and chart (its own Save) and its metrics; leaving it with its name changed asks first; a
/// retired group is under its own chip; and New group adds one.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class MetricsInspectorTests(TideApp app) : IClassFixture<TideApp>
{

    private async Task<Guid> NewGroup(string name, params string[] metrics)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        var svc = scope.ServiceProvider.GetRequiredService<MetricsService>();
        var id = await svc.AddGroupAsync(name);
        foreach (var m in metrics) await svc.SaveMetricAsync(new MetricForm { GroupId = id, Name = m });
        return id;
    }

    [Fact]
    public async Task NoGroupChosen_ShowsTheImportsAndExamples_WithTheirSettingsRows_AndThePinnedRowCurrent()
    {
        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/admin/metrics"));

        html.Should().Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/metrics\" aria-current=\"true\"", "the imports and examples are the ones shown")
            .And.Contain("Imports and examples").And.Contain("<div class=\"tide-li\">").And.NotContain("Back to the list")
            .And.Contain("id=\"metric-imports\"", "Metric imports' old address goes here").And.Contain("Import the example set");
        html.Split("aria-current=\"true\"").Should().HaveCount(2, "one row is current");
        foreach (var s in SettingsCatalog.InApp.Where(s => s.EditedIn == "admin/metrics"))
            html.Should().Contain($"id=\"{SettingField.Anchor(s.Key)}\"", $"\"{s.Label}\" has its row under the imports");
        html.Should().NotContain("id=\"group-name\"", "no group's form is open");
    }

    [Fact]
    public async Task AGroupChosenByItsAddress_IsMarkedInTheList_WithItsChartAndMetrics_AndAWayBack()
    {
        var name = Named("Inspector Queue");
        var id = await NewGroup(name, "Open alerts", "Older than a day");

        var html = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync($"/admin/metrics?item={id}"));

        html.Should().Contain($"href=\"admin/metrics?item={id}\" aria-current=\"true\"", "its row is the current one")
            .And.Contain("<a class=\"tide-li-row tide-li-row-pinned\" href=\"admin/metrics\">", "the imports aren't")
            .And.Contain($"<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">{name}")
            .And.Contain("<div class=\"tide-li tide-li-chosen\">").And.Contain("<a class=\"tide-li-back\" href=\"admin/metrics\">")
            .And.Contain($"Save {name}</button>").And.Contain($"id=\"chart-{id}\"").And.Contain("Open alerts").And.Contain("Older than a day")
            .And.Contain("Add a metric").And.Contain($"aria-label=\"Retire {name}\"")
            .And.NotContain("id=\"metric-imports\"", "the imports aren't drawn under a group");
    }

    [Fact]
    public async Task LeavingAGroupWithItsNameChanged_AsksFirst_StayKeepsIt_DiscardPutsItBack()
    {
        var name = Named("Inspector Vulns");
        var id = await NewGroup(name);
        await using var page = await RenderAsync<MetricsAdmin>(app, $"/admin/metrics?item={id}");
        page.Component.Chosen!.Id.Should().Be(id);
        page.Component.GroupDirty.Should().BeFalse();

        await page.Set(p => { p.GroupName = name + " (typed)"; });
        page.Component.GroupDirty.Should().BeTrue();

        (await page.AskedAndStayed(p => p.GroupGuard!)).Should().Contain($"You've changed {name} and not saved it.");
        page.Component.GroupName.Should().Be(name + " (typed)", "Stay keeps what's typed");

        (await page.AskedAndDiscarded(p => p.GroupGuard!)).Should().BeTrue();
        page.Component.GroupName.Should().Be(name, "Discard and leave puts the saved name back");
    }

    [Fact]
    public async Task SavingAGroup_RenamesItAndSetsItsChart_ItsInspectorStayingOpen()
    {
        var name = Named("Inspector SLA");
        var id = await NewGroup(name, "Within SLA");
        await using var page = await RenderAsync<MetricsAdmin>(app, $"/admin/metrics?item={id}");
        await page.Set(p => { p.GroupName = name + " renamed"; p.GroupChart = MetricChart.Bars; });

        var saved = false;
        await page.Click(async p => saved = await p.SaveGroup());

        saved.Should().BeTrue();
        page.Component.Chosen!.Name.Should().Be(name + " renamed");
        page.Component.Chosen.Chart.Should().Be(MetricChart.Bars);
        page.Component.GroupDirty.Should().BeFalse("the form is the group as saved");
        await page.Drawn();
        WebUtility.HtmlDecode(await page.Html()).Should().Contain($"id=\"chart-help-{id}\">Side by side: Suits comparing today's values side by side.");
    }

    [Fact]
    public async Task AMetricAColleagueChangedSince_IsRefusedOnSave_AndTheListThenShowsTheirs()
    {
        var id = await NewGroup(Named("Inspector Stale"), "Open alerts");
        await using var page = await RenderAsync<MetricsAdmin>(app, $"/admin/metrics?item={id}");
        MetricDefinition Shown() => page.Component.Chosen!.Metrics.Single();
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var theirs = MetricForm.From(Shown());
            theirs.Name = "Theirs";
            await scope.ServiceProvider.GetRequiredService<MetricsService>().SaveMetricAsync(theirs);
        }

        bool? saved = null;
        await page.Click(async p =>
        {
            var form = MetricForm.From(Shown());
            _ = p.Edit(form);
            form.Name = "Mine";
            saved = await p.SaveMetric();
        });

        saved.Should().BeFalse("the dialog stays open, with what was typed");
        Shown().Name.Should().Be("Theirs");
    }

    private async Task AsColleague(Func<MetricsService, Task> change)
    {
        await using var scope = SignedIn(app, SignIn.Analyst);
        await change(scope.ServiceProvider.GetRequiredService<MetricsService>());
    }

    [Fact]
    public async Task SettingAGroupsChart_OnAPageOpenedBefore_KeepsAColleaguesRename()
    {
        var name = Named("Inspector Stale group");
        var id = await NewGroup(name, "Open", "Aged");
        await using var page = await RenderAsync<MetricsAdmin>(app, $"/admin/metrics?item={id}");

        await AsColleague(s => s.UpdateGroupAsync(id, name + " by B", MetricChart.Trend));
        // A's list is read again by a change of their own; the form still shows the group as it opened.
        await page.Click(async p => { _ = p.Edit(new MetricForm { GroupId = id, Name = "Closed" }); await p.SaveMetric(); });
        page.Component.Chosen!.Name.Should().Be(name + " by B", "the list was read again");
        page.Component.GroupDirty.Should().BeFalse("A has typed nothing");
        await page.Set(p => { p.GroupChart = MetricChart.Bars; });
        var saved = false;
        await page.Click(async p => saved = await p.SaveGroup());

        saved.Should().BeTrue();
        (page.Component.Chosen!.Name, page.Component.Chosen.Chart).Should().Be((name + " by B", MetricChart.Bars), "A left the name alone, so the colleague's stands");
        page.Component.GroupName.Should().Be(name + " by B", "the form shows the group as saved");
    }

    [Fact]
    public async Task ChangingAGroupsNameAndChart_AfterAColleagueRenamedIt_IsRefusedWhole_AndDiscardShowsTheirs()
    {
        var name = Named("Inspector Stale group clash");
        var id = await NewGroup(name);
        await using var page = await RenderAsync<MetricsAdmin>(app, $"/admin/metrics?item={id}");

        await AsColleague(s => s.UpdateGroupAsync(id, name + " by B", MetricChart.Trend));
        await page.Set(p => { p.GroupName = name + " by A"; p.GroupChart = MetricChart.Bars; });
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var saved = true;
            await page.Click(async p => saved = await p.SaveGroup());
            saved.Should().BeFalse($"attempt {attempt} would undo the colleague's rename");
        }

        (page.Component.Chosen!.Name, page.Component.Chosen.Chart).Should().Be((name + " by B", MetricChart.Trend), "nothing of a refused save is kept");
        page.Component.GroupName.Should().Be(name + " by A", "what's typed stays");
        (await page.AskedAndDiscarded(p => p.GroupGuard!)).Should().BeTrue();
        page.Component.GroupName.Should().Be(name + " by B", "Discard starts from theirs");
    }

    [Fact]
    public async Task ARetiredGroup_IsUnderItsChip_AndChosenByItsAddressShowsThere_WithBringBack()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var inUse = await NewGroup($"Chip in use {tag}");
        var retired = await NewGroup($"Chip retired {tag}", "Old count");
        await using (var scope = app.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
        {
            db.MetricGroups.Single(g => g.Id == retired).IsRetired = true;
            await db.SaveChangesAsync();
        }

        await using var page = await RenderAsync<MetricsAdmin>(app, "/admin/metrics");
        await page.Set(p => { p.List.Filter = tag; });
        page.Component.List.Listed.Select(g => g.Id).Should().Equal(inUse);
        await page.Set(p => { p.List.View = "retired"; });
        page.Component.List.Listed.Select(g => g.Id).Should().Equal(retired);
        await page.Set(p => { p.List.View = "in-use"; p.List.Filter = $"{tag} old count"; });
        page.Component.List.Listed.Should().BeEmpty("a retired group is under Retired only, though a metric of it matches");

        await using var chosen = await RenderAsync<MetricsAdmin>(app, $"/admin/metrics?item={retired}");
        chosen.Component.List.View.Should().Be("retired");
        WebUtility.HtmlDecode(await chosen.Html()).Should().Contain($"aria-label=\"Bring back Chip retired {tag}\"").And.NotContain($"id=\"chart-{retired}\"", "a retired group draws no slide");
    }

    [Fact]
    public async Task NewGroup_AddsTheGroup_AndEmptiesTheForm()
    {
        var name = Named("Inspector New group");
        await using var page = await RenderAsync<MetricsAdmin>(app, "/admin/metrics?item=new");
        (await page.Html()).Should().Contain("<h2 class=\"tide-li-inspect-name\" tabindex=\"-1\">New group").And.Contain("Add group</button>");

        await page.Set(p => { p.GroupName = name; });
        page.Component.GroupDirty.Should().BeTrue();
        var saved = false;
        await page.Click(async p => saved = await p.SaveGroup(go: false));

        saved.Should().BeTrue();
        page.Component.List.Listed.Should().Contain(g => g.Name == name);
        page.Component.GroupDirty.Should().BeFalse();
    }
}
