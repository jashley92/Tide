# Performance validation, dev environment, December 2026

What TIDE's speed looks like on the dev environment that stands in for production (Server22-AppA for IIS,
Server22-DBA for SQL Server, Windows sign-in against the `ad.lab.jameseashley.com` domain), measured on
2026-12-01 between 03:50 and 05:15 local time (08:50–10:15 UTC): first on the nearly empty dev database, then on the
same database filled to the scale harness's volume (10,000 articles, 2,000 briefs, 5,000 actions, 50,000 feed items).
It answers most of the **Needs verification** items in [reference/performance.md](../reference/performance.md) and
finds two problems: one in the environment (fixed the same day) and one in TIDE's code that caps it at volume. It
doesn't repeat the limits already listed there or in [reference/known-issues.md](../reference/known-issues.md).

**Contents**

- [Summary](#summary)
- [The environment and how it was measured](#the-environment-and-how-it-was-measured)
- [Results](#results)
- [After the fix](#after-the-fix)
- [At volume](#at-volume)
- [Findings, ranked](#findings-ranked)
- [Suggested fixes, ranked by impact](#suggested-fixes-ranked-by-impact)
- [Not measured, and why](#not-measured-and-why)
- [The data left in place](#the-data-left-in-place)
- [Running it again](#running-it-again)

## Summary

- **At volume, one query on every page caps TIDE.** The sidebar's Triage badge (`NavMenu` → `IntakeService.NewCountAsync`
  → `OlderCount`) reads every New feed item older than the age cutoff, with its title and excerpt, to count the ones
  that aged into Older, and SQL Server runs it by walking every feed item of each active source by
  `IX_FeedItems_SourceId` with a key lookup each (about 150,000 logical reads with 45,000–50,000 feed items). With the
  scale data it adds 65–130 ms to **every** page (`/help` went from 28 ms to 87–145 ms), takes **69% of SQL Server's
  CPU** under a normal page mix, and pins Server22-DBA's 2 CPUs, so throughput falls from 143 requests a second to
  **15** (10 with a heavy untriaged backlog). The same count read from the index alone takes 2–4 ms. See
  [at volume](#at-volume). *Fixed on this branch and deployed to dev:* the read now seeks the status index (71 ms →
  6 ms) and a 30 s process-wide cache makes most badges two index counts. `/help` went from 87 ms to 16 ms, throughput rose
  from 15 to 48–50 requests a second, and the next limits are Triage's inbox read, search and Today's brief candidates.
- **Warm, on the small database, TIDE is fast.** Pages answer in about 20 ms on the server (Triage about 60 ms, Diagnostics about 60 ms),
  a fresh browser loads a page fully in about 550 ms and has its circuit in about 830 ms, moving between pages inside
  the app over the circuit takes a median of 16 ms, and a click's round trip on the circuit is about 3 ms. Every
  circuit uses WebSockets.
- **One environment problem causes every slow request seen.** SQL Server on Server22-DBA has TCP/IP turned off and
  accepts only Named Pipes. TIDE's connection string (`Server=Server22-DBA;…`, as the installer writes it) names no
  protocol, so each *new* pooled connection first tries TCP 1433, is refused, retries for about 2 seconds, and only
  then falls back to Named Pipes. Opening a connection takes about **4.0 s** this way and **3–4 ms** with `np:`.
  That adds 2–4 s to:
  - the first request after the connection pool shrinks (idle connections are closed after about 4–8 minutes),
    which is the first click after a coffee break;
  - any page or burst that needs one more connection than the pool holds (Today, Triage and the Library, which read
    in parallel, were the ones caught);
  - every cold start (first `/health` after a start: 4.7–7.4 s);
  - load: the p99 at 10 simultaneous users is 2.1 s, and at 40 it's 6.5 s (max 10.8 s), while the median stays
    under 130 ms.
- **Fixed the same day.** TCP/IP was turned on for SQL Server on Server22-DBA at about 04:35: a new connection now
  opens in 2–4 ms over TCP, and under load the p99 at 10 users fell from 2.1 s to 190 ms and at 40 from 6.5 s to
  674 ms, with 50–65% more throughput ([after the fix](#after-the-fix)). `Verify-Install.ps1` now times a new connection
  and fails when it's slow, and `Upgrade-Tide.ps1` warns; before, nothing in TIDE said so.
- **On the small database, SQL Server is idle and fast.** In 30 days of Query Store, no TIDE query averages over 1.3 ms except
  EF's own schema query; the busiest are the job lease heartbeats. The network from AppA to DBA is under 1 ms
  (`SELECT 1` median 0.16 ms on an open connection).
- **Memory per circuit is about 0.5–1.4 MB** (20 open tabs on Triage added 24–27 MB of private memory on the small
  database; 10 added 5 MB at volume).
- **Search at volume is within ADR 0011's expectations but not instant:** an indicator search takes about 490 ms, a CVE
  about 390 ms, a word about 140 ms (10,000 articles, 5,000 actions).

## The environment and how it was measured

| | |
|---|---|
| Web server | Server22-AppA: Windows Server 2022, 4 vCPUs (QEMU), 12 GB RAM. IIS site `TIDE`, pool `TIDE` as the gMSA `AD\svc-tide$`, in-process hosting, `startMode=AlwaysRunning`, `preloadEnabled=false`. Shared with the CaseBook site. |
| Build | The development build of `feat/diagnostics-sign-in-protocol` (on `d8105e5`), .NET 10.0.12, Environment Production. |
| Database | Server22-DBA: SQL Server 2022 RTM (16.0.1000.6, no cumulative update), Enterprise Evaluation, 2 CPUs, 8 GB RAM, `max server memory` unset. Database `Tide`: compatibility 160, RCSI on, Query Store on (read-write), 82 migrations. |
| Data | First **nearly empty**: 6 articles, 12 briefs, 1,010 feed items, 1,767 CVE records, 470 adversaries, 52,112 job runs. Then filled to the scale harness's volume ([at volume](#at-volume)). |
| Sign-in | Windows Negotiate. Every client here was on AppA itself, so every sign-in was **NTLM** (loopback); domain clients elsewhere get Kerberos, which Diagnostics confirms for another user today. |

How:

- **Server response.** .NET `HttpClient` with the signed-in Windows account, 3–10 requests a page; IIS `time-taken`
  and TIDE's own Performance panel for comparison.
- **Real browser.** Headless Microsoft Edge 158 (installed), driven over the DevTools protocol by a small script and
  by Playwright 1.65.1 (the repo's pinned version, from `tools/screenshots`, with `channel: 'msedge'`), with
  `--auth-server-allowlist=*.jameseashley.com` so it signs in as the current user. Navigation Timing for the
  document; the `/_blazor` WebSocket's first and last render frames for the circuit; a `MutationObserver` for
  clicks.
- **Interactions.** Triage's *Newest* / *Likely used* toggle (read-only; it re-reads the inbox, and its preference
  is kept in the throwaway browser profile), and clicks on the sidebar's links (the router is interactive,
  `<Routes @rendermode="InteractiveServer">`, so these run over the circuit with no HTTP request).
- **Database.** Read-only queries on Server22-DBA: Query Store (30 days), `sys.dm_os_wait_stats`,
  `sys.dm_exec_connections`, the error log's listening addresses. Network: ping, TCP connect to 1433, `SELECT 1` on
  an open connection, and connection open time with and without a protocol prefix.
- **Load.** A closed loop with no think time over 12 signed-in pages, 1 to 40 workers for 20 s each, from AppA itself.
  A worker with no think time asks far more than an analyst does, so read each level as many more people.

**Caveats.** The load generator and browsers ran on the web server, sharing its 4 vCPUs. Another session was
building and running tests on AppA from 03:50 to 03:53; nothing here is taken from that window, and the stalls seen
in it were later shown to be the database connection, not the build. The app pool was **not** recycled for this
report (the request was declined), so the cold-start figures come from the four starts the logs recorded earlier
that day.

## Results

### 1. Cold start

From the IIS log and the ASP.NET Core Module's "started successfully" events (1032) for today's four starts:

| Start (local) | First `/health` after it (IIS `time-taken`) |
|---|---|
| 02:07 | 7,354 ms |
| 02:39 | 5,506 ms |
| 02:40 | 5,168 ms |
| 03:09 (after a reboot) | 5,916 ms |
| 03:11 | 4,665 ms |

So **4.7–7.4 s from the first request to `Healthy`**, including the migration check ("Schema: applied by the app at
start") and the job history restore. At least one new SQL connection, about 2 s here, sits on that path, and likely
more (start-up, `/health`'s own query, the job lease). A circuit reconnecting during a start waited 3.7 s
(`/_blazor/negotiate` at 08:11:40).

Whether the app starts without a request (the pool is `AlwaysRunning` but not `preloadEnabled`) couldn't be
settled. After the 02:58 reboot, no job ran until a request at 03:09:39, but WAS had also disabled the TIDE pool at
boot (events 5021, 5057, 5059 at 02:58:11: the known gMSA boot race), so that gap has two possible causes. See
[not measured](#not-measured-and-why).

### 2. Page timings

Warm, server side (`HttpClient`, the median of 9 after the first; IIS `time-taken` agrees), and in a real browser
(Edge, the mean of runs 2 and 3, a full page load each):

| Page | Server, warm | Size | Browser: load event | Browser: circuit settled |
|---|---|---|---|---|
| `/` (Today) | 23 ms | 26 KB | 52 ms | 105 ms |
| `/triage` | 61 ms | 96 KB | 108 ms | 179 ms |
| `/articles` | 23 ms | 19 KB | 48 ms | 97 ms |
| `/briefs` | 20 ms | 18 KB | 48 ms | 89 ms |
| `/actions` | 21 ms | 24 KB | 50 ms | 115 ms |
| `/search?q=ransomware` | 34 ms | 17 KB | 68 ms | 130 ms |
| `/trends` | 23 ms | 70 KB | 64 ms | 131 ms |
| `/reports` | 21 ms | 34 KB | 58 ms | 116 ms |
| `/workload` | 20 ms | 17 KB | 45 ms | 86 ms |
| `/library` | 22 ms | 24 KB | 46 ms | 101 ms |
| `/stories` | 18 ms | 17 KB | 48 ms | 93 ms |
| `/metrics` | 19 ms | 19 KB | 50 ms | 92 ms |
| `/coverage` | 22 ms | 19 KB | 50 ms | 95 ms |
| `/published` | 22 ms | 16 KB | 46 ms | 90 ms |
| `/rotation` | 21 ms | 21 KB | 46 ms | 93 ms |
| `/notifications` | 22 ms | 22 KB | 45 ms | 89 ms |
| `/adversaries` | 23 ms | 19 KB | 47 ms | 100 ms |
| `/stack` | 23 ms | 17 KB | 43 ms | 90 ms |
| `/admin` | 25 ms | 23 KB | 54 ms | 171 ms |
| `/admin/system` (Diagnostics) | 63 ms | 50 KB | 94 ms | 196 ms |
| `/help` | 28 ms | 149 KB | 64 ms | 132 ms |

Each page loads 44 resources; after the first page they come from the browser's cache.

**First visit in a fresh browser** (Playwright, Triage): TTFB 89 ms, `DOMContentLoaded` 546 ms, `load` 550 ms,
circuit settled at 831 ms.

**Cold page renders** (the first render of each page in the process) cost 30–250 ms more than warm ones: `/search`
256 ms, `/trends` 248 ms, `/actions` 222 ms, `/articles` 144 ms, `/admin/system` 181 ms. That's JIT and first-use cost,
paid once per page after each start.

**Stalls.** Fourteen signed-in requests in today's IIS log took 1.5–4.2 s, all on `/`, `/triage`, `/library` or
`/admin/system`. Those whose connections were still open on Server22-DBA when checked
(`sys.dm_exec_connections.connect_time`) each fall on a new TIDE connection opened in that second: the burst on `/`
at 08:51:48–53 (a connection at 08:51:50) and all four from 09:09 on. The others' connections had since been closed
by the pool, so they couldn't be matched; nothing else was found that takes about 2 s. For example, `/triage` at 09:09:00–04 took 4,084 ms while two connections opened
at 09:09:02 and 09:09:04, and `/library` took 2,023 ms while two opened at 09:09:58 and 09:10:00. A probe on `/` every
3 s for 8 minutes, and another cycling four pages every 15 s for 7 minutes, saw none (median 25 ms, max 103 ms),
because they kept the pool's connections in use. TIDE's Performance panel shows the same: `/` median 23 ms,
slowest 4.2 s; `/triage` median 64 ms, slowest 4.1 s.

### 3. The Blazor circuit

- **Transport: WebSockets, always.** Diagnostics › Connections: "All 66 since the app started used WebSockets"; no
  Server-Sent Events or long polling. IIS logs every `/_blazor` as 101, including another user's over Kerberos.
- **In-app navigation** (sidebar clicks over the circuit, 47 of them, click to the page's DOM settled): median
  **16 ms**, p90 53 ms, max 156 ms. Briefs, Stories, Stack and Published take 8–13 ms; Trends about 47 ms; Triage
  about 82 ms; **Articles about 150 ms every time** (the most of any page, not explained; there's no deliberate delay
  in `Articles.razor`).
- **A click's round trip** (Triage's sort toggle, click to the pressed state drawn): median **2.7 ms**, p90 6 ms, max
  8 ms, on loopback. Add the network's round trip for a remote analyst.
- **Twenty circuits clicking at once** (20 tabs toggling at the same moment, 40 clicks): median 38.5 ms, p90 258 ms,
  max 458 ms. Opening those 20 tabs made the pool open two more connections (09:18:16 and 09:18:18).
- **TIDE's own figure for page events** (the Performance panel, 1,302 events): median 0.3 ms, 95th percentile 5.7 ms,
  slowest 24 ms. None was over `Diagnostics:SlowEventMs`.

### 4. The database

- **Round trip AppA → DBA:** ping under 1 ms; `SELECT 1` on an open connection: median 0.16 ms, p95 0.22 ms (200
  queries).
- **Opening a connection:**

  | `Server=` | Opening a new connection (`Pooling=False`, 3 tries) |
  |---|---|
  | `Server22-DBA` (as configured) | 4,009 / 4,005 / 3,988 ms |
  | `np:Server22-DBA` | 4 / 3 / 3 ms |
  | `tcp:Server22-DBA,1433` | fails after 14.4 s: refused |

  A plain TCP connect to 1433 is "actively refused" after about 2,020 ms every time: Windows retries a refused
  connection before giving up. SQL Server's error log shows it listening on TCP only for the dedicated admin connection
  (`127.0.0.1:1434`, `::1:1434`). Every TIDE session (and CaseBook's) is `net_transport = Named pipe`, Kerberos,
  encrypted. (The 4 s above is `System.Data.SqlClient` from PowerShell; TIDE's `Microsoft.Data.SqlClient` paid about
  2 s per connection, judging by the IIS log.)
- **Query Store, 30 days (1 Nov to 1 Dec):** the most total time goes to the job lease's heartbeat (`JobProcesses`
  and `JobLeases`, about 47,000 runs each, 0.04–0.11 ms on average) and the sources read by the feed pass (0.18 ms).
  The slowest on average is EF's schema query at start-up (120 ms, 9 runs). Of TIDE's own queries, one reads more than
  a few hundred pages: `JobRunLog.RestoreAsync`'s "latest failure" lookup (1,086 logical reads, 10 ms, once a job at
  start-up). With no failed run in the history, it walks every one of that job's rows by `IX_JobRuns_Job_StartedAtUtc`
  looking for one with `Succeeded = 0`. It grows with the history: about 24,000 rows a job now, about 43,000 at the
  30-day steady state (`JobRunLog.Keep`).
- **Waits:** nothing TIDE causes. The top waits are `PREEMPTIVE_OS_QUERYREGISTRY` and Extended Events (the server's own
  sessions) and `WRITELOG` (1 ms average). `LCK_M_X`: 24 waits averaging 837 ms since August, too few to place.
- **Slow commands TIDE logged** (event 7201, over 500 ms): six on SQLite (a test run on this box, not the site) and
  one on SQL Server (808 ms at 03:51:07, the search index's dirty-row read, which Query Store times at under 1 ms
  on the server; the time was spent on AppA during the build).

### 5. Concurrent load

12 signed-in pages at random, no think time, 20 s a level, from AppA:

| Workers | Requests | Errors | Req/s | p50 | p90 | p99 | Max | AppA CPU (avg / max) | w3wp working set |
|---|---|---|---|---|---|---|---|---|---|
| 1 | 706 | 0 | 35 | 22 ms | 53 ms | 66 ms | 163 ms | 33% / 42% | 396 MB |
| 2 | 932 | 0 | 47 | 25 ms | 63 ms | 93 ms | 2,055 ms | 37% / 56% | 482 MB |
| 5 | 1,523 | 0 | 76 | 42 ms | 90 ms | 193 ms | 2,076 ms | 61% / 75% | 603 MB |
| 10 | 1,732 | 0 | 87 | 63 ms | 130 ms | 2,081 ms | 2,242 ms | 71% / 77% | 639 MB |
| 20 | 1,854 | 0 | 93 | 95 ms | 216 ms | 2,230 ms | 6,188 ms | 78% / 83% | 613 MB |
| 40 | 1,919 | 0 | 96 | 130 ms | 315 ms | 6,520 ms | 10,778 ms | 78% / 88% | 817 MB |

- **Where it bends:** throughput flattens at about 90 requests a second from 10 workers on; past that, each worker
  adds latency, not throughput. The CPU (shared with the load generator) is the limit. At 40 workers the median is
  still 130 ms; Triage is the slowest page throughout (57 ms alone, 332 ms median at 40).
- **The tail is the connection pool growing.** During the run TIDE opened 37 new connections (09:22:34 to 09:24:35;
  47 TIDE sessions after it). Each costs about 2 s here, and a pool opens them one after another, so a burst that
  needs several waits for several in a row: 2 s at 2–10 workers, 6–11 s at 20–40.
- No errors, no 429s (pages aren't rate limited), no failed circuits.

### 6. What TIDE measures about itself

- **`/health`** `Healthy` in 2–40 ms warm; **`/health/live`** 1 ms; **`/health/jobs`** `Healthy`, 1–7 ms.
- **Diagnostics › Performance** agrees with the outside measurements (requests median 23 ms, p95 64 ms; the 4.1–4.2 s
  slowest are the connection stalls above) and lists the one slow SQL Server command. It reports memory 325 MB, of which
  45 MB is .NET heap, and 5 thread-pool threads.
- **Diagnostics › Background jobs:** none failing, overdue or hung. **Sources:** all 3 failing (HackerNews,
  BleepingComputer, RecordedFuture: the lab has no route to them); the back-off keeps that cheap.
- **Memory per circuit** (the open question in [performance.md](../reference/performance.md#memory-and-connections)):
  w3wp's private memory went from 165 MB to 189–192 MB with 20 tabs open on Triage, so about **1.2–1.4 MB a circuit**
  for that page, measured from outside. Closed abruptly, the 20 circuits stayed (201 MB) for the 20-minute retention.

## After the fix

With the user's go-ahead, TCP/IP was turned on for SQL Server on Server22-DBA (`Tcp\Enabled = 1`; port 1433 was
already set under IPAll; the Domain firewall profile, which applies there, is off) and the SQL Server service was
restarted at about 04:35 (4 s; SQL Agent started again). Then:

- **Opening a new connection:** 29 ms the first time, then 2–4 ms (it was about 4,000 ms). TIDE's 8 connections came
  back over **TCP**, Kerberos, encrypted. `/health` and `/health/jobs` stayed `Healthy`.
- **Load,** the same test as [above](#5-concurrent-load):

  | Workers | Req/s | p50 | p90 | p99 | Max | Before: p99 / max |
  |---|---|---|---|---|---|---|
  | 10 | 143 (was 87) | 59 ms | 123 ms | 190 ms | 566 ms | 2,081 / 2,242 ms |
  | 40 | 146 (was 96) | 247 ms | 443 ms | 674 ms | 821 ms | 6,520 / 10,778 ms |

  The limit is now the CPU (91–100% on AppA, shared with the load generator).
- **`Verify-Install.ps1`** (the new check, run from this branch): "A new database connection opens in 3 ms over TCP";
  all checks passed. Against a connection string naming a closed port it fails with the fix.
- **A start:** the site was then upgraded from this branch (`Upgrade-Tide.ps1 -Build`, 04:45; its preflight said "A
  new database connection opens in 3 ms over TCP"). The first `/health` after the start took **2,672 ms** in IIS,
  against 4.7–7.4 s for the five starts before the fix; the whole upgrade, backups and warm-up included, took 17 s.

## At volume

**The data.** With the user's go-ahead, the dev database was filled with the scale harness's data set
(`tests/Tide.IntegrationTests/Audit/ScaleSeed.cs` at factor 1), by a small console program writing through
`AppDbContext` with `SearchDirtyInterceptor`, adapted to a database that already has data: brief dates already taken
skipped, keys prefixed `scale-`, the rotation left alone, its feed source (`Scale feed`) turned off so intake never
polls it. A `COPY_ONLY` backup was taken first (`Tide-preseed-20261201-044750.bak`, verified, in Server22-DBA's
default backup folder). After it: 10,002 articles, 2,004 briefs, 5,000 actions (with 10,000 comments, 15,000 events,
15,000 checklist items, 500 hunts), 50,505 feed items (5,500 New), 2,000 metric values. Seeding took 41 s.

Two backlogs were measured:

- **Heavy:** as seeded, 5,491 New items older than the age cutoff (the seed spreads 50,000 items over five years).
  Plausible for a team with several busy feeds that rarely dismisses.
- **Steady state:** what the daily prune leaves (`IntakeService.PruneAsync`: New items fetched more than
  `Intake:RetentionDays`, 90, ago), done by hand with the same condition on the seeded feed only (4,784 rows): 716
  New, 707 of them past the age cutoff, 45,721 feed items in all.

**The search index** (`ArticleSearchIndex`, the `search-index` job) built the 10,000 seeded articles' rows in about
100 s, 1,000 a run at about 11.5 s a run (about 11.5 ms an article; [performance.md](../reference/performance.md)
gives about 4 s for all 10,000 on SQLite). A one-off after a bulk change; searches use the old path meanwhile.

### Pages

Server time (`HttpClient`, median of 5 after the first), small database against the scale data:

| Page | Small | Heavy backlog | Steady state |
|---|---|---|---|
| `/help` (reads no data of its own) | 28 ms | 140 ms | 87 ms |
| `/` Today | 23 ms | 155 ms | 152 ms |
| `/triage` | 61 ms | 450 ms | 335 ms |
| `/articles` | 23 ms | 153 ms | 104 ms |
| `/actions` | 21 ms | 142 ms | 99 ms |
| `/trends` | 23 ms | 171 ms | 120 ms |
| `/reports` | 21 ms | 173 ms | 91 ms |
| `/adversaries` | 23 ms | 251 ms | 231 ms |
| `/search?q=ransomware` | 34 ms | 157 ms | 136 ms |
| `/search?q=CVE-2025-0042` | — | 374 ms | 389 ms |
| `/search?q=10.1.2.9` (an indicator) | — | 607 ms | 493 ms |
| `/admin/system/audit` | — | 142 ms | 87 ms |

Every page carries the same floor: 115 ms with the heavy backlog, 60–65 ms at the steady state. In a real browser at
the heavy backlog, a fresh browser's Triage load took 923 ms (TTFB 532 ms, circuit settled at 1.2 s), and moving
between pages over the circuit a median of 33 ms (16 ms on the small database): Articles 146 ms, Trends 109 ms,
Today 87 ms, Reports 77 ms. The sidebar's count is drawn after the page, so in-app navigation doesn't wait for it, but
the server still pays for it on each.

### Where the time goes

`sys.dm_exec_query_stats` read before and after ten requests of each page, at the heavy backlog:

| Page | SQL per request | Statements | Logical reads | The biggest |
|---|---|---|---|---|
| `/help` | 156 ms | 8 | 162,550 | the sidebar's aged-New read: 126 ms, 161,471 reads |
| `/` | 258 ms | 24 | 205,988 | the sidebar's read (147 ms); the brief's candidate articles (`@briefId`, `@since`: 77 ms, 43,051 reads) |
| `/triage` | 567 ms | 56 | 494,552 | the aged-New read **twice** (`TallyAsync`'s Older fold and the sidebar: 310 ms); the inbox read (`@filter_Status`: 185 ms, 161,601 reads) |
| `/search?q=10.1.2.9` | 624 ms | 32 | 395,252 | related articles' `LIKE` (221 ms); the actions and comments `LIKE` counts and reads (103–109 ms each, 109,000–121,000 reads); the sidebar (151 ms) |
| `/search?q=ransomware` | 320 ms | 23 | 214,839 | the sidebar (152 ms); the articles' `LIKE` (74 ms) |
| `/adversaries` | 194 ms | 12 | 163,771 | the sidebar (135 ms); every article's `Actors` (20 ms) |

The sidebar's read is `IntakeService.AgedAmongAsync`, through `OlderCount`, from `NewCountAsync`, which `NavMenu` calls
on every page for anyone who can write articles:

```sql
SELECT f.Id, f.SourceId, f.Title, f.Cves, f.PublishedAtUtc, f.FetchedAtUtc, f.Status, SUBSTRING(f.Excerpt, 1, 400)
FROM FeedItems f JOIN Sources s ON f.SourceId = s.Id
WHERE s.IsRetired = 0 AND f.Status = 0 AND f.FetchedAtUtc < @cutoff
```

Each aged item is read whole (title, CVEs, 400 characters of excerpt) to run the "what we run" matcher and the KEV and
EPSS exemption in memory, only to be counted. And SQL Server's plan scans `Sources`, seeks `IX_FeedItems_SourceId` for
each active source and looks up every one of its items in the clustered index before filtering on status and date
(estimated 62 rows), so it reads the whole feed table whatever the backlog. Statistics were current and a fresh compile
chose the same plan. The same query at the steady state (707 rows):

| Variant | Time |
|---|---|
| As the app runs it | 72–84 ms |
| Forced to `IX_FeedItems_Status_FetchedAtUtc_SourceId` | 8–11 ms |
| `COUNT(*)` only (the index alone) | 2–4 ms |

At the heavy backlog: 121–136 ms, 50–55 ms and 2–4 ms. Triage's inbox read (`@filter_Status`) has the same shape.

**The fix, on this branch (not yet deployed).** `IntakeService` now reads the retired sources' ids first (a few,
usually none) and leaves their items out by id instead of joining `Sources`, so the aged-item read seeks the status
index. And a process-wide `AgedCountCache` (a singleton) keeps the aged count for 30 s against how many new items are
past the cutoff: while that number holds, the badge is two index counts and reads no rows. Triaging, pruning or a new
item ageing changes the number and the next badge reads again; what doesn't (an Our stack entry, a CVE newly
KEV-listed) shows within 30 s. Triage's second fold is now served from the cache too. Measured on Server22-DBA at the
steady state (632 aged rows, 10 runs each):

| Query | Median |
|---|---|
| The aged-item read, joined to `Sources` (before) | 70.9 ms |
| The same read, retired sources left out by id (after) | 5.7 ms |
| The count past the cutoff (each cached badge) | 0.3 ms |

Tests: `IntakeServiceTests.TheSidebarsCount_ReadsTheAgedItemsOnce_…` (the cache, what refreshes it and the 30 s
lifetime) and `HotScanIndexTests.TheSidebarsAgedItemRead_SeeksTheStatusIndex_WithoutJoiningSources` (the plan). The
query budget's Today and Triage rows still pass.

**After the fix, deployed** (Upgrade-Tide `-Build` from this branch at 12:41, Verify-Install 11/11; steady state, 745
New items, 632 past the cutoff). The sidebar is now three statements a page (the retired ids, the count past the cutoff,
the New count): about 0.3 ms and 28 reads, against 72–84 ms and 161,000 reads.

| Page | Server time, steady state: before → after | SQL reads a request after | What's left |
|---|---|---|---|
| `/help` | 87 → 16 ms | about 30 | nothing |
| `/` Today | 152 → 102 ms | 43,900 | the brief's candidates (57 ms, 43,051 reads) |
| `/triage` | 335 → 178 ms | 155,100 | the inbox read (72 ms, 146,314 reads) |
| `/search?q=ransomware` | 136 → 130 ms | 52,800 | the articles' `LIKE` (52 ms) |
| `/search?q=10.1.2.9` | 493 → 483 ms | 245,400 | related articles' `LIKE` (217 ms), the actions and comments scans |

("Before" is the steady-state column of the pages table above; the after times are medians of 10 with SQL measured
around them. Search pages barely move because the badge was the smaller part of them.)

The same stepped load test (12 pages, no think time, 20 s a level):

| Workers | Steady before: req/s | p50 | p99 | After: req/s | p50 | p99 |
|---|---|---|---|---|---|---|
| 1 | 7.6 | 97 ms | 323 ms | 15.9 | 38 ms | 198 ms |
| 5 | 13.5 | 337 ms | 1,329 ms | 39.5 | 78 ms | 490 ms |
| 10 | 14.8 | 600 ms | 2,189 ms | 48.1 | 135 ms | 800 ms |
| 20 | 15.8 | 1,085 ms | 3,984 ms | 49.8 | 247 ms | 1,560 ms |

No errors. **Throughput is about 3.3 times what it was.** Server22-DBA still reaches 96–100% CPU at 20 workers
(AppA 40–47%), so the 2-CPU instance is still the limit, but each request now costs it about 36 ms of CPU instead of
130. Over a 10-worker run (34.9 s of SQL CPU), the badge no longer shows among the top statements. The rest is spread
out: Triage's inbox read 20% (86 runs, 146,000 reads each: the same `Sources` join), article search 13%, Today's
brief candidates 13%, search's prose `COUNT` 9%, then Trends and Reports' tag, technique and article reads at 4–5% each.

### Load

The same stepped test (12 pages, no think time, 20 s a level):

| Workers | Heavy: req/s | p50 | p99 | Steady: req/s | p50 | p99 |
|---|---|---|---|---|---|---|
| 1 | 5.7 | 147 ms | 480 ms | 7.6 | 97 ms | 323 ms |
| 5 | 9.0 | 524 ms | 1,760 ms | 13.5 | 337 ms | 1,329 ms |
| 10 | 10.5 | 892 ms | 3,227 ms | 14.8 | 600 ms | 2,189 ms |
| 20 | 10.6 | 1,786 ms | 5,778 ms | 15.8 | 1,085 ms | 3,984 ms |

No errors. **Server22-DBA is the limit:** its CPU (2 vCPUs) sampled at 94–100% through a 20-worker run, with 307 s of
`SOS_SCHEDULER_YIELD` signal wait in 20 s (queries waiting for a CPU), while AppA ran at 42%. Over 300 requests at 10
workers (steady state), SQL Server spent 37.7 s of CPU: **69% on the sidebar's read** (333 runs: one a page, two on
Triage), 7% on Triage's inbox read, 4% on the brief's candidates, 4% on article search; nothing else over 2%.

What it means for a team: an analyst's page costs SQL Server about 130 ms of CPU, so this 2-CPU instance serves about
15 pages a second in all. Ten analysts clicking every few seconds stay well under that; a burst (a meeting's followers
all opening Today, an upgrade's reconnect) queues behind it, and so does anything else on the instance.

### The circuit and memory at volume

- A click's round trip (Triage's sort toggle, 30 clicks): median 3.9 ms, p90 11 ms, max 18 ms (2.7 / 6 / 8 ms on the
  small database). Ten circuits clicking at once: median 9.6 ms, max 38 ms.
- Ten Triage circuits added about 5 MB of private memory (0.5 MB each), against 1.2–1.4 MB each for 20 on the small
  database: the range to plan with is **0.5–1.4 MB a circuit**, read from outside the GC heap.

## Findings, ranked

1. **At volume, the sidebar's Triage badge is most of the database's work.** `NavMenu` → `NewCountAsync` →
   `OlderCount` reads every aged New item in full, on every page for every analyst, and SQL Server's plan reads every
   feed item to find them. It adds 65–130 ms to every page, takes 69% of SQL Server's CPU and caps the app at 10–15
   requests a second on this 2-CPU instance. [performance.md](../reference/performance.md#indexes-that-matter) says
   the sidebar's count reads the status index alone; its `COUNT` does (2–4 ms), but the aged-item fold beside it
   doesn't. Triage runs the fold twice and its inbox read has the same plan.
2. **Every new SQL connection cost 2–4 s, because SQL Server on Server22-DBA accepted only Named Pipes.** *Fixed
   2026-12-01.* It was the only slowness on the small database: the first click after a quiet spell, Today, Triage and
   the Library when the pool needed another connection, every cold start, and the tail under load. Nothing in TIDE
   reported it; `Verify-Install.ps1` and `Upgrade-Tide.ps1` now do. Check production's instance.
3. **Search at volume:** an indicator search about 490 ms, a CVE about 390 ms, a word about 140 ms. The indicator
   search's cost is the prose scan of actions and comments (`LIKE` over 5,000 actions and 10,000 comments, about
   110,000 reads each) and the related articles' `LIKE`; ADR 0011 accepts this, and these are its first SQL Server
   numbers.
4. **Today's brief candidates read 43,000 pages** (77 ms) for the articles of the last 14 days.
5. **A cold start took 4.7–7.4 s to `Healthy`** before the connection fix and 2.7 s after; JIT adds 30–250 ms to each
   page's first render.
6. **The app may not start, and its background jobs may not run, until a request arrives after a recycle or reboot**
   (`preloadEnabled` false). Not proven: the one reboot was confounded by the gMSA boot race.
7. **The search index rebuilds at about 11.5 ms an article on SQL Server** (10,000 in 100 s), about 30 times
   performance.md's SQLite figure. Background only.
8. **`JobRunLog.RestoreAsync` scans a job's whole history** for its last failure when it has none (1,086 reads, 10 ms a
   job at start-up).
9. **Articles takes about 150 ms to draw over the circuit** on the small database and at volume alike.
10. **Server22-DBA is SQL Server 2022 RTM with no cumulative update, 2 vCPUs, and `max server memory` unset.** The 2
    vCPUs are what finding 1 saturates.

## Suggested fixes, ranked by impact

1. **Make the sidebar's badge cheap** (finding 1). Any one of these removes most of the database's load; together they
   make the badge a few milliseconds:
   - Count in SQL what can be counted there, and fold in only what can't: read the aged items' ids, titles and CVEs
     (no excerpt) only when the "what we run" list or the KEV/EPSS exemption could change the answer, or keep the
     aged-out decision on the row once made.
   - Cache the badge process-wide for a short time (say 30 s), dropped when a feed item changes (`ChangeFeed` already
     carries those topics), so one read serves every analyst's navigation.
   - Fix the plan: filter by the active sources' ids (a handful, read once) instead of joining `Sources`, so SQL
     Server seeks `IX_FeedItems_Status_FetchedAtUtc_SourceId` (8–11 ms instead of 72–84 ms here); and have Triage
     work the fold out once, not twice.
   Then add `NewCountAsync` to the query budget (`QueryBudgetTests`) with rows read, so it can't grow back.
   *Done on this branch and deployed to dev (3.3 times the throughput):* the plan fix and a 30 s cache keyed on the number past the cutoff (rather
   than dropped through `ChangeFeed`), with a plan test and a cache test; the query budget already counts
   `NewCountAsync` in Today. Still open: reading less of each aged item, and keeping the decision on the row.
2. **TCP/IP on SQL Server.** *Done, with the check in `Verify-Install.ps1` (fails) and `Upgrade-Tide.ps1` (warns),
   `Measure-TideSqlConnection` and `Get-TideSqlConnectionVerdict` in `deploy/lib/TideSql.ps1`, a troubleshooting entry
   and TCP/IP in INSTALL.md's prerequisites.* Still open: the same check on Diagnostics.
3. **Size SQL Server for it until fix 1 lands:** 4 vCPUs on Server22-DBA would roughly double what this instance serves.
4. **Today's brief candidates:** bound the read by an index on `Articles.CreatedAtUtc` the query can seek (it has one;
   check why the plan reads 43,000 pages) or read only the columns the list shows.
5. **Settle preload:** recycle the TIDE pool once, send no request for a minute, and look for job runs and TIDE sessions
   on Server22-DBA. If none, have `Install-Tide.ps1` set `preloadEnabled=true` (with Application Initialization).
6. **The search index rebuild:** profile one 1,000-article run on SQL Server (11.5 s) for row-at-a-time writes.
7. **`JobRunLog.RestoreAsync`:** an index including `Succeeded`, or ask for the last failure only when there is one.
8. **Look at Articles' render** on the circuit (about 150 ms).
9. **Patch Server22-DBA** to a current cumulative update and set `max server memory`.

## Not measured, and why

- **A controlled cold start, and whether jobs start without a request.** Recycling the pool was declined for this run.
  The test in fix 5 settles both in about two minutes, and drops any open circuits.
- **Kerberos sign-in timings and a remote analyst's latency.** Every client was on AppA, so every sign-in was NTLM over
  loopback, and click round trips have no network in them.
- **Circuit memory on the heavy pages** (present mode, the article editor). Only Triage was measured.
- **Load from separate machines and as separate people.** One account and one client box; real Kerberos sign-ins and
  per-person rate limits weren't exercised.
- **Volume beyond the scale harness,** and its data's shape: one feed holds nearly all the feed items, and the seeded
  text is short and repetitive. Real feeds spread items over several sources; the plan in finding 1 reads every active
  source's items either way.

## The data left in place

The scale data is still in the dev database, for further testing. Its rows are recognizable: the source
`Scale feed` (off) and its items, the teams `scale-cyber-defense` and `scale-vuln-mgmt`, the metric group
`scale-queue`, the story "Edge VPN exploitation (scale)", the user `S-1-5-21-TEST-1` ("Test Analyst",
`test@example.com`) who wrote the seeded articles and briefs and is assigned 1,250 of the seeded actions (250 of them
open; 1,000 seeded actions are open in all). Email is off on this server; if it's
turned on, reminders and digests would go to `test@example.com` and `vm@example.org`. To go back, restore
`Tide-preseed-20261201-044750.bak` (taken just before; the only changes since are the seed, the hand-run prune and
background jobs).

## Running it again

The scripts are not in the repo; they were scratch tools for this run, kept in the session's scratchpad (ask for them
if they're wanted under `tools/`):

- `Measure-Pages.ps1`, `Sweep.ps1`, `Probe.ps1`, `Cycle.ps1`: `HttpClient` with `UseDefaultCredentials`, per-page TTFB.
- `cdp.mjs`: headless Edge over the DevTools protocol (`pages`, `interact`, `circuits`, `text` modes).
- `perf-probe.local.mjs` (Playwright, run from `tools/screenshots` after `npm ci --ignore-scripts`): first load, in-app
  navigation, the toggle's round trip.
- `Load.ps1`: the stepped closed-loop load.
- `DbPerPage.ps1`: `sys.dm_exec_query_stats` read before and after a page's requests, for the SQL each one runs.
- `seeder\` (a console project referencing `src/Tide.Infrastructure` and `src/Tide.Application`): the scale data, as
  [at volume](#at-volume) describes; it refuses to run twice (it looks for the `Scale feed` source).
- For the connection finding alone, from AppA:

```powershell
foreach ($s in 'Server22-DBA','np:Server22-DBA') { $c = New-Object System.Data.SqlClient.SqlConnection "Server=$s;Database=Tide;Integrated Security=True;TrustServerCertificate=True;Pooling=False"; $w = [Diagnostics.Stopwatch]::StartNew(); $c.Open(); "$s $($w.ElapsedMilliseconds) ms"; $c.Dispose() }
```
