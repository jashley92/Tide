using AwesomeAssertions;
using Tide.Web.Components.Shared;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>
/// The pieces under the administration pages' lists: which new kinds a page's address may open (one it doesn't add reads
/// as nothing chosen), a list's chips taking in an item by the time worked out afresh once that time has passed, and a
/// change that was made counting as made when only reading the page's data again after it fails.
/// </summary>
[Trait(Areas.Trait, Areas.Administration)]
public class ListInspectorPiecesTests
{
    [Fact]
    public void ANewKindThePageDoesntAdd_ReadsAsNothingChosen()
    {
        var plain = new ListSelection("admin/teams");
        plain.Read("new");
        plain.IsNew.Should().BeTrue();
        plain.NewKind.Should().Be("");
        plain.Read("new-token");
        plain.IsNew.Should().BeFalse("a page that adds only one kind of thing doesn't open a form for a mistyped kind");
        plain.Key.Should().BeNull();

        var api = new ListSelection("admin/api", ["token", "webhook"]);
        api.Read("new");
        api.IsNew.Should().BeFalse("API access has no plain new item");
        api.Read("new-webhook");
        api.NewKind.Should().Be("webhook");

        var rules = new ListSelection("admin/detections", []);
        rules.Read("new");
        rules.IsNew.Should().BeFalse("detection rules are imported, never added on the page");
    }

    private sealed record Token(string Name, DateTimeOffset Expires);

    [Fact]
    public void AChipThatTakesAnItemInByTheTime_IsWorkedOutAfresh_OnceThatTimeHasPassed()
    {
        var now = new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
        var list = new ListView<Token>(
        [
            new("live", "In use", t => t.Expires > now),
            new("ended", "Expired", t => t.Expires <= now),
        ], t => t.Name, now: () => now, changesAt: t => t.Expires);
        var soon = new Token("Soon", now.AddMinutes(5));
        list.Load([soon, new Token("Later", now.AddDays(30))]);
        list.Listed.Should().HaveCount(2);

        now = now.AddMinutes(10);

        list.Listed.Select(t => t.Name).Should().Equal(["Later"], "the token that expired has left In use");
        list.Chips.Select(c => c.Count).Should().Equal([1, 1]);
        list.View = "ended";
        list.Listed.Should().Equal(soon);
    }

    [Fact]
    public async Task AChangeThatWasMade_CountsAsMade_WhenOnlyReadingTheDataAgainFails()
    {
        var toasts = new ToastService();
        var made = false;
        var gate = new BusyGate(toasts, () => throw new InvalidOperationException("The database went away."));

        (await gate.Run(() => { made = true; return Task.CompletedTask; })).Should().BeTrue("the change was made");

        made.Should().BeTrue();
        toasts.Toasts.Should().ContainSingle(t => t.IsError, "the failed read is said on its own");
        gate.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task AChangeThatFails_IsSaid_UnlessThePageDealsWithIt()
    {
        var toasts = new ToastService();
        var gate = new BusyGate(toasts);
        (await gate.Run(() => throw new ArgumentException("No."))).Should().BeFalse();
        toasts.Toasts.Should().ContainSingle(t => t.IsError);

        (await gate.Run(() => throw new KeyNotFoundException(), handled: ex => ex is KeyNotFoundException)).Should().BeFalse();
        toasts.Toasts.Should().ContainSingle("a failure the page deals with isn't toasted as well");
    }
}
