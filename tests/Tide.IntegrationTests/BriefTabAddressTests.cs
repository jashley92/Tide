using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Tide.Application.Org;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>A past day's brief keeps the tab picked (Running order or Preview both editions) in its address, as Today does.</summary>
[Trait(Areas.Trait, Areas.Briefs)]
public class BriefTabAddressTests(ScriptedTideApp app) : IClassFixture<ScriptedTideApp>
{
    private async Task<DateOnly> ABriefTheDayBefore()
    {
        var day = WorkingDays.Weekdays.Previous(app.Services.GetRequiredService<OrgClock>().CurrentBriefDate);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.Briefs.AnyAsync(b => b.BriefDate == day)) return day;
        var brief = new Brief { BriefDate = day, AnalystId = "system", AnalystName = "Sample data", Status = BriefStatus.Draft };
        brief.Items.Add(new BriefItem { ArticleId = (await db.Articles.FirstAsync()).Id, SortOrder = 0 });
        db.Briefs.Add(brief);
        await db.SaveChangesAsync();
        return day;
    }

    // The address after a tab is picked: where the page navigated (outside a circuit that throws, saying where), or the
    // last one its scripts wrote, or the one it was opened at if it wrote none.
    private static async Task<string> AfterPicking(ComponentHarness.Rendered<BriefPage> r, string key, string opened) =>
        await After(r, p => (Task)typeof(BriefPage).GetMethod("SelectTab", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p, [key])!, opened);

    private static async Task<string> After(ComponentHarness.Rendered<BriefPage> r, Func<BriefPage, Task> pick, string opened)
    {
        var scripts = (ScriptedTideApp.Scripts)r.Scope.ServiceProvider.GetRequiredService<IJSRuntime>();
        var before = scripts.Sent("tideRows.remember").Count;
        try
        {
            await r.Click(pick);
        }
        catch (NavigationException e) { return Uri.UnescapeDataString(e.Location); }
        var written = scripts.Sent("tideRows.remember");
        return written.Count > before && written[^1] is { } last ? last : opened;
    }

    [Fact]
    public async Task PickingATabOnAPastDaysBrief_PutsItInTheAddress()
    {
        var day = await ABriefTheDayBefore();
        var running = $"/briefs/{day:yyyy-MM-dd}";

        await using (var r = await ComponentHarness.RenderAsync<BriefPage>(app, running, new() { ["Day"] = $"{day:yyyy-MM-dd}" }))
        {
            (await r.HtmlOnce("aria-labelledby=\"brief-panel-tab-0\"")).Should().Contain("aria-labelledby=\"brief-panel-tab-0\"");
            var address = await AfterPicking(r, "1", running);
            address.Should().Contain("tab=preview", "a reload or a copied link should open the preview the person picked");
        }

        var preview = $"/briefs/{day:yyyy-MM-dd}?tab=preview";
        await using (var r = await ComponentHarness.RenderAsync<BriefPage>(app, preview, new() { ["Day"] = $"{day:yyyy-MM-dd}" }))
        {
            (await r.HtmlOnce("aria-labelledby=\"brief-panel-tab-1\"")).Should().Contain("aria-labelledby=\"brief-panel-tab-1\"");
            var shown = await After(r, p => (Task)typeof(BriefPage).GetMethod("Show", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p, [Edition.Public])!, preview);
            shown.Should().Contain("tab=company", "a narrow screen's reload should show the edition the person switched to");
            var address = await AfterPicking(r, "0", preview);
            address.Should().NotContain("tab=preview", "a reload or a copied link should open the running order the person picked");
        }
    }
}
