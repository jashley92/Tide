# Backup and recovery

What to back up so TIDE can be restored whole, how the scripts in `deploy/` do it, how to restore, what runs on a
schedule inside and outside the app, and how to watch that it's healthy. It's for the operator who runs TIDE in
production. The commands themselves are in [INSTALL.md](../INSTALL.md#6-back-up) and
[UPGRADE.md](../UPGRADE.md#upgrading-with-upgrade-tideps1); this page explains them and links there rather than
repeating them.

**Contents**

- [What to back up, and why together](#what-to-back-up-and-why-together)
- [The scripts](#the-scripts)
- [Restoring](#restoring)
- [What runs when](#what-runs-when)
- [Health endpoints and monitoring](#health-endpoints-and-monitoring)
- [Where it lives in code](#where-it-lives-in-code)

## What to back up, and why together

A TIDE install is four things. Back them up on the same schedule, and restore them together.

| Part | Where | What's in it | Lost without it |
|---|---|---|---|
| **The database** | SQL Server, the database the connection string names | Every article, brief, send, action, comment, the audit trail, users, role mappings, sources, and the in-app settings (the `Settings` table: ceilings, recipients, SLA, reminders, email templates; `Holidays`) | Everything. |
| **The files** | `Files:RootPath` (`<data root>\files`) | Screenshots, files on actions and their comments, hunt evidence, frozen copies of sent images, and the metrics drop folder (`metrics-inbox`) | Every image and file. The database lists each one by id, size and SHA-256 (ADR [0003](../decisions/0003-files-on-disk.md)), so a database restored without them shows broken images and downloads that 404. |
| **The key ring** | `DataProtection:KeyPath` (`<data root>\dp-keys`) | The keys that protect antiforgery tokens, circuit state, webhook signing secrets and the secrets saved in Administration › Server & secrets | Sign-ins and open forms reset (harmless). Webhook secrets and saved secrets can't be decrypted, so every webhook has to be added again and each saved secret saved again (Secrets marks them *Won't decrypt*). |
| **The server's settings** | The site's `appsettings.Production.json`, and the app pool's environment variables | The connection string, the data folders, email, intake limits, AI, sign-in mode; secrets (`Email__SmtpPassword`, `Cve__NvdApiKey`, `Ai__ApiKey`) | The app won't start, or starts against the wrong database or folders. |

**Why together.** The database and the files are one record: a row points at a file by id and hash, and a file is
only meaningful through its row. A database newer than its files has images that aren't there; files newer than the
database have orphans nobody can reach. The restore drill checks exactly this. The key ring belongs with the
database because the webhooks' secrets are rows encrypted with it.

**Not covered by any backup set:** the environment variables (record the secrets in your password vault, not in the
set), the IIS site and pool definitions (re-created by `Install-Tide.ps1`), and in-memory state that a restart clears
anyway (the reminder scans' last runs, the last CVE run, Diagnostics' job history).

**The configuration bundle is not a backup.** It carries setup (in-app settings, role mappings, sources, scorecard,
query templates, holidays) to copy to another server, and no content. See
[configuration.md](configuration.md#the-configuration-bundle).

**The key ring is tied to the machine.** `Program.cs` protects the key ring with machine-scope DPAPI
(`ProtectKeysWithDpapi(protectToLocalMachine: true)`). Restored to the same server, it reads. Restored to a different
server, the keys can't be decrypted: sign-ins reset and webhooks must be added again.
**Needs verification:** a restore drill onto a second server that confirms a webhook's secret can't be read there,
which would also confirm nothing else depends on the old ring.

If your organization's backup product backs up SQL Server (with log backups) and file shares, use it for the database
and the whole data root on the same schedule, and don't schedule `Backup-Tide.ps1`. Otherwise use the scripts.

## The scripts

All are Windows PowerShell 5.1 in `deploy/`; see [deploy/README.md](../../deploy/README.md). Install and upgrade keep a
copy beside the site (`<site folder>-deploy`), and scheduled tasks run that copy, so each upgrade refreshes them.

### Backup-Tide.ps1

Backs up one install as one set. A run:

1. Reads the site's `appsettings.Production.json` to find the database and the data folders.
2. Takes a full database backup `WITH CHECKSUM` (or `COPY_ONLY` with `-CopyOnly`, beside another product) and checks it
   with `RESTORE VERIFYONLY`.
3. Copies the files folder (screenshots, action files and the drop folder), the key ring, and the site's
   `appsettings.Production.json`.
4. Writes `backup-set.json`, naming the server, site and contents.
5. Keeps the newest `-Keep` (14) sets of this install. A failure removes the unfinished set and exits with code 1.

`-Log` takes a transaction-log backup instead. The database is in the FULL recovery model (`Install-Database.ps1` sets
it), so without log backups the log grows until the disk is full. `-Register` schedules both. With `-CopyOnly` or
`-LogEveryMinutes 0` it schedules only the nightly set, and removes this site's log backup task if an earlier
`-Register` made one, so another product's log chain isn't broken. The account it runs as, and
the grants `Install-Database.ps1 -BackupAccount` gives it, are in [INSTALL.md](../INSTALL.md#6-back-up).

A set is a folder `TIDE-<server>-<site folder>-<yyyyMMdd-HHmm>` (`lib/TideBackup.ps1`) holding `db\`, `files\files\`,
`files\dp-keys\`, `files\site\` and `backup-set.json`. Log backups go to `log\<server>-<site folder>\`. The script's
own help text still shows the older name `TIDE-<yyyyMMdd-HHmm>`. Lock the destination down as tightly as the data
root: the set holds the key ring.

### Test-TideRestore.ps1

The restore drill. It takes the newest set of this install (or `-BackupSet`) and:

- restores the database as a scratch database (`Tide_RestoreDrill_<server>_<site folder>`) on `-SqlInstance`, the
  live instance by default, or a recovery server's;
- runs `DBCC CHECKDB`;
- checks the restored database has TIDE's migration history;
- checks every stored file the database lists, but for removed ones whose bytes were purged
  (`Files:PurgeRemovedAfterDays`), is in the set at its recorded size, and that `-Sample` (200) of them, or all with
  `-HashAll`, match their SHA-256;
- checks the set holds the key ring and the site's settings file. With `DataProtection:KeyPath` not set there's no key
  ring to back up, so that check is skipped and marked `[SKIP]` with why, not failed.

It writes `restore-check-<time>.json` into the set, with how long the database restore took (`restoreSeconds`), drops the scratch database (unless `-KeepRestored`), and exits with
code 2 on a failed check. `-Register` schedules it every fourth Sunday. It refuses a scratch name that's the live
database's on any instance, since `.`, `localhost` and the server's full name all reach the live one. It marks each
scratch database it restores (a `TideRestoreDrill` extended property) and replaces an existing database of the scratch
name only when it carries that mark, so on a shared instance it never drops another install's database. A scratch
database kept from a drill before the mark is refused once: drop it yourself after checking.

### Upgrade-Tide.ps1

Every upgrade backs up and can roll back by itself ([UPGRADE.md](../UPGRADE.md#upgrading-with-upgrade-tideps1)):

- before deploying, a `COPY_ONLY` database backup checked with `RESTORE VERIFYONLY` (`-SkipDbBackup` when your
  product's is current), the site's `appsettings.Production.json`, and a snapshot of the site folder (`site-rollback`),
  under `<site folder's parent>\tide-upgrade-backups\<time>` (or `-BackupRoot`);
- after deploying, it polls `/health` for up to 11 minutes;
- if deploying fails (the copy, removing old files, the pool's settings, starting the pool) or TIDE doesn't answer
  `Healthy`, it puts the previous files back and starts the pool, unless the database records a migration the previous
  build doesn't know (the new build's, or an earlier failed upgrade's), in which case it leaves the pool stopped and
  says which backup to restore. Migrations a DBA applied before a DbaApplies upgrade don't count: the previous build
  ran on them. When it can't read the database's migration history, or the previous build's, it leaves the pool
  stopped too and says what to check, unless the failure came before the new build could start;
- once the new build has answered, it keeps the newest three successful upgrades' backups (`-KeepUpgradeBackups`,
  this run's among them; `-KeepAllUpgradeBackups` keeps every one), plus any failed run's since the last success, and deletes the older
  `<database>-preupgrade-<time>.bak` files and `tide-upgrade-backups\<time>` folders, listing each. It touches only
  this install's: folders whose `snapshot.json` names this server and site (sibling sites share the folder), and
  `.bak` files those records name and this SQL Server's backup history records for this database. Backups from
  upgrades before the records (no `snapshot.json`) are never pruned: delete them by hand. The `.bak` files go only
  where the web server reaches SQL Server's backup folder (a UNC path, or SQL Server on the same host); otherwise it
  lists the ones it left. With `-BackupRoot` nothing is pruned. A failed upgrade, or one whose start wasn't proven,
  deletes none. These are the upgrade's own backups: your scheduled backups
  (`Backup-Tide.ps1 -Keep`) are pruned separately.

```mermaid
flowchart TD
    A["Preflight checks<br/>-WhatIf stops here"] --> B["Back up: COPY_ONLY database (verified),<br/>settings file, site snapshot"]
    B --> C["Stop pool, copy release,<br/>keep settings, logs, App_Data"]
    C --> D["Start pool<br/>AppMigrates: migrations run"]
    C -->|A step fails| G
    D --> E{"/health Healthy<br/>within 11 minutes?"}
    E -->|Yes| F["Write VERSION.txt, refresh kept scripts,<br/>prune older upgrade backups"]
    E -->|No| G{"Restore site-rollback.<br/>Does the database have migrations<br/>the previous build doesn't know?"}
    G -->|No| H["Start pool"]
    G -->|"Yes, or can't tell"| I["Leave pool stopped:<br/>restore the pre-upgrade backup"]
```

## Restoring

### The whole install, on the same server

1. Stop the app pool.
2. Restore the set's `.bak` over the database `WITH NORECOVERY`, then the log backups taken after it in order, the
   last `WITH RECOVERY` (to a point in time with `STOPAT` if you're undoing a mistake).
3. Copy the set's `files\files` to the data root's `files`, and `files\dp-keys` to `dp-keys`, replacing what's there.
   Each log backup (`-Log`) also copies the files added since into the newest set, so the newest set holds every file up
   to the last log backup: the database and the files both restore to within 15 minutes (the recovery point decided on
   2026-11-21). A file newer than the point you restore to is harmless: no row names it.
4. If the settings file was lost, copy `files\site\appsettings.Production.json` into the site folder, and set the
   environment variables from your vault.
5. Start the app pool, and check `/health` answers `Healthy` and **Administration › System › Diagnostics** is clean.

[INSTALL.md](../INSTALL.md#6-back-up) has the same steps in brief.

### On a new server

1. Install the prerequisites and run `Install-Database.ps1` and `Install-Tide.ps1` with the server's answers file
   ([INSTALL.md](../INSTALL.md)). Lost it? The old server's **Configuration bundle** page writes one; keep a copy.
2. Stop the pool, restore the database as above, and copy the files folder.
3. Copy `dp-keys`. With a certificate-protected ring (`DataProtection:CertificateThumbprint`), import the certificate
   with its private key on the new server first, and the ring reads as it did. With machine DPAPI (the default) the old
   ring is unreadable there: leave the new, empty ring, then re-add each webhook on **Administration › API access** and
   give its new secret to the receiver.
4. Start the pool and verify (`Verify-Install.ps1`, Diagnostics).

### A warm standby (optional)

TIDE runs as one process by design (ADR 0001): there is no active-active. For a server you can switch to within minutes
if the live one is lost, with the database's own availability left to your DBA:

1. **Key ring on a certificate.** Issue a certificate for TIDE (an internal CA's, two years or more), import it with its
   private key into `LocalMachine\My` on both servers, and give the app pool's identity read access to its key (MMC ›
   Certificates › Manage Private Keys). Set `DataProtection:CertificateThumbprint` on both. Keys made from then on are
   readable on either server. A key made before the switch stays DPAPI-protected, readable only on the old server,
   until it expires (90 days): until then, a failover loses saved webhook secrets (re-add them) and signs everyone out.
   When the certificate is renewed, set the new thumbprint and move the old one to `DataProtection:PreviousThumbprints`.
2. **Files and keys on a share.** Set `Files:RootPath` and `DataProtection:KeyPath` to a UNC share both servers' app pool
   identities (one gMSA) can modify, such as `\\files01\tide\files` and `\\files01\tide\dp-keys`. Diagnostics' storage check
   confirms the app can write there.
3. **The standby.** Install it with the same answers file. Leave its app pool **stopped**: a second running process is
   flagged as an alarm on Diagnostics and `/health/jobs`, and its caches would go stale. Keep its site at the same release
   (upgrade both).
4. **Failing over.** Point DNS (or the load balancer) at the standby, start its app pool, and check `/health` and
   Diagnostics. Meetings in progress and unsaved edits on the old server are lost; open pages reconnect after a refresh.
   Kerberos needs the `HTTP/<name>` SPN on the account both pools run as. Expect a few minutes, most of it DNS.

### After a failed upgrade

The script rolls back by itself. When it couldn't, follow "Rolling back by hand" in
[UPGRADE.md](../UPGRADE.md#upgrading-with-upgrade-tideps1): restore `site-rollback` over the site folder (keeping the
settings file, `logs` and `App_Data`), restore the pre-upgrade database backup if the new build migrated, and start
the pool.

### One lost file

A single screenshot or file is a file under `Files:RootPath`, named by its id and fanned out into folders
(`DiskFileStore`). Copy it back from the newest set's `files\files` at the same relative path.

## What runs when

### Scheduled tasks (Windows Task Scheduler)

Created by `-Register`; each name ends with the site folder's name, so two sites on one server keep their own.

| Task | Runs | Default schedule | Fails as |
|---|---|---|---|
| `TIDE nightly backup (<site>)` | `Backup-Tide.ps1` | Daily at 01:30 (`-At`) | Exit code 1 |
| `TIDE log backup (<site>)` | `Backup-Tide.ps1 -Log` | Every 15 minutes (`-LogEveryMinutes`), not with `-CopyOnly` | Exit code 1 |
| `TIDE monthly restore drill (<site>)` | `Test-TideRestore.ps1` | Every fourth Sunday at 03:00 (`-At`) | Exit code 2 |

Alert on a task's last result, not only on its running.

### Hosted services (inside the app)

Each runs in the app pool's process, reports to `JobMonitor` (shown on Diagnostics), logs a failure, and tries again
at its next pass. None stops the app. An IIS pool that idles out would stop them too, so `Install-Tide.ps1` sets the
pool's `startMode` to `AlwaysRunning` and its idle timeout to zero, and an app IIS hasn't started runs none of them, so
it also installs IIS Application Initialization and sets the application's `preloadEnabled` (the upgrade sets them on
an older install). Don't change any of them: `Verify-Install.ps1` fails without them.

**One process runs them.** Every process on the database asks for one lease (the `JobLeases` table) before each pass:
the holder runs the jobs, and any other (a web garden, an overlapping recycle, a standby server started by mistake)
skips its passes, so no reminder is sent twice. The lease is taken and renewed with one conditional `UPDATE` every 30
seconds (`JobUpkeepHostedService`) and lapses 3 minutes after its last renewal, so a standby takes over within a few
minutes of the holder dying, within 30 seconds when the holder shuts down cleanly (it lets the lease go), and at its
next check when the holder was on the same server and its process is gone (killed or crashed). The expiry is
compared on each server's clock, so keep the servers' clocks in sync (domain time is enough). Diagnostics names the
holder ("Job lease"), and on a standby says it's standing by. The installer and the upgrade also set the pool to one
worker process (`maxProcesses = 1`).

**A second process is an alarm.** TIDE is meant to run as one process ([ADR 0001](../decisions/0001-blazor-server-on-prem.md)):
some of its locks are the process's own, so a second one serving pages can make conflicting changes even though only
one runs the jobs. Each process writes a heartbeat (the `JobProcesses` table) when it checks the lease, and one that
sees another's shows administrators a banner on every page, a "Second process" problem on Diagnostics, and answers
`/health/jobs` with `Degraded`, naming both processes (machine and process id). A heartbeat lapses 3 minutes after it
was last written, so the alarm clears within a few minutes of the other process stopping, and at once when it shuts
down cleanly. Expect it briefly during an overlapping recycle; one that lasts means a web garden or a second server.

**Each run is kept** in the job history (the `JobRuns` table) for 30 days, pruned daily: the job, the server, when it
started and finished, whether it went well, and its summary or its error (scrubbed of credentials, at most 500
characters). At start-up each job's latest run is read back, so Diagnostics and `/health/jobs` know when it last went
well across a restart. Diagnostics shows each job's runs and failures over the 30 days, and the 10 latest failures.

**Each failure is logged** as a Warning (category `Tide.Application.Operations.JobMonitor`, "Background job … failed (N
in a row) …"), with an event id of its own per job, for an alert rule on one job:

| Event id | Job (Diagnostics name) |
|---|---|
| 7101 | Polling the sources |
| 7102 | Refreshing the CVE data |
| 7103 | Pruning old feed items |
| 7104 | Reminder and digest emails |
| 7105 | Metrics drop folder |
| 7106 | Update check |
| 7107 | Webhooks |
| 7108 | Hashing stored addresses |
| 7109 | Keying stored indicators |
| 7110 | Search index |
| 7111 | Daily statistics |
| 7112 | Checking stored files |
| 7113 | Archiving the audit log |
| 7114 | Purging removed files' bytes |
| 7115 | API token expiry warnings |
| 7116 | Brief rotation's coming weeks |

| Job (Diagnostics name) | Service | How often | When it does something |
|---|---|---|---|
| Polling the sources | `IntakeHostedService` | Every minute | `Intake:Enabled`; each source on its own interval, doubled per consecutive failure up to 16 times |
| Refreshing the CVE data | `IntakeHostedService` | Asked every minute | `Cve:Enabled`, every `Cve:RefreshHours` |
| Pruning old feed items | `IntakeHostedService` | Daily | Always: items past `Intake:RetentionDays`, kept texts past `Intake:ReadingDays` |
| Reminder and digest emails | `ReminderHostedService` | Every 5 minutes | Each kind when enabled and its time has come |
| Metrics drop folder | `MetricImportHostedService` | Every `Metrics:Import:PollMinutes`; every minute while off | `Metrics:Import:DropFolderEnabled` |
| Update check | `UpdateCheckHostedService` | 2 minutes after start, then every `Updates:CheckIntervalHours`; re-reads the switch every 5 minutes | `Updates:CheckEnabled` |
| Webhooks | `WebhookHostedService` | Every minute | A webhook is added |
| Hashing stored addresses | `UrlHashFillHostedService` | Once the app is listening, a run a second apart | After an upgrade, until every older article and link has its address hash; then it stops |
| Checking stored files | `FileSweepHostedService` | An hour after start-up, then weekly; a check that failed is tried again 15 minutes later | Reports rows whose bytes are missing, files with no row (older than an hour), and a sample of 50 files whose SHA-256 no longer matches; a Warning (7112) when it finds any. Deletes and changes nothing |
| Archiving the audit log | `AuditArchiveHostedService` | Daily, from an hour after start-up | Only with `Audit:RetentionDays` set: whole months older go to `audit-archive` files, then out of the database |
| Keying stored indicators | `IndicatorKeyFillHostedService` | Once the app is listening, a run a second apart | After an upgrade, until every older indicator has its lookup keys; then it stops |
| Search index | `SearchIndexHostedService` | Every 10 seconds | Rebuilds the search text of articles edited since; after an upgrade, every article's, a run at a time. Its work is recorded as one run every 5 minutes |
| Daily statistics | `SystemStatsHostedService` | Every 5 minutes | Once a day: a snapshot of the tables', files' and disk's sizes (`SystemStats`) for Data & retention on Diagnostics. Every pass: reads the newest backup `Backup-Tide.ps1` recorded, and warns of a low disk (7203) or a stale backup (7205) |
| API token expiry warnings | `TokenExpiryHostedService` | Hourly, from 5 minutes after start-up | Only when a token used in the last 30 days expires within 14 days: one email to administrators, and another within 3 days |
| Brief rotation's coming weeks | `RotationCycleHostedService` | Daily, from 3 minutes after start-up | Only when someone is in the rotation: gives each of the next 16 weeks nobody has, or that the cycle now gives someone else, to whoever the cycle gives it; leaves exceptions and this week's presenter |
| Local model host (Diagnostics' line, not a job) | `LocalModelProbe` | 30 seconds after start, then every 5 minutes | Only with a local model set up (`Ai:Providers:Local`): a GET of its model list |
| Purging removed files' bytes | `FilePurgeHostedService` | Daily, from an hour after start-up | Only with `Files:PurgeRemovedAfterDays` set: the bytes of files removed (or on actions deleted) longer ago, used nowhere else; rows and hashes stay |

### Timers and periodic work in the request path

| What | How often |
|---|---|
| An open page's roles re-derived (`PermissionRevalidatingAuthStateProvider`) | Every 2 minutes |
| A failed role-directory reload retried (`RoleDirectory`) | Every 30 seconds until it succeeds |
| A SID with no name, or a failed translation, asked again (`SidNames`) | After 5 minutes, or 1 minute |
| A person's AD name and email re-checked (`WindowsNames`) | Every 24 hours, when next seen |
| The user mirror written (`UserDirectory`) | At most every 30 minutes per person, unless something changed |
| Files moved out of the drop folder deleted | After 90 days |
| A send left "sending" read as outcome unknown | After 15 minutes |

## Health endpoints and monitoring

### Endpoints

All three answer without sign-in (the installer sets an anonymous carve-out for `/health` and the paths below it),
with status only and no detail. All are rate limited to 120 requests a minute per address.

| Endpoint | Checks | Answers |
|---|---|---|
| `/health/live` | Nothing: the process answers | `Healthy` |
| `/health` | Readiness: the database answers a query within 5 seconds (`DatabaseHealthCheck`) | `Healthy` or `Unhealthy`, as `text/plain` |
| `/health/jobs` | The background jobs (`JobsHealthCheck`, from memory: it asks the database nothing) | `Healthy`, `Degraded` (HTTP 200) or `Unhealthy` (HTTP 503), as `text/plain` |

Point IIS, a load balancer or an uptime monitor at `/health`. `Upgrade-Tide.ps1` and `Verify-Install.ps1` use it too.
While it's failing, one warning a minute is logged as `Tide.Health` ("Readiness is Unhealthy: database …"), not one
per probe.

Point SCOM, or an uptime monitor that reads the body, at `/health/jobs` as a second monitor: the app can answer
`/health` while its jobs have quietly stopped. A job that's turned on makes it:

- **Unhealthy** when it's **hung** (a run has gone on past the job's limit: 30 minutes for most, 2 hours for the CVE
  refresh, 10 minutes for the update check) or **overdue** (it last went well more than three of its intervals ago, at
  least 15 minutes, counted from when it was turned on or the process took the lease if that's later);
- **Degraded** when its last 3 or more runs failed.

It's also **Degraded** while a second TIDE process is running on the database (see above), on either process. A job
that's off isn't counted, and a process standing by under the job lease answers `Healthy` (another runs the jobs)
unless it sees that second process. Alert on `Unhealthy`, and on `Degraded` that lasts; Diagnostics says which job and why. A monitor that only
reads status codes sees `Degraded` as 200: match the body's word instead. While it isn't healthy, one warning a minute
is logged as `Tide.Health` ("Background jobs is Unhealthy: jobs …").

### Diagnostics

**Administration › System › Diagnostics** is the deeper check, for administrators: the build and uptime; the
database and whether its schema is current; the screenshot folder is writable (it writes and deletes one empty file; the app makes the folder at start-up, and
logs a `Tide.Files` warning if it can't);
the key ring is on disk; email is on, signs in properly, and isn't backed off; which sources are failing; each
background job's last run, result and next run, whether it's failing, overdue or hung, and its runs and failures over
30 days; which process holds the job lease (or that this one is standing by); whether the role mappings loaded; whether WebSockets are in use (this
page's connection and everyone's since start); and whether a newer release is out. It changes nothing.

### What to watch

| Watch | Where | Means |
|---|---|---|
| `/health` not `Healthy` | Your monitor | The database is down or slow, or the app isn't running. |
| `/health/jobs` `Unhealthy`, or `Degraded` for a while | Your monitor | A background job is hung, overdue, or keeps failing; or the data root's disk is under 10% free; or (with `Backup:StaleAfterHours` set) the newest full backup is too old. Diagnostics says which. |
| "The data root's disk has … free", event id 7203 | Application log | Under 10% free on the disk holding `Files:RootPath`; logged once an hour while it lasts. |
| "The newest full backup finished …", event id 7205 | Application log | Only with `Backup:StaleAfterHours` set: the nightly set hasn't run, or failed. |
| Data & retention on Diagnostics | The page | The largest tables, files by folder, growth over 30 and 90 days, disk free, the last backups recorded, and what's pruned when. |
| Scheduled backup or drill task failed | Task Scheduler last result, or your monitoring of it | No usable set tonight, or a set that doesn't restore. |
| Critical entries | Windows Application log, source `.NET Runtime` | The role directory couldn't reload, or the server's AD domain can't be found. |
| "A database command took …", event id 7201 | Application log | A command ran past `Diagnostics:SlowSqlMs`. A few are normal (a big export); many point at an index, statistics or a busy server. Diagnostics › Performance lists the last 20 with their SQL. |
| "An event on … took …", event id 7202 | Application log | A click or keystroke on that page took past `Diagnostics:SlowEventMs`. |
| Performance on Diagnostics | The page | Requests, page events and database commands in the last hour and day (median, 95th percentile, slowest), memory and the thread pool. Open pages are under Connections. |
| "Background job … failed", event ids 7101 to 7116 | Application log | A background job failed (see [troubleshooting.md](troubleshooting.md)). |
| Disk on the data root and SQL log volume | Your monitor | Files grow with screenshots; the log grows without log backups. |
| "The weekly check of stored files found problems", event id 7112 | Application log | A file the database names is missing (restore it from the newest set), a file has no row (left by a failed delete or an older database: harmless), or a file's bytes changed (disk fault or tampering: restore it and look into the disk). Nothing was changed. |
| Diagnostics checks not Ok | The page | Anything above, explained, with where to fix it. |

How to read the log, and how to raise its level, is in [INSTALL.md](../INSTALL.md#logs).

## Where it lives in code

| What | Where |
|---|---|
| Backup set, drill, task registration | `deploy/Backup-Tide.ps1`, `deploy/Test-TideRestore.ps1`, `deploy/lib/TideBackup.ps1` (`Register-TideTask`) |
| Upgrade backup and rollback | `deploy/Upgrade-Tide.ps1`, `deploy/lib/TideUpgrade.ps1` |
| Key ring | `src/Tide.Web/Program.cs` (data protection) |
| File store | `src/Tide.Infrastructure/Storage/DiskFileStore.cs` |
| Hosted services | `src/Tide.Web/Services/IntakeHostedService.cs`, `ReminderHostedService.cs`, `MetricImportHostedService.cs`, `UpdateCheckHostedService.cs`, `UrlHashFillHostedService.cs`; `src/Tide.Web/Api/WebhookServices.cs` (`WebhookHostedService`) |
| Job reporting | `src/Tide.Application/Operations/JobMonitor.cs`, `JobHealth.cs`, `JobRunLog.cs` |
| Job lease | `src/Tide.Application/Operations/BackgroundJobLease.cs`, `src/Tide.Web/Services/JobUpkeepHostedService.cs` |
| Pool settings | `deploy/lib/TideIis.ps1` (`Set-TideSingleWorkerProcess`) |
| Health | `src/Tide.Web/Program.cs` (`MapHealthChecks`), `src/Tide.Web/Services/Services.cs` (`DatabaseHealthCheck`, `JobsHealthCheck`) |
| Diagnostics | `src/Tide.Web/Services/SystemDiagnostics.cs`, `src/Tide.Web/Components/Pages/Admin/DiagnosticsAdmin.razor` |
