using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// Where focus goes on an administration page's list and inspector (ListInspector) as another item is chosen, run in
/// Node over a stand-in for the page: the inspector's name, but the list's title when the inspector is drawn under the
/// list (inspector.js).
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

    // What the script in js/ named file does on the page, as the page logs it.
    private static async Task<JsonElement> Run(string page, string file)
    {
        var script = Path.Combine(Path.GetTempPath(), "tide-inspector-test-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(script, page);
        try
        {
            var psi = new ProcessStartInfo("node", [script, Path.Combine(Root(), "src", "Tide.Web", "wwwroot", "js", file)])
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
