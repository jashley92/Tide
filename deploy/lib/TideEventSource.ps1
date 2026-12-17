# The Windows event log source TIDE writes its security events under (Application log, source "TIDE"), shared by
# Install-Tide.ps1, Upgrade-Tide.ps1 and Verify-Install.ps1. A SOC's agent (Windows Event Forwarding, the Splunk
# forwarder, the Azure Monitor agent) collects them from there. Registering a source needs an administrator, which
# the app pool's account isn't, so the scripts register it; without it the app writes the events to its log only.
# The app reads the source's name from SecurityEvents:EventLogSource ("TIDE" unless set).

function Get-TideEventSourceName { return 'TIDE' }

function Test-TideEventSource([string] $Source = (Get-TideEventSourceName)) {
    # Whether the source is registered under the Application log: the registry key the app checks too.
    return Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$Source"
}

function Register-TideEventSource([string] $Source = (Get-TideEventSourceName)) {
    # Registers the source under the Application log when it isn't; returns whether it did. Throws when Windows refuses
    # (not elevated, or the name already belongs to another log).
    if (Test-TideEventSource $Source) { return $false }
    New-EventLog -LogName Application -Source $Source -ErrorAction Stop
    return $true
}
