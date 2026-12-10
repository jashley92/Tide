# 05. Value reporting

- **Theme:** A. One cut, every channel
- **Horizon:** team **Next** (WSJF 4.2) · adoption **Later** (1.0)
- **Size:** M
- **Findings:** [P-19](../evaluation.md#product-and-analyst-workflow) and [P-02](../evaluation.md#product-and-analyst-workflow)
  (build on), [A-12](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0013](../../decisions/0013-trends-count-articles-by-first-brief.md),
  [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md) (05.2 uses the pipeline)

## Problem

Trends, the Monthly report, Team commitments and Brief timeliness are built from TIDE's own records
([screens.md](../../product/screens.md)). They report activity: articles, actions, on-time rates. They don't say what
the intelligence led to: hunts with hits, blocks applied, patches confirmed. A narrative summary for the period would
help, but report numbers are AMBER, so under the default GREEN `Ai:MaxTlp` it is blocked
([ProseAssistService.cs](../../../src/Tide.Application/Assist/ProseAssistService.cs)).

## Who it's for

The TI lead and the leadership who read the Monthly report.

## Outcome and how we'll measure it

- The Monthly report has an outcomes section leadership uses. Measure: the lead quotes it in the quarterly review.

## Add-ons

None. 05.2 needs the local provider ([17](17-local-model-provider.md)) or a policy decision on AMBER to the cloud.

## Dependencies

05.2 needs [16](16-guarded-suggestion-pipeline.md) and [17](17-local-model-provider.md). 05.3 needs
[03](03-reader-response.md) and [04](04-requirements-and-rfis.md).

## Risks

- Outcomes depend on actions being closed with the right outcome. Mitigation: show the share of actions closed
  without one.

## Features

| Id | Feature | Size |
|---|---|---|
| 05.1 | "Intelligence that led to action" | M |
| 05.2 | Executive summary draft | M |
| 05.3 | Reader response and requirement sections | S |

## Example stories

### 05.1 "Intelligence that led to action"

**As a** TI lead, **I want** a Monthly report section that counts what our briefs led to, **so that** leadership sees
outcomes.

- **Given** a month, **then** the section counts sweeps with hits, sweeps with none (and the window searched), blocks
  applied, patches confirmed and outreach answered, each with a drill-through to the actions.
- **Given** an action closed with no outcome, **then** it's counted under "closed without an outcome".

Notes: AMBER like other report numbers; held to the team edition's ceiling. CSV with the report's others.

### 05.2 Executive summary draft

**As a** TI lead, **I want** a drafted summary of the period from sections the team has already accepted, **so that**
I start from a checked draft.

- **Given** accepted section assessments and a provider whose ceiling covers AMBER, **when** I ask for a summary,
  **then** a draft fills an unsaved box, every number in it is checked against the material, and each claim names its
  section.
- **Given** no provider covers AMBER, **then** "Copy a prompt" is offered, as today.

## Open questions

- Which outcomes does leadership actually value: hits, blocks, patches, or time to patch?
