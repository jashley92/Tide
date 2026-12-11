using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// TIDE starts with no visitor (roadmap 22.1). Its background jobs run in the web process, which IIS starts only at the
/// first request unless the pool is AlwaysRunning and the application preloaded (IIS Application Initialization). The
/// installer and the upgrade set all three; Verify-Install fails without them.
/// </summary>
public partial class DeployScriptTests
{
    [Fact]
    public void The_installer_and_the_upgrade_set_TIDE_to_start_without_a_request_and_Verify_Install_fails_without_it()
    {
        var install = Read("deploy", "Install-Tide.ps1");
        install.Should().Contain(". (Join-Path $deployDir 'lib\\TidePreload.ps1')");
        install.IndexOf("Set-TideAlwaysStarted -IisPath $iisPath -AppPoolName $AppPoolName", StringComparison.Ordinal)
            .Should().BeGreaterThan(install.IndexOf("Sync-TideAnonymousCarveOuts", StringComparison.Ordinal), "the site or application exists by then")
            .And.BeLessThan(install.IndexOf("# --- 5. Start ---", StringComparison.Ordinal));

        var upgrade = Read("deploy", "Upgrade-Tide.ps1");
        upgrade.Should().Contain(". (Join-Path $deployDir 'lib\\TidePreload.ps1')");
        var set = upgrade.IndexOf("Set-TideAlwaysStarted -IisPath $iisPath", StringComparison.Ordinal);
        set.Should().BeGreaterThan(upgrade.IndexOf("Stop-TideAppPool -Name $AppPoolName", StringComparison.Ordinal), "it's set while the pool is stopped")
            .And.BeLessThan(upgrade.IndexOf("Write-Step \"Starting app pool\"", StringComparison.Ordinal));
        var block = upgrade[upgrade.LastIndexOf("try {", set, StringComparison.Ordinal)..upgrade.IndexOf("Write-Step \"Starting app pool\"", StringComparison.Ordinal)];
        block.Should().Contain("catch {").And.Contain("Write-Warn2").And.Contain("Get-TidePreloadFixText", "a failure warns and the upgrade carries on");

        var verify = Read("deploy", "Verify-Install.ps1");
        verify.Should().Contain("Get-TidePreloadVerdict -Feature (Get-TideAppInitFeature) -Preload (Get-TidePreload -IisPath $iisPath) -StartMode $startMode");
        verify.Should().Contain("Report $preload.Ok", "a missing piece is a failed check, not a warning");

        var lib = Read("deploy", "lib", "TidePreload.ps1");
        lib.Should().Contain("Install-WindowsFeature -Name Web-AppInit").And.Contain("Enable-WindowsOptionalFeature -Online -FeatureName IIS-ApplicationInit -All -NoRestart");
        lib.Should().Contain("/preloadEnabled:true").And.Contain("/text:preloadEnabled");
    }
}

public partial class DeployScriptPowerShellTests
{
    [Fact]
    public void Preload_is_judged_from_the_feature_the_application_and_the_pool_and_set_only_where_it_is_missing()
    {
        foreach (var shell in Shells())
        {
            var r = Run("""
                . (Join-Path (Join-Path $deploy 'lib') 'TidePreload.ps1')
                $ok = Get-TidePreloadVerdict -Feature ([pscustomobject]@{ Installed = $true; Name = 'Web-AppInit' }) -Preload 'true' -StartMode 'AlwaysRunning'
                $bad = Get-TidePreloadVerdict -Feature ([pscustomobject]@{ Installed = $false; Name = 'Web-AppInit'; InstallCommand = 'Install-WindowsFeature Web-AppInit' }) -Preload 'false' -StartMode 'OnDemand'
                $unread = Get-TidePreloadVerdict -Preload $null

                # Stand-ins for Windows and IIS: a server without the feature, a pool started on demand, no preload.
                $script:calls = @()
                function Get-TideAppInitFeature { [pscustomobject]@{ Kind = 'Server'; Name = 'Web-AppInit'; Installed = $script:installed; InstallCommand = 'x' } }
                function Install-TideAppInitFeature($Feature) { $script:calls += 'install'; [pscustomobject]@{ Installed = $true; RestartNeeded = 'No' } }
                function Get-ItemProperty([string] $Path, [string] $Name) { [pscustomobject]@{ startMode = $script:mode } }
                function Set-ItemProperty([string] $Path, [string] $Name, $Value) { $script:calls += "$Path $Name=$Value" }
                function Get-TidePreload([string] $IisPath, [string] $Appcmd) { $script:preload }
                function Set-TidePreload([string] $IisPath, [string] $Appcmd) { $script:calls += "preload $(Get-TideAppcmdAppName $IisPath)"; [pscustomobject]@{ ExitCode = 0 } }
                $script:installed = $false; $script:mode = 'OnDemand'; $script:preload = 'false'
                $changed = @(Set-TideAlwaysStarted -IisPath 'TIDE' -AppPoolName 'TIDE')
                $first = $script:calls
                $script:calls = @(); $script:installed = $true; $script:mode = 'AlwaysRunning'; $script:preload = 'true'
                $again = @(Set-TideAlwaysStarted -IisPath 'Intranet/tide' -AppPoolName 'TIDE')
                ConvertTo-Json -Compress -InputObject ([ordered]@{
                    ok = $ok.Ok; badCount = $bad.Problems.Count; bad = ($bad.Problems -join ' | '); unreadOk = $unread.Ok
                    root = (Get-TideAppcmdAppName 'TIDE'); under = (Get-TideAppcmdAppName '/Intranet/tide/')
                    calls = @($first); changed = $changed.Count; againCalls = @($script:calls).Count; againChanged = $again.Count })
                """, shell);
            r.GetProperty("ok").GetBoolean().Should().BeTrue(shell);
            r.GetProperty("badCount").GetInt32().Should().Be(3, shell);
            r.GetProperty("bad").GetString().Should().Contain("Install-WindowsFeature Web-AppInit").And.Contain("preloadEnabled is false").And.Contain("startMode is OnDemand");
            r.GetProperty("unreadOk").GetBoolean().Should().BeFalse("a preload that can't be read isn't taken as on");
            (r.GetProperty("root").GetString(), r.GetProperty("under").GetString()).Should().Be(("TIDE/", "Intranet/tide"), shell);
            r.GetProperty("calls").EnumerateArray().Select(c => c.GetString()).Should()
                .Equal(["install", @"IIS:\AppPools\TIDE startMode=AlwaysRunning", "preload TIDE/"], shell);
            r.GetProperty("changed").GetInt32().Should().Be(3, shell);
            (r.GetProperty("againCalls").GetInt32() + r.GetProperty("againChanged").GetInt32()).Should().Be(0, "nothing is changed where it's already set");
        }
    }
}
