using System.Diagnostics;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// When a guide's page counts as settled (tideTips.present, wwwroot/js/tips.js), run in Node over a small stand-in for
/// the page. It waited while anything had the tide-loading class, and the top bar's slow-page cue (MainLayout) always
/// has it, so every guide start and every page a guide opened waited the full four seconds with nothing on screen.
/// </summary>
public class GuideSettleTests
{
    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Tide.sln"))) return dir.FullName;
        throw new InvalidOperationException("Couldn't find the repo root (Tide.sln).");
    }

    // Just enough of a page: elements by class, and querySelector for a class with an optional :not(.class).
    private const string Page = """
        const vm = require('vm'), fs = require('fs');
        const elements = [];
        function matches(el, sel) {
            const m = /^\.([\w-]+)(?::not\(\.([\w-]+)\))?$/.exec(sel.trim());
            return !!m && el.classes.includes(m[1]) && !(m[2] && el.classes.includes(m[2]));
        }
        global.window = global;
        global.addEventListener = () => {};
        global.MutationObserver = class { observe() {} disconnect() {} };
        global.ResizeObserver = class { observe() {} disconnect() {} };
        global.document = {
            documentElement: {},
            addEventListener: () => {},
            querySelector: sel => sel.split(',').map(s => elements.find(e => matches(e, s))).find(Boolean) || null,
            querySelectorAll: sel => elements.filter(e => sel.split(',').some(s => matches(e, s))),
        };
        vm.runInThisContext(fs.readFileSync(process.argv[2], 'utf8'));
        (async () => {
            const out = {};
            elements.push({ classes: ['tide-loading', 'tide-nav-cue'] });   // the top bar's cue, always there
            let at = Date.now();
            await tideTips.present([]);
            out.withCue = Date.now() - at;
            const block = { classes: ['tide-loading'] };                     // a LoadingBlock still loading
            elements.push(block);
            setTimeout(() => elements.splice(elements.indexOf(block), 1), 1200);
            at = Date.now();
            await tideTips.present([]);
            out.withBlock = Date.now() - at;
            console.log(JSON.stringify(out));
        })();
        """;

    [Fact]
    public async Task A_guide_shows_once_the_page_settles_not_after_four_seconds_but_still_waits_for_a_page_loading()
    {
        var script = Path.Combine(Path.GetTempPath(), "tide-settle-test-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(script, Page);
        try
        {
            var psi = new ProcessStartInfo("node", [script, Path.Combine(Root(), "src", "Tide.Web", "wwwroot", "js", "tips.js")])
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
                var said = System.Text.Json.JsonElement.Parse(stdout);
                said.GetProperty("withCue").GetInt32().Should().BeLessThan(2000,
                    "the top bar's hidden slow-page cue isn't a page still loading");
                said.GetProperty("withBlock").GetInt32().Should().BeInRange(1200, 3900,
                    "a LoadingBlock on the page is waited for until it goes");
            }
        }
        finally { File.Delete(script); }
    }
}
