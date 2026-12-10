#Requires -Version 5.1

<#
.SYNOPSIS
    Adds a migration to both sets under one name: SQLite (src/Tide.Infrastructure, development and tests) and SQL Server
    (src/Tide.Migrations.SqlServer, production). Then runs CI's "no un-migrated model changes" check for each.

.DESCRIPTION
    The SQL Server set is made with TIDE_MIGRATIONS_PROVIDER=SqlServer, which AppDbContextFactory reads at design time;
    the SQLite set without it, even if it was left set. The variable is cleared when the script ends, whether or not a
    step failed, so it can't leak into the next command in the session. No database is contacted. A step that fails
    stops the script, and nothing after it runs. Read both generated files after: they should make the same change.

.PARAMETER Name
    The migration's name, a C# class name (AddFlash). The same name is used for both sets.

.EXAMPLE
    .\tools\new-migration.ps1 -Name AddFlash
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Name
)

$ErrorActionPreference = 'Stop'
if ($Name -notmatch '^[A-Za-z][A-Za-z0-9_]*$') {
    throw "A migration's name is a C# class name: a letter, then letters, digits or underscores (AddFlash), not '$Name'."
}

$common = @('--startup-project', 'src/Tide.Web', '--context', 'AppDbContext')
$sqlite = @('--project', 'src/Tide.Infrastructure')
$sqlServer = @('--project', 'src/Tide.Migrations.SqlServer')

function Invoke-Dotnet([string] $what, [string[]] $arguments) {
    Write-Host "==> $what" -ForegroundColor Cyan
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "$what failed (dotnet exit $LASTEXITCODE)." }
}

Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    Remove-Item Env:\TIDE_MIGRATIONS_PROVIDER -ErrorAction SilentlyContinue
    Invoke-Dotnet 'Restoring dotnet-ef' @('tool', 'restore')
    Invoke-Dotnet "Adding $Name to the SQLite set" (@('ef', 'migrations', 'add', $Name) + $sqlite + $common + @('--output-dir', 'Persistence/Migrations'))
    $env:TIDE_MIGRATIONS_PROVIDER = 'SqlServer'
    Invoke-Dotnet "Adding $Name to the SQL Server set" (@('ef', 'migrations', 'add', $Name) + $sqlServer + $common + @('--output-dir', 'Migrations'))
    # The add built everything, the new SQLite migration included: the checks reuse that build.
    Invoke-Dotnet 'Checking the SQL Server set has no un-migrated model changes' (@('ef', 'migrations', 'has-pending-model-changes', '--no-build') + $sqlServer + $common)
    Remove-Item Env:\TIDE_MIGRATIONS_PROVIDER
    Invoke-Dotnet 'Checking the SQLite set has no un-migrated model changes' (@('ef', 'migrations', 'has-pending-model-changes', '--no-build') + $sqlite + $common)
    Write-Host "Added $Name to both sets. Read both generated files: they should make the same change." -ForegroundColor Green
}
finally {
    Remove-Item Env:\TIDE_MIGRATIONS_PROVIDER -ErrorAction SilentlyContinue
    Pop-Location
}
