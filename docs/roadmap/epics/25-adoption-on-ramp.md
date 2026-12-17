# 25. Adoption on-ramp

- **Theme:** D. Trusted by other teams
- **Horizon:** team **Later** (WSJF 0.6) · adoption **Next** (3.0). 25.1 and 25.5 are quick wins.
- **Size:** M (job size 8)
- **Findings:** [P-14](../evaluation.md#product-and-analyst-workflow), [P-18](../evaluation.md#product-and-analyst-workflow),
  [S-18](../evaluation.md#security-operations-and-integrations), building on [P-01](../evaluation.md#product-and-analyst-workflow)
  and [A-17](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0007](../../decisions/0007-frozen-sends-and-cid-email.md) (a Graph sender keeps frozen-send
  semantics)

## Problem

TIDE has 66 routes and a 1,376-line [screens.md](../../product/screens.md). Many features are opt-in or tucked into
rails; tour, tips and What's new help. A new team has no "start here" per role and no way to switch on the core loop
first. The pieces of a starter kit exist ([ConfigBundle.cs](../../../src/Tide.Application/Operations/ConfigBundle.cs),
[StarterSources.cs](../../../src/Tide.Application/Intake/StarterSources.cs), starter saved queries, playbooks and
outreach templates) but are presented as an admin backup tool. The README lists the edition cut as one bullet among
six and doesn't say TIDE is useful with AI off. Email supports a pickup directory and anonymous relay, but an
Exchange Online-only organization has no documented path ([SmtpClientFactory.cs](../../../src/Tide.Infrastructure/Notifications/SmtpClientFactory.cs)).

## Who it's for

A second team installing TIDE; its administrator and first analysts.

## Outcome and how we'll measure it

- Time from install to the first sent brief. Measure: ask the first adopter; target one week.

## Add-ons

None.

## Dependencies

None for 25.1, 25.2 and 25.5.

## Risks

- A pack leaks this organization's sources or names. Mitigation: packs are built from public sources only and
  reviewed before publishing.

## Features

| Id | Feature | Size |
|---|---|---|
| 25.1 | README leads with the edition cut and "useful with AI off" | S |
| 25.2 | "First week with TIDE" per role | S |
| 25.3 | Team packs and "Start from a pack" | M |
| 25.4 | Features page with modules | L |
| 25.5 | Supported email patterns in INSTALL.md | S |
| 25.6 | Microsoft Graph sender | M |

## Example stories

### 25.3 Team packs and "Start from a pack"

**As a** new team's administrator, **I want** to start from a published pack, **so that** I have sources, tags,
metric groups and templates on day one.

- **Given** a fresh install, **when** I open "Start from a pack", **then** I can preview and import a pack from the
  repository; sources come in paused, as starter sources do today.
- **Given** a pack built for an older schema version, **then** it's refused with the version it needs.

### 25.5 Supported email patterns in INSTALL.md

**As an** operator on Exchange Online, **I want** the supported ways to send documented, **so that** I know TIDE can
send without basic auth.

- **Given** INSTALL.md, **then** it describes an internal relay, an Exchange Online connector by IP or certificate with
  no AUTH, and the pickup directory, each with a test step.

## Open questions

- Which packs can be published without naming this organization or its sources?
- Is a Features page worth its test surface, or do tips and per-role guides suffice?
