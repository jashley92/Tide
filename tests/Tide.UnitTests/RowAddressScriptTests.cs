using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// The address a list keeps for its selected row (wwwroot/js/rows.js, tideRows.remember), run in Node over a stand-in for
/// the page. The server asks for it a moment after the selection moved, and a link may have been followed by then.
/// </summary>
public class RowAddressScriptTests
{
    // What the address is after the server's `asked` arrives with the browser at `at`.
    private const string Page = """
        const vm = require('vm'), fs = require('fs');
        global.window = global;
        global.document = { baseURI: 'http://localhost/tide/' };
        global.location = new URL('http://localhost/tide/');
        global.history = { state: null, replaceState(state, title, url) { global.location = new URL(url); } };
        vm.runInThisContext(fs.readFileSync(process.argv[2], 'utf8'));
        function after(at, asked) {
            global.location = new URL(at, document.baseURI);
            tideRows.remember(asked);
            return location.pathname + location.search;
        }
        console.log(JSON.stringify({
            onTheList: after('actions?view=all', 'http://localhost/tide/actions?view=all&card=57'),
            relative: after('triage', 'triage?tab=sources'),
            typedAnotherWay: after('Triage/', 'triage?tab=new&row=2'),
            linkFollowed: after('actions/57', 'http://localhost/tide/actions?card=57'),
            profileOpened: after('adversaries/0b1c', 'http://localhost/tide/adversaries?row=2'),
        }));
        """;

    [Fact]
    public async Task ARowsAddress_IsWrittenOnTheListsOwnEntry_NeverOnThePageALinkHasOpenedSince()
    {
        var said = await Run();

        said.GetProperty("onTheList").GetString().Should().Be("/tide/actions?view=all&card=57");
        said.GetProperty("relative").GetString().Should().Be("/tide/triage?tab=sources");
        said.GetProperty("typedAnotherWay").GetString().Should().Be("/tide/triage?tab=new&row=2", "it's the same page however its address was typed");
        said.GetProperty("linkFollowed").GetString().Should().Be("/tide/actions/57", "a reload or a copied link opens the action on screen");
        said.GetProperty("profileOpened").GetString().Should().Be("/tide/adversaries/0b1c");
    }

    private static async Task<JsonElement> Run()
    {
        var script = Path.Combine(Path.GetTempPath(), "tide-row-address-" + Guid.NewGuid().ToString("N") + ".js");
        await File.WriteAllTextAsync(script, Page);
        try
        {
            var psi = new ProcessStartInfo("node", [script, Path.Combine(DeployScriptTests.RepoRoot(), "src", "Tide.Web", "wwwroot", "js", "rows.js")])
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
