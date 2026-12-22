using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Web.Components.Layout;

namespace Tide.IntegrationTests.Components;

/// <summary>
/// The top bar's slow-page cue (tideNavCue, theme.js) starts on every change of address and goes only when the layout
/// says the new page has rendered. Leaving present mode draws a new main layout, whose first render is that page's.
/// </summary>
public sealed class SlowPageCueTests : ComponentTest
{
    // The layouts are the real ones; what they draw isn't what's tested.
    public SlowPageCueTests() => ComponentFactories.AddStub(type =>
        type != typeof(LayoutView) && type != typeof(MainLayout) && type != typeof(BlankLayout));

    private int Dones => JSInterop.Invocations.Count(i => i.Identifier == "tideNavCue.done");

    private void Go(IRenderedComponent<LayoutView> cut, string address, Type layout)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(address);
        cut.Render(p => p.Add(x => x.Layout, layout));
    }

    [Fact]
    public void Leaving_present_mode_ends_the_cue_once_the_page_it_lands_on_has_rendered()
    {
        var cut = Render<LayoutView>(p => p.Add(x => x.Layout, typeof(MainLayout)));
        Go(cut, "present/2026-10-29", typeof(BlankLayout));
        var before = Dones;

        Go(cut, "brief/2026-10-29", typeof(MainLayout));

        Dones.Should().Be(before + 1, "the brief page is on screen, in a main layout drawn for the first time");
    }

    [Fact]
    public void Each_page_in_the_same_layout_ends_the_cue_once()
    {
        var cut = Render<LayoutView>(p => p.Add(x => x.Layout, typeof(MainLayout)));
        var before = Dones;

        Go(cut, "published", typeof(MainLayout));
        cut.Render(p => p.Add(x => x.Layout, typeof(MainLayout)));

        Dones.Should().Be(before + 1, "a redraw at the same address is no new page");
    }
}
