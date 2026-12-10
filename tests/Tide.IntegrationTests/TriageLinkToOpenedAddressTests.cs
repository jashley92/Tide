using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tide.Domain.Entities;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>The app with a navigation manager that follows a link as the browser's does: the address is set and the
/// location-changed event fires, even when the link names the address the router already holds.</summary>
public sealed class FollowLinkApp : TideApp
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddScoped<NavigationManager, Following>());
    }

    public sealed class Following : NavigationManager, IHostEnvironmentNavigationManager
    {
        void IHostEnvironmentNavigationManager.Initialize(string baseUri, string uri) => Initialize(baseUri, uri);

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).ToString();
            NotifyLocationChanged(isInterceptedLink: true);
        }
    }
}

/// <summary>The app's router showing the page at the address, as Routes does, handing over the Triage it shows.</summary>
public sealed class RoutedTriage : ComponentBase
{
    public Triage? Page { get; private set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<Router>(0);
        builder.AddComponentParameter(1, nameof(Router.AppAssembly), typeof(Triage).Assembly);
        builder.AddComponentParameter(2, nameof(Router.Found), (RenderFragment<RouteData>)(data => b =>
        {
            b.OpenComponent<Shown>(0);
            b.AddComponentParameter(1, nameof(RouteView.RouteData), data);
            b.AddComponentParameter(2, nameof(Shown.Got), (Action<Triage>)(t => Page = t));
            b.CloseComponent();
        }));
        builder.CloseComponent();
    }

    // A RouteView that hands over the page it draws (no layout).
    private sealed class Shown : RouteView
    {
        [Parameter] public Action<Triage> Got { get; set; } = _ => { };

        protected override void Render(RenderTreeBuilder builder)
        {
            builder.OpenComponent(0, RouteData.PageType);
            foreach (var (name, value) in RouteData.RouteValues) builder.AddComponentParameter(1, name, value);
            builder.AddComponentReferenceCapture(2, c => { if (c is Triage t) Got(t); });
            builder.CloseComponent();
        }
    }
}

/// <summary>Triage writes its own address as its tab, filters and page change in place. A link to the address it was
/// opened at (the sidebar's Triage) then shows what that address names.</summary>
[Trait(Areas.Trait, Areas.Intake)]
public class TriageLinkToOpenedAddressTests(FollowLinkApp app) : IClassFixture<FollowLinkApp>
{
    private static string ActiveTab(string html)
    {
        var at = html.IndexOf("class=\"tide-tabbar-item active", StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, "a tab is shown");
        return html[at..html.IndexOf("</button>", at, StringComparison.Ordinal)];
    }

    [Fact]
    public async Task ALinkToTheOpenedAddress_AfterAnotherTabWasChosenInPlace_ShowsTheTabTheLinkNames()
    {
        const string key = "linkback";
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Tide.Infrastructure.Persistence.AppDbContext>();
            var source = new Source { Name = "Link source " + key, Url = "https://link.example/feed/" + key };
            db.Add(source);
            db.Add(new FeedItem { Source = source, Title = $"{key} report: a vendor fixes a gateway bug", Url = $"https://link.example/{key}/1",
                UrlHash = $"{key}-1", PublishedAtUtc = DateTimeOffset.UtcNow, FetchedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var r = await ComponentHarness.RenderAsync<RoutedTriage>(app, "/triage");
        ActiveTab(await r.HtmlOnce($"{key} report")).Should().Contain("<span>New</span>");
        var triage = r.Component.Page!;

        // The Shortlisted tab, chosen on the page: it writes ?tab=shortlisted itself, which the router doesn't hear of.
        // (In the browser the click's handler draws the page again; "toggle" draws it, doing nothing off a group's row.)
        await r.Click(async _ =>
        {
            await triage.SetStatus(FeedItemStatus.Shortlisted);
            await triage.OnTriageKey("toggle");
        });
        ActiveTab(await r.Html()).Should().Contain("<span>Shortlisted</span>");

        // A link to the address the page was opened at (the router still holds it): the sidebar's Triage, href="triage".
        var nav = r.Scope.ServiceProvider.GetRequiredService<NavigationManager>();
        await r.Renderer.Dispatcher.InvokeAsync(() => nav.NavigateTo("triage"));
        await Task.Delay(500);

        ActiveTab(await r.Html()).Should().Contain("<span>New</span>", "the link names the New tab, and the address bar now shows it");
    }
}
