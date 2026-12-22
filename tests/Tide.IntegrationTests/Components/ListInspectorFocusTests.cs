using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests.Components;

/// <summary>What takes focus as another item of an administration page's list is chosen, as the inspector's head asks the
/// browser for it.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public sealed class ListInspectorFocusTests : ComponentTest
{
    private readonly ListSelection _chosen = new("admin/sources");
    private readonly ListView<string> _list = new([new("all", "All", _ => true)], s => s);

    // The page at ?item=item: its inspector headed by the item's name, or the defaults'.
    private void Choose(ComponentParameterCollectionBuilder<ListInspector> page, string? item)
    {
        _chosen.Read(item);
        page.Add(p => p.Title, "Sources").Add(p => p.Selection, _chosen).Add(p => p.Chosen, item is not null).Add(p => p.List, _list)
            .Add(p => p.Rows, "")
            .Add(p => p.Inspector, b =>
            {
                b.OpenComponent<ListInspectorHead>(0);
                b.AddComponentParameter(1, nameof(ListInspectorHead.Title), item ?? "Defaults for every source");
                b.CloseComponent();
            });
    }

    private int Calls(string identifier) => JSInterop.Invocations.Count(i => i.Identifier == identifier);

    [Fact]
    public void GoingBackToTheList_LetsThePagesLayoutSayWhatTakesFocus()
    {
        var page = Render<ListInspector>(p => Choose(p, "NCSC"));
        JSInterop.Invocations.Should().BeEmpty("a page's first drawing leaves focus be");

        page.Render(p => Choose(p, null));

        Calls("tideInspector.focus").Should().Be(1, "the list's title takes focus where the defaults are drawn under the list");
        Calls("Blazor._internal.domWrapper.focus").Should().Be(0, "focusing the defaults' name would scroll past the whole list");
    }
}
