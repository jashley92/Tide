using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>The "TIDE" event source security events go under (roadmap 22.3): the app pool's account can't register it,
/// so the installer and the upgrade do, and Verify-Install fails without it.</summary>
public partial class DeployScriptTests
{
    [Fact]
    public void The_installer_and_the_upgrade_register_the_event_source_the_app_writes_security_events_under()
    {
        var lib = Read("deploy", "lib", "TideEventSource.ps1");
        lib.Should().Contain("New-EventLog -LogName Application -Source $Source");
        // The same key the app checks (WindowsEventLogSink.IsRegistered), and the same default name.
        lib.Should().Contain(@"HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$Source");
        Read("src", "Tide.Web", "Security", "WindowsEventLogSink.cs").Should().Contain(@"SYSTEM\CurrentControlSet\Services\EventLog\Application\{source}")
            .And.Contain("DefaultSource = \"TIDE\"");
        lib.Should().Contain("function Get-TideEventSourceName { return 'TIDE' }");

        foreach (var script in new[] { "Install-Tide.ps1", "Upgrade-Tide.ps1" })
        {
            var text = Read("deploy", script);
            text.Should().Contain(". (Join-Path $deployDir 'lib\\TideEventSource.ps1')");
            var at = text.IndexOf("if (Register-TideEventSource)", StringComparison.Ordinal);
            at.Should().BePositive(script);
            text[at..].Should().Contain("} catch {", "a source Windows won't register is a warning, not a stop ({0})", script);
        }
        Read("deploy", "Verify-Install.ps1").Should().Contain("Report (Test-TideEventSource)");
    }
}
