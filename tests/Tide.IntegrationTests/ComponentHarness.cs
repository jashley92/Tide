using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tide.Application.Security;
using Tide.Web.Components.Layout;
using Tide.Web.Components.Shared;

namespace Tide.IntegrationTests;

/// <summary>
/// A component rendered in the real app's services, signed in as someone, and handed over so a test can do what its
/// buttons would and read the markup after.
/// </summary>
public static class ComponentHarness
{
    /// <summary>Who's signed in: the user's id, name and roles.</summary>
    public sealed record SignIn(string UserId, string Name, params string[] Roles)
    {
        /// <summary>A tester with the dev sign-in's default roles (Analyst and Admin).</summary>
        public static readonly SignIn Analyst = new("dev:tester", "Tester", "Analyst", "Admin");
    }

    private sealed class Host<T> : ComponentBase where T : IComponent
    {
        [Parameter] public IReadOnlyDictionary<string, object?> Values { get; set; } = new Dictionary<string, object?>();
        [Parameter] public Action<T> Got { get; set; } = _ => { };
        // A page drawn inside a layout (PageIn) gets the layout's own outlets.
        private static readonly bool InLayout = typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(PageIn<>);

        // The page, then its context rail where MainLayout draws it, after the content: a page that places a ContextRail
        // has its region in the markup, and one that places none adds nothing.
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<T>(0);
            foreach (var (name, value) in Values) builder.AddComponentParameter(1, name, value);
            builder.AddComponentReferenceCapture(2, c => Got((T)c));
            builder.CloseComponent();
            if (InLayout) return;
            builder.OpenComponent<SectionOutlet>(3);
            builder.AddComponentParameter(4, nameof(SectionOutlet.SectionId), ContextRail.RegionSection);
            builder.CloseComponent();
        }
    }

    public sealed record Rendered<T>(HtmlRenderer Renderer, HtmlRootComponent Root, T Component, AsyncServiceScope Scope, HttpContext Signedin) : IAsyncDisposable
    {
        /// <summary>Whether disposing this ends the scope: not for a component rendered beside another (<see cref="RenderBesideAsync"/>).</summary>
        public bool OwnsScope { get; init; } = true;

        public Task<string> Html() => Renderer.Dispatcher.InvokeAsync(Root.ToHtmlString);

        /// <summary>The markup once it shows <paramref name="text"/> (a dialog opened after the page read the database).</summary>
        public async Task<string> HtmlOnce(string text)
        {
            // Up to 15 seconds: a page's live feed waits LiveChanges.Pause before it re-reads, and a loaded machine can
            // take several seconds more. Only a failure waits that long.
            for (var i = 0; i < 150; i++)
            {
                var html = await Html();
                if (html.Contains(text, StringComparison.Ordinal)) return html;
                await Task.Delay(100);
            }
            return await Html();
        }

        /// <summary>Waits until <paramref name="done"/> holds, read on the renderer's thread, so it never sees a reload
        /// halfway (a page that has set one field and not yet the next); gives up after <paramref name="seconds"/>, for
        /// the assertion after to say what's wrong.</summary>
        public async Task<bool> Until(Func<T, bool> done, int seconds = 15)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                if (await Renderer.Dispatcher.InvokeAsync(() => done(Component))) return true;
                if (DateTime.UtcNow > until) return false;
                await Task.Delay(50);
            }
        }

        /// <summary>Does what a button would, on the renderer's thread, without waiting for the dialog it opens.</summary>
        public Task Press(Func<T, Task> what) => Renderer.Dispatcher.InvokeAsync(() => { _ = Pressed(what); });

        /// <summary>Does what a button would, on the renderer's thread, and waits for it.</summary>
        public Task Click(Func<T, Task> what) => Renderer.Dispatcher.InvokeAsync(() => Pressed(what));

        /// <summary>Sets what a control would (a chip chosen, a box typed in), on the renderer's thread.</summary>
        public Task Set(Action<T> change) => Click(c =>
        {
            change(c);
            return Task.CompletedTask;
        });

        /// <summary>Draws it again, as a browser's event does once its handler ends (Click calls the handler alone).</summary>
        public Task Redraw() => Set(c => typeof(ComponentBase).GetMethod("StateHasChanged",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, null));

        /// <summary>The leave question <paramref name="guard"/> asks as a link to another address is followed (another
        /// row of a list), answered Stay: its text, as asked.</summary>
        public async Task<string> AskedAndStayed(Func<T, UnsavedGuard> guard)
        {
            var elsewhere = new LocationChangingContext { TargetLocation = "http://localhost/elsewhere" };
            Task? asking = null;
            await Renderer.Dispatcher.InvokeAsync(() => { asking = guard(Component).ConfirmLeave(elsewhere); });
            var asked = System.Net.WebUtility.HtmlDecode(await HtmlOnce("Leave with unsaved changes?"));
            await Renderer.Dispatcher.InvokeAsync(() => guard(Component).Leave.Stay());
            await asking!;
            return asked;
        }

        /// <summary>The leave question <paramref name="guard"/> asks before a change that leaves the item (Retire),
        /// answered Discard and leave: whether it may go on.</summary>
        public async Task<bool> AskedAndDiscarded(Func<T, UnsavedGuard> guard)
        {
            Task<bool>? leaving = null;
            await Renderer.Dispatcher.InvokeAsync(() => { leaving = guard(Component).MayLeave(); });
            await HtmlOnce("Leave with unsaved changes?");
            await Renderer.Dispatcher.InvokeAsync(() => guard(Component).Leave.Close(LeaveDialog.Choice.Discard));
            return await leaving!;
        }

        /// <summary>The same, handing back what the button started.</summary>
        public Task Pressed(Func<T, Task> what)
        {
            // As a request would: the sign-in is the one the page rendered with (a test's own flow doesn't carry it).
            Scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = Signedin;
            return what(Component);
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            if (OwnsScope) await Scope.DisposeAsync();
        }
    }

    /// <summary>The section headed by the heading with id <paramref name="headingId"/>, whole: one part of a page's markup
    /// for a test to read alone.</summary>
    public static string Section(string html, string headingId)
    {
        var heading = html.IndexOf($"id=\"{headingId}\"", StringComparison.Ordinal);
        if (heading < 0) throw new InvalidOperationException($"No heading has the id {headingId}.");
        var at = html.LastIndexOf("<section", heading, StringComparison.Ordinal);
        return html[at..(html.IndexOf("</section>", at, StringComparison.Ordinal) + "</section>".Length)];
    }

    /// <summary>A name made unique to the test (a team, a rule), so tests sharing an app don't find each other's.</summary>
    public static string Named(string name) => $"{name} {Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>A scope of the app's services signed in as <paramref name="who"/>, for a test to set things up as them.</summary>
    public static AsyncServiceScope SignedIn(TideApp app, SignIn who)
    {
        var scope = app.Services.CreateAsyncScope();
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, who.UserId), new(ClaimTypes.Name, who.Name), new(ClaimTypes.Email, "tester@example.com") };
        claims.AddRange(who.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(RoleDefinitions.PermissionsForRoleNames(who.Roles).Select(p => new Claim(AppClaimTypes.Permission, p.ToString())));
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext =
            new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
        return scope;
    }

    /// <summary>Renders <typeparamref name="T"/> at <paramref name="path"/>, signed in as <paramref name="as"/> (an analyst by default),
    /// with the app at <paramref name="baseUri"/> (<c>http://localhost/tide/</c> for a sub-path). The page's context rail, if
    /// it has one, follows it, as MainLayout draws it.</summary>
    public static async Task<Rendered<T>> RenderAsync<T>(TideApp app, string path, Dictionary<string, object?>? values = null, SignIn? @as = null,
        string baseUri = "http://localhost/")
        where T : IComponent
    {
        var scope = SignedIn(app, @as ?? SignIn.Analyst);
        var sp = scope.ServiceProvider;
        var signedIn = sp.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        if (sp.GetRequiredService<NavigationManager>() is IHostEnvironmentNavigationManager nav) nav.Initialize(baseUri, baseUri.TrimEnd('/') + path);
        return await RenderInAsync<T>(scope, signedIn, values);
    }

    /// <summary>Renders <typeparamref name="TOther"/> in <paramref name="beside"/>'s services, as the same circuit draws a
    /// second component (the sidebar beside the page): it hears the page's changes as its own circuit's. The page's scope
    /// stays the page's.</summary>
    public static async Task<Rendered<TOther>> RenderBesideAsync<TOther, T>(Rendered<T> beside) where TOther : IComponent =>
        await RenderInAsync<TOther>(beside.Scope, beside.Signedin, null) with { OwnsScope = false };

    private static async Task<Rendered<T>> RenderInAsync<T>(AsyncServiceScope scope, HttpContext signedIn, Dictionary<string, object?>? values)
        where T : IComponent
    {
        var sp = scope.ServiceProvider;
        // The sign-in flows into the render from here (it's held per async flow, so a second render sets it again).
        sp.GetRequiredService<IHttpContextAccessor>().HttpContext = signedIn;
        var renderer = new HtmlRenderer(sp, sp.GetRequiredService<ILoggerFactory>());
        T? got = default;
        var root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var r = await renderer.RenderComponentAsync<Host<T>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Values"] = (IReadOnlyDictionary<string, object?>)(values ?? []),
                ["Got"] = (Action<T>)(c => got = c),
            }));
            await r.QuiescenceTask;
            return r;
        });
        return new Rendered<T>(renderer, root, got!, scope, signedIn);
    }
}
