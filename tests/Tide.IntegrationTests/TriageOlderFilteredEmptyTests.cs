using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>
/// Triage's Older view filtered to nothing: the list says how many of Older's items the filters hide, not New's count
/// (and never "Inbox zero" while Older has items).
/// </summary>
public class TriageOlderFilteredEmptyTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task OlderView_FilteredToNothing_CountsOldersItems_NotNews()
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var key = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var source = new Source { Name = "Older feed " + key, Url = $"https://older.example/{key}/feed" };
            FeedItem Item(string t, int daysAgo) => new()
            {
                Source = source, Status = FeedItemStatus.New, Title = $"{t} {key}", Url = $"https://older.example/{key}/{t}",
                UrlHash = $"older-{t}-{key}", PublishedAtUtc = now.AddDays(-daysAgo), FetchedAtUtc = now.AddDays(-daysAgo),
            };
            // Two fresh items in New and one aged into Older: the two counts differ.
            db.AddRange(Item("fresh-a", 0), Item("fresh-b", 0), Item("stale", 30));
            await db.SaveChangesAsync();
        }

        await using var r = await ComponentHarness.RenderAsync<Triage>(app,
            "/triage?older=true&q=" + Uri.EscapeDataString("no-such-words-" + Guid.NewGuid().ToString("N")));
        var html = WebUtility.HtmlDecode(await r.HtmlOnce("Back to New"));

        var olderCount = (int)typeof(Triage).GetField("_olderCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(r.Component)!;
        var counts = (IReadOnlyDictionary<FeedItemStatus, int>)typeof(Triage).GetField("_counts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(r.Component)!;
        olderCount.Should().BeGreaterThan(0, "an item was seeded 30 days old and untouched");
        counts[FeedItemStatus.New].Should().NotBe(olderCount, "the test needs New and Older to differ");

        html.Should().Contain("Nothing matches these filters", "Older has items; the filters hide them").And.NotContain("Inbox zero");
        var said = Regex.Match(html, @"(\d[\d,]*) items? in \w+ (is|are) hidden by them\.");
        said.Success.Should().BeTrue();
        int.Parse(said.Groups[1].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture).Should().Be(olderCount,
            "the Older view's filters hide Older's items, not New's {0}", counts[FeedItemStatus.New]);
    }
}
