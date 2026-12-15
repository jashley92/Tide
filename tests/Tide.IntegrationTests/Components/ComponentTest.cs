using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Tide.Application.Abstractions;
using Tide.Application.Intake;
using Tide.Application.Org;
using Tide.Application.Search;
using Tide.Web.Services;

namespace Tide.IntegrationTests.Components;

/// <summary>
/// The base for a Razor component test (bUnit). It registers what the pickers and the palette inject, over a
/// <see cref="TestDb"/>, so a test is <c>Render&lt;T&gt;(p =&gt; p.Add(...))</c>, a keystroke or a click, and an assertion:
/// <list type="bullet">
/// <item><see cref="ICurrentUser"/> (<see cref="User"/>, an analyst), <see cref="OrgClock"/>, <see cref="ToastService"/>
/// (<see cref="Toasts"/>, on a <see cref="ManualClock"/> so a confirmation stays until read), <see cref="PrerenderHandoff"/>,
/// <see cref="PaletteCommands"/> and logging;</item>
/// <item>the real <see cref="StoryService"/> and <see cref="SearchService"/> over <see cref="Db"/>, an in-memory SQLite
/// database with the real migrations, opened the first time one of them (or <see cref="Db"/>) is asked for. A test
/// makes one read slow with <c>Db.Held</c> (<see cref="HeldReads"/>) or fail with <c>Db.Commands.Before</c>;</item>
/// <item>bUnit's own <see cref="NavigationManager"/> (read <c>Uri</c> to see where a click went) and <c>IJSRuntime</c> in
/// loose mode (every call answers the default; <c>JSInterop.Setup</c> a reply a component reads).</item>
/// </list>
/// Components render as an interactive circuit draws them. To fake a service instead, register yours in the test's
/// constructor: the last registration wins. Do it before the first <c>Render</c> or <see cref="Db"/>; bUnit locks the
/// services once one has been resolved.
/// </summary>
public abstract class ComponentTest : BunitContext
{
    private TestDb? _db;

    /// <summary>The database the services read, for a test to set up its rows with <c>Db.Stories()</c> and the rest.</summary>
    protected TestDb Db => _db ??= new TestDb();

    /// <summary>The signed-in user the services and components see.</summary>
    protected FakeUser User => Db.User;

    /// <summary>The page's toasts, to check what a component told the user.</summary>
    protected ToastService Toasts { get; } = new(new ManualClock());

    // Debounced searches finish on their own: a loaded machine can take far longer than bUnit's default second. (A static of
    // bUnit's, so it holds for the whole run.)
    static ComponentTest() => DefaultWaitTimeout = TimeSpan.FromSeconds(15);

    protected ComponentTest()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddLogging();
        Services.AddSingleton<ICurrentUser>(_ => User);
        Services.AddSingleton(_ => Db.Clock);
        Services.AddSingleton(Toasts);
        Services.AddSingleton(_ => new PrerenderHandoff(new PrerenderStore(TimeProvider.System), User, Db.Feed));
        Services.AddSingleton<PaletteCommands>();
        Services.AddSingleton(_ => Db.Stories());
        Services.AddSingleton(_ => Db.Search());
    }

    /// <summary>Renders <typeparamref name="T"/> as an interactive circuit draws it (<see cref="RendererInfo"/>, which
    /// <see cref="PrerenderHandoff"/> reads). Set here rather than in the constructor: it starts the renderer, which locks
    /// the services, and a test registers its fakes in its own constructor. bUnit's other <c>Render</c> overloads don't set it.</summary>
    protected new IRenderedComponent<T> Render<T>(Action<ComponentParameterCollectionBuilder<T>>? parameters = null) where T : IComponent
    {
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        return base.Render(parameters);
    }

    /// <summary>Types <paramref name="text"/> into the box <paramref name="selector"/> finds and hands back the keystroke's
    /// handler, which finishes once the component's typing pause (and the search after it) has. To act mid-pause, use
    /// <see cref="TypeAndThen"/>.</summary>
    protected static Task Type<T>(IRenderedComponent<T> cut, string selector, string text) where T : IComponent =>
        cut.InvokeAsync(() => cut.Find(selector).InputAsync(new ChangeEventArgs { Value = text }));

    /// <summary>Types <paramref name="text"/> and then, before the typing pause can run out, does <paramref name="meanwhile"/>
    /// (a key, a click, a look at the markup); hands back the keystroke's handler. Both start in one call on the renderer's
    /// thread, so the pause, which ends there too, can't end between them however slow the machine.</summary>
    protected static async Task<Task> TypeAndThen<T>(IRenderedComponent<T> cut, string selector, string text, Func<Task> meanwhile) where T : IComponent
    {
        var typing = Task.CompletedTask;
        await cut.InvokeAsync(async () =>
        {
            typing = cut.Find(selector).InputAsync(new ChangeEventArgs { Value = text });
            await meanwhile();
        });
        return typing;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _db?.Dispose();
    }
}
