using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// The reconnect dialog's Try again (wired in wwwroot/js/theme.js), run in Node over a small stand-in for the page and
/// for Blazor, as <see cref="RailOverlayTests"/> runs the rail. A custom dialog is moved between its panels only by
/// Blazor's own retries; once those have run out, Try again must say what came of it, as Blazor's default dialog does:
/// back on the circuit, resumed on a server that lost it, or else the session is gone (the Reload panel). A server that's
/// still unreachable leaves the dialog on its failed panel.
/// </summary>
public class ReconnectRetryTests
{
    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Tide.sln"))) return dir.FullName;
        throw new InvalidOperationException("Couldn't find the repo root (Tide.sln).");
    }

    // The page: the dialog (its classes) and its Try again button. `server` is what Blazor's calls come back with.
    private const string Page = """
        const vm = require('vm'), fs = require('fs');
        function el(id) {
            const attrs = {};
            return { id, attrs, getAttribute: n => (n in attrs ? attrs[n] : null), hasAttribute: n => n in attrs,
                setAttribute: (n, v) => { attrs[n] = String(v); }, removeAttribute: n => { delete attrs[n]; },
                toggleAttribute(n, on) { if (on) attrs[n] = ''; else delete attrs[n]; }, focus() {}, contains: () => false };
        }
        const classes = new Set();
        const modal = Object.assign(el('components-reconnect-modal'), { classList: {
            add: (...n) => n.forEach(c => classes.add(c)), remove: (...n) => n.forEach(c => classes.delete(c)),
            contains: c => classes.has(c) } });
        const retry = Object.assign(el('components-reconnect-retry'), { closest: s => s === '#components-reconnect-retry' ? retry : null });
        const listeners = {};
        global.document = {
            documentElement: el('html'), body: el('body'), activeElement: null,
            getElementById: id => id === modal.id ? modal : null,
            querySelectorAll: () => [], querySelector: () => null,
            addEventListener: (t, f) => { (listeners[t] || (listeners[t] = [])).push(f); },
        };
        global.window = global;
        global.addEventListener = () => {};
        global.localStorage = { getItem: () => null, setItem() {}, removeItem() {} };
        let reloaded = false;
        global.location = { href: 'https://tide.test/', reload() { reloaded = true; } };
        global.history = { pushState() {} };
        global.requestAnimationFrame = f => f();
        global.getComputedStyle = () => ({ getPropertyValue: () => '' });
        global.MutationObserver = function () { this.observe = () => {}; this.disconnect = () => {}; };
        const server = { reconnect: null, resume: null };
        const unhandled = [];
        process.on('unhandledRejection', e => unhandled.push(String(e)));
        global.Blazor = {
            reconnect: async () => { if (server.reconnect === 'down') throw new Error('Failed to start the connection'); if (server.reconnect) classes.clear(); return server.reconnect; },
            resumeCircuit: async () => { if (server.resume) classes.clear(); return server.resume; },
        };
        vm.runInThisContext(fs.readFileSync(process.argv[2], 'utf8'));

        (async () => {
            const out = {};
            for (const [name, reconnect, resume] of [['back', true, false], ['resumed', false, true], ['lost', false, false], ['down', 'down', false]]) {
                classes.clear(); classes.add('components-reconnect-failed'); reloaded = false;
                Object.assign(server, { reconnect, resume });
                listeners.click.forEach(f => f({ target: retry }));
                await new Promise(r => setTimeout(r, 10));
                out[name] = { classes: [...classes].sort().join(' '), reloaded };
            }
            out.unhandled = unhandled.length;
            console.log(JSON.stringify(out));
        })();
        """;

    private sealed record Shown(string Classes, bool Reloaded);

    private static async Task<JsonElement> Run()
    {
        var script = Path.Combine(Path.GetTempPath(), "tide-reconnect-test-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(script, Page);
        try
        {
            var psi = new ProcessStartInfo("node", [script, Path.Combine(Root(), "src", "Tide.Web", "wwwroot", "js", "theme.js")])
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            Process p;
            try { p = Process.Start(psi)!; }
            catch (System.ComponentModel.Win32Exception ex) { throw new InvalidOperationException("This test needs Node.js (node) on the PATH.", ex); }
            using (p)
            {
                var stderr = p.StandardError.ReadToEndAsync();
                var stdout = await p.StandardOutput.ReadToEndAsync();
                p.WaitForExit(60_000).Should().BeTrue("node finishes");
                p.ExitCode.Should().Be(0, "the script ran: {0}", await stderr);
                return JsonDocument.Parse(stdout).RootElement.Clone();
            }
        }
        finally { File.Delete(script); }
    }

    private static Shown After(JsonElement said, string name) => said.GetProperty(name).Deserialize<Shown>(JsonSerializerOptions.Web)!;

    [Fact]
    public async Task TryAgain_OnAServerThatLostTheSession_ShowsTheReloadPanel_NotCantReachTheServer()
    {
        var said = await Run();

        After(said, "lost").Should().Be(new Shown("components-reconnect-rejected", false),
            "the server answered but has no circuit to go back to, so retrying can never work: the session is gone");
    }

    [Fact]
    public async Task TryAgain_BackOnTheCircuit_OrResumed_LeavesTheDialogToBlazor()
    {
        var said = await Run();

        After(said, "back").Should().Be(new Shown("", false), "Blazor hides the dialog once it's back");
        After(said, "resumed").Should().Be(new Shown("", false), "a circuit resumed on the new server is back too");
    }

    [Fact]
    public async Task TryAgain_WhileTheServerIsStillDown_KeepsTheFailedPanel_AndLeavesNoErrorUnhandled()
    {
        var said = await Run();

        After(said, "down").Should().Be(new Shown("components-reconnect-failed", false), "the server is still unreachable");
        said.GetProperty("unhandled").GetInt32().Should().Be(0, "the failed attempt is handled, not left to the console");
    }
}
