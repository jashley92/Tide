using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// Where focus goes on an administration page's list and inspector (ListInspector) as another item is chosen, run in
/// Node over a stand-in for the page: the inspector's name, but the list's title when the inspector is drawn under the
/// list (inspector.js), and the setting's control when the address names one of the item's settings (hash.js).
/// </summary>
public class InspectorFocusScriptTests
{
    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Tide.sln"))) return dir.FullName;
        throw new InvalidOperationException("Couldn't find the repo root (Tide.sln).");
    }

    // The list and the inspector's name, each drawn where the test says; says which of the name and the title took focus.
    private const string Page = """
        const vm = require('vm'), fs = require('fs');
        global.window = global;
        global.location = { hash: '' };
        vm.runInThisContext(fs.readFileSync(process.argv[2], 'utf8'));
        function chosen(list, nameTop) {
            let focused = null;
            const title = { focus() { focused = 'title'; } };
            const listEl = {
                getClientRects: () => (list ? [list] : []),
                getBoundingClientRect: () => list || { top: 0, bottom: 0 },
                querySelector: sel => (sel === '.tide-li-title' ? title : null),
            };
            const frame = { querySelector: sel => (sel === '.tide-li-list' ? listEl : null) };
            tideInspector.focus({
                closest: sel => (sel === '.tide-li' ? frame : null),
                getBoundingClientRect: () => ({ top: nameTop }),
                focus() { focused = 'name'; },
            });
            return focused;
        }
        console.log(JSON.stringify({
            under: chosen({ top: 200, bottom: 4200 }, 4230),
            beside: chosen({ top: 200, bottom: 900 }, 216),
            besideScrolled: chosen({ top: 70, bottom: 900 }, -1400),
            alone: chosen(null, 240),
        }));
        """;

    [Fact]
    public async Task BackToTheList_OnANarrowPage_FocusesTheList_NotTheDefaultsUnderIt()
    {
        var said = await Run(Page, "inspector.js");

        said.GetProperty("under").GetString().Should().Be("title", "the inspector is under the whole list, which was asked for");
        said.GetProperty("beside").GetString().Should().Be("name", "beside the list, the item is read from its name");
        said.GetProperty("besideScrolled").GetString().Should().Be("name");
        said.GetProperty("alone").GetString().Should().Be("name", "an item chosen on a narrow page is drawn without the list");
    }

    // A page whose address goes to a setting of another item: hash.js follows it as the item is drawn, then the
    // inspector's name is asked to take focus. Says what has focus, and whether the name's focus scrolled the page.
    private const string SettingPage = """
        const vm = require('vm'), fs = require('fs');
        const heard = [];
        let active = null, scrolled = false;
        function focusable(name, is) {
            return {
                name, matches: sel => sel.split(',').some(s => is.includes(s.trim())),
                closest: () => null,
                focus(options) {
                    active = this;
                    if (!(options && options.preventScroll)) scrolled = true;
                    heard.filter(l => l.type === 'focusin').forEach(l => l.run({ target: this }));
                },
            };
        }
        const control = focusable('control', ['input']), name = focusable('name', ['h2', '.tide-li-inspect-name']);
        const row = { classList: { contains: c => c === 'tide-setrow', add() {}, remove() {} }, scrollIntoView() {}, querySelector: () => control };
        global.window = global;
        global.location = { hash: '#set-cve' };
        global.history = { pushState() {} };
        global.addEventListener = (type, run) => heard.push({ type, run });
        global.removeEventListener = (type, run) => { const i = heard.findIndex(l => l.type === type && l.run === run); if (i >= 0) heard.splice(i, 1); };
        global.ResizeObserver = class { observe() {} disconnect() {} };
        global.document = { body: {}, getElementById: id => (id === 'set-cve' ? row : null), querySelectorAll: () => [], querySelector: () => null };
        process.argv.slice(2).forEach(f => vm.runInThisContext(fs.readFileSync(f, 'utf8')));
        tideHash.follow();
        tideInspector.focus(name);
        console.log(JSON.stringify({ active: active.name, scrolled }));
        process.exit(0);
        """;

    [Fact]
    public async Task ASettingOfAnotherItemGoneTo_KeepsFocus_WhenTheItemIsDrawn()
    {
        var said = await Run(SettingPage, "hash.js", "inspector.js");

        said.GetProperty("active").GetString().Should().Be("control", "what's typed next goes into the setting that was searched for");
        said.GetProperty("scrolled").GetBoolean().Should().BeFalse("the page stays at the setting, not back at the inspector's top");
    }

    // What the scripts in js/ do on the page, as the page logs it.
    private static async Task<JsonElement> Run(string page, params string[] files)
    {
        var script = Path.Combine(Path.GetTempPath(), "tide-inspector-test-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(script, page);
        try
        {
            var psi = new ProcessStartInfo("node", [script, .. files.Select(f => Path.Combine(Root(), "src", "Tide.Web", "wwwroot", "js", f))])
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
                return JsonElement.Parse(stdout);
            }
        }
        finally { File.Delete(script); }
    }
}
