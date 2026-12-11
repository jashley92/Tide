# 10. Indicator feed

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Later** (WSJF 1.2) · adoption **Next** (2.0)
- **Size:** L
- **Findings:** [P-06](../evaluation.md#product-and-analyst-workflow), [S-07](../evaluation.md#security-operations-and-integrations),
  [S-11](../evaluation.md#security-operations-and-integrations) (merged)
- **ADRs touched:** [0012](../../decisions/0012-exports-carry-tlp-and-stable-ids.md) (amend: pull by API and TAXII;
  push only through an optional sidecar), [0016](../../decisions/0016-api-tokens-scopes-and-signed-webhooks.md)
  (new scope)

## Problem

Indicators leave TIDE as files a person downloads. `ExportScope` is Article, Brief, Story and Lookup, served outside
`/api/v1`, so a token can't reach it ([ExportService.cs](../../../src/Tide.Application/Exports/ExportService.cs)).
`GET /api/v1/briefs/{day}` does return a day's indicators nested per article, cut to the token's TLP
([ApiService.cs](../../../src/Tide.Application/Api/ApiService.cs)), but there's no "indicators changed since", no EDL
that a firewall polls, and no TAXII server, which Sentinel, XSIAM, Splunk, MISP and OpenCTI all consume
([integrations.md](../../operations/integrations.md): "TIDE has no SIEM connection").

## Who it's for

SOC and detection engineers; firewall owners; ISAC partners; adopters evaluating TIDE as a source.

## Outcome and how we'll measure it

- Controls pull TIDE's indicators. Measure: distinct tokens calling the indicators or EDL endpoints weekly.
- Nothing above a token's ceiling leaves. Measure: leak tests per format and ceiling.

## Add-ons

- **Optional push sidecar** (10.5): a signed PowerShell scheduled task in `deploy/` that reads `/api/v1/indicators` and
  pushes to CrowdStrike IOC management or the Sentinel upload API. Ops cost: one task and one vendor credential. TIDE
  runs unchanged without it.
- The TAXII 2.1 server (10.3) is plain HTTP inside Tide.Web, not a sidecar.

## Dependencies

[09.1 and 09.2](09-indicator-lifecycle.md) so expired and warning-listed values are left out; [26](26-guardrails-as-tests.md);
[06.1](06-webhooks-with-their-own-ceiling.md) before 10.4.

## Risks

- A feed amplifies a bad indicator into blocks. Mitigation: warning list, expiry, and GREEN-capped tokens by default.

## Features

| Id | Feature | Size |
|---|---|---|
| 10.1 | `GET /api/v1/indicators` | M |
| 10.2 | Plain-text EDL per type | S |
| 10.3 | Read-only TAXII 2.1 server | L |
| 10.4 | Indicators in `brief.sent` | S |
| 10.5 | Push sidecar | M |

## Example stories

### 10.1 `GET /api/v1/indicators`

**As a** detection engineer, **I want** to pull indicators added or changed since a time, **so that** our SIEM's
watchlist stays current.

- **Given** a token with a new `indicators:read` scope at GREEN, **when** it calls
  `GET /api/v1/indicators?since=…&type=domain&format=stix`, **then** it gets indicators from articles at or under the
  lower of the token's and team ceiling, with stable ids, paged.
- **Given** an expired or warning-listed indicator, **then** it's left out unless `include=expired` is asked for, and
  expired ones are marked `revoked` in STIX.

### 10.2 Plain-text EDL per type

**As a** firewall owner, **I want** a plain-text list per indicator type that PAN-OS or FortiGate polls, **so that** a
block needs no script.

- **Given** `GET /api/v1/edl/ipv4` with a bearer token, **then** the response is one value per line, cut as 10.1.

## Open questions

- Which controls would pull first: PAN-OS, Sentinel, XSIAM, Splunk?
- Do ISAC partners want a TAXII collection from us at all?
