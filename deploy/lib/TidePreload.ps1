# Preload helpers shared by Install-Tide.ps1, Upgrade-Tide.ps1 and Verify-Install.ps1.
#
# TIDE's background jobs (intake, reminders, escalation, webhooks and the rest) run inside the web process. IIS starts
# that process at the first request unless the app pool is AlwaysRunning AND the application has preloadEnabled, which
# needs the IIS Application Initialization feature. Without all three, after a reboot or a recycle no job runs until
# someone opens TIDE: overnight reminders and intake are late after patch night.
#
# Reads and writes go through appcmd, which works whether or not the IIS PowerShell provider is there.
if (-not (Get-Command Get-TideWindowsKind -ErrorAction SilentlyContinue)) { . (Join-Path $PSScriptRoot 'TideWebSockets.ps1') }

function Get-TidePreloadFixText {
    # What to do when TIDE won't start without a request: the same words in every script and the docs.
    return ("Install IIS Application Initialization (Install-WindowsFeature Web-AppInit; on Windows 10/11 " +
            "Enable-WindowsOptionalFeature -Online -FeatureName IIS-ApplicationInit -All), set the pool's Start mode to " +
            "AlwaysRunning and the application's preloadEnabled to true: Install-Tide.ps1 and Upgrade-Tide.ps1 do all three.")
}

function Get-TideAppInitFeature {
    # Whether IIS Application Initialization is installed: Web-AppInit on Windows Server (Get-WindowsFeature),
    # IIS-ApplicationInit on client Windows (Get-WindowsOptionalFeature -Online). Returns Kind, Name, Installed ($true or
    # $false; judged by its module file, warmup.dll, when the cmdlet can't say), InstallCommand and Detail.
    [CmdletBinding()]
    param([ValidateSet('Server', 'Client')] [string] $Kind = (Get-TideWindowsKind))
    $detail = $null
    if ($Kind -eq 'Server') {
        $name = 'Web-AppInit'; $command = 'Install-WindowsFeature Web-AppInit'
        try { $f = Get-WindowsFeature -Name $name -ErrorAction Stop; $installed = if ($f) { [bool]$f.Installed } else { $null } }
        catch { $installed = $null; $detail = $_.Exception.Message }
    } else {
        $name = 'IIS-ApplicationInit'; $command = 'Enable-WindowsOptionalFeature -Online -FeatureName IIS-ApplicationInit -All'
        try { $f = Get-WindowsOptionalFeature -Online -FeatureName $name -ErrorAction Stop; $installed = if ($f) { "$($f.State)" -eq 'Enabled' } else { $null } }
        catch { $installed = $null; $detail = $_.Exception.Message }
    }
    if ($null -eq $installed) {
        # The cmdlets need elevation or ServerManager: IIS puts the feature's module in inetsrv only when it's installed.
        $installed = Test-TideInetsrvFile 'warmup.dll'
        $detail = "judged by warmup.dll: $detail"
    }
    return [pscustomobject]@{ Kind = $Kind; Name = $name; Installed = $installed; InstallCommand = $command; Detail = $detail }
}

function Test-TideInetsrvFile([string] $Name) {
    # Whether a file is in IIS's inetsrv folder, the 64-bit one even from a 32-bit shell.
    if (-not $env:WINDIR) { return $false }
    foreach ($dir in 'System32', 'Sysnative') { if (Test-Path (Join-Path $env:WINDIR "$dir\inetsrv\$Name")) { return $true } }
    return $false
}

function Install-TideAppInitFeature {
    # Installs the feature Get-TideAppInitFeature described. Returns Installed and RestartNeeded ('Yes', 'No' or 'Maybe').
    # Throws when the cmdlet fails.
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)] $Feature)
    if ($Feature.Kind -eq 'Server') {
        $r = Install-WindowsFeature -Name Web-AppInit -ErrorAction Stop
        $restart = "$($r.RestartNeeded)"
        if (-not $restart) { $restart = 'No' }
        return [pscustomobject]@{ Installed = [bool]$r.Success; RestartNeeded = $restart }
    }
    $r = Enable-WindowsOptionalFeature -Online -FeatureName IIS-ApplicationInit -All -NoRestart -ErrorAction Stop
    return [pscustomobject]@{ Installed = $true; RestartNeeded = $(if ($r.RestartNeeded) { 'Yes' } else { 'No' }) }
}

function Get-TideAppcmdAppName([string] $IisPath) {
    # The application's name as appcmd knows it: 'TIDE/' for a site's root application, 'Intranet/tide' under a site.
    $p = "$IisPath".Trim('/')
    if ($p.Contains('/')) { return $p }
    return "$p/"
}

function Get-TidePreload {
    # The application's preloadEnabled ('true' or 'false'), or $null when appcmd can't say.
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)] [string] $IisPath, [string] $Appcmd = (Join-Path $env:WINDIR 'System32\inetsrv\appcmd.exe'))
    if (-not (Test-Path $Appcmd)) { return $null }
    $ErrorActionPreference = 'Continue'
    $out = & $Appcmd list app (Get-TideAppcmdAppName $IisPath) /text:preloadEnabled 2>&1
    if ($LASTEXITCODE -ne 0) { return $null }
    return ConvertTo-TideEnabledText ("$out".Trim())
}

function Set-TidePreload {
    # Sets the application's preloadEnabled to true. Returns ExitCode (0 when it worked) and Output.
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)] [string] $IisPath, [string] $Appcmd = (Join-Path $env:WINDIR 'System32\inetsrv\appcmd.exe'))
    if (-not (Test-Path $Appcmd)) { throw "appcmd.exe not found at $Appcmd - is the IIS 'Web-Server' role installed?" }
    $ErrorActionPreference = 'Continue'
    $out = & $Appcmd set app (Get-TideAppcmdAppName $IisPath) /preloadEnabled:true 2>&1
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $out }
}

function Get-TidePreloadVerdict {
    # Whether TIDE starts without a request: Ok and Problems (each a sentence with its fix), from the feature
    # (Get-TideAppInitFeature), the application's preloadEnabled and the pool's startMode.
    [CmdletBinding()]
    param($Feature, [AllowNull()] [string] $Preload, [AllowNull()] [string] $StartMode)
    $problems = @()
    if ($Feature -and -not $Feature.Installed) {
        $problems += "IIS Application Initialization ($($Feature.Name)) isn't installed: $($Feature.InstallCommand)."
    }
    if ($Preload -ne 'true') {
        $problems += "The application's preloadEnabled is $(if ($Preload) { $Preload } else { 'unreadable' }), not true: appcmd set app ""<site>/"" /preloadEnabled:true."
    }
    if ($StartMode -and $StartMode -ne 'AlwaysRunning') {
        $problems += "The app pool's startMode is $StartMode, not AlwaysRunning."
    }
    return [pscustomobject]@{ Ok = ($problems.Count -eq 0); Problems = $problems }
}

function Set-TideAlwaysStarted {
    # The pool AlwaysRunning, IIS Application Initialization installed, and the application preloaded, so TIDE (and its
    # background jobs) starts after a reboot or a recycle with no visitor. Returns what it changed, each a line. Throws
    # when a step fails, saying which.
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)] [string] $IisPath,
        [Parameter(Mandatory = $true)] [string] $AppPoolName,
        [string] $Appcmd = (Join-Path $env:WINDIR 'System32\inetsrv\appcmd.exe')
    )
    $changed = @()
    $feature = Get-TideAppInitFeature
    if (-not $feature.Installed) {
        $r = Install-TideAppInitFeature -Feature $feature
        if (-not $r.Installed) { throw "Installing $($feature.Name) failed. Run '$($feature.InstallCommand)' by hand and read its error." }
        $changed += "installed $($feature.Name)$(if ($r.RestartNeeded -ne 'No') { " (Windows says a restart is $(if ($r.RestartNeeded -eq 'Yes') { 'needed' } else { 'maybe needed' }))" })"
    }
    if ("$(ConvertTo-TideIisText (Get-ItemProperty "IIS:\AppPools\$AppPoolName" -Name startMode) 'startMode')" -ne 'AlwaysRunning') {
        Set-ItemProperty "IIS:\AppPools\$AppPoolName" -Name startMode -Value AlwaysRunning
        $changed += "app pool startMode -> AlwaysRunning"
    }
    if ((Get-TidePreload -IisPath $IisPath -Appcmd $Appcmd) -ne 'true') {
        $set = Set-TidePreload -IisPath $IisPath -Appcmd $Appcmd
        if ($set.ExitCode -ne 0) {
            throw "Failed to set preloadEnabled on '$IisPath' (appcmd exit $($set.ExitCode)): $($set.Output). By hand: appcmd set app ""$(Get-TideAppcmdAppName $IisPath)"" /preloadEnabled:true"
        }
        $changed += "preloadEnabled -> true for '$IisPath'"
    }
    return $changed
}
