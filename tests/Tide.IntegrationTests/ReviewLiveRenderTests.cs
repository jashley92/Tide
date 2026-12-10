using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Articles;
using Tide.Application.Reviews;
using Tide.Domain.Entities;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>A review asked or decided in one person's browser shows on the other person's open page without a reload.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ReviewLiveRenderTests(TideApp app) : IClassFixture<TideApp>
{
    [Fact]
    public async Task TheReviewersToday_AndTheWritersReviewLine_HearTheOtherPerson()
    {
        var sam = new ComponentHarness.SignIn("dev:review-live-sam", "Sam Live", "Analyst");
        var title = "Review heard live " + Guid.NewGuid().ToString("N")[..8];
        Article article;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
        {
            await using (var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync())
            {
                db.Users.Add(new AppUser { Sid = sam.UserId, DisplayName = sam.Name, RolesCsv = "Analyst", LastSeenUtc = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }
            var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
            article = (await articles.GetAsync(await articles.CreateAsync(title, "Vendor")))!;
        }

        await using var today = await ComponentHarness.RenderAsync<ReviewsForYou>(app, "/", @as: sam);
        await using var line = await ComponentHarness.RenderAsync<ReviewCard>(app, $"/articles/{article.Id}",
            new() { ["Article"] = article, ["CanWrite"] = true });
        (await today.Html()).Should().NotContain(title);

        Guid review;
        await using (var scope = ComponentHarness.SignedIn(app, ComponentHarness.SignIn.Analyst))
            review = await scope.ServiceProvider.GetRequiredService<ReviewService>().AskAsync(article.Id, sam.UserId, null);
        (await today.HtmlOnce(title)).Should().Contain(title, "a review asked of Sam shows on their open Today");
        (await line.HtmlOnce("waiting for Sam Live")).Should().Contain("waiting for Sam Live");

        await using (var scope = ComponentHarness.SignedIn(app, sam))
            await scope.ServiceProvider.GetRequiredService<ReviewService>().DecideAsync(review, approve: true, [], ReviewService.ContentVersion(article));
        (await line.HtmlOnce("approved by Sam Live")).Should().Contain("approved by Sam Live", "the writer's open editor hears the approval")
            .And.NotContain("Take the request back");
        (await today.HtmlOnce("None waiting.")).Should().NotContain(title, "a decided review leaves the reviewer's list");
    }
}
