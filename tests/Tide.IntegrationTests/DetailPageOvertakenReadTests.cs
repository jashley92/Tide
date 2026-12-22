using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Actions;
using Tide.Application.Adversaries;
using Tide.Application.Stack;
using Tide.Domain.Enums;
using Tide.Web.Components.Pages;
using static Tide.IntegrationTests.ComponentHarness;

namespace Tide.IntegrationTests;

/// <summary>
/// An action, product or profile page moved on (Back, Forward, a link) while it's still reading the last one: the read it
/// moved on from is dropped, so the page shows (and its edit form acts on) the one in the address.
/// </summary>
public class DetailPageOvertakenReadTests(HeldMeetingReadApp app) : IClassFixture<HeldMeetingReadApp>
{
    // Moves the page to `held` (its read stopped at `table`), then to `shown` before that read is done.
    private Task MoveOnWhileReading<T>(Rendered<T> r, string table, string key, object held, object shown) where T : IComponent =>
        WhileReading(r, table, key, held, p => p.SetParametersAsync(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [key] = shown })));

    // Moves the page to `held` (its read stopped at `table`), then does `step` before that read is done.
    private Task WhileReading<T>(Rendered<T> r, string table, string key, object held, Func<T, Task> step) where T : IComponent =>
        WhileReading(r, table, p => p.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { [key] = held })), step);

    // Starts `read` (stopped at `table`), then does `step` before it's done.
    private async Task WhileReading<T>(Rendered<T> r, string table, Func<T, Task> read, Func<T, Task> step) where T : IComponent
    {
        app.Held.Arm(table);
        Task first = Task.CompletedTask;
        await r.Renderer.Dispatcher.InvokeAsync(() => { first = r.Pressed(read); });
        (await Task.WhenAny(app.Held.Reached, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(app.Held.Reached);
        try
        {
            await r.Click(step).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { app.Held.Release(); }
        await first.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task FollowingALinkToAnotherAction_WhileTheLastIsStillReading_ShowsTheActionInTheAddress()
    {
        int start, older, newer;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var actions = scope.ServiceProvider.GetRequiredService<ActionService>();
            var team = (await scope.ServiceProvider.GetRequiredService<TeamService>().ListAsync())[0];
            start = await actions.CreateAsync(new ActionForm { Title = "Overtaken start action", Kind = ActionKind.Block, TeamId = team.Id });
            older = await actions.CreateAsync(new ActionForm { Title = "Overtaken older action", Kind = ActionKind.Block, TeamId = team.Id });
            newer = await actions.CreateAsync(new ActionForm { Title = "Overtaken newer action", Kind = ActionKind.Block, TeamId = team.Id });
        }

        await using var r = await RenderAsync<ActionPage>(app, "/actions/" + start, new() { ["Number"] = (int?)start });
        await MoveOnWhileReading(r, "\"ActionChecklistItems\"", "Number", (int?)older, (int?)newer);

        var html = await r.Html();
        html.Should().Contain("Overtaken newer action").And.NotContain("Overtaken older action",
            "the page shows the action in the address, not the one it moved on from");
    }

    [Fact]
    public async Task FollowingALinkToAnotherProduct_WhileTheLastIsStillReading_ShowsAndEditsTheProductInTheAddress()
    {
        Guid start, older, newer;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var stack = scope.ServiceProvider.GetRequiredService<StackService>();
            start = await stack.SaveAsync(new StackForm { Name = "Overtaken start product" });
            older = await stack.SaveAsync(new StackForm { Name = "Overtaken older product" });
            newer = await stack.SaveAsync(new StackForm { Name = "Overtaken newer product" });
        }

        await using var r = await RenderAsync<StackPage>(app, $"/stack/{start}", new() { ["Id"] = (Guid?)start });
        await MoveOnWhileReading(r, "FROM \"StackProducts\"", "Id", (Guid?)older, (Guid?)newer);

        r.Component.Detail!.Product.Id.Should().Be(newer, "the page shows the product in the address");
        r.Component.Form!.Name.Should().Be("Overtaken newer product", "its edit form is the one in the address");
    }

    [Fact]
    public async Task FollowingALinkToAnotherProfile_WhileTheLastIsStillReading_ShowsAndEditsTheProfileInTheAddress()
    {
        Guid start, older, newer;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var adversaries = scope.ServiceProvider.GetRequiredService<AdversaryService>();
            start = await adversaries.SaveAsync(new AdversaryForm { Name = "Overtaken start profile" });
            older = await adversaries.SaveAsync(new AdversaryForm { Name = "Overtaken older profile" });
            newer = await adversaries.SaveAsync(new AdversaryForm { Name = "Overtaken newer profile" });
        }

        await using var r = await RenderAsync<AdversariesPage>(app, $"/adversaries/{start}", new() { ["Id"] = (Guid?)start });
        await MoveOnWhileReading(r, "FROM \"Adversaries\"", "Id", (Guid?)older, (Guid?)newer);

        r.Component.Detail!.Adversary.Id.Should().Be(newer, "the page shows the profile in the address");
        r.Component.Form!.Name.Should().Be("Overtaken newer profile", "its edit form is the one in the address");
    }

    [Fact]
    public async Task MovingToAnotherProduct_WhileRetireIsStillSaving_LeavesTheTypedFormBehind()
    {
        Guid typed, next;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var stack = scope.ServiceProvider.GetRequiredService<StackService>();
            typed = await stack.SaveAsync(new StackForm { Name = "Typed then left product" });
            next = await stack.SaveAsync(new StackForm { Name = "Moved to product" });
        }

        await using var r = await RenderAsync<StackPage>(app, $"/stack/{typed}", new() { ["Id"] = (Guid?)typed });
        await r.Set(p => p.Form!.Notes = "Typed, not saved");
        await WhileReading(r, "FROM \"StackProducts\"", "Id", (Guid?)next, p => p.Retire(true));

        r.Component.Detail!.Product.Id.Should().Be(next, "the page shows the product in the address");
        r.Component.Form!.Id.Should().Be(next, "its edit form is the one in the address, not the one left");
        r.Component.Form.Notes.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task MovingToAnotherProduct_WhileAColleaguesChangeIsStillReading_StaysOnTheProductInTheAddress()
    {
        Guid left, next;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var stack = scope.ServiceProvider.GetRequiredService<StackService>();
            left = await stack.SaveAsync(new StackForm { Name = "Changed then left product" });
            next = await stack.SaveAsync(new StackForm { Name = "Gone on to product" });
        }

        await using var r = await RenderAsync<StackPage>(app, $"/stack/{left}", new() { ["Id"] = (Guid?)left });
        await WhileReading(r, "FROM \"StackProducts\"", p => p.OnChangedElsewhere([]), p => p.SetParametersAsync(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = (Guid?)next })));

        r.Component.Detail!.Product.Id.Should().Be(next, "the change was to the product left");
        r.Component.Form!.Id.Should().Be(next);
    }

    [Theory]
    [InlineData("Watch")]
    [InlineData("Retire")]
    public async Task MovingToAnotherProfile_WhileAStepIsStillSaving_LeavesTheTypedFormBehind(string step)
    {
        Guid typed, next;
        await using (var scope = SignedIn(app, SignIn.Analyst))
        {
            var adversaries = scope.ServiceProvider.GetRequiredService<AdversaryService>();
            typed = await adversaries.SaveAsync(new AdversaryForm { Name = $"{step} then left profile" });
            next = await adversaries.SaveAsync(new AdversaryForm { Name = $"{step} moved to profile" });
        }

        await using var r = await RenderAsync<AdversariesPage>(app, $"/adversaries/{typed}", new() { ["Id"] = (Guid?)typed });
        await r.Set(p => p.Form!.Notes = "Typed, not saved");
        await WhileReading(r, "FROM \"Adversaries\"", "Id", (Guid?)next, p => step == "Watch" ? p.Watch(true) : p.Retire(true));

        r.Component.Detail!.Adversary.Id.Should().Be(next, "the page shows the profile in the address");
        r.Component.Form!.Id.Should().Be(next, "its edit form is the one in the address, not the one left");
        r.Component.Form.Notes.Should().BeNullOrEmpty();
    }
}
