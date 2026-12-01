# Shared SQL helpers for Upgrade-Tide.ps1, Backup-Tide.ps1 and Test-TideRestore.ps1. Dot-source this file.
#
# Uses System.Data.SqlClient, which ships with Windows PowerShell 5.1 / .NET Framework, so the scripts need neither the
# SqlServer module nor sqlcmd.exe. Windows integrated authentication by default; pass a PSCredential (Get-Credential)
# only where integrated auth isn't possible. Nothing is stored.
# ASCII only: Windows PowerShell 5.1 misreads non-ASCII in BOM-less files.

function New-TideConnectionString {
    # A connection string. Always encrypted; -ValidateServerCertificate also checks the instance's certificate, as the
    # site's connection string does when it says TrustServerCertificate=False. Built, not written out, so a name with a
    # ';' or '=' in it is quoted.
    param(
        [Parameter(Mandatory)] [string] $SqlInstance,
        [Parameter(Mandatory)] [string] $DbName,
        [System.Management.Automation.PSCredential] $SqlCredential,
        [switch] $ValidateServerCertificate,
        [string] $ApplicationName = 'TIDE deploy'
    )
    $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $b['Data Source'] = $SqlInstance
    $b['Initial Catalog'] = $DbName
    $b['Encrypt'] = $true
    $b['TrustServerCertificate'] = -not $ValidateServerCertificate
    $b['Application Name'] = $ApplicationName
    if ($SqlCredential) {
        $b['User ID'] = $SqlCredential.UserName
        $b['Password'] = $SqlCredential.GetNetworkCredential().Password
    } else {
        $b['Integrated Security'] = $true
    }
    return $b.ConnectionString
}

function New-TideSqlConnection {
    # An open connection (New-TideConnectionString's).
    param(
        [Parameter(Mandatory)] [string] $SqlInstance,
        [Parameter(Mandatory)] [string] $DbName,
        [System.Management.Automation.PSCredential] $SqlCredential,
        [switch] $ValidateServerCertificate,
        [string] $ApplicationName = 'TIDE deploy'
    )
    $conn = New-Object System.Data.SqlClient.SqlConnection (New-TideConnectionString @PSBoundParameters)
    $conn.Open()
    return $conn
}

function Invoke-TideSqlScalar {
    param(
        [Parameter(Mandatory)] [System.Data.SqlClient.SqlConnection] $Connection,
        [Parameter(Mandatory)] [string] $Sql,
        [hashtable] $Parameters = @{},
        [int] $TimeoutSeconds = 0
    )
    $cmd = $Connection.CreateCommand()
    $cmd.CommandText = $Sql
    $cmd.CommandTimeout = $TimeoutSeconds
    foreach ($k in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($k, $Parameters[$k]) }
    $v = $cmd.ExecuteScalar()
    if ($v -is [System.DBNull]) { return $null }
    return $v
}

# A query's rows, with parameters, no time limit by default (backups and restores take as long as they take).
function Invoke-TideSqlQuery {
    param(
        [Parameter(Mandatory)] [System.Data.SqlClient.SqlConnection] $Connection,
        [Parameter(Mandatory)] [string] $Sql,
        [hashtable] $Parameters = @{},
        [int] $TimeoutSeconds = 0
    )
    $cmd = $Connection.CreateCommand()
    $cmd.CommandText = $Sql
    $cmd.CommandTimeout = $TimeoutSeconds
    foreach ($k in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($k, $Parameters[$k]) }
    $reader = $cmd.ExecuteReader()
    $rows = @()
    try {
        do {
            while ($reader.Read()) {
                $row = [ordered]@{}
                for ($i = 0; $i -lt $reader.FieldCount; $i++) {
                    $v = $reader.GetValue($i)
                    $row[$reader.GetName($i)] = if ($v -is [System.DBNull]) { $null } else { $v }
                }
                $rows += [pscustomobject]$row
            }
        } while ($reader.NextResult())
    } finally { $reader.Close() }
    return ,$rows   # one array, even of one row or none: callers don't wrap it in @() again
}

# The first column of each row, as strings.
function Invoke-TideSqlColumn {
    param(
        [Parameter(Mandatory)] [System.Data.SqlClient.SqlConnection] $Connection,
        [Parameter(Mandatory)] [string] $Sql
    )
    $cmd = $Connection.CreateCommand()
    $cmd.CommandText = $Sql
    $reader = $cmd.ExecuteReader()
    $out = New-Object System.Collections.Generic.List[string]
    try { while ($reader.Read()) { $out.Add([string]$reader.GetValue(0)) } }
    finally { $reader.Close() }
    # The items themselves (no leading comma): the caller collects them with @(). A ',' here would wrap the list in a
    # second array, so every applied migration would read as unknown.
    return $out.ToArray()
}

# The SQL Server instance and database a connection string names, and whether it checks the instance's certificate.
function ConvertFrom-TideConnectionString([string] $ConnectionString) {
    $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $ConnectionString
    return [pscustomobject]@{
        Instance = $b.DataSource
        Name = $b.InitialCatalog
        ValidateServerCertificate = (-not $b.TrustServerCertificate)
    }
}

# How long a new connection may take to open before the connection check calls it slow. Over a LAN a new encrypted,
# Kerberos-signed-in connection opens in tens of milliseconds; the app opens one whenever its pool grows (a burst, a
# quiet spell after which idle connections were closed, a start), and the request that asked waits for it.
function Get-TideSlowConnectMs { return 1000 }

function Measure-TideSqlConnection {
    # Opens new connections the way the app does (the instance named exactly as the connection string names it, so the
    # client picks the protocol as the app's does, and no pool) and times them. Returns OpenMs (the faster of -Tries,
    # so one cold DNS or ticket lookup doesn't count), Transport (CONNECTIONPROPERTY('net_transport'): 'TCP',
    # 'Named pipe', 'Shared memory') and Error (the message when no try connected; OpenMs then says how long it took to
    # fail). Never throws.
    param(
        [Parameter(Mandatory)] [string] $SqlInstance,
        [Parameter(Mandatory)] [string] $DbName,
        [switch] $ValidateServerCertificate,
        [string] $ApplicationName = 'TIDE deploy',
        [int] $Tries = 2
    )
    $cs = New-Object System.Data.SqlClient.SqlConnectionStringBuilder (New-TideConnectionString -SqlInstance $SqlInstance -DbName $DbName `
        -ValidateServerCertificate:$ValidateServerCertificate -ApplicationName $ApplicationName)
    $cs['Pooling'] = $false
    $cs['Connect Timeout'] = 15
    # The client retries some refusals itself (a database the login can't open, 10 s later): that time isn't the
    # network's, and would read as a slow connection.
    $cs['ConnectRetryCount'] = 0
    $best = $null; $transport = $null; $err = $null
    for ($i = 0; $i -lt $Tries; $i++) {
        $conn = New-Object System.Data.SqlClient.SqlConnection $cs.ConnectionString
        $sw = [Diagnostics.Stopwatch]::StartNew()
        try {
            $conn.Open()
            $ms = [int]$sw.Elapsed.TotalMilliseconds
            if ($null -eq $best -or $ms -lt $best -or $err) { $best = $ms; $err = $null }
            if (-not $transport) { $transport = [string](Invoke-TideSqlScalar -Connection $conn -Sql "SELECT CONNECTIONPROPERTY('net_transport')" -TimeoutSeconds 30) }
        } catch {
            $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }
            if ($null -eq $best) { $best = [int]$sw.Elapsed.TotalMilliseconds; $err = ($e.Message -replace '\s+', ' ').Trim() }
            break   # a refusal says what it has to; trying again only doubles the wait
        } finally { $conn.Dispose() }
    }
    return [pscustomobject]@{ OpenMs = $best; Transport = $transport; Error = $err }
}

function Get-TideSqlConnectionVerdict {
    # Whether new connections open quickly, from Measure-TideSqlConnection's result. Pure: no SQL here.
    #   -Instance  : the instance as the connection string names it (a 'np:' or 'tcp:' prefix there picks the protocol).
    #   -OpenMs, -Transport, -Failure : what was measured (Measure-TideSqlConnection's OpenMs, Transport and Error).
    # Returns Ok, Checked (false when no connection opened: the check couldn't tell), and Message (a sentence for the
    # operator, with the fix when it isn't Ok).
    param(
        [Parameter(Mandatory)] [string] $Instance,
        $OpenMs,
        [string] $Transport,
        [string] $Failure,
        [int] $SlowMs = (Get-TideSlowConnectMs)
    )
    $named = if ($Instance -match '^\s*(np|tcp|lpc|admin):') { $Matches[1].ToLowerInvariant() } else { $null }
    $secs = if ($null -ne $OpenMs) { '{0:N1} s' -f ($OpenMs / 1000.0) } else { 'unknown' }
    $fix = ("SQL Server's TCP/IP protocol is probably off, so each new connection tries TCP, is refused, and only then " +
        "falls back to Named Pipes, and every page that needs a new connection waits for it. On the SQL Server, turn on " +
        "TCP/IP (SQL Server Configuration Manager > SQL Server Network Configuration > Protocols > TCP/IP > Enabled), " +
        "restart the SQL Server service and allow its port (1433 for a default instance) through the firewall. " +
        "Until then, 'np:' before the server's name in ConnectionStrings:Default skips the TCP attempt.")
    if ($Failure) {
        if ($null -ne $OpenMs -and $OpenMs -ge $SlowMs) {
            return [pscustomobject]@{ Ok = $false; Checked = $true
                Message = "A new database connection took $secs and then failed ($Failure). $fix" }
        }
        return [pscustomobject]@{ Ok = $true; Checked = $false
            Message = "Couldn't open a database connection to time it ($Failure). Run this as an account with a login on the database to check." }
    }
    $how = if ($Transport) { " over $Transport" } else { '' }
    if ($null -ne $OpenMs -and $OpenMs -ge $SlowMs) {
        $why = if ($named -eq 'np' -or $Transport -ne 'Named pipe') {
            "Each new connection the app opens waits as long. Check the network and DNS between this server and SQL Server, and its name resolution (a stale name or a dead address tried first)."
        } else { $fix }
        return [pscustomobject]@{ Ok = $false; Checked = $true; Message = "A new database connection takes $secs to open$how (over $($SlowMs / 1000) s). $why" }
    }
    return [pscustomobject]@{ Ok = $true; Checked = $true; Message = "A new database connection opens in $OpenMs ms$how." }
}

# A SQL Server identifier, bracketed and with any closing bracket doubled.
function Get-SqlName([string] $Name) { return '[' + $Name.Replace(']', ']]') + ']' }

# The table every TIDE database has from its first migration on: its presence with no migration history means a schema
# the manifest can't account for.
function Get-TideSchemaMarkerTable { return 'dbo.Articles' }

function Compare-TideMigrations {
    # Compares the migrations a database has applied (its __EFMigrationsHistory) with a release's manifest
    # (migrations-sqlserver.txt), and says whether the release may be deployed over it. Pure: no SQL here.
    #   -Expected     : the manifest's migration ids.
    #   -Applied      : the database's applied ids.
    #   -HasAppSchema : whether TIDE's tables exist (Get-TideSchemaMarkerTable).
    #   -DbaApplies   : the app doesn't migrate (Database:ApplyMigrations false), so nothing may be pending.
    # Returns Verdict ('ok', 'pending', 'dba-pending', 'no-history', 'unknown', 'baseline'), Ok (the release may be
    # deployed), Pending and Unknown (ids), and Message (a sentence for the operator).
    param(
        [string[]] $Expected = @(),
        [string[]] $Applied = @(),
        [bool] $HasAppSchema,
        [bool] $DbaApplies
    )
    $exp = @($Expected | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
    $app = @($Applied | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
    $unknown = @($app | Where-Object { $exp -notcontains $_ })
    $pending = @($exp | Where-Object { $app -notcontains $_ })
    $baseline = $exp | Sort-Object | Select-Object -First 1   # the Initial this release expects

    $result = { param($v, $ok, $msg) [pscustomobject]@{ Verdict = $v; Ok = $ok; Pending = $pending; Unknown = $unknown; Message = $msg } }

    if ($app.Count -eq 0 -and $HasAppSchema) {
        return & $result 'no-history' $false ("MIGRATION MISMATCH: the database has TIDE's tables but no migration history. " +
            "Applying this release would try to create tables that exist and the app would fail to start ('There is already " +
            "an object named ...'). Reconcile the migration history first (docs/UPGRADE.md).")
    }
    if ($unknown.Count -gt 0) {
        return & $result 'unknown' $false ("MIGRATION MISMATCH: the database records migration(s) this release doesn't have " +
            "($([string]::Join(', ', @($unknown | Select-Object -First 5)))). It's on a newer or different lineage than this " +
            "build: don't deploy it over this database (docs/UPGRADE.md).")
    }
    if ($HasAppSchema -and $baseline -and ($app -notcontains $baseline)) {
        return & $result 'baseline' $false ("MIGRATION MISMATCH: this release's first migration ('$baseline') isn't in the " +
            "database's history, but TIDE's tables exist: the lineage diverged. Deploying would fail at startup (docs/UPGRADE.md).")
    }
    if ($pending.Count -eq 0) {
        return & $result 'ok' $true 'The database is already at this release''s schema (no pending migrations).'
    }
    if ($DbaApplies) {
        return & $result 'dba-pending' $false ("This install's schema is applied by a DBA (Database:ApplyMigrations is false), " +
            "and the database lacks $($pending.Count) of this release's migration(s): $([string]::Join(', ', $pending)). " +
            "Nothing has been changed. Have the DBA apply this release's schema script from its deploy\sql folder to the " +
            "database first (docs/UPGRADE.md, DbaApplies), then run the upgrade again. The upgrade never migrates a " +
            "DbaApplies database itself.")
    }
    return & $result 'pending' $true ("$($pending.Count) migration(s) will be applied when the new build starts: " +
        [string]::Join(', ', $pending))
}
