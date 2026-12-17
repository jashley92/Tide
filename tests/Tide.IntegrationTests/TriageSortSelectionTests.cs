using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Intake;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>A new order starts on its first page with its first row selected, as a filter change does.</summary>
[Trait(Areas.Trait, Areas.Intake)]
public partial class TriageSortSelectionTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task SwitchingToLikelyUsed_SelectsTheNewTopRow()
    {
        var key = Guid.NewGuid().ToString("N");
        var cve = $"CVE-2026-{Random.Shared.Next(100000, 999999)}";
        Guid source;
        string newer, kevOne;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var feed = new Source { Name = "Sort feed " + key, Url = $"https://sort.example/{key}/feed" };
            var now = DateTimeOffset.UtcNow;
            FeedItem Item(int n, string? cves) => new()
            {
                Source = feed, Status = FeedItemStatus.Shortlisted, Title = $"Sort {key} row {n}", Url = $"https://sort.example/{key}/{n}",
                UrlHash = $"sort-{key}-{n}", PublishedAtUtc = now.AddMinutes(-n), FetchedAtUtc = now.AddMinutes(-n), Cves = cves,
            };
            var items = new[] { Item(0, null), Item(1, cve) };   // newest first; the older one names a KEV-listed CVE
            db.Add(feed);
            db.AddRange(items);
            db.CveRecords.Add(new CveRecord { CveId = cve, IsKev = true });
            await db.SaveChangesAsync();
            (source, newer, kevOne) = (feed.Id, items[0].Title, items[1].Title);
        }

        await using var r = await ComponentHarness.RenderAsync<Triage>(app, $"/triage?tab=shortlisted&source={source}");
        var before = Rows(await r.HtmlOnce(kevOne));
        before[0].Should().Contain($"aria-label=\"{newer}\"").And.Contain("aria-current=\"true\"", "Newest selects its top row");

        var setSort = typeof(Triage).GetMethod("SetSort", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var redraw = typeof(Microsoft.AspNetCore.Components.ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await r.Click(async t => { await (Task)setSort.Invoke(t, [InboxSort.Likely])!; redraw.Invoke(t, null); });

        var after = Rows(await r.Html());
        after[0].Should().Contain($"aria-label=\"{kevOne}\"", "Likely used puts what names a KEV-listed CVE on top");
        after[0].Should().Contain("aria-current=\"true\"", "a new order starts on its first row");
        after[1].Should().NotContain("aria-current", "the old order's first item isn't kept selected at its new place");
    }

    private static List<string> Rows(string html) => TriageRowTag().Matches(html).Select(m => m.Value).ToList();

    [GeneratedRegex("<li class=\"tide-triage-row[^>]*>")]
    private static partial Regex TriageRowTag();
}
