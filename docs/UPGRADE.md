# Releases and upgrading TIDE

How TIDE versions ship and how to move an install to a newer one. For a first install see **[INSTALL.md](INSTALL.md)**.

> Development needs none of this: `git pull` and `dotnet run` against SQLite ([development/getting-started.md](development/getting-started.md)).

---

## How releases ship

Each version tag builds a **release bundle** attached to the matching
[GitHub Release](https://github.com/jashley92/Tide/releases): `tide-<version>.zip`, its `.sha256` and `.sig`, and a
CycloneDX SBOM of the packages it carries (`tide-<version>.sbom.cdx.json`, signed too). The
bundle holds the published app (`app/`), the deploy scripts (`deploy/`), the SQL Server migration ids it carries
(`migrations-sqlserver.txt`) and a `VERSION.txt`. Deploying from it means **the server needs no .NET SDK and no NuGet
access**. The version is stamped into the assemblies.

The release workflow ([release.yml](../.github/workflows/release.yml)) refuses a tag unless:

- it's a version: `vX.Y.Z`, or `vX.Y.Z-alpha.N` (`-beta.N`, `-rc.N`) for a pre-release;
- its commit is on `main`;
- every CI gate passes on that commit (build, tests, SQL Server migrations, migrations in sync with the model, the
  vulnerable-package scan) and SonarQube Cloud's quality gate passed for it on `main`;
- no migration that an earlier release shipped (alphas included) was edited or removed;
- a release (not a pre-release) has its notes: a `### vX.Y.Z` section under [Notes](#notes) below.

### Versions

TIDE ships **releases from `main`**: `v1.0.0`, `v1.1.0` and so on, with `vX.Y.Z-rc.N` (or `-alpha.N`, `-beta.N`)
for a pre-release. Pre-releases never show as the latest release. A release's description is its section under
[Notes](#notes); a pre-release without one gets GitHub's list of the pull requests merged since the previous tag.

Once a release ships (a pre-release too), its migrations are fixed: databases installed from it have to keep upgrading.
Change the schema by adding a migration ([development/recipes.md](development/recipes.md#add-an-entity-or-a-column-and-its-migration)).

### Cutting a release

1. Merge what's going in to `main` and wait for CI on `main` to pass (SonarQube Cloud included).
2. For a release, add its `### vX.Y.Z` section under [Notes](#notes) and merge that. For a pre-release it's optional.
3. Tag the commit on `main` and push the tag:

   ```bash
   git tag v1.0.0 origin/main
   git push origin v1.0.0
   ```

The Release workflow reruns the gates on that commit and publishes the release about 15 minutes later. If it fails,
fix the cause on `main`, delete the tag (`git push origin :refs/tags/v1.0.0`, then `git tag -d`) and tag again.

---

## Installing or upgrading from a bundle

A **first install** runs `Install-Tide.ps1` from the bundle ([below](#a-first-install-from-a-bundle)). Every
**upgrade** after that runs `Upgrade-Tide.ps1`, which backs up, swaps the app's files, and rolls back if the new build
doesn't start.

### Upgrading with Upgrade-Tide.ps1

In an elevated Windows PowerShell (`powershell.exe`, 5.1) on the web server. PowerShell 7 doesn't have the `IIS:` drive the
upgrade works through, so the script refuses to run there, as `Install-Tide.ps1` and `Verify-Install.ps1` do. Once an install or upgrade has kept the deploy scripts beside the site
(`<site folder>-deploy`, such as `D:\inetpub\tide-deploy`), an upgrade is one line, which **Administration › System ›
Updates** shows with the newest version filled in:

```powershell
& 'D:\inetpub\tide-deploy\Upgrade-Tide.ps1' -Version v0.2.0
```

Before it stops anything it reads the `activity.json` the running app writes into its data root every 30 seconds, and
says when pages are open (their unsaved work is lost) or a meeting is running in present mode (it ends), then asks
before going on; `-Force` goes on with only the warning. If it has to roll back, it reads which migrations the build it
replaced knows from that build's `migrations-sqlserver.txt` (shipped in the app folder since this release), or, for an
older build, from its `Tide.Migrations.SqlServer.dll`.

It downloads `tide-v0.2.0.zip` and its `.sha256` from this repository's releases (through `-Proxy` if the server needs
one), refuses a bundle whose hash doesn't match, and hands over to the bundle's own copy of the script, so a fix to the
upgrade itself takes effect in the upgrade that ships it. `-Version latest` takes the newest release (or, before 1.0,
the newest pre-release). A server without outbound HTTPS: download the bundle elsewhere, copy it over, and pass it
instead:

```powershell
Expand-Archive .\tide-v0.2.0.zip -DestinationPath .
cd .\tide-v0.2.0\deploy
.\Upgrade-Tide.ps1 -BundleZip ..\..\tide-v0.2.0.zip
```

A downloaded zip is marked as coming from the internet, and Windows carries the mark onto every file unzipped from it.
A release whose scripts are **Authenticode-signed** runs as it is, under `RemoteSigned` and `AllSigned` alike:
`Get-AuthenticodeSignature .\Upgrade-Tide.ps1` shows `Valid` and TIDE's publisher. The first time, PowerShell asks
whether to trust that publisher; to answer once for the server, scheduled tasks included, put its certificate in the
machine's Trusted Publishers store:

```powershell
(Get-AuthenticodeSignature .\Upgrade-Tide.ps1).SignerCertificate | Export-Certificate -FilePath .\tide-publisher.cer
Import-Certificate .\tide-publisher.cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher
```

Signing needs a code-signing certificate, and a release made without one ships its scripts unsigned
([releasing.md](development/releasing.md#authenticode-signed-deploy-scripts)): `Get-AuthenticodeSignature` then shows
`NotSigned`, and under `RemoteSigned` the marked scripts won't run. For such a release only, clear the mark from the
one file you copied before expanding it (`Unblock-File .\tide-v0.2.0.zip`). Don't loosen the machine's policy. With `-BundleZip`, the script checks the zip against the `.sha256` of the release its `VERSION.txt`
names when the server can reach GitHub, and warns that it couldn't when it can't. The hash shows the bundle arrived
whole; it doesn't show who published it, so take bundles only from this repository's
[Releases](https://github.com/jashley92/Tide/releases) page.

Installed under another site (`Install-Tide.ps1 -ParentSite Intranet -AppPath tide`)? Name that site and the path:
`-SiteName Intranet -AppPath tide`. The kept copy remembers both, and the Updates page's command includes them.

What it does, in order:

1. **Resolves the install** from IIS and the site's `appsettings.Production.json`: the site folder, the app pool, the
   SQL Server instance and database, the schema mode (`Database:ApplyMigrations`), and the address it probes
   (`<site>/health`, from the site's binding; `-HealthUrl` overrides it).
2. **Preflight**, which changes nothing:
   - the ASP.NET Core Module and the .NET 10 runtime are installed, and SQL Server answers;
   - how long a new database connection takes to open, as the app opens one. Over a second, it warns and carries on:
     usually SQL Server's TCP/IP protocol is off, so every connection the app opens falls back to Named Pipes after
     seconds ([troubleshooting](operations/troubleshooting.md#pages-pause-for-a-few-seconds-now-and-then-slow-database-connections));
   - the database's `__EFMigrationsHistory` against the release's `migrations-sqlserver.txt`. It stops if the database
     has a migration the release doesn't (a newer or different lineage), or TIDE's tables but no history, the state
     that makes the app fail at startup with "There is already an object named ...";
   - **DbaApplies:** it stops unless the database already has every migration the release lists, and names the ones
     missing. The upgrade never migrates a DbaApplies database: have the DBA apply the release's schema script,
     `deploy\sql\tide-schema-sqlserver.sql` in the new bundle, first (it's idempotent, so it applies only what's
     missing; the `sqlcmd` switches are in [deploy/README.md](../deploy/README.md#the-dba-schema-script)), then run
     the upgrade again;
   - settings a newer release added that the file lacks: a data folder (added under the data root; pass `-DataRoot`
     when it can't be worked out), or a server setting (added at the value the app already uses without it, so nothing
     changes until you edit it). A setting already there is never changed, and secrets (`Email__SmtpPassword`,
     `Cve__NvdApiKey`) stay in environment variables. Comments in the file are read past, as the app reads them, but
     adding a setting writes the file again without them (it says so first; the copy in step 3 keeps them);
   - the anonymous `/health` and `/api/v1` carve-outs, and that the server can reach the site at the probe address.

   **`-WhatIf` stops here**, having reported all of it.
3. **Backs up**: a `COPY_ONLY` full backup of the database (to SQL Server's default backup folder; `-SkipDbBackup` when
   your backup product's is current), checked with `RESTORE VERIFYONLY` as `Backup-Tide.ps1` checks its sets, then
   `appsettings.Production.json` and a snapshot of the site folder, under
   `<site folder's parent>\tide-upgrade-backups\<time>` (or `-BackupRoot`). A backup that reads back wrong stops the
   upgrade with nothing deployed. Reading it back needs `CREATE DATABASE` permission (`dbcreator`) as well as the right
   to back up; without it the upgrade warns that the backup was written `WITH CHECKSUM` but not read back, and carries
   on. Older upgrades' backups are pruned once this one has succeeded (step 6).
4. **Deploys**: adds the missing settings and the carve-outs, stops the pool (waiting until its worker has let go of the
   files), copies the release's `app` folder over the site, and removes what the earlier release shipped under
   `wwwroot`, and the assemblies at the top of the folder, that this one doesn't. `appsettings.Production.json` (and
   its `.new`), `logs` and `App_Data` stay, and the data root is outside the site. While the pool is stopped it sets
   the pool as the installer does: no scheduled recycle, no overlapping recycle, and one worker process
   (`processModel.maxProcesses = 1`, Maximum Worker Processes in IIS Manager). It reads that back; a pool that still
   reads more than 1 (a lock in `applicationHost.config`) is a warning, not a failure, since the new build is already
   in place: set it by hand. Only one process runs the background jobs either way (the job lease), but each worker
   keeps its own sign-ins and live pages. If any of this fails (the copy, a file it can't remove, an IIS setting, the
   pool not starting), it rolls back as in step 5.
5. **Starts and warms up**: on AppMigrates the first start applies the new migrations; it polls `/health` for up to 11
   minutes (past the 10-minute `startupTimeLimit`). If TIDE doesn't answer `Healthy`, it puts the previous files back
   and starts the pool again, but only when the database records no migration the previous build doesn't know (it
   reads them from that build's `Tide.Migrations.SqlServer.dll`). Otherwise it leaves the pool **stopped** and says
   so: restore the pre-upgrade database backup, then start the pool. That includes a re-run after a failed upgrade
   that migrated: the second run's backup already has the new migrations, so it names the earlier run's backup. On a
   DbaApplies install the new release's migrations were there before the upgrade (the DBA applied them, and the
   previous build ran on them), so it starts the previous build and says so: keep the database for the next attempt.
   It leaves the pool stopped too when it can't read the database's migration history, or the previous build's, and
   says what to check, unless the failure came before the new build could start (the copy, a file, an IIS setting):
   then the database is as it was, and the previous build is started again if it was running when the upgrade began
   (on AppMigrates, a pool already stopped may be an earlier failed upgrade's, so it stays stopped). On success it writes `VERSION.txt` into the site (the version, the one before, when and who), and
   refreshes the kept deploy scripts.
6. **Prunes older upgrade backups**, on a proven success only. Each upgrade's folder holds a `snapshot.json` naming the server
   and site folder it belongs to, and whether that upgrade succeeded. The upgrade keeps the newest
   `-KeepUpgradeBackups` (3 by default, this run's among them) successful upgrades' `<database>-preupgrade-<time>.bak`
   files and `<time>` folders, deletes the older ones, and lists each it deleted. To keep every one, pass
   `-KeepAllUpgradeBackups` (in v1.16.0, which doesn't have it, `-KeepUpgradeBackups 0`). A failed run doesn't count toward
   the number, and a failed run's backups newer than the last successful upgrade are always kept: after failed
   retries, the first one's backup may be the only one from before its migrations. Only this install's backups are
   touched:
   - a folder only when its `snapshot.json` names this server and site folder. Sibling sites (`D:\inetpub\tide` and
     `D:\inetpub\tide-test`) share `tide-upgrade-backups`;
   - a `.bak` only when one of those records names it and this SQL Server's backup history (`msdb`) records it for
     this database, with the name matched case and all. Another server sharing the backup folder, or a database whose
     name differs only in case, keeps its own. If the history can't be read, none is deleted.

   Backups from upgrades before these records existed (folders without a `snapshot.json`, and the `.bak` files they
   took) are never pruned: once you no longer need them, delete them by hand from `tide-upgrade-backups` and SQL
   Server's backup folder.

   The `.bak` files are deleted only when the web server reaches the folder: a UNC path, or SQL Server on the same
   host. Otherwise the upgrade warns and lists the older ones, for you to delete there. With `-BackupRoot` nothing is
   pruned, since that run's record isn't with the others. A link (junction) inside a folder is removed as a link,
   never followed. `0` keeps everything. A failed or rolled-back upgrade deletes nothing, since its backups may be
   needed for a restore. Nor does one whose start wasn't proven (Windows authentication answered the warm-up, and the
   upgrade asks you to check the site), which isn't recorded as a success either. A backup that can't be deleted is a
   warning, not a failed upgrade.

Then run `Verify-Install.ps1` ([INSTALL.md](INSTALL.md#5-check-it)); the script prints the command.

Upgrading from the repository instead: `-Build` publishes the app (it needs the .NET 10 SDK on the server) and reads the
migration list from the source; `-AppSource <folder>` takes an app already published. Both run the same checks.

**Rolling back by hand**, if the automatic rollback couldn't: stop the pool, copy `site-rollback` from the backup folder
over the site folder (leave `appsettings.Production.json`, `logs` and `App_Data`), restore the pre-upgrade database
backup if the new build migrated, and start the pool. A version without the `AccessBlocks` table ignores blocks on people,
and a restored database has only those made before the backup: check who should still be out. After a failed upgrade that migrated, restore the database before
running the upgrade again; a re-run's own backup is taken after those migrations.

### A first install from a bundle

1. Download `tide-<version>.zip` and its `.sha256` from [Releases](https://github.com/jashley92/Tide/releases), check
   it (`(Get-FileHash .\tide-<version>.zip).Hash` matches the hash in the `.sha256`), then unzip it as above
   (unblocking it first only if its scripts aren't signed).
2. From the bundle's `deploy` folder, with your `tide.config.psd1`, run `Install-Database.ps1`, then the installer
   ([INSTALL.md](INSTALL.md)):

   ```powershell
   .\Install-Tide.ps1 -ConfigFile .\tide.config.psd1
   ```

   It sees it's in a bundle and copies the bundle's `app` folder into the site folder (`SitePath`); no SDK is needed. It
   keeps the deploy scripts beside the site, so the next upgrade is `Upgrade-Tide.ps1 -Version`.
3. Run `Verify-Install.ps1` ([INSTALL.md](INSTALL.md#5-check-it)).

Re-running `Install-Tide.ps1` over an install still works as a repair: it stops the pool, copies the bundle's app over
the site, removes what the release no longer ships, and keeps `appsettings.Production.json`. It takes no backup and
doesn't roll back, so upgrade with `Upgrade-Tide.ps1`.

Lost the server's `tide.config.psd1`? **Administration › System › Configuration bundle** writes one from what the
running server knows (its SQL Server instance and database, app pool, folders, AD groups and organization; never a
credential), with anything it can't know left blank and marked.

### Knowing when there's a new release

**Administration › System › Updates** shows the running version and, once an administrator turns the check on there
(or sets `Updates:CheckEnabled` on the server), asks GitHub's public releases list for newer ones about once a day
(the interval is set on the same page; `Updates:CheckIntervalHours` is the server's default), through `Intake:Proxy` when one is set. A newer release is marked on the
Administration tabs, with its notes and the upgrade command above. The check is one anonymous request with a 10-second limit:
it's off by default, and a server without internet access just shows that it couldn't check. A server on a
pre-release follows pre-releases; one on a release doesn't. While the repository is private, GitHub answers an
anonymous request with 404, and the page says so.

---

## Notes

Each release's notes, newest first, under a `### vX.Y.Z` heading (a pre-release's under its own tag, when it has
any). What changed for administrators: new settings, steps the upgrade needs, anything that behaves differently.

### v1.21.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations, no new settings, and no new outbound hosts. From
v1.20.0 or earlier, read v1.21.0's notes too: its steps before and after upgrading still apply.

**Fixes**
- **An API source no longer looks paused or offers polling settings.** TIDE never polls one: its items are proposed
  through the API. Diagnostics no longer counts it among the sources that answer, and retiring it is what stops its
  proposals.
- **The audit log and its export name a webhook by its host**, such as `hooks.slack.com`, rather than by its ID. The
  rest of its address stays hidden.
- **Deleted actions** stacks each action's details on a narrow window, rather than scrolling sideways.
- **The save bar no longer covers what you've moved to** on a settings page or in the article editor, whatever the bar's
  height.
- **A note typed without a metric's number** is kept in its box and marked as not saved, rather than lost.

### v1.21.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds three migrations, and none of the earlier ones change:
`RotationWeekCycleAnalyst` (`CycleAnalystId` on `RotationWeeks`) and `AdversaryMergeGave` (what a merge gave the profile
that was kept), which only add empty columns, and `AccessBlocks` (a new table). On a DbaApplies install, the DBA applies
them first.

**Before upgrading**
- **TIDE asks Active Directory about the people using it.** With Windows sign-in, every two minutes and as someone
  arrives, it asks whether their account is disabled, expired or gone, and blocks them from TIDE until it's enabled
  again. `Access:DirectoryCheck=false` turns that off; `Access:DirectoryCheckMinutes` (1 to 60) sets how often. It asks as
  the app pool's account, which needs no more than an ordinary domain account's read access.
- **No other new settings, and no new outbound hosts.**

**After upgrading**
- **Check Diagnostics › Disabled AD accounts** once people have signed in: OK with a count of people means the app
  pool's account can read theirs.
- **Replace a webhook address that may have been shared.** A Slack or Teams webhook's address is itself the secret. It's
  now left out of the logs, Diagnostics, the audit log and its exports, but ones written by an earlier version may still
  hold it.
- **Check weeks set by hand more than 16 weeks ahead** on the brief rotation. v1.20.0's job could give them to someone
  else; this release stops that, but doesn't put back ones already changed.
- **Register the backup tasks again** (`Backup-Tide.ps1 -Register`) if you use `-CopyOnly`: it now removes the log backup
  task an earlier registration made, which broke another product's log chain.
- **Run the restore drill again.** It failed on a backup holding two or more stored files; it now checks them all.
- **Rolling back** to an earlier version lets blocked people in again: check who should still be out.

**Changed**
- **Blocked people** (Access & distribution): an administrator puts one person out at once, with a reason and until
  lifted or for up to 90 days. Their open pages lose access and are disconnected. Blocks and lifts are audited and are
  security events 7310 and 7311. API tokens the person made are listed there to revoke; a block doesn't stop them.
- **Deleting an article**: a draft or a ready article can be deleted, and comes off any brief not presented or sent. One
  that's part of the record (presented, sent, flashed, discussed, or with meeting notes or actions) is kept, and the
  button says why.
- **More downloads are audited**: a period's articles (`/trends/articles.csv`) and its report (`/reports/export.csv`),
  each also a security event (7307) when it holds anything above GREEN.
- **A SIEM reading `GET /api/v1/audit` must key on `id`.** `recordKey` no longer names a CVE, a technique or an indicator
  looked up, so two rows can share one.
- **An API source's address and kind can't be changed** once it's made; its name can.
- **Past Brief timeliness figures can shift**: an excused day that was then covered or handed over counts for whoever
  took it, as the excuse was the first analyst's.
- **Files on an action**: one file over the size limit refuses the whole pick.
- **Today's warning about feeds not pulled** leaves out feeds that are on schedule, and goes once they've been pulled.
- **The starter scorecard set** is offered once, so categories you delete stay deleted.
- **Retired metrics**: imports skip a retired group's metrics, and `POST /metrics` answers 400, not 404, for a retired
  one.
- **Bugs fixed**, many of them where two people change the same thing at once: the later save is refused or keeps the
  other's change, rather than undoing it.

### v1.20.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds two migrations: `TeamOverrides` (eight columns on
`Teams`, each empty until a team overrides the default: the SLA days for P1 to P4, the reminder time, the team digest's
day and time, and whether escalation runs) and `RotationCycle` (`JoinsOn` and `LeavesOn` on `RotationMembers` in place
of `IsActive`, whose rows taken out of the rotation get a leaving week in the past; `IsException` on `RotationWeeks`).
None of the earlier ones change. On a DbaApplies install, the DBA applies them first.

**Before upgrading**
- **No new settings and no new outbound hosts.**
- **Old Administration addresses still work.** Pages that were merged (Source health, Metric imports, AI quality,
  Server configuration, Setting sources, Secrets) redirect to where they are now; update bookmarks when convenient.

**After upgrading**
- **The brief rotation becomes a cycle.** A new background job, *Brief rotation's coming weeks* (`rotation-cycle`,
  event id 7116, daily from 3 minutes after start-up), keeps the next 16 weeks given out in the roster's order. On its
  first pass, coming weeks already set to someone the cycle wouldn't give are kept as exceptions, not reassigned. Check
  Administration › Brief rotation once after the upgrade.

**Changed**
- **Administration is laid out afresh**: a rail of seven groups, a settings search (in the rail, and in Ctrl+K for
  administrators), one save bar per page that asks before leaving unsaved changes, and an Overview that shows what
  needs you, the system's health and recent changes. Lists open beside an inspector (Teams, Sources, Card rules, API
  access, Detection rules, Opening metrics, Scorecard tags, Query templates, Organization settings, Access &
  distribution, Server & secrets, Diagnostics).
- **Per-team overrides** on Teams & SLA: a team can have its own SLA per priority, reminder time, digest and
  escalation; the rest follows the defaults.
- **Brief rotation**: the coming weeks as a strip of people by weeks; a week given by hand is an exception that the
  cycle leaves be until it's put back; someone can join or leave from a week set ahead.
- **Holidays** import from a CSV list (a date and a name a row) as well as an .ics calendar.
- **Email templates** insert values where the cursor is, suggest them after `{{`, and check the draft as it's typed.
- **Starter sources** have their own item at the top of Sources.

### v1.19.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations, no new settings, and no new outbound hosts.

**Fixes**
- **Add a bullet** takes you into the bullet it added, so typing goes there. Before, focus stayed on the button, and
  each space typed pressed it again.
- **A closed action reads as closed in Present mode.** On the slide, an action raised by hand shows its status, and its
  due date only while it's open. In the presenter's rail, a closed action shows its status instead of its due date
  and assignee controls.

### v1.19.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds eight migrations: `ApiTokenLimits` (two columns on
`ApiTokens`: the addresses a token may call from and the teams it's held to), `AiDraftRoute` (two on `AiDrafts`: the
ceiling a draft was sent under and whether its provider was on our network), `WebhookCeiling` (five on `Webhooks`: a
hook's own ceiling, what it does above it, its format and teams, and a mark that its ceiling was carried over for
review), `AddAiDraftCheckCounts` (four counts on `AiDrafts` from the checks each draft passed through),
`FlashAlerts` (a flash's article and reason on `BriefSends`; `BriefId` on `BriefSends` and `BriefCorrections` becomes
nullable), `ArticleConfidence` (three columns on `Articles`: the confidence level, its "based on" line and that line's
marking), `ActionDueAfresh` (a column on `Actions`: when an action's due date last moved or it was reopened) and
`BriefEditionsWithNothing` (two columns on `Briefs`: whether each edition had nothing in it when the brief went). None
of the earlier ones change. On a DbaApplies install, the DBA applies them first.

**Before upgrading**
- **Upgrade-Tide installs IIS Application Initialization** (`Web-AppInit`) and turns on the application's
  `preloadEnabled`, so the background jobs start after a reboot or recycle without waiting for a request. It also
  registers the `TIDE` source in the Application event log for security events. Both need the elevated session the
  upgrade already runs in; `Verify-Install.ps1` now fails without them.
- **No new outbound hosts.** A local model server, if you set one up, is a host of your own; a Teams Workflows or
  Slack webhook address is one you choose, as any webhook's is.
- **Move the Azure OpenAI settings** to `Ai:Providers:Azure` (below) before the next release.

**New settings** ([configuration](operations/configuration.md))
- **AI providers.** `Ai:Endpoint` and `Ai:Deployment` are now `Ai:Providers:Azure:Endpoint` and
  `Ai:Providers:Azure:Deployment`. The old keys are still read for this release where the new ones are blank, and
  **Diagnostics** says to move them. Azure's key may stay as it is: a key saved in **Administration › Secrets**, or
  `Ai__ApiKey`, is still read (`Ai:Providers:Azure:ApiKey` wins when set). `Ai:Provider` now names the preferred
  provider (`AzureOpenAI` or `Local`); with it blank, nothing is sent, as before.
- **A local model** (`Ai:Providers:Local:BaseUrl`, `Model`, an optional `ApiKey`, `Name`, `OnOurNetwork` (`false`) and
  `InternalHosts`) points TIDE at an OpenAI-compatible server of your own: Ollama, vLLM, llama.cpp or LM Studio
  ([integrations](operations/integrations.md#a-local-model-server)). It's never reached through `Intake:Proxy`.
- **A ceiling per provider.** `Ai:Providers:Azure:MaxTlp` and `Ai:Providers:Local:MaxTlp` lower `Ai:MaxTlp` for one
  provider; they never raise it. `Ai:MaxTlp` `Red` is read as `AmberStrict`.
- **Flashes.** `Distribution:TeamUrgentRecipients` and `Distribution:PublicUrgentRecipients` (`[]`): who else gets
  each edition's flashes, set on **Access & distribution**.
- **Confidence.** `Intake:ConfidenceByGrade` (set on Sources), and the level names and descriptions,
  `Confidence:Labels` and `Confidence:{Low,Moderate,High}Description` (set in **Organization settings**). Until saved,
  ICD 203's words hold.
- **Security events.** `SecurityEvents:EventLogSource` (`TIDE`). With `Telemetry:OtlpEndpoint` set, TIDE's own
  counters (meter `Tide`: emails sent and failed, poll and webhook failures, job durations, token sign-ins) are exported
  too.

**Changes**
- **AMBER+STRICT goes only to a provider on our network.** An install with `Ai:MaxTlp` `AmberStrict` and Azure OpenAI
  now sends Azure AMBER at most: AMBER+STRICT drafts are refused there with a note to copy a prompt, and
  **Diagnostics** says so. A local model takes AMBER+STRICT only with `OnOurNetwork` on and its host loopback or in
  `InternalHosts`. Diagnostics shows a *Local model host* line, checked every 5 minutes.
- **Article drafts are held to the team edition's ceiling too**, as report assessments already were. **An install
  with a GREEN team edition can no longer draft AMBER articles**, whatever `Ai:MaxTlp` says, and *Copy a prompt* is
  refused too. Raise the team edition's ceiling to have them back. A TLP marking written in pasted or fetched text
  raises what the draft is sent at, each paste has a TLP picker of its own, and TLP:RED is never sent to a model.
- **AI quality** (Intelligence, administrators): how many suggestions analysts accept and what the checks caught, by
  provider, model and prompt version, with a CSV. The draft prompt is now v4: it walks ATT&CK from reconnaissance and
  resource development, so techniques there are offered.
- **Flash alerts.** *Send as flash…* on a ready article sends it at once to each edition's list and urgent list, with
  the analyst's reason under "Why it's a flash". The flash is listed in Published, can be corrected, and goes on the
  next brief whose meeting hasn't been held, marked "First sent as a flash". Every preview, a flash's and the send
  dialog's, is now the copy readers get.
- **Confidence on the page.** An article carries Low, Moderate or High confidence with a "based on" line, suggested
  from its sources' grades. It shows on the slide, in both editions and in STIX, and the monthly report counts it.
- **Webhooks with their own ceiling.** Each webhook has a TLP ceiling (GREEN for new ones), posts an event above it
  without its content or not at all, can be limited to some teams' actions, and can post as a Microsoft Teams card or
  Slack blocks. **Existing webhooks keep the team edition's ceiling** and are marked for review on API access until
  saved.
- **API tokens.** A token expires (1 to 366 days; 90 proposed) and can be renewed; administrators are emailed 14 and 3
  days before a used token expires. A token can be limited to addresses and to teams: one held to teams works their
  actions with `actions:write` alone. `GET /api/v1/audit` (`audit:read`) reads the audit log for a SIEM.
- **Security events** go to the Windows Application log under `TIDE`, with fixed event ids, as well as the app's log.
- **CVE lookup.** Searching a CVE shows its facts (product, CVSS, EPSS, KEV listing, SSVC), the Our stack products
  "We run" that it names and the newest items "New in Triage". **Look up now** fetches one TIDE has no record of, and
  Sources says how many CVEs are stored and how many are due a check.
- **Releases** carry a signed CycloneDX SBOM beside the zip, and the repository has a `SECURITY.md` for reporting
  vulnerabilities. Deploy scripts are signed once there's a code-signing certificate; until then, unblock the zip as
  before.

**Fixes**
- **TLP and editions.** Raising only the team edition's ceiling no longer lifts the company-wide one unseen. AI
  suggestions from AMBER text go into the article at AMBER. A Detection gap action names only articles within its own
  marking. Our stack's notes stay off the meeting's product card and API tokens when the team edition is below AMBER.
  Attaching a report, or a stricter report joining a group being promoted, raises the article's TLP. A team send or
  flash a TLP slip covers can't be corrected, and a slip of a flash doesn't repeat its headline in the subject.
- **Saving over a colleague's change.** Saving a webhook, a closed action's outcome or the rotation's managers no
  longer undoes a newer change. Autosave keeps a bullet's marking when bullets are removed or swapped, and an autosave
  finishing after *Discard and leave* no longer makes the next article stale. **Adding a hunt query now changes the
  action**, so an edit form or list opened before it is refused as stale, and a sweep can't close "No hits" while a query is
  added.
- **Triage and CVE enrichment.** An item put back in New stays in New and isn't pruned at once, also after an undo.
  *Missed this week?* sees an article covering a KEV CVE named late in a long item. A CVE refresh isn't lost when a KEV
  poll stores its CVE first, and a KEV poll overlapping a refresh keeps every listing. Searching a CVE id lists only
  the items it counted; a host or process indicator is found. An outreach CVE's exploitation stays blank until its
  CVE.org record is read. A bundle that changes a source's filter or address takes effect at its next poll.
- **The brief, meeting and flashes.** Your own actions on the brief page keep the opening note, presenter and title
  slide line you haven't saved. A flash sent after the meeting goes on the next working day's brief, and one sent
  before the day's brief is started goes on that day's. Correcting a brief that carried a flash no longer lists its
  flash line as removed. *Back to ready* waits while the brief is being sent. A past day's cover is offered for
  whoever ran its meeting, and a rota week that isn't saved goes back to its presenter.
- **Actions, hunts and webhooks.** **An API token may close a sweep or hunt Done as NoHits when no hunt query is on
  record**, as the SOAR example does; its history names the token. A person still needs a query run with no hits.
  `action.overdue` no longer posts again after every edit, only when the due date moves or the action reopens. Raise
  action refuses a technique a rule now covers. A meeting note whose action was deleted can be raised again. AI
  suggestion counts are right when Adds are clicked quickly; a suggested bullet can be kept at the bullet limit.
- **Reports and timeliness.** **`Briefs.TeamHadNothing` and `PublicHadNothing` judge timeliness on what was due when
  the brief went**, for briefs sent from now on, so a later ceiling or marking change no longer rewrites a past day;
  older briefs are read from today's settings as before. A day isn't "not sent" when a marking raised later emptied
  the other edition. The period report leaves out retired metric groups and no longer counts days before a metric
  existed, or today before its meeting, as missing.
- **Today and navigation.** Today left open overnight moves to the new day, and *Go to*'s "Present today's brief"
  opens today's after midnight. The Escalated card counts every escalated action and opens the ones it counts. A
  rotation decision heard while Today saves shows when the save is done. Similar articles says "Briefed" only for a
  presented or sent brief. A guide's step shows as soon as its page settles. *Try again* on the reconnect dialog
  offers Reload when the server has restarted. Action links among plain text are underlined.
- **Operations.** API access no longer calls a token issued or renewed in the last 30 days unused, nor does
  Diagnostics. Diagnostics' *Data & retention* shows the retention in force, the audit log and removed files
  included. A failed weekly stored-files check is tried again in 15 minutes. Security-event failure counts still in
  their minute are written when TIDE stops. Search no longer errors when a matching article is deleted mid-search.

### v1.18.2

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration, `MetricNoteByPerson` (a column on
`MetricValues` saying a person wrote the note, so a file read again keeps it). None of the earlier ones change. On a
DbaApplies install, the DBA applies it first.

No new settings, and no new outbound hosts.

**Changes**
- **Raising an edition's ceiling asks again** about the outside addresses on its list, naming them and the new
  marking, before it's saved ([configuration](operations/configuration.md#distribution)).
- **The `action.overdue` webhook** also posts for an action reopened or moved past its due date, not only one whose due
  date just passed. **`brief.sent`** posts once for a send the relay took a few seconds over.
- **Diagnostics says when a job's mail or posts were refused.** A reminder scan whose emails the relay refused, and a
  webhook whose receiver refuses its posts, show as failing, not as sent. A removed file whose bytes can't be deleted
  isn't marked purged; the next day's run tries it again. The *setspn* fix names the computer account in the server's
  domain, not `IIS APPPOOL`.
- **A weekly digest missed on its day** (TIDE down or standing by) goes at the next poll that week.
- **CVE enrichment:** a failed run or a refresh by hand no longer delays the next scheduled run (`Cve:LastRun`), and a
  KEV item counts as KEV-listed at once.

**Fixes**
- **Access.** A Visitor seated in a meeting can't read the open action through the API, or read anything through a
  seat they present from. A presenter whose access is cut mid-meeting stops presenting. A reviewer an article is
  handed to can't approve it while writing it. The send log shows a send's recipients only to analysts.
- **Saving over a colleague's change.** Saving Access's lists and ceilings, SLA targets, a card rule, a hunt query or a
  template's CC no longer puts back or erases a colleague's newer change; a hunt query changed since you opened it is
  refused. Raising the same meeting note or Coverage gap from two places at once makes one action.
- **Screens that showed an older read.** Pages and filters changed quickly (Actions, Reports, the article editor and
  others) show the one chosen last, not a slower earlier one.
- **Data.** Raising *Feed items kept* no longer brings pruned items back into Triage. Restoring a deleted action brings
  its purged files back as removed. An edit saved while search rebuilds is no longer missing from search. Two sources
  listing the same new link no longer fail a poll.
- **The meeting and the brief.** Skipping the open actions stays skipped once the meeting starts; ending from the
  company-wide edition offers to carry the team-only articles not discussed; sending the other edition while a
  colleague's send is out goes without asking again; an action due on a weekend or holiday groups as *This week*.
- **Audit log search** ignores case for accented and non-Latin letters too.

### v1.18.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration, `CveSsvcExploitation` (two nullable
columns on `CveRecords`: CISA's SSVC exploitation and when it was last checked). None of the earlier ones change. On a
DbaApplies install, the DBA applies it first.

**Before upgrading**
- **A new outbound host: `cveawg.mitre.org`** (HTTPS), for CVE enrichment. Allow it through the proxy or firewall where
  outbound traffic is restricted, as for the NVD and FIRST. Without it the new step stops for the run and says so on
  Sources; KEV, EPSS and the NVD carry on.

**New settings**
- `Cve:CveOrgUrl` (`https://cveawg.mitre.org/api/cve`), the CVE record API, and `Cve:MaxSsvcPerRun` (`100`), how many
  CVEs a run looks up there ([configuration](operations/configuration.md#cve-enrichment)). Upgrade-Tide lists them to
  add to `appsettings.Production.json` at the values in use; nothing changes until you edit them.

**New**
- **A block for each CVE in outreach templates.** `{{#cve}}…{{else}}…{{/cve}}` repeats for each of the article's CVEs,
  with its CVSS, EPSS and percentile, KEV status, known exploitation, exploit maturity, product and description
  ([Outreach](workflows/actions-and-hunting.md#outreach)). *Insert placeholder* offers it with a starting layout.
  `{{cve.exploited}}` counts CISA's KEV list, CISA's SSVC "active" and the article's *Actively exploited* tag; a public
  proof of concept reads "Not seen in the wild yet", not "No known exploitation".
- **CISA's SSVC from CVE.org.** CVE enrichment gains a fourth step, reading each CVE's record on CVE.org weekly for the
  exploitation CISA assessed (`{{cve.maturity}}`). A reserved or mistyped CVE is marked checked; any other failure stops
  the step for that run. Enrichment has to be on, and have run since the upgrade, before EPSS, KEV or SSVC values
  appear in a template.

**Changes**
- **EPSS never reads as certain.** Everywhere TIDE shows an EPSS score (outreach, the AI draft prompt, the KEV
  round-up, CVE notices, the CVE chip and the triage rail) it's one decimal place, ">99.9%" above 99.9% and "<0.1%"
  below 0.05%. A score of 0.99999 showed as "100%", and the chip and triage rail rounded to whole percents. The chip's
  percentile reads "99th percentile".

### v1.18.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations and no new settings.

**Checked at upgrade** (neither stops it)
- **Kerberos.** Upgrade-Tide's preflight and Verify-Install check each host name's `HTTP/<host>` SPN on the account
  that decrypts the site's tickets (the computer account with IIS's defaults). One that's missing, on another account
  or on two accounts means people sign in with NTLM without noticing; the warning gives the `setspn` command that fixes
  it. [INSTALL.md](INSTALL.md) now covers Kerberos with the app pool's account, for a load-balanced farm.
- **The database connection.** Upgrade-Tide and Verify-Install time a new connection to SQL Server. With TCP/IP off
  there, each new connection waits 2–4 s for TCP to be refused before falling back to Named Pipes: page stalls, a slow
  start and a long tail under load. Verify-Install fails on one over a second. TCP/IP is now a listed prerequisite.

**New**
- **Diagnostics shows whether people sign in with Kerberos or NTLM:** *Your sign-in* and *Everyone's sign-ins* since
  the app started, with the host names used, Attention when anyone used NTLM with the `setspn` command for this
  server, and a *Windows sign-in* card beside Connections.
- **A pasted AI answer that isn't valid JSON says where and why,** in an article's *Draft from the sources*, a report's
  *Draft an assessment* and the title slide line: the line and column, the reason in plain words, the line with the
  spot marked, and *Show where* to select it in the box. When TIDE can be sure of the fix, a button applies it: *Fix
  the quotes* (quote marks written raw inside a text), *Fix the escaping* (raw line breaks, tabs, or backslashes such
  as a Windows path) or *Straighten the quotes* (curly quote marks round a name or text). The copied prompt asks for
  `\"` and `\n` inside strings, and for the JSON alone; comments and trailing commas are accepted.
- **ATT&CK Enterprise v20.1.** Nine techniques were added and none removed. Among them are AI Result Poisoning
  (T1608.007), Impair Autonomous Defenses (T1685.007), Anti-Automation Evasion (T1696), Steal Application Specific
  Passwords (T1697), Indirect and Direct Prompt Injection (T1698, T1699) and AI-Enabled Exfiltration (T1700).

**Changes**
- **The sidebar's Triage count is much cheaper.** At volume it was most of SQL Server's CPU, reading every feed item
  of every source on every page for every analyst. It now seeks an index and is cached for 30 s (triage, pruning and
  ageing still refresh it at once); on the test server throughput went from 15 to about 50 requests a second.

**Fixes**
- **Upgrade-Tide could fail on a pool that runs as a gMSA or domain account.** It couldn't resolve the account, so
  every upgrade left the kept deploy folder readable by Administrators and SYSTEM only. The Updates page then lost
  sight of the script.
- **Upgrade-Tide exits 0 after a successful upgrade.** It ended with robocopy's 3, so a scheduled task or pipeline
  read a successful upgrade as failed. It also exits 0 after `-WhatIf`.
- **Search no longer lists an article twice while the search index is being rebuilt.** The count is right too.

### v1.17.3

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations.

**New**
- **The meeting can go through the other open actions.** After *Actions that need review*, every other open action, ten
  to a slide, soonest due first. The presenter marks each *Reviewed* (it counts as an update), adds an update, or changes
  its status or due date. Off until set in Organization settings: *Go through the other open actions*, at every meeting or
  on chosen days (`Org:OpenActionsReview`). The presenter can skip it for one meeting from the rail.

**Changes**
- **An external team's action comes to the meeting once it's overdue.** *Actions that need review* no longer lists one
  that is only quiet or escalated.
- **The context rail slides in and out at every width.** Docked beside the page on wide screens, it now moves as it does
  over the page.

**Fixes**
- **Present mode's page turns no longer snap.** On a slide long enough to scroll, the page turning keeps its size, so
  what's on it doesn't jump as the turn starts or ends.

### v1.17.2

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations.

**Fixes**
- **Present mode turns the page back.** Going back a slide turns the page in as going on turns it away, instead of the
  slide going blank and blinking in.
- **The brackets no longer flash the scroll bar.** The corners that close in on a hovered or focused row or card, a card
  landing and a Copy button that copied now close in by their offset, so they never make the page wider for a moment.

### v1.17.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations.

**Changes**
- **Shortlisted puts what we run first.** Items that name a product on Our stack come first, under *Matches what we
  run*, and the rest follow under one *Everything else*, as on New. Before v1.17.0, Shortlisted kept time order and
  drew an *Everything else* heading after each item we run; v1.17.0 drew no headings there at all.

### v1.17.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds three migrations, in this order: `ForYouNotices` (a
`Notices` table for the For you bell), `ActionLaneRank` (a `LaneRank` column on `Actions`, the board's own order) and
`HotScanIndexes` (the `FeedItems` status index also holds `SourceId`, and `Actions` gets a filtered index on
`ClosedDate`). None of the earlier ones change. On a DbaApplies install, the DBA applies them first. No settings are
added or renamed, and the deploy scripts are unchanged.

**Behaves differently**
- **More cloud addresses are refused.** Feeds, article fetches, enrichment and webhooks always refuse a cloud
  platform's metadata or host service outside the link-local range (168.63.129.16, 100.100.100.200, 192.0.0.192,
  `fd00:ec2::254`, `fd20:ce::254`), whether or not private networks are allowed. `192.0.0.0/24` and `192.88.99.0/24`
  are refused as reserved, `198.18.0.0/15` counts as private, and a Teredo address is judged as the IPv4 address it
  carries.
- **The AI provider's redirects aren't followed.** A 3xx answer from `Ai:Endpoint` is reported as an error
  (*The AI provider answered HTTP 302.*), so the key and the article text go only to the configured endpoint.
- **The antiforgery cookie is marked Secure over HTTPS.** Behind a proxy that ends TLS and forwards plain HTTP without
  forwarded headers, the request doesn't look like HTTPS, so the cookie stays as it was.
- **A setting that can't be read no longer stops the site.** If a `Files` or `Audit` value in appsettings won't bind,
  the removed-file purge and the audit archive log an error, count as off and read it again at their next 15-minute
  poll. The activity file skips its write and tries again in 30 seconds.
- **Configuration bundles carry the review rule** (it shows on Setting sources) and a turned-off query template. The
  import preview warns when a bundle turns review off or loosens it, and a bundle with one scorecard tag key under
  two categories imports.
- **The API.** `GET /metrics` with no `to` ends on the current brief day, as `?to=today` does. `POST /metrics` without
  a note keeps the day's saved note. A status `PATCH` that leaves an action open keeps its note on the history line,
  and one to the status the action already has, with no note, changes nothing. A proposed address that's too long
  once encoded is refused with a reason, and no source is made for it.
- **Emails.** `{{` typed into an action's title, description or ticket link stays as typed in reminder and digest
  emails instead of being filled in. The digest says how a cancelled or not-applicable action closed, and the
  escalation ladder no longer emails a retired external team.
- **Intake.** A feed whose links are relative (or an RSS `<link/>` left empty) no longer loses its items. A CVE id is
  taken only with ASCII digits, and a KEV entry only when its `cveID` is wholly one. The daily feed-item prune
  finishes however large the backlog is, and with intake off a pass no longer records a *Polling the sources* run.
- **Notices are kept for 30 days once seen**, and 90 unseen. The reminder job's daily prune removes older ones. Like
  reminder marks, they're per-person bookkeeping and aren't audited.

**New**
- **Motion and depth.** Live data moves like an instrument: corner brackets on hover, press and focus, a scan pass
  on new and changed rows, rolling counts, a scan bar instead of a spinner for slow actions and pages, and charts
  that sweep in once. Dialogs, menus and pickers unfold, the context rail lays on like a sheet, and toasts slip in.
  The brief reads like paper: serif brief and slide titles, a *READY* stamp and a page turn in Present mode. *Promote
  and keep triaging* sends the row into the sidebar's Articles count. Surfaces are raised with elevation, and numbers
  are monospace. With reduced motion set in the system, nothing moves: changes fade instead.
- **Drag cards on the board.** A card lifts, follows the pointer and settles where it's let go; Esc cancels and touch
  drags after a hold. Each lane keeps the team's own order, for everyone. *Sort* (each person's choice) switches the
  board to due date or priority.
- **The For you bell.** In the top bar, for anyone who can work on actions or articles: a count and a panel of what's
  addressed to them (an article handed to them, a review asked, an action assigned or handed to their team, a
  rotation swap or cover asked or decided), and a toast as one arrives. *My notifications* › *In TIDE* turns the toast
  off; the bell stays. Readers and visitors don't get one.
- **`/` goes to the page's search box**, or the top bar's on a page without one. Help lists every page's keyboard
  shortcuts.
- **Search with no match says what to try**, and for someone who triages, how many new Triage items have the words,
  with *Look in Triage*.

**Changes**
- **A brief is held while a send of it is out or unconfirmed.** Its articles, the day's numbers, its presenter, title
  slide line and team note can't change, and Triage's *Undo* of a promote into it is refused.
- **Triage**: *Undo* pressed while another step is saving waits and runs; a promote that never finished can be tried
  again or put back; `O` or `Enter` straight after `J` opens the right item; *Poll now*, a new source's first poll and
  a deleted draft update open Triage pages and the sidebar count; *Since last brief* follows a meeting held after the
  page opened; an address and its punycode form are one item; filtered to nothing, it says the filters hide items
  rather than *Inbox zero*; and `at=` links, *Likely used* and a cancelled promote form behave on reload.
- **Briefs and meetings**: ending a meeting no longer carries articles onto a brief already held; undoing a removal
  from a presented brief keeps its tick; a presented article stays Presented when an older editor tries to set it back;
  a report removed from an article goes back to Triage; a past day's brief keeps its tab and edition in the address;
  and Present's *Go to today's brief* opens the current brief day.
- **Actions**: a colleague's change no longer moves the selection on the list or acts through a dialog left open on
  another action; an open edit still saves after your own status move, *Take* or hunt result; *Edit* chosen again keeps
  unsaved edits; hand-offs refused because a colleague got there first say so and leave the writer as it was; the
  layout switch keeps another tab's default; and the escalation ladder's reminders can be turned off when it's the only
  reminder.
- **Rotation**: filling empty weeks keeps who presented held days and carries on after a taken-out analyst; the
  calendar shows who presents on the last week's days after the month ends; and a decided or withdrawn request reads
  right in the bell.
- **Administration**: retiring a team keeps the stack products it owns, and retiring a source whose old items were
  pruned retires it; saving one section on Sources keeps unsaved edits in the others, and a profile's *Watch* or
  *Retire* keeps what's typed in its form; *Move up* and *Move down* on Scorecard and Metrics pass a hidden retired
  item; a source with a corrected address or resumed polling polls on its own schedule, not the failure backoff;
  holidays added by hand are held to 2000 to 2100, and imported names keep non-Latin letters and emoji whole.
- **Search, reports and metrics**: Search keeps each section's page in the address; *Add an existing article* adds
  only what the typed words find; indicator lookup counts every article; the month under way counts its next brief
  day; a note on an imported metric value keeps the import; Trends starts a new period kind at its own range; a
  scorecard tag named *None* or imported with capitals filters correctly; a STIX object keeps one created time; and
  year-9999 dates no longer crash pages and CSVs.
- **Faster on large sites.** The sidebar's new-item count (every navigation), Triage's tab tally, Workload and the
  team digest read indexes instead of whole tables, and the article editor's *Similar articles* seeks by address hash.
  On SQLite with 48,000 feed items, the count went from about 95 ms to 1.2 ms and the tally from 470 ms to 14 ms.
- **The dark theme stays** when Actions or a library page puts its address right.

### v1.16.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations.

**New**
- **`Upgrade-Tide.ps1 -KeepAllUpgradeBackups`** keeps every earlier upgrade's backups: the run deletes none of the
  older `<database>-preupgrade-<time>.bak` files or `tide-upgrade-backups\<time>` folders, and says so. It does what
  `-KeepUpgradeBackups 0` did in v1.16.0, which still works. Given with `-KeepUpgradeBackups` set to another number,
  the script stops before changing anything.
- **Saved queries offer their placeholders as you write.** In the Library's saved query form and *Save for the team* on
  an action, typing `{{` lists `{{days}}`, `{{values}}` and each `{{values:<kind>}}`, and an *Insert placeholder* menu
  puts one in at the cursor.

**Changes**
- **The placeholder list opens at the cursor.** Typing `{{` in an outreach template or a saved query opens the list just
  under what you're typing, or over it near the bottom of the screen, not under the whole box.
- **An inserted placeholder flashes.** *Insert placeholder* brings what it put in into view and marks it briefly, so
  it's easy to find. With reduced motion, the mark shows and goes without fading.
- **American spelling** in the text people read: organization, license, behavioral, color.

### v1.16.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds fourteen migrations, in this order:
`ActionCreatedAtIndex`, `ActionClosedAtIndex`, `WebhookCursors`, `DetectionRuleCaller`, `ArticleUrlHashes`,
`ArticleWriter`, `ReportAssessments`, `MeetingNoteFollowUps`, `IndicatorKeys`, `AiDraftKinds`, `ArticleSearch`,
`SystemStatsAndBackupRuns`, `SavedViewPages` and `StoredFileBytesPurged`. None of the earlier ones change. On a
DbaApplies install, the DBA applies them first: the bundle now carries `deploy\sql\tide-schema-sqlserver.sql`, an
idempotent script of every migration, so `Install-Database.ps1 -SchemaMode DbaApplies -ApplySchema` works.

**Behaves differently**
- **Webhooks refuse loopback and link-local addresses**, including the cloud metadata address 169.254.169.254, as feeds
  already did. Private networks stay allowed (`Webhooks:AllowPrivateNetworks`, on by default), so internal receivers
  keep working. Redirects aren't followed. A webhook run stops after 5 minutes and resumes where it stopped.
- **`{{article.cves}}` in an outreach template gives the CVE numbers only**, one a line. Its KEV and EPSS notes moved
  to the new `{{article.cves-detailed}}`. Saved templates that use it send shorter emails.
- **The theme follows the system** for anyone who hasn't chosen one. A light or dark choice already saved stays.
- **Settings forms save only what you changed**, and refuse the save if another administrator changed the same setting
  since the page loaded.
- **A failed upgrade always rolls back**, and never starts the old build on a schema it doesn't know. The restore
  drill drops only its own scratch databases.
- **An escalation email that went isn't sent again** if its run dies part way. The daily prune clears old reminder
  and escalation marks.

**After upgrading**
- **Two fills run in the background.** *Keying stored indicators* (event 7109) and *Search index* (event 7110) work
  through existing rows after start-up. Search and indicator lookups give the same answers while they run; they're
  only slower until the fills finish. Diagnostics shows both under Background jobs.
- **Re-run `deploy\sql\02-Grant-Backup.sql`**, so `Backup-Tide.ps1` can record each run in the new `dbo.BackupRuns`
  table. Until you do, backups still work and only warn that they couldn't record the run.
- **The upgrade asks before stopping a busy site.** If people are using TIDE, `Upgrade-Tide.ps1` asks
  *People are using TIDE. Back up and deploy anyway? (y/N)*. Each build ships `migrations-sqlserver.txt` for rollback.
- **Upgrades prune their own backups.** After a successful upgrade the newest three upgrades' backups are kept
  (`-KeepUpgradeBackups`, `0` keeps everything); see [Upgrading with Upgrade-Tide.ps1](#upgrading-with-upgrade-tideps1).

**New, and off until you turn it on**
- **Audit log archive.** With `Audit:RetentionDays` set (365 or more), each whole month older than that is written to a
  gzipped file with a SHA-256 manifest under the file store, read back, and only then deleted from the database.
- **Purging removed files' bytes.** With `Files:PurgeRemovedAfterDays` set (30 or more), a daily job (event 7114) deletes
  the bytes of files removed that long ago. The row and its hash stay, and backups still hold the bytes; the file
  shows *Bytes purged* instead of *Restore*.
- **A stale-backup warning.** With `Backup:StaleAfterHours` set, `/health/jobs` reports Degraded when the newest backup
  is older than that (event 7205).
- **Metrics to your own monitoring.** `Telemetry:OtlpEndpoint` sends request, Kestrel and runtime metrics over OTLP
  (`Telemetry:Protocol`, `Telemetry:Headers`, a secret). Traces only with `Telemetry:Traces`, sampled
  (`Telemetry:TraceSampleRatio`, 0.05) and without query strings. Nothing is sent unless the endpoint is set.
- **A key ring another server can read.** `DataProtection:CertificateThumbprint` protects new keys with that
  certificate (`DataProtection:PreviousThumbprints` keeps old ones readable), for a warm standby
  ([operations](operations/backup-and-recovery.md)). Diagnostics says how keys are protected and warns 30 days before
  the certificate expires. Keys made before the switch stay machine-bound until they expire.

**New**
- **Diagnostics › Performance**: requests, page events and database commands, with medians, 95th percentiles and the
  slowest. Slow SQL (over 500 ms, event 7201) and slow page events (over 1 s, event 7202) are logged. Nothing leaves
  the server.
- **Diagnostics › Data & retention**: the largest tables, files by folder, growth over 30 and 90 days, free disk, the
  last backups and the retention settings. `/health/jobs` reports Degraded under 10% free disk (event 7203).
- **A weekly stored-file check** (event 7112) compares files on disk with their rows and samples their hashes. It
  reports; it never deletes.
- **`Tide.Web.dll --verify-database`** says whether a build can run on a database (migrations both ways, a page of each
  core table). The restore drill runs it as its *app* check.
- **Each 15-minute log backup also copies new files**, so files and the database are both recoverable to within 15
  minutes.
- **How long the meeting takes** (Administration › Organization, 5 to 180 minutes, 30 by default). Present mode's clock
  shows time against it.
- **AI drafting of report assessments** respects the page's marking. The report's numbers are AMBER, so at the default
  `Ai:MaxTlp` (GREEN) drafting is off and says why. Raise it to AMBER to allow it. With no provider set, *Copy a prompt*
  and paste the answer back.

**For people using TIDE**
- **Outreach templates** can list an article's other links (`{{article.other-links}}`) and its CVE links
  (`{{article.cve-links}}`). A placeholder ending in `?` is left out when there's nothing to fill, `{{name|text}}`
  gives text for an empty one, and `{{#name}} … {{else}} … {{/name}}` keeps or drops a section. The template form has
  an *Insert placeholder* menu, offers names as `{{` is typed, checks as you write and previews the draft on an
  action. A starter nobody has edited offers its newer version (*Use it*).
- **Triage**: promote and keep going (`Shift+Enter`, with *Undo*), choose several items to decide together, a KEV
  round-up, and saved views. Dismissing a group asks the reason, and a single dismiss or shortlist can be undone.
- **Articles**: *Mine* (what you're writing) and *By…*, saved views, drafts in progress on Today, and *Hand to…* a
  colleague. Editor keys: `G` then a letter, `N` for the next gap, `Ctrl+Shift+Enter` to mark ready.
- **Ctrl+K runs the page's commands** (`>` lists only those). **Actions** can be changed several at once.
- **Report assessments are saved** for their period, with a TLP and who edited them. Trends and Reports say what moved.
- **Meetings**: send both editions at once, meeting notes become actions, an ended meeting shows a recap, and who ran
  a meeting is kept.
- **Accessibility**: every page passes an automated WCAG A/AA scan, click targets are at least 24px, and screen
  readers hear the labels shown on screen.

**Changes**
- **Faster on large sites.** Indicator lookups, text search, Triage's *already covered*, reminders, the digest,
  webhooks, detection-rule sync, Trends and the action lists read only the rows they need. Each article's searched
  text lives in one `ArticleSearch` row, rebuilt within about 10 seconds of a save. Answers and their order are
  unchanged.
- **Job event ids run 7101 to 7114**; performance and health warnings use 7201 to 7205.
- **Dependencies**: System.DirectoryServices.AccountManagement 11.0.0, System.Security.Cryptography.Pkcs 11.0.0, and
  EF Core and its tool pinned together.

### v1.15.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration, `SourceUserAgent` (two columns on
`Sources`: each source's user agent choice, which starts as *the global setting*, and its custom string). None of the
earlier ones change. On a DbaApplies install, the DBA applies it first.

**Changes**
- **The user agent names the release.** Outbound requests (feeds, reading articles, CVE and KEV data, adversaries, the
  update check, the assistant's fetches) now send `TIDE/<release> (+https://github.com/jashley92/Tide)`, such as
  `TIDE/1.15.0`, instead of `TIDE/1.0`. A development build sends `TIDE/dev+<commit>`. Webhooks are unchanged.
- **NVD is given longer, and a second and third try.** NVD requests have their own time limit, `Cve:NvdTimeoutSeconds`
  (60, held to 10 to 180), instead of the feeds' `Intake:TimeoutSeconds`. One that times out or is answered 5xx or 429
  is tried again after 10 s and 30 s (or NVD's `Retry-After`, up to 2 minutes) before the run stops asking NVD. The
  CVE refresh now runs beside the feed polling rather than holding it up; Diagnostics shows it running (since when),
  and the Sources card says "Refreshing now". It's called hung only past the longest a run can take on its settings.

**New**
- **User agent settings** (Administration › Sources, the *User agent* card): TIDE's own (the default), a current
  desktop browser (a recent Chrome on Windows, refreshed with TIDE's releases), or a custom string (printable ASCII,
  at most 256 characters). Settings `Intake:UserAgent` (`Tide`, `Browser` or `Custom`) and `Intake:CustomUserAgent`.
  A change applies to the next request and is audited.
- **Per source.** A source's form can override the global choice for that source: the global setting (the default
  for every existing source), TIDE's own, the browser, or custom. It's sent when the feed is pulled and when its
  articles are read in triage, and travels in configuration bundles.

**Fixes**
- **Editing a source brings its form into view.** *Edit* on a source in Administration › Sources scrolls to the form
  and puts the cursor in its name, rather than leaving the form above the fold. The sources table scrolls within
  itself on a narrow window instead of widening the page.
- **A guide step's ring follows its control.** A step of a page's guide rings the control it names at the size it
  ends up, so a heading that shrinks to fit no longer leaves the ring on a sliver of it.

### v1.14.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration, `BriefExcuses` (a new, empty table of
brief days excused as late). None of the earlier ones change. On a DbaApplies install, the DBA applies it first, as for
any release that carries one.

**New**
- **A Manager role.** Map an AD group to it on Role mappings (Administration › Access & distribution), as for Viewer
  and Visitor, or name it in `RoleMapping:Groups:Manager` before the first start. A Manager reads what a Viewer reads,
  sees every analyst's brief timeliness, and can mark a day *proactively notified of late*, with a reason, so it
  doesn't count against the analyst. Administrators can too. In development, `?roles=Manager` signs in as one.
- **Brief timeliness.** Each business day's brief owner (the rotation's analyst, or whoever the day was handed or
  covered to) is due to have both editions sent by **11:30** and, where posting to SharePoint is required, the copy
  confirmed posted by **12:00**, in the organization's time zone. Holidays don't count; test copies don't count.
  Every brief already sent is judged from the send log and the SharePoint records, so the history is there after the
  upgrade. An analyst sees only their own days; Managers and administrators see everyone's.
- **Reports has tabs**: Monthly report, Team commitments and Brief timeliness, each at the address it had
  (`/reports`, `/reports/teams`) or its own (`/reports/timeliness`, with a CSV). They replace the Team commitments
  link in the report's subtitle. Reports is now in the sidebar for Managers too.
- **Team commitments by person.** *By person* beside a team splits its actions by who held each on its due date, from
  the actions' history (a hand-off before the due date moves it). Managers and administrators see everyone's lines;
  anyone else who reads actions sees only their own. Team lines are unchanged.
- **Add an article from a story.** A story's page has *New article on this story*, which starts a draft on the story
  with the CVEs, scorecard tags and products we run that its articles at or below the new article's TLP name (never
  threat actors or techniques, and never what only a more restricted article says), and *Add an existing article*, a
  search over the articles not on the story. Analysts only; a new article isn't put on a brief by itself.

**New settings**
- `Org:SentBy` (`11:30`) and `Org:PostedBy` (`12:00`), on **Organization settings**. Changing either judges every
  day by the new time, past days too: nothing about a day's timeliness is stored but an excuse.

**Changes**
- **What's new catches up.** Someone who has never seen *What's new* now gets every release's highlights for their
  role since the version this server ran before the upgrade, newest first, rather than only the newest. TIDE records
  the version it runs in its settings (`App:Version`, and `App:UpgradedFrom`, the one before it) from this release on;
  a server upgraded from v1.13.0 or earlier, which didn't record it, counts as coming from before v1.13.0, so people who
  never opened TIDE on v1.13.0 see its highlights as well as this release's. Someone who has seen some still gets every
  release after it. A new install, or a version not recorded, shows only the newest, and someone signing in for the
  first time still gets the tour instead.
- **Pages with a tip for this release:** a story's page (adding an article) and Reports (its tabs), on the first visit
  after the upgrade, as for v1.13.0's.

**Fixes**
- **Who attended shows once the meeting has been held.** A brief shows its attendance once its meeting has been held,
  while it runs, or once its day has gone; present mode's wrap-up and the presenter's rail follow the same rule, and a
  rehearsal shows none. Someone who joined only a meeting started ahead of its brief's day (which versions before
  v1.13.0 allowed) isn't counted as attending, on any page or by the rotation; their row is kept, never deleted, and a
  name added by hand is kept as typed. Sending a brief and its send panel use the same rule.
- **The rotation's "held" rule.** A meeting counts as held from the brief's own record, with attendance and notes taken
  as a sign only for a past day, so rows left by a meeting started early no longer fix today's presenter early or put a
  brief off the rota. A past day's brief off the rota names who presented it once that's recorded, else whom the brief
  names.
- **The action page's tip keeps clear of its buttons** (Take it and More), as other pages' tips do.
- **Arrow keys in rehearsal.** While a step of *Learn to present* has focus, the arrows, Home and End move the slides,
  as its first step says; Enter, Space, Escape and Tab stay the step's, and fields keep their keys.

### v1.13.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds seven migrations: `ActionStatusChangedAt` (which fills
when each action entered its status, from its close time, its latest status line or when it was raised),
`WhyItMattersKept` (five nullable columns on `Articles`, filled with nothing), `ActionRecommendationLine` (which
links each existing action to the recommended line its title matches on its article, once), `JobProcesses` (a table
of the TIDE processes running on the database, for the second-process alarm), `MeetingAttendeeAddedBy` (who added a
name to a meeting's attendance; empty for names already there), `StoryEditVersion` (an edit version on each story, so
a stale save is refused) and `BriefPresentedBy` (who actually presented a brief; empty for briefs already presented,
which keep showing the rotation's presenter). None of the earlier ones change. On a DbaApplies install, the DBA applies them first, as for any release that carries one.

Most pages are laid out afresh around one idea: what you select shows what TIDE already knows about it, in a column on
the right, so you leave the page less. Every route, key and name that worked before still works.

**Changes to check before upgrading**
- **A new screenshot starts at TLP:AMBER**, or the article's marking when that's higher, so pasting one never puts it
  into the company-wide edition. Lowering it is a marking change, saved with Save. Screenshots already added keep
  their markings.
- **The article editor saves itself** after a two-second pause in typing. It never saves a change to a TLP marking, or
  anything that would put a part into the company-wide edition (those wait for Save), never saves over a colleague's
  newer version, and never touches an article on a sent brief. The audit log keeps every save, each autosave marked
  *Autosaved*; the article's history shows one editing session as one entry.
- **The meeting's open-actions slide is now *Actions that need review*.** As well as overdue and escalated actions,
  it lists open actions nobody has updated for 2 business days (5 when Blocked). Updates by TIDE itself (the
  escalation ladder's, a skipped reminder's) don't count. The team email's "Still open from earlier briefs" is
  unchanged.
- **Raising and working actions in the meeting is the presenter's, from the presenter's rail.** Someone following,
  an analyst included, raises or works an action on the action pages.
- **STIX exports give indicators, vulnerabilities and attack patterns new ids.** Each id now includes the object's TLP
  marking (a UUIDv5 of `type|value|tlp`), so the same indicator exported at CLEAR and at AMBER is two objects, never
  two conflicting versions of one. A platform that imported earlier exports sees these objects once more under new ids
  on the first import after upgrading; retire the old ones there if it doesn't. From then on, the same object at the
  same TLP keeps its id across exports and re-imports merge as before. Report ids don't change.
- **An action's assignee is a member of its team, in the editor too.** The action editor offers only the team's
  members and the server refuses anyone else, as the meeting already did. An action raised from the meeting goes to
  whoever raises it only when they're on the team; otherwise it's the team's. Actions whose holder isn't on the team
  keep them, and editing such an action without changing the holder still saves. Moving an action to another team
  keeps its holder only if they're on that team, as before.
- **Take it is for a member of the action's team.** It's shown, and allowed, only to the team's members, everywhere
  it appears (the action page, the Actions list and board, a lookup's sweeps, Today, the meeting). An analyst who isn't
  on the team still works the action but no longer takes it on: add them to the team if they should. Actions they
  already hold stay theirs.
- **Today says *1 of 2 sent*** in its header, its step strip and the top bar's brief chip while one of the day's two
  editions has gone and the other hasn't. It says *Sent* once both have (or the one that went is the only one with
  anything in it).
- **Signed-in Viewers see TLP:RED and AMBER+STRICT titles on Today and Our stack**, as they already did elsewhere in
  the app (*Recently presented*, a product's articles and its rail). Readers and Visitors are unchanged, and nothing
  that leaves the app changes: the editions, emails, the SharePoint copy and exports keep their ceilings. Present
  mode's product card keeps the team edition's ceiling, as Visitors may share that screen.
- **An action is held only by a team member who can work actions.** Readers, Viewers and Visitors on a team stay
  members but aren't offered, or accepted, as an action's holder. Someone holding an action from before keeps it until
  it changes hands.
- **A closed action takes no new hunt query or indicator** (Reopen it first), and a threat hunt closes as *No hits*
  only once a query was kept, run and found nothing, whichever way it's closed. An external team's hunts are exempt.
- **Team names are unique**, ignoring case and spacing. Existing duplicates keep working; rename one of them.
- **A meeting starts on its brief's day.** On a weekend Today shows Monday's brief, and Present says when its meeting
  can start instead of starting it; a rehearsal still runs.
- **Everyone in a live meeting can add to who attended** (never a Visitor), and remove a name they added; the
  presenter can remove anyone, and after the meeting whoever presents can still correct the record. The brief says
  who actually presented ("Robin and Sam" when it changed hands).
- **Two people editing a story:** the second save is refused with a message, as for articles.
- **Text boxes have length limits**, and a paste over a limit is cut with a note rather than lost. The server takes
  messages up to 1 MB from a browser (was 256 KB).

**New settings** (all unchanged until set)
- `Org:ActionBesideSlide`: `false`. *In a meeting, an action opens beside the slide* (Organization settings). Turn it
  on after a rehearsal in the meeting room.
- `Org:StaleOpenDays` (`2`) and `Org:StaleBlockedDays` (`5`): business days, 1 to 30, an open or a blocked action may
  go without an update before *Actions that need review* lists it (Organization settings).
- `Intake:PulledBy`: `08:00`. From then on each working day, while polling is on, Today tells analysts how many feeds
  haven't been pulled since (Sources).
- `Onboarding:Enabled`: `true`. Set to `false`, TIDE no longer shows *What's new*, a page's tip or the first-sign-in
  tour by itself; Help still lists every release's notes.

**For everyone**
- **What's new.** The first time each person opens TIDE after this upgrade, a dialog lists what changed for their
  role, once. **See all changes**, and **Help and what's new** in the account menu, open Help with each release's
  highlights for that role (and, for administrators, the full notes). Never in present mode, and never for a Reader
  or a Visitor. Then each page that changed shows a tip on the first visit to it, until **Got it**; Help's **Show tips
  again** brings them back. Someone signing in for the first time gets a short tour for their role instead, which
  Help's **Take the tour** starts again.
- **Every page.** A **context rail** on the right of Today, Triage, the article editor, Actions, an action, Search,
  Our stack, the Library and Adversaries shows what TIDE knows about what's selected. It's open beside the page on a
  window 1500px or wider; below that, **Context** in the top bar opens it over the page. `]` shows or hides it. A
  **brief chip** in the top bar ("Brief 10:30 AM · step 3 of 5 · Order") goes back to Today from anywhere. The
  sidebar fits a short laptop screen. Popouts (Triage's Attach to…, the account menu, Export indicators) close on
  Escape, a click outside, or Tab.
- **Today.** The brief takes the page: the step strip, the running order, the opening note (read-only until Edit),
  My actions, Not on a brief yet and today's numbers. The edition check, your teams' queue, Escalated, reviews, the
  meeting and coming up are in the rail. A *Why it matters* warning has **Set to AMBER** and **Keep it** beside it: Keep
  it records that the paragraph is meant to go to everyone as it is, and the warning comes back if the text or marking
  changes. The edition check lists only the exceptions, and the Triage step says how many new items are on KEV and
  how many feeds weren't pulled since the morning, with **Pull all**.
- **Triage.** The decisions sit under the reading pane, with a line saying why the suggested step is suggested. A
  report an article already covers is attached in one click (**Attach to “…”**), and a covered group with **Attach
  all**, every report or none. The rail shows the item's CVE, what already covers it and its open actions, the other
  reports of the same event, the story, and what it names. The reading pane opens by itself on a wide window but
  never fetches an article until you press V or *Read it here*. **Pull all** on the Sources tab pulls every source,
  one at a time.
- **The article editor.** One column, in the order the brief reads, with the reader preview in the rail. *Why it
  matters* has the same Set to AMBER and Keep it as Today. Adding an indicator enables Save again, and bullets grow with
  their text again.
- **Actions.** Each tab shows its count, and **No owner** finds work nobody has. List rows offer **Take it**, a status
  menu and a Progress column; All open and My teams are grouped by due date. The board's four lanes fit the window,
  with Done, Cancelled and Not applicable as chips under them that still take a dropped card and open those actions.
  Select a row or card with a click or `J`/`K`; `T` takes it, `Enter` opens it, and the rail shows its next step,
  hunt query, article and last activity. A closed action's rail on Recently closed has **Reopen**. An external team's
  action that nobody here holds is named by its ticket ("INC-4411"), or "no ticket yet".
- **An action's page.** One column of work; the facts, the source article, the other actions raised from it, an
  external team's contact and Files are in the rail. Drop a file anywhere on the page. On a sweep or hunt the query is
  shown when the page opens and nothing is saved until you Copy or keep it; every built-in template now limits it to
  the last N days. Saved queries and playbooks can't be added to a closed action. A team's recorded reply reads as a
  quote.
- **Search.** A lookup answers in its first line ("On 1 article · briefed Mon Nov 9 · 2 actions open · no hunt result
  yet"), lists each article once, and shows what's *Seen with* it. The hunt query, who is sweeping for it and an
  export of its articles are in the rail.
- **Our stack.** Products that need a look come first, with a *Right now* column (CVEs, KEV, new triage items),
  filters, and old checks flagged. The selected product shows in the rail, with Edit, Start an outreach and Mark
  checked.
- **Library.** Saved queries, Outreach templates, Playbooks and Board rules are one page with four tabs and one search;
  the old addresses still work. The rail tries an entry on one of your open actions before you add it, and lists
  where it's been used.
- **Adversaries.** The list's selected profile, and a profile's facts and buttons, are in the rail.
- **Present mode.** Who is here and whose hand is up are in the top bar, for everyone. The article slide shows its
  indicators, and each recommended line the action it became. The footer names the slides, and the title slide says
  what comes first. The presenter's controls (take, raise, notes, Mark discussed, the opening note, missing numbers,
  hands, ending) are in the presenter's rail, never on a follower's screen. The wrap-up is three lists: not raised,
  who has what, and not discussed.

### v1.12.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration, `MissedDismissKept`: two nullable columns
on `FeedItems`. None of the earlier ones change. On a DbaApplies install, the DBA applies it first, as for any release
that carries one.

**Changes to check before upgrading**
- **"Missed this week?" on Triage: Right to dismiss replaces Hide until next week.** The notice lists dismissed
  stories that name a KEV-listed CVE or a watched adversary and that no brief covered. Each now has *Right to dismiss*
  beside *Put back in New*, and the notice has *All N were right to dismiss*. One click, no dialog, Undo on the toast.
  It takes the story off the notice for the whole team (open Triage pages update), and the Dismissed tab shows who kept
  it. A story put back and dismissed again is asked about again. *Hide until next week*, which hid the whole notice in
  one browser, is gone.

### v1.11.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations.

**New**
- **Chart several metrics at once.** On Metric history, *Chart: …* replaces the single-metric list. It opens every
  metric under its group: tick metrics one by one, or tick a group to add all its current metrics, and find one by name.
  Retired metrics are listed when you ask for them. What's charted is kept in the page's address, so a link shows the
  same chart.
  - **Layouts.** Up to 6 metrics in the same unit share one chart. *A chart each* draws a small chart per metric, each
    on its own scale over the same days. It's used for more than 6 metrics, or for mixed units.
  - **Readings.** Each metric shows its latest change, green when it moved the good way and red when the bad way. A
    chart of one metric shades where its warning and critical thresholds trip.
  - **From the table.** Filtering the table by group offers *Chart the groups shown*.
- **An Insight section in the sidebar** holds Trends, Metrics, Coverage and Reports.

**Changes**
- **Wide tables use the whole window.** Metric history and Trends no longer stop at 1400px, as the actions board
  already didn't, so on a wide screen their tables scroll sideways only when they're wider than the screen. Other pages
  keep the usual width.

### v1.10.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). No migrations.

**Fixes**
- **The meeting's quick add is one row again.** In v1.10.0 its controls (what needs doing, kind, team, due date, Add)
  stacked one per line, full width, on every article slide: a stylesheet edit had dropped their layout. A test now
  checks each row of controls on a slide keeps its own.

### v1.10.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds two migrations: `OpeningNoteReviewed` and
`StoredSecrets`. None of the earlier ones change. On a DbaApplies install, the DBA applies them first, as for any
release that carries one.

**Changes to check before upgrading**
- **Secrets can be saved in the app.** The mail relay password, the NVD API key and the Azure OpenAI key can now be
  saved in Administration › System › Secrets, encrypted with the server's Data Protection keys, instead of only as
  environment variables on the app pool (which IIS keeps unencrypted in `applicationHost.config`). An environment
  variable still wins, so nothing changes until you save one and remove the variable. Back up the key ring
  (`DataProtection:KeyPath`) with the database: a database restored without it can't decrypt a saved secret, which
  Secrets then marks *Won't decrypt* until it's saved again.
- **Actions raised in the meeting are assigned to whoever raises them,** and go to internal teams only: the quick add
  and a recommended line's Raise no longer offer an external team. An external team's work is split off an action as
  a part, so it has a parent to follow it up.
- **The opening note is flagged until it's looked at.** A brief that starts with the previous brief's note shows
  analysts *Not updated* on Today until someone saves it or keeps it with *Still current*. A brief not yet presented
  when you upgrade shows the flag too, if it has a note.

**For administrators**
- **Secrets** (Administration › System). Each saved secret is never shown again: the page says whether one is saved,
  when and by whom, and whether the server's configuration sets it (which wins). The audit log records it only as set.
  Server configuration and Setting sources show a secret saved here as *Saved in Administration, encrypted*.

**For everyone**
- **Actions title first.** In lists and on cards an action leads with its title and ends with its number, small and
  muted: the Actions table (no # column; typing `A-1201` in its filter still finds it), the board, Today, search,
  stories, trends, our stack, adversaries and the slides. Where the number is what's quoted (an action's own page,
  "Part of", "Raised as", toasts and emails) it still leads.
- **An article's actions, in reach.** Beside the article editor, Preview, Actions and Details are now tabs, the count
  of its actions on the Actions tab, with how many recommended lines aren't raised yet. `?side=actions` or
  `?side=details` opens a tab. Above the tabs, from any of them: *Ready to brief*, or how many things are missing (in
  this edition and the other), with Show, which goes to the first.
- **The meeting slides.**
  - An article's actions are one line each: the whole title opens the action over the slide (the presenter's for
    everyone following), its number after it, then team and due date, then Take it, the assignee and the date. They
    share their control columns with the recommended lines above, so the boxes and buttons line up down the slide.
  - Tags and ATT&CK read better: tags as chips, a column per tactic with its techniques, and the CVEs summed up ("5
    CVEs, all on KEV") with the most pressing one and "+4 more", which opens them all over the slide.
  - The "won't be emailed" note is gone from the slides, and on actions it no longer appears when external team
    reminders are off for everyone (an administrator's choice); it still says when one team's reminders are off or it
    has no contact email.
- **Today in a narrow window.** The step strip compacts by its own width, so "Now" no longer runs into the next step
  beside an open sidebar; words no longer split mid-word; and no line starts with "·".
- **The opening note's helper text** under its box is gone: the toolbar shows the formatting.

### v1.9.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds four migrations: `SavedActionViews`,
`ActionOriginalDueDate` (which fills the new original due date from each action's current one), `ActionSoftDelete`
and `JobLeaseAndRuns`. None of the earlier ones change. On a DbaApplies install, the DBA applies them first, as for any
release that carries one. The upgrade also sets the app pool to one worker process (`processModel.maxProcesses = 1`)
and reads it back.

**Changes to check before upgrading**
- **Know your organization's email domains.** TIDE now asks before saving any address outside them, on every list
  that sends mail: the edition recipients, rotation managers, brief-not-ready recipients, a team's mailbox and
  escalation contact, external teams' contacts, and template copies. With `Email:OrganizationDomains` unset, the
  domain of `Email:From` is used. If you send from a relay or SaaS domain, set your real domains on Access &
  distribution first, or every address will be asked about. Addresses already saved aren't asked about again.
- **External teams' emails are held to the team edition's TLP ceiling.** An external team's reminder, and the
  escalation contact's email for an external team or an outside contact, no longer name an action whose article is
  marked above that ceiling. It's counted, with "1 more request is marked above what we share by email: ask {team}".
- **Reminders stop for people who no longer have access.** Each scheduled reminder and digest now goes only to someone
  whose roles grant what it shows and who has signed in within `Notifications:ActiveWithinDays` (30 by default, on
  Teams & SLA). An inactive assignee's reminder goes to the team mailbox or its active members instead, and the run's
  note counts who was skipped. Someone who rarely signs in may stop getting reminders: raise the setting if so.
- **One server runs the background jobs.** A database lease means only one process runs the reminders, intake,
  webhooks and the other jobs. A second server or process on the same database stands by, says so on Diagnostics,
  and refuses an administrator's Run now, naming the server that holds the lease. Servers sharing a database need
  roughly synchronized clocks.
- **A risky file downloads zipped from any link.** A link straight to an action's file (one pasted in a comment, say)
  now gets the password-protected zip when `Files:ZipDownloads` says so. Only the file list's "as is" link, which
  carries a short-lived pass for that person and file, gets the plain file. Under `Always`, the API zips every file
  too, whatever `?zip` says.
- **A configuration bundle import asks first.** A bundle that widens what leaves the organization (raises a TLP
  ceiling, adds recipients or outside addresses, lowers a source's TLP, turns on external reminders or the escalation
  ladder, adds an escalation step that emails outside, rewords an email that goes outside) shows a warning on each such
  change, and Import needs "I've read the warnings". An import whose plan changed since its preview is refused.

**New settings** (all unchanged until set)
- `Email:OrganizationDomains`: your organization's email domains (Access & distribution).
- `Notifications:ActiveWithinDays`: 30. Who still gets scheduled reminders (Teams & SLA).
- `Notifications:ExternalReminders:NewTeamsOn` (`true`), `NewTeamsBeforeDays` (`2`), `NewTeamsEveryDays` (`3`, `0`
  for once): how a new external team's reminders start (Teams & SLA).

**For administrators**
- **Standing copies on email templates.** Each template can carry an *Always copy (CC)* and *Always blind-copy (BCC)*
  list, and one archive address can be blind-copied on every email TIDE sends. Templates to people outside TIDE take
  blind copies only; an outside copy is confirmed; the archive copy must be inside the organization. Copies are
  audited and never travel in a configuration bundle. A copy the relay refuses never costs the email its recipients.
- **Deleted actions.** An analyst or administrator can delete an action raised by mistake or twice, with a reason
  (Cancelled and Not applicable stay for work that won't be done). It disappears everywhere: lists, counts, reminders,
  search, the API and exports. Administration › Deleted actions shows who deleted each, when and why, with Restore.
  Numbers are never reused.
- **Job health for monitoring.** `/health/jobs` answers Unhealthy when an enabled job is hung or overdue, and Degraded
  after three failures in a row; point SCOM or an uptime checker at it. Run history is kept for 30 days and survives a
  restart, and each job failure is logged as a Warning with a stable event id (7101–7107). Diagnostics shows Hung,
  Overdue and Failing badges and recent failures.
- **Downloads leave a record.** Exports above GREEN, every file download, the configuration bundle, the install answers
  file and `audit.csv` are in the audit log (Downloads), and every download is in the access log.
- **External teams.** New teams can start with their reminders off, and with their own schedule. Wherever work is
  handed to an external team that won't be emailed (reminders off for everyone or for the team, or no contact email),
  TIDE says so, with the fix for whoever may make it, and External teams marks such a team *Not emailed*.

**For everyone**
- **Actions page.** New filters: held by (anyone holding an open action), internal or external teams, and raised by
  you, with a *Raised by me* pill. *+ Filter* is grouped under Who, Where, What and When, with a find box for a long
  list. Choose the tab Actions opens on (*Open here by default*), and save any combination of tab, layout and filters
  as a named view beside the tabs.
- **Honest on-time rates.** Each action keeps the first due date it was given and how often it moved. Team
  commitments adds "on time vs. original date" and "dates moved", and an action's page says when its date has moved.
- **Today.** Whoever writes the brief sees *Not on a brief yet*: Ready articles, then their own drafts, each with Add.
  Everyone else sees *Recently presented*, within the team edition's TLP.
- **Unsaved work is kept.** Leaving a page with unsaved changes (email templates, a comment, Record an update, an
  outreach email, the brief's note, the meeting note) asks first.
- **Toasts.** A toast waits while it's pointed at or focused, its buttons are larger, and Alt+Z presses the newest
  Undo.
- **Fixes:** on Mine, filtering to a team or kind with no matches no longer says "Nothing assigned to you".

### v1.8.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds seven migrations: `PlaybooksTeamLibrary`,
`LongerHuntQueries`, `EditVersionsForRepliesProfilesProducts`, `SourceEditVersion`, `KeptRotationDays`,
`ChecklistItemAddedAt` and `TeamEditVersion`. None of the earlier ones change. On a DbaApplies install, the DBA
applies them first, as for any release that carries one.

**Changes to check before upgrading**
- **`Database:Provider` is checked at start-up.** It must be `SqlServer` or `Sqlite` (any case), or blank for SQLite.
  A mistyped value such as "SQL Server" used to be quietly read as SQLite. It now stops start-up with a message
  naming the setting. Check yours if it was ever hand-edited.
- **Playbooks moved.** They're now at Team › Playbooks (`/playbooks`), kept by anyone who works actions, like Saved
  queries and Outreach templates. The old `/admin/playbooks` address redirects. Existing playbooks keep their steps and
  order; one that was inactive is now *retired*.
- **An email whose delivery isn't known is Unknown, not Failed.** A send that times out, or whose connection drops
  after the relay may have taken it, is recorded as Unknown and never retried by itself. Diagnostics, the reminder
  runs, an escalation's history and the brief's next send confirmation say to check whether it arrived before sending
  again. A clear refusal (a bad recipient, sign-in, relay unreachable, pickup folder unusable) is still Failed.
- **One reminder a day per external contact.** When the escalation ladder's remind step and an external team's own
  reminder fall on the same day for the same action, the second is skipped, and its history says so.

**For administrators**
- **Brief rotation keeps who presented.** Changing a week on Administration › Brief rotation now leaves days whose
  brief was already presented (or sent, or held) with the person who presented them. **Correct past days** is a
  separate, deliberate step to change those too, recorded in the audit log as a correction.
- **Two administrators editing the same team, source or product** no longer overwrite each other. A form opened
  before someone else's save is refused with who changed it, and stays open with a Reload button. The same applies to
  adversary profiles and to recording an outreach reply.
- **Diagnostics shows a failing reminder scan** as a failed job, naming the scan, not "No failures".
- **A retired team stays on Workload** while it still has open actions, marked Retired.
- **Links written from the site root** (`[x](/actions/12)`) now work when TIDE runs under a sub-path such as /tide,
  and in email they point at `App:BaseUrl`.

**For everyone**
- **The action page is laid out around the next step.**
  - One main button for what the action needs now: take it, record the reply, write the email, record an update, or
    close it. Everything else is under **More**.
  - A **Next** line says what the action is waiting on.
  - **What's happened** is one feed of comments and history.
  - The checklist, timeline, hunt queries and outreach sit in a drawer beside it.
- **Board rules** (Team › Board rules): everyone can see the card rules; administrators still edit them in Settings.
- **Text boxes grow** with what you type, up to a limit, then scroll.
- **Ctrl+Enter** (Cmd+Enter on a Mac) posts or saves the text box you're in.
- **Hand-offs ask about reminders.** Handing off an action whose reminders are off asks whether to keep them off.
- **A story's page updates live** when a colleague links an article to it, takes one off, or changes one of its
  articles.
- **Checklists keep one order**, and a playbook applied by two people at once adds its steps once. A playbook that
  doesn't fit on the checklist is refused whole, saying how much room is left, rather than added in part.
- **Hunt queries** search an international domain in both forms (as written and as logs record it), and a query TIDE
  fills with hundreds of indicators is no longer refused for its length.
- **Pages keep up with colleagues.** Adversary profiles, external teams and a story's page update as others change
  them, without losing what you've typed. Two quick changes can no longer leave a page showing the older one.
- **Safer text.**
  - A link a web page planted in a drafting suggestion, in any Markdown form, reaches the brief as plain text.
  - Angle-bracket links open in a new tab without telling the site where you came from.
  - A web address inside a command-line, registry or other indicator is defanged.
  - Long URLs and hashes wrap instead of running off their card.
- **Fixes**, among about 45:
  - Feed items with a wrong weekday, a placeholder date or a future date keep a sensible date.
  - A meeting note stays on the article it was begun on, and a meeting that runs past midnight keeps its day.
  - Escalation emails aren't sent twice after a run is interrupted.
  - An external team an action is handed to gets its own reminder.
  - The meeting, the action page and Coverage all ask for a reason when a team is at its "Warn" limit.
  - A garbled link no longer breaks a list page.
  - Tab and Shift+Tab move through a filter's form.
  - Escape closes a dialog after its text was clicked.
  - Undo puts an article back on the brief it came off.
  - An outreach placeholder typed wrongly is refused on save, not sent as typed.

### v1.7.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds two migrations, `HandoffsTrackingAndExternalTeams` and
`EscalationLadder`; none of the earlier ones change. On a DbaApplies install, the DBA applies them first, as for any
release that carries one.

**Changes to check before upgrading**
- **A new action status, Tracking.** The API can now return `Tracking` as an action's status: handed to others and
  being followed. It counts as open. A script or SOAR playbook that lists the statuses it expects needs to allow it.
- **Starter content on upgrade.** If your Saved queries, Outreach templates or Playbooks library is still empty, it
  gets a starter set once: 13 hunt queries (KQL, XQL, Falcon), 5 email templates and 7 playbooks, saved by "TIDE".
  A library that already has anything in it is left alone, and starters you delete or retire never come back.
- **The menu.** Saved queries and Outreach templates moved from Daily to Team.

**For administrators**
- **Escalation ladder** (Administration › Organization › Teams & SLA › Escalation). Steps run by themselves on an open
  action as it slips, a set number of business days before or after its due date: remind the team, copy the team's
  escalation contact, raise the priority, or flag it escalated (a badge, an Escalated card on Today, and the top of the
  meeting's overdue list). Off until you turn it on; "Use the defaults" fills in a starting ladder. Each team can have
  an escalation contact.
- **Active-work limit per team** (Teams & SLA), optional: show the count, warn and ask for a reason, or refuse.
- **External teams** (Actions › External teams): teams tracked in TIDE that work elsewhere and have no members, with a
  contact, how to engage them, and their own reminder schedule. Anyone who works actions can add and edit them.
  Their reminder emails make sense without TIDE access (no links, nothing from an article unless the analyst wrote it
  in). They're off until you turn on external reminders on Teams & SLA.
- **Triage grouping settings** (Administration › Sources): how far apart two reports of one event can be (12 to 96
  hours, 48 by default), and extra words for the grouping to ignore, beside the built-in ones.
- **New settings** (all off or unchanged until set): `Notifications:ExternalReminders:Enabled`,
  `Notifications:Escalation:Enabled`, `:Scope` and `:Steps`. They're in Teams & SLA and in the config bundle.
- **Documentation.** The docs are rewritten as a full set (architecture, data model, API reference, business rules,
  workflows, operations), in `docs/`.

**For everyone**
- **Hand off, split and follow work across teams.**
  - **Hand off** any action to another team with a reason; the history shows where it came from. Changing the team in
    the editor counts as a hand-off too.
  - **Split to teams**: from one action, create a part for each responsible team, each with its own due date and
    ticket link. Parts fill in from the parent.
  - **Tracking** is a new status for work handed to others and being followed, with its own board column.
  - **Lineage** on a parent or a part: the article, the parent and every part, coloured by state, with a
    **remediation timeline** of each part against its due date. "Part of A-12" filters the board to its parts.
  - **Record an update**: paste a team's emailed reply and set the status, a new date and a note in one step.
- **Team commitments** (Reports › Team commitments): for each team, over 30 to 365 days, how many actions were due,
  the share done on time, the average days late, and what's open and overdue now. It exports to CSV.
- **One filter bar on every list.** Search, one-click pills for the common filters (Overdue, P1–P2, Tracking; in
  Triage, Names a CVE, KEV, We run it), chips for the rest, and a "+ Filter" menu. Links and bookmarks still work.
- **Pages.** Triage and the actions list come in pages of 50, with the real count (Triage no longer stops quietly at
  200); Saved queries and Outreach templates in pages of 20. Board columns show 20 cards with "Show more", and Done
  shows the last 7 days, with "Show older" for 30.
- **More filters**: actions by search, priority, due date and status; triage items by CVE, KEV and "Names what we run".
- **Triage groups** reports whichever way each outlet capitalises its headline, and "Not the same: split" now holds
  for the whole team, with Undo.
- **Outreach templates** can name a date in business days: `{{today:+2}}` (or `-2`).
- **Typing quickly** in the ATT&CK picker, a table's filter box or a type-ahead field no longer loses letters.

### v1.6.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds two migrations, `OutreachEmailsAndStackContacts` and
`TriageSplitsAndGroupingSettings`; none of the earlier ones change. On a DbaApplies install, the DBA applies them
first, as for any release that carries one.

**Changes to check before upgrading**
- **"Vendor inquiry" is now "Outreach".** Every existing vendor inquiry becomes an Outreach action, with its outcomes,
  SLA, playbooks and card rules unchanged. An SLA target saved under the old name moves with the migration. A server's
  `Actions:Sla:Kind:VendorInquiry` value, an older config bundle and an old trends link still read as Outreach.
- **The API says `Outreach`.** Where it used to return the kind `VendorInquiry`, it now returns `Outreach`. A script
  or SOAR playbook that matches on the old name needs updating.

**For administrators**
- **New settings:**
  - **Outreach follow-up reminder**, in Administration › Organization › Teams & SLA. It's off until you turn it on.
    The wait is 1 to 30 business days, default 5. Each person can turn it off in My notifications.
  - **Triage grouping**, in Administration › Sources:
    - How far apart two reports of one event can be, 12 to 96 hours, default 48 (unchanged).
    - Extra words for the grouping to ignore.
    - The built-in words it always ignores, shown read-only.
- **Open pages no longer break after a reconnect.** A page left open could start showing "Cannot access a disposed
  object … SafeAccessTokenHandle" on every action once its connection had dropped and come back (a network blip, a
  laptop waking). Until then, reloading cleared it. The same fault stopped the two-minute permission re-check on
  those pages, so role changes might not have reached them.
- **Pages open with less server work.** A page used to read everything twice as it opened: once to draw it, again
  when it went live. It now reads again only if something was saved in between. Today's reload costs about half the
  server time it did.

**For everyone**
- **Outreach emails from templates.** For asking a vendor, an ISAC, another team or a site's owner for information:
  - **Outreach templates**, in the menu, is the team's library of email templates. Anyone who works actions can add,
    edit and retire them. A template fills in the article (title, bottom line, source, CVEs with KEV and EPSS), its
    indicators (defanged, all of them or one kind), the Our stack product, and the action and sender. Its TLP ceiling
    decides what it may carry: anything above it is left out, and the email says so.
  - On an Outreach action, **Write the email** fills a template for you to copy into your own mail. TIDE never sends
    it. **Mark sent** records who it went to, and the action then waits for the reply. **Record the reply** attaches what
    came back and closes the conversation.
  - A template can name a date in business days, skipping weekends and holidays: `{{today:+2}}` is two business
    days from today, as in "action required by {{today:+2}}", and `{{today:-2}}` two back.
  - **Our stack products have a contact**, a name and an email address. When an Outreach action names that product,
    its contact is offered as the recipient.
- **Triage groups more of the same story.** Two reports of one event now group even when one outlet writes its
  headline in sentence case and the other capitalises every word (as with the two DigiCert breach reports). They still
  need a name in common.
- **"Not the same: split" is kept for everyone.** Splitting a suggested group used to last until you left the page. It
  now holds for the whole team, the row says who split it and when, and Undo puts it back.

### v1.5.4

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration (`SavedQueriesAndActionIndicators`);
none of the earlier ones change. No settings are new or renamed. On a DbaApplies install, the DBA applies that
migration first, as for any release that carries one.

**For administrators**
- **"Something went wrong" can be traced.** When an action fails unexpectedly, its message now ends with a short
  reference, such as `(reference 9C41F07A)`. The full error is in the Application event log under `Tide.Errors`, with
  that reference, who it happened to and what they were doing. INSTALL.md's "Logs" section explains how to find each
  kind of error.
- **A page closing as the connection drops no longer ends the session.** Leaving a page with the running order, the
  board, triage or present mode on it while the connection was shutting down could end the whole session ("Something
  went wrong. Reload the page"). Those page cleanups now let a cancelled call go.
- **Saved hunt queries** are a new team library, at **Saved queries** after Actions in the menu. Anyone who can read
  actions sees them. Anyone who works actions can add, edit, retire and restore them. Deleting is for whoever saved one,
  or an administrator. The built-in generation templates (**Administration > Query templates**) stay admin-only.

**For everyone**
- **Pages no longer flicker on reload.** Today, Triage, the actions list and board, an action's page, a new action,
  present mode, the article editor and the review page used to draw, flash a loading skeleton, then draw again on
  every reload. They now draw once.
- **Hunt queries:**
  - **Add a saved query** from an action's Hunt queries card, and **Save for the team** on any hunt, including one
    you've edited.
  - A saved query can say `{{days}}`, `{{values}}` (every indicator) or `{{values:domain}}`, `{{values:sha256}}` and
    so on (one kind). Tide fills them in for the action, quoted for the query language. It lists the values the query
    doesn't use, so **No hits, close** still asks you to acknowledge them.
  - **Add indicators** from the hunt card: one at a time, or found in pasted text. On an action raised from an
    article, they're saved on the article, so the brief, exports and other actions see them; that needs the right to
    edit articles, and the card says so if you can't. An action with no article keeps its own.
- **Present mode:**
  - On an article's slide, **N indicators** is a button that opens them over the slide, by type and defanged. When
    the presenter opens them, everyone following sees them, as with a product's card. Team edition only.
  - The source's name at the top of an article's slide links to the original report, in a new tab.

### v1.5.3

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds no migration and no setting.

**For administrators**
- **Reminder runs keep what they sent.** The reminder check comes round every few minutes after its time; a later
  check that found nothing new no longer replaces the day's real result, so Teams & SLA no longer says "0 sent" (or
  "all recipients opted out") after emails went out.
- **On Teams & SLA, a count opens one list.** The rotation reminder and the brief-not-ready nudge share one choice;
  clicking either count now opens the list of people under that row only.
- **A broken email pickup folder is a failed send.** When `Email:PickupDirectory` can't be created or written, a send
  or correction is recorded as failed with a plain message, instead of an unknown outcome that blocked finishing the
  brief; a test copy shows the message instead of an error.
- **Too-large metrics are refused everywhere.** A value or a warning or critical threshold that would round past what
  the database holds is refused with "too large" on SQLite as on SQL Server, and thresholds keep four decimal places.
- **The repository's automation asks for less.** The release workflow passes CI only the one secret it reads, and
  Dependabot waits a week before proposing a newly published version (security updates aren't held back).

**For everyone**
- **Files on actions:**
  - a file whose name hides an invisible character in its extension (`update.ps1` written with one) is judged by the
    name it's stored and downloaded under, so a script is flagged and zipped as it should be;
  - present mode no longer lists a comment's removed files;
  - adding many files at once keeps every file's SHA-256 in the history;
  - someone moved to a role that only reads (Viewer, Reader) can no longer remove files they added before.
- **Rotation:** undoing an approved swap or cover partway through gives back only the days still to come; days already
  presented stay with whoever presented them, and a change whose days have all passed can't be undone.
- **Metrics:** the day a number is compared with is named the same way in the email and the edition preview as on the
  entry form and in present mode, so after a holiday it says "vs Fri".
- **Search:** typing a single digit finds that action (it used to find nothing).
- **Reports:** the period report's CSV also guards names that start with a tab or a line break, as the other exports do.

### v1.5.2

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds no migration and no setting.

**For administrators**
- **Diagnostics shows the real connection type again.** Administration › System › Diagnostics showed every live
  page's connection as "Unknown", so a page stuck on long polling never got its warning. It now shows WebSockets or
  Long polling, with the warning for the latter.
- **Verify-Install and the upgrade no longer report OK for what they couldn't read.** When the WebSocket feature or
  IIS's setting for it can't be read (usually because the script isn't elevated), Verify-Install now warns "run
  elevated to check it", or fails if it is already elevated; the upgrade warns and carries on. Verify-Install also
  reads the site's folder whichever way IIS gives it, so its web.config check is no longer skipped without a word.
- **The audit log names threat-actor and We run tags** ("Article threat actor", "Article product we run") and links
  the article they're on, instead of a raw key.

**For everyone**
- **Pickers act on what you typed.** Pressing Enter or clicking straight after typing in Threat actors, We run or the
  threat story picker could pick from the list for the earlier letters, such as tagging APT28 for "APT29", making a
  new profile for a MITRE id an existing one has, or linking the wrong story. A double click on "Add" adds once.
- **An article's History shows its threat actors and products we run** being added and removed, by name.
- **Present mode follows better:**
  - someone joining late is no longer paused as soon as they land, and catches up on a title slide that scrolls;
  - after the presenter changes hands, a late joiner lands where the new presenter is, and a follower's earlier pause
    doesn't come back;
  - Space and Page Down scroll the open card or tag panel, not the slide behind it, and closing the tag panel puts a
    follower back in step;
  - a scroll the presenter made just before moving on is no longer applied to the next slide.

### v1.5.1

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds no migration and no setting, and nothing you see changes.

**Present mode, under the hood**
- **Space and Page Down answer at once.** The page decides for itself whether to scroll the slide or move to the next
  one, instead of asking the server first.
- **Fitting a slide does less work.** A slide is measured fewer times when it's fitted, and only when the slide or
  its content changes size, not on every change elsewhere on the page. The sizes slides settle at are the same.
- **Following the presenter's scroll is lighter.** The presenter's page sends at most ten updates a second, and each
  follower is sent only the latest one at a time, so slow connections don't fall behind.

### v1.5.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds no migration and no setting.

**For everyone**
- **Long slides fit the screen.** In present mode a slide that's too tall for the window shrinks smoothly, down to 80%
  of its normal size (text, metric tiles, charts and screenshots together). Below that, only the slide's content
  scrolls: the header and the progress bar stay put, and the page itself never scrolls.
- **Scrolling a slide looks the part.** The content fades at the edge where there's more, the scrollbar is slim and in
  the slide's colours, and a **More ↓** button scrolls most of a screen and hides at the bottom. Long action and
  product cards get the same scrollbar and fades. With reduced motion, scrolling is instant and nothing fades in.
- **Space and Page Down scroll first,** and go to the next slide only once you're at the bottom; Shift+Space and
  Page Up do the reverse. The arrow keys still change slides straight away. The shortcuts list says so.
- **Followers follow the presenter's scroll.** When the presenter scrolls a slide, everyone following on that slide
  scrolls to the same place, and someone joining late starts there. Scrolling on your own pauses following for that
  slide only and shows **Back to {presenter}'s place**; that button or the next slide picks following back up. In a
  held meeting you can still scroll on your own, and the presenter's next scroll brings you back.

### v1.4.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds no migration and no setting.

**For administrators**
- **WebSockets are checked.** TIDE's pages need IIS's WebSocket Protocol feature; without it (or behind a proxy that
  strips the `Upgrade` header) they silently fall back to long polling, one request per keystroke. `Upgrade-Tide.ps1`
  now warns when the feature is missing or turned off for the site (it never stops the upgrade); install it with
  `Install-WindowsFeature Web-WebSockets`. `Install-Tide.ps1` checks for it and offers to install it (`-InstallWebSockets`
  to do so unasked), `Verify-Install.ps1` fails without it and tries a real WebSocket handshake, and Administration >
  System > Diagnostics shows the connection type your page is using and how many connections used each since the app
  started (a page that reconnects counts again). An unattended install (answers file or a non-interactive session)
  without `-InstallWebSockets` or `InstallWebSockets = $true` warns and carries on; the answers file downloaded from
  Administration now carries the `InstallWebSockets` key. See [INSTALL.md](INSTALL.md#1-what-you-need).
- **The article's free-text "Threat actors" box is gone.** Its column (`Articles.Actors`) is kept and nothing in it is
  deleted or rewritten by the upgrade; the editor no longer writes it. Each article's earlier text shows under the
  Threat actors picker as an **earlier note**: names a profile goes by (its name or an alias, ignoring case) are offered
  as one-click "Tag X" buttons, and the rest stay in sight as "Earlier note: ..." until an analyst clears them (×).
  Nothing is tagged automatically. Clearing is recorded in the article's history as "Threat actors (earlier note)".
- **Where the text was read, the tags are now read first.** A story's actors list and search use the tagged profiles'
  names, then whatever the earlier note names that no tag covers, so nothing that showed before disappears. No email,
  edition, slide, SharePoint copy, export or API field carried the text, so sent briefs are unchanged. The API never
  accepted it either, so no client needs changing.

**For everyone**
- **Threat actors** is the adversary picker, under Tags & ATT&CK › Context, where the text box was: the one place to tag.
- **We run** sits inside "Why it matters to us", always open, and uses the same search picker as Threat actors: what the
  text names first, then what was tagged lately, any other name ("(also Pulse Secure)"), retired products last, and
  "Add 'X' to Our stack". Mention still adds a product to why it matters.
- **The rail's Related tab is gone.** Similar articles is a folded section under the threat story, "Similar articles
  (N)". Someone who can't edit sees the article's products and threat actors as read-only cards in the rail.
- **Scorecard tags** show the tags chosen, an "Add a tag" search by tag or category name, and the full list folded
  under "Browse all tags", in the editor and in present mode's tag panel.
- **The ATT&CK picker** hides tactics with no match while you search (smoothly, or at once with reduced motion), says
  how many tactics and techniques match, and scrolls back to the start.
- **Search pickers** wait for a short pause in typing before they search (the story picker too, now), and keep the
  highlighted option in view as the arrow keys move.

### v1.3.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds three migrations (`ActionFiles`, `CommentFileRemoval`,
`UserPreferences`); none of the earlier ones change.

**For administrators**
- **Two new roles: Viewer and Visitor.** Map an AD group to each on Role mappings if you want them. A **Viewer** reads
  everything (actions included) and can join a live meeting, raise a hand and add meeting notes, but changes nothing. A
  **Visitor** sees the company-wide archive, and inside a live meeting sees what the room sees, for as long as they're
  seated; they can raise a hand. Role mappings now shows **What each role can do**, the same table as in INSTALL.md.
- **Commenting on actions** now needs to be able to work actions or write articles; reading the team edition alone no
  longer allows it. No existing role loses anything.
- **New settings:** `Files:ZipDownloads` (Teams & SLA, "Action files": which files download in a zip with the password
  `infected`; default the ones that can run) and `Notifications:PersonalDigest:Enabled` (Teams & SLA; offer the
  personal digest, default on).
- **Downloads** of action and comment files are sent with a stricter header (`sandbox; default-src 'none'`), so nothing
  in a file can run as a page in TIDE.
- **People choose their own notifications** under My notifications in the account menu. Teams & SLA shows how many have
  turned each email off, and who.
- **Clock boxes** (reminder, digest and meeting times, the Send dialog's "held at") can be typed into again.

**For everyone**
- **Files on actions:** a Files section in the side column lists an action's files and its comments' files, with size,
  SHA-256 and a check of each file's real type. Files are removed with a reason and kept; an administrator can restore
  them. Lists show a paperclip count.
- **Present mode:** article slides show ATT&CK by tactic and the scorecard tags, which analysts can edit from the slide;
  "Following" is a small pill in the header instead of a bar.
- **Actions** remembers List or Board for each person (Board by default).
- **Adversaries** on an article are picked from a search by name, alias or MITRE id, with "Add" for a new one.
- **The article's draft pane** folds away once every suggestion is decided.
- **My notifications:** turn off reminders, digests and rotation emails you don't want, or take a personal digest.

### v1.2.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). It adds one migration (`ActionCommentEditVersion`); none of the
earlier ones change. No settings are new or renamed.

- **Upgrade script fix.** `Upgrade-Tide.ps1` no longer stops with `DriveNotFoundException` right after the database
  backup when the SQL Server's backup drive doesn't exist on the web server. If you hit that upgrading to v1.1.0, the
  backup was taken and the site was unchanged.
- **"Title slide line".** The brief's older one-line, TLP-marked note on the title slide is now called the title slide
  line, so Today has one "Opening note" (the team's). Nothing about either changes.
- **API:** a brief's response has a new `finishedAs` field (`emailed`, `distributed` or `notSent`; null until it's
  finished). Its `status` is still `Sent` for all three.
- **AD:** names and email addresses are looked up again every 24 hours, so a change in AD shows within a day instead of
  at the next app-pool recycle. If AD can't be reached, a test copy goes to the address saved from AD on an earlier visit.
- **Briefs:** Finish as Not sent waits while an edition is still being sent; Back to ready is refused while the brief's
  meeting is running in present mode; a rota change no longer moves the presenter of a meeting that was held. History
  no longer shows user-id rows.
- **Our stack:** a product's page names only articles at or below the team edition's ceiling and counts the rest, and it
  updates live.
- **Comments on actions:** a save that would overwrite someone else's change to the same comment is refused, with their
  text shown; editing a second comment asks before discarding unsaved changes to the first.
- **Opening metrics:** trend charts include the brief's own day and any weekday holiday with values; the Metrics history
  filter hides days with nothing in the groups shown.
- **Formatting toolbar:** Enter on an empty sub-bullet moves it out a level; a new list after a paragraph gets a blank
  line first.
- About 40 fixes from four bug-fix rounds over the v1.1.0 features: present mode's live meetings (hand-off, reloads,
  edition switches, followers), the numbers form under slow saves, the toolbar, the opening note, Back to ready and Not
  sent, Pull now, and running on SQL Server (lists now sort the same, ignoring case, on both databases).

### v1.1.0

Upgrade as usual (`Upgrade-Tide.ps1 -Version latest`). The upgrade adds new migrations; none of the earlier ones change.

- **Email addresses come from AD.** With Windows authentication, TIDE now reads each user's `mail` attribute along with
  their display name, as the app-pool account. Test copies, reminders, digests and rotation emails reach people who had
  no address before. Each user's address is filled in on their next visit. A UPN is never used in place of `mail`.
- **New setting: Analyst pull-now window** (`Intake:PullNowMinutes`, default 15, 1 to 1440), on the Sources admin
  page's Polling card. Analysts can pull a polled source from Triage's new Sources tab at most once per window per
  source. Admin Poll now on the Sources page isn't limited.
- **Opening metrics set-up** has a chart per group for present mode: Trend (the default for existing groups), One trend
  per metric, Share of the whole, Mix over time, Side by side, Against threshold, or None. Present mode now shows one
  slide per group, and a group whose values are all 0 is listed on the first metrics slide instead of getting its own.
- **Team opening note** on each brief: team edition only (brief page, its own slide, the team email), carried forward
  from the previous brief. It never appears in the company-wide edition, archive, SharePoint copy or API.
- **Back to ready** reopens a presented brief's meeting, bringing back articles carried to the next brief. Briefs
  presented before this upgrade can't tell carried articles from hand-added ones, so both stay on the next brief.
- **Finish as Not sent**: with email on, a brief can be finished without sending, with a required reason shown in the
  archive. It locks the day's numbers as a send does and can still be emailed later.
- **Present mode** shows "We run" product chips on team-edition article slides, with a card the presenter can open for
  everyone, and each metric's note on its tile.
- **A formatting toolbar** (bullets, numbering, indent, bold, italic, link) on the Markdown text boxes.
- **Today's numbers and Metrics history** handle many groups: a progress bar with a chip per group, finished groups
  folded, a grouped history table with a fixed header and Day column, and a group filter.

### v1.0.0

The first public release. A server on any `v0.1.0-alpha` release upgrades to it as usual (`Upgrade-Tide.ps1 -Version
latest`): every migration the alphas shipped is unchanged, and new ones are added on top.

- **Webhooks** post an event once it's 30 seconds old, so a save still being written is never skipped.
- **Reviewers** can be any user who can write articles, Admins included.
- **New-TideConfig.ps1** suggests `Intranet` as the parent IIS site when installing under one; type your own site's name.
