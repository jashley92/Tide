using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests.Components;

/// <summary>The save bar's Save is the page's: once it's done, the page draws itself again, so its count, its marks and its
/// list show what was saved, and the bar goes.</summary>
public sealed class PageSaveBarTests : ComponentTest
{
    // A page with one setting changed, whose save (after a wait, as a database's would) leaves nothing changed.
    private sealed class Page : ComponentBase
    {
        private int _changed = 1;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "class", "page-count");
            builder.AddContent(2, _changed);
            builder.CloseElement();
            builder.OpenComponent<PageSaveBar>(3);
            builder.AddComponentParameter(4, nameof(PageSaveBar.Changed), _changed);
            builder.AddComponentParameter(5, nameof(PageSaveBar.Save), (Func<Task<bool>>)Save);
            builder.CloseComponent();
        }

        private async Task<bool> Save()
        {
            await Task.Yield();
            _changed = 0;
            return true;
        }
    }

    [Fact]
    public void Save_DrawsThePageAgain_AndTheBarGoes()
    {
        var page = Render<Page>();
        page.Find(".tide-savebar").HasAttribute("hidden").Should().BeFalse();

        page.Find(".tide-savebar button[data-submit]").Click();

        page.WaitForAssertion(() =>
        {
            page.Find(".page-count").TextContent.Should().Be("0", "the page drew itself again after its save");
            page.Find(".tide-savebar").HasAttribute("hidden").Should().BeTrue();
        });
    }
}
