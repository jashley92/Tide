using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tide.Web.Components.Pages;

namespace Tide.IntegrationTests;

/// <summary>The app's router showing the page at the address, as Routes does, handing over the Articles page it shows.</summary>
public sealed class RoutedArticles : ComponentBase
{
    public Articles? Page { get; private set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<Router>(0);
        builder.AddComponentParameter(1, nameof(Router.AppAssembly), typeof(Articles).Assembly);
        builder.AddComponentParameter(2, nameof(Router.Found), (RenderFragment<RouteData>)(data => b =>
        {
            b.OpenComponent<Shown>(0);
            b.AddComponentParameter(1, nameof(RouteView.RouteData), data);
            b.AddComponentParameter(2, nameof(Shown.Got), (Action<Articles>)(a => Page = a));
            b.CloseComponent();
        }));
        builder.CloseComponent();
    }

    // A RouteView that hands over the page it draws (no layout).
    private sealed class Shown : RouteView
    {
        [Parameter] public Action<Articles> Got { get; set; } = _ => { };

        protected override void Render(RenderTreeBuilder builder)
        {
            builder.OpenComponent(0, RouteData.PageType);
            foreach (var (name, value) in RouteData.RouteValues) builder.AddComponentParameter(1, name, value);
            builder.AddComponentReferenceCapture(2, c => { if (c is Articles a) Got(a); });
            builder.CloseComponent();
        }
    }
}

/// <summary>A New article form opened by <c>articles?new=1</c> (the command palette, Triage's Write one by hand) and then
/// cancelled stays closed when the person pages through the list.</summary>
[Trait(Areas.Trait, Areas.Articles)]
public class ArticlesNewFormCancelTests(FollowLinkApp app) : IClassFixture<FollowLinkApp>
{
    private const string Form = "<h2>New article</h2>";

    [Fact]
    public async Task ACancelledNewArticleForm_StaysClosed_WhenThePagerIsFollowed()
    {
        await using var r = await ComponentHarness.RenderAsync<RoutedArticles>(app, "/articles?new=1");
        (await r.HtmlOnce(Form)).Should().Contain(Form, "?new=1 opens the form");
        var page = r.Component.Page!;

        // Cancel: the button's handler, and the click draws the page again.
        await r.Renderer.Dispatcher.InvokeAsync(() =>
        {
            typeof(Articles).GetMethod("CancelNew", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);
        });
        await Task.Delay(200);
        (await r.Html()).Should().NotContain(Form, "Cancel closed the form");

        // The pager's link to page 2, built as DataTable's PageHref builds it, from the current address.
        var nav = r.Scope.ServiceProvider.GetRequiredService<NavigationManager>();
        var pageTwo = nav.GetUriWithQueryParameter("page", 2);
        await r.Click(_ => { nav.NavigateTo(pageTwo); return Task.CompletedTask; });
        await Task.Delay(500);

        (await r.Html()).Should().NotContain(Form, $"the person cancelled the form before following the pager to {pageTwo}");
    }
}
