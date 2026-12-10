using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Domain.Entities;
using Tide.Infrastructure.Persistence;
using Tide.Web.Components.Pages;
using Tide.Web.Services;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// Triage's "Since last brief" follows the latest held meeting while the page is open: a meeting a colleague ends after
/// the page was opened moves the cutoff the next time the list is read. Its own app, so its briefs are the latest.
/// </summary>
[Trait(Areas.Trait, Areas.Intake)]
public partial class TriageLastBriefTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task SinceLastBrief_FollowsAMeetingHeldAfterThePageOpened()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new Source { Name = "Last brief feed", Url = "https://lastbrief.example/feed" };
        FeedItem Item(string title, int minutes, int n) => new()
        {
            SourceId = source.Id, Title = title, Url = $"https://lastbrief.example/{n}", UrlHash = $"lastbrief-{n}",
            PublishedAtUtc = now.AddMinutes(minutes), FetchedAtUtc = now.AddDays(-1),
        };
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(source);
            db.Briefs.Add(new Brief { BriefDate = new(2099, 1, 1), MeetingHeldAtUtc = now.AddMinutes(400) });
            db.FeedItems.Add(Item("Zelvora loader before the new meeting", 450, 0));
            await db.SaveChangesAsync();
        }

        await using var r = await RenderAsync<Triage>(app, "/triage?since=true");
        var first = await r.HtmlOnce("Zelvora loader");
        first.Should().Contain("Zelvora loader before the new meeting", "it came after the last meeting");
        var firstTitle = PillTitle().Match(first).Value;
        firstTitle.Should().NotBeEmpty();

        // A colleague ends today's meeting; a new item arrives after it and a colleague's triage is heard.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Briefs.Add(new Brief { BriefDate = new(2099, 1, 2), MeetingHeldAtUtc = now.AddMinutes(480) });
            db.FeedItems.Add(Item("Pantherline wiper after the new meeting", 500, 1));
            await db.SaveChangesAsync();
        }
        app.Services.GetRequiredService<ChangeFeed>().Publish(new Change(ChangeFeed.Triage, "dev:robin", "Robin", Guid.NewGuid()));

        var html = await r.HtmlOnce("Pantherline wiper");
        // Its row goes (only the live ghost saying it left this list stays a moment): the cutoff is now the meeting just
        // held, which came after it.
        html.Should().Contain("href=\"https://lastbrief.example/1\"")
            .And.NotContain("href=\"https://lastbrief.example/0\"", "the cutoff is now the meeting just held, which came after it");
        PillTitle().Match(html).Value.Should().NotBeEmpty().And.NotBe(firstTitle, "the pill's title names the meeting just held");
    }

    [GeneratedRegex(@"Since the last brief \([^)]*\)")]
    private static partial Regex PillTitle();
}
