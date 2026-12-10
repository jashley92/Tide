# 23. RED for named people

- **Theme:** D. Trusted by other teams
- **Horizon:** team **Later** (WSJF 1.2) · adoption **Next** (2.4). 23.1 and 23.2 are quick wins on their own.
- **Size:** L
- **Findings:** [S-04](../evaluation.md#security-operations-and-integrations), the open test from
  [P-01](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0005](../../decisions/0005-editions-from-one-model.md), [0012](../../decisions/0012-exports-carry-tlp-and-stable-ids.md),
  [0002](../../decisions/0002-permissions-as-code.md) (a new permission atom). Extends TLP handling; the current owner
  decision stays the default.

## Problem

Inside TIDE no page filters by TLP. By an owner decision of 2026-11-03
([editions-and-tlp.md](../../architecture/editions-and-tlp.md)), everyone with `ReadTeamEdition` (Analyst, Manager,
Action owner, Viewer; [Security.cs](../../../src/Tide.Application/Security/Security.cs)) reads RED in every page. Any
of them can download a STIX or CSV export with `?tlp=red`: `ExportService.GatherAsync` checks only `ReadTeamEdition`,
and downloads above GREEN are audited but never blocked ([ExportService.cs](../../../src/Tide.Application/Exports/ExportService.cs)).
TLP 2.0 RED means named recipients only. An adopting organization whose Action owner groups are whole IT teams would
breach its own policy by installing TIDE. No test pins today's behaviour.

## Who it's for

Adopting organizations with a strict reading of TLP:RED; the TI lead; auditors.

## Outcome and how we'll measure it

- An adopter can choose "RED is named" at install. Measure: the choice exists and is leak-tested like the editions.
- Exports above GREEN need a reason. Measure: every such download has a reason in `DownloadAudit`.

## Add-ons

None.

## Dependencies

[26](26-guardrails-as-tests.md); [22.3](22-operable-by-a-soc.md) so RED reads can be seen by a SOC.

## Risks

- Named RED breaks actions raised from a RED article for an owner who isn't named. Mitigation: the action shows a
  redacted article reference; the design must cover every page in the leak-test table.

## Features

| Id | Feature | Size |
|---|---|---|
| 23.1 | Pin today's RED behaviour with a test | S |
| 23.2 | Export-above-GREEN permission and reason | S |
| 23.3 | Named-audience RED, chosen at install | L |

## Example stories

### 23.1 Pin today's RED behaviour with a test

**As a** maintainer, **I want** a test that an Action owner reads a RED article in the team pages, **so that** the
owner decision is pinned and any change to it is deliberate.

- **Given** an Action owner and a RED article, **when** they open the article, search, and export at `?tlp=red`,
  **then** the test asserts today's outcome for each, and the "Needs verification" note in editions-and-tlp.md is
  removed.

### 23.2 Export-above-GREEN permission and reason

**As a** TI lead, **I want** exports above GREEN limited to Analysts and Administrators, with a typed reason, **so
that** a bulk RED download is deliberate.

- **Given** an Action owner, **when** they request `?tlp=amber`, **then** it's refused with "Exports above GREEN need
  the ExportAboveGreen permission".
- **Given** an Analyst exporting above AMBER, **then** they type a reason, which is stored with the download audit.

## Open questions

- Does "RED is team-wide" stay this team's default? (Proposed: yes; 23.3 is an install-time choice.)
- For named RED, who is named by default: the author and Analysts only?
