using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Tide.Application.Mitre;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests.Components;

/// <summary>
/// The ATT&amp;CK matrix picker: Enter filters without waiting for the typing pause, Escape drops a filter still waiting,
/// a technique ticked in one tactic's column is ticked in all of them, and an id ATT&amp;CK retired can be swapped for its
/// replacement. (<c>AttackMatrixPickerTypingTests</c> holds what a keystroke sends the browser.)
/// </summary>
public sealed class AttackMatrixPickerTests : ComponentTest
{
    private IReadOnlyList<string>? _applied;
    private int _cancelled;

    private IRenderedComponent<AttackMatrixPicker> RenderPicker(params string[] current) => Render<AttackMatrixPicker>(p => p
        .Add(x => x.Current, current)
        .Add(x => x.OnApply, ids => _applied = ids)
        .Add(x => x.OnCancel, () => _cancelled++));

    private const string Filter = "input[aria-label='Filter techniques']";

    private static string Summary(IRenderedComponent<AttackMatrixPicker> cut) => cut.Find(".tide-atkm-summary").TextContent.Trim();

    [Fact]
    public async Task Enter_FiltersAtOnce_WithoutWaitingForTheTypingPause()
    {
        var cut = RenderPicker();

        var typing = await TypeAndThen(cut, Filter, "phishing", () =>
        {
            cut.FindAll(".tide-atkm-filterline").Should().BeEmpty("the filter waits for typing to pause");
            return cut.Find(Filter).KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        });

        cut.Find(".tide-atkm-filterline").TextContent.Should().NotBeEmpty();
        cut.FindAll(".tide-atkm-col:not(.tide-atkm-col-hidden) .tide-atkm-tid").Select(e => e.TextContent)
            .Should().Contain("T1566").And.NotContain("T1078");
        await typing;
    }

    [Fact]
    public async Task Escape_WhileTheFilterWaits_Cancels_AndTheFilterNeverLands()
    {
        var cut = RenderPicker();

        await await TypeAndThen(cut, Filter, "phishing", () => cut.Find(".tide-atkm-panel").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" }));

        _cancelled.Should().Be(1);
        _applied.Should().BeNull();
        cut.FindAll(".tide-atkm-filterline").Should().BeEmpty("the pause that was waiting was dropped on close");
        cut.FindAll(".tide-atkm-col-hidden").Should().BeEmpty();
    }

    [Fact]
    public async Task ATechniqueTickedInOneColumn_IsTickedInEachOfItsTactics_AndApplyHandsBackMatrixOrder()
    {
        var cut = RenderPicker("T1566");
        var validAccounts = AttackCatalog.Find("T1078")!;
        validAccounts.Tactics.Should().HaveCountGreaterThan(1, "the test needs a technique in several tactics");

        await cut.FindAll(".tide-atkm-cell").First(c => c.QuerySelector(".tide-atkm-tid")?.TextContent == "T1078").ClickAsync(new MouseEventArgs());

        cut.FindAll(".tide-atkm-cell.tide-atkm-on .tide-atkm-tid").Count(e => e.TextContent == "T1078")
            .Should().Be(validAccounts.Tactics.Count);
        Summary(cut).Should().Be("2 selected · +1 / −0 on apply");

        await cut.Find("button.btn-primary").ClickAsync(new MouseEventArgs());
        _applied.Should().Equal(AttackMatrix.InMatrixOrder(["T1566", "T1078"]));
    }

    [Fact]
    public async Task ARetiredId_IsKeptInItsOwnStrip_AndCanBeReplacedByWhatReplacedIt()
    {
        var cut = RenderPicker("T1574.002");

        cut.Find(".tide-atkm-retired .tide-chip").TextContent.Should().Contain("T1574.002");
        await cut.Find("button:contains('Replace with T1574.001')").ClickAsync(new MouseEventArgs());

        cut.FindAll(".tide-atkm-retired").Should().BeEmpty();
        Summary(cut).Should().Be("1 selected · +1 / −1 on apply");
        await cut.Find("button.btn-primary").ClickAsync(new MouseEventArgs());
        _applied.Should().Equal("T1574.001");
    }
}
