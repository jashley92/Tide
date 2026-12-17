using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Search;
using Tide.Domain.Entities;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>The page of a kind of hit reached with its pager is in Search's address, so Back from a hit, a reload or a
/// copied link opens the search on that page, as the app's other paged lists do.</summary>
[Trait(Areas.Trait, Areas.Search)]
public class SearchPageInAddressTests(FollowLinkApp app) : IClassFixture<FollowLinkApp>
{
    [Fact]
    public async Task TheArticlesPageReachedWithThePager_IsInTheAddress_SoBackReturnsToIt()
    {
        var word = $"Quokka{Guid.NewGuid():N}"[..18];
        var now = DateTimeOffset.UtcNow;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IAppDbContextFactory>().CreateAsync();
            for (var i = 0; i < SearchService.MaxHits + 5; i++)
                db.Articles.Add(new Article { Title = $"{word} {i}", Bluf = "Summary.", AuthorId = SignIn.Analyst.UserId, AuthorName = SignIn.Analyst.Name, CreatedAtUtc = now.AddMinutes(-i) });
            await db.SaveChangesAsync();
        }

        string address;
        await using (var r = await RenderAsync<Search>(app, "/search?q=" + word))
        {
            WebUtility.HtmlDecode(await r.Html()).Should().Contain("(1–50 of 55)");
            // The Articles pager's Next: what its OnPage does.
            await r.Click(async p =>
            {
                await p.More(new SearchPages(Articles: 2, LookupOnce: true));
                // The click draws the page again, as the pager's event callback does.
                typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p, null);
            });
            WebUtility.HtmlDecode(await r.Html()).Should().Contain("(51–55 of 55)", "the pager moved the articles to page 2");
            address = r.Scope.ServiceProvider.GetRequiredService<NavigationManager>().Uri;
        }

        // Back from a hit (or a reload) opens the page again at the address the person left.
        var path = "/" + new Uri(address).PathAndQuery.TrimStart('/');
        await using var back = await RenderAsync<Search>(app, path);
        WebUtility.HtmlDecode(await back.Html()).Should().Contain("(51–55 of 55)",
            $"the person was on the articles' second page when they left {address}");

        // An old link to a page past the end (hits gone since) opens the last page rather than an empty one.
        await using var past = await RenderAsync<Search>(app, $"/search?q={word}&articles=9");
        WebUtility.HtmlDecode(await past.Html()).Should().Contain("(51–55 of 55)");
    }
}
