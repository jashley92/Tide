# 22. Operable by a SOC

- **Theme:** D. Trusted by other teams
- **Horizon:** team **Next** (WSJF 3.6; 22.1 and 22.2 go first as quick wins) · adoption **Now** (4.2)
- **Size:** M
- **Findings:** [C-08](../evaluation.md#architecture-and-code-health), [S-09](../evaluation.md#security-operations-and-integrations),
  [S-17](../evaluation.md#security-operations-and-integrations)
- **ADRs touched:** [0001](../../decisions/0001-blazor-server-on-prem.md) (kept: single process),
  [0016](../../decisions/0016-api-tokens-scopes-and-signed-webhooks.md) (additive: an audit scope, per-token addresses
  and team scoping, done under "v1 is additive")

## Problem

Three operational gaps, each small, each the sort a SOC or an operator finds the hard way.

- **Jobs may not start after a reboot.** [Install-Tide.ps1](../../../deploy/Install-Tide.ps1) sets
  `startMode=AlwaysRunning` but never `preloadEnabled`, and nothing installs Application Initialization. 16 hosted
  services, including intake, reminders and escalation, run inside the web process. Perf validation saw no job run
  after a 02:58 reboot until a request at 03:09, though a gMSA boot race confounds it ("Not proven",
  [perf-validation-2026-12.md](../../operations/perf-validation-2026-12.md)).
- **Security events don't reach a SOC.** Downloads log at Information to `Tide.Access`, which IIS doesn't keep
  ([INSTALL.md](../../INSTALL.md), [ExportEndpoints.cs](../../../src/Tide.Web/Api/ExportEndpoints.cs)). The audit log
  is an admin page or a 10,000-row CSV. OTLP carries only ASP.NET Core, Kestrel and runtime meters
  ([Telemetry.cs](../../../src/Tide.Web/Services/Telemetry.cs)).
- **API tokens expire silently and are broad.** Expiry is checked only at sign-in and shown only as a date; nothing
  warns. No address restriction; `actions:write` also grants `WriteArticles`; per-team limits are "not done"
  ([ApiTokens.cs](../../../src/Tide.Application/Api/ApiTokens.cs)).

## Who it's for

Operators, the SOC that monitors TIDE's own access, and administrators who own integrations.

## Outcome and how we'll measure it

- Jobs run within five minutes of a reboot with no visitor. Measure: `JobRunLog` after the next patch night.
- A SOC collects TIDE's security events with its usual agent. Measure: the documented event ids appear in the SIEM.
- No integration breaks on token expiry without two warnings. Measure: tokens that expired while still in use (zero).

## Add-ons

None. The event log source is created by the installer; Windows Event Forwarding, the Splunk forwarder, the Azure
Monitor agent or the XSIAM agent collect it, as they already do on the box.

## Dependencies

None. 22.3 unblocks [23.3](23-red-for-named-people.md) and [20](20-assistant-read-surface.md).

## Risks

- Event log volume. Mitigation: security events only, and a per-minute cap per kind for failures.
- Preload alone may not fix the reboot gap if the gMSA race is the cause. Mitigation: 22.1 confirms on dev first.

## Features

| Id | Feature | Size |
|---|---|---|
| 22.1 | IIS preload | S |
| 22.2 | Token expiry warnings and renew | S |
| 22.3 | Security event log source | M |
| 22.4 | Audit read API | S |
| 22.5 | TIDE meters over OTLP | S |
| 22.6 | Per-token addresses and team scoping | M |

## Stories

### 22.1 IIS preload

**As an** operator, **I want** TIDE's background jobs to start after a reboot or recycle without anyone opening it,
**so that** overnight reminders and intake aren't late after patch night.

- **Given** the dev server, **when** the app pool is recycled and no request is sent, **then** we record whether
  `JobRunLog` shows runs within five minutes (confirming the gap before the fix).
- **Given** Install-Tide.ps1 or Upgrade-Tide.ps1 runs, **then** the Application Initialization feature is installed
  and the site has `preloadEnabled=true`.
- **Given** Verify-Install.ps1 runs, **then** it fails if either is missing.

Notes: update [INSTALL.md](../../INSTALL.md), [deploy/README.md](../../../deploy/README.md) and DeployScriptTests. No
separate Windows-service worker (see the [not-to-build list](../README.md#stop-or-dont-build)).

### 22.2 Token expiry warnings and renew

**As an** administrator, **I want** to be warned before a used API token expires, and to renew it in one step, **so
that** integrations don't stop on a weekend.

- **Given** a token used in the last 30 days that expires in 14 days, **when** the daily job runs, **then**
  administrators get an email and Diagnostics shows a warning; again at 3 days.
- **Given** "Renew" on the API access page, **then** a new token with the same name, scopes and ceiling is issued,
  shown once, and the old one keeps working until its own expiry.
- **Given** a token unused for 30 days, **then** no warning is sent; it's listed as unused instead.

### 22.3 Security event log source

**As a** SOC analyst, **I want** TIDE's security events in the Windows event log, **so that** our usual agent collects
them.

- **Given** the installer, **then** it registers a "TIDE" event source, and TIDE writes security events there at
  Information with fixed event ids.
- **Given** an access denial, a token sign-in failure, a token issued or revoked, a role mapping change, a ceiling
  change, an export above GREEN, a file download or a refused circuit origin, **then** each writes one event with
  who, what and when, and no article content.
- **Given** a burst of failures from one token hint, **then** at most one event per minute is written for it, with a
  count.

Notes: event ids in [troubleshooting.md](../../operations/troubleshooting.md); a unit test that every id is
documented.

### 22.4 Audit read API

**As a** SOC engineer, **I want** to pull the audit log since a point in time, **so that** our SIEM keeps it.

- **Given** a token with a new `audit:read` scope, **when** it calls `GET /api/v1/audit?since=`, **then** it gets
  audit rows after that time, paged, oldest first.
- **Given** a token without the scope, **then** the call is refused, and the refusal is an event (22.3).

### 22.5 TIDE meters over OTLP

**As an** operator, **I want** TIDE's own counters on the OTLP exporter, **so that** I can alert on failed feeds and
sends.

- **Given** OTLP is configured, **then** TIDE publishes counters for sends, send failures, feed poll failures, webhook
  failures, job durations and token use.
- **Given** OTLP isn't configured, **then** nothing changes.

### 22.6 Per-token addresses and team scoping

**As an** administrator, **I want** to limit a token to known source addresses and to chosen teams, **so that** a
ticket queue's token can't move another team's actions.

- **Given** a token with allowed addresses, **when** a call comes from elsewhere, **then** it's refused and logged.
- **Given** a token scoped to Network, **when** it patches an Identity action, **then** it's refused.
- **Given** a new `actions:write` token, **then** it no longer grants `WriteArticles` unless an administrator ticks
  "also edit articles"; existing tokens keep what they had.

## Open questions

- Does the SOC want events in the Application log under a "TIDE" source, or in a dedicated channel?
- Which tokens exist today, and who owns each?
