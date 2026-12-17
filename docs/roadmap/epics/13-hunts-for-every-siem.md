# 13. Hunts for every SIEM

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Later** (WSJF 1.25) · adoption **Next** (2.25). 13.1 and 13.2 can go earlier on their own.
- **Size:** M (job size 8)
- **Findings:** [P-17](../evaluation.md#product-and-analyst-workflow), [A-10](../evaluation.md#ai-and-automation),
  [A-11](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0006](../../decisions/0006-query-dialects-are-templates.md) (kept: TIDE holds no SIEM credentials
  and runs nothing), [0017](../../decisions/0017-detection-rules-are-referenced-and-tagged.md) (kept: a drafted rule
  never counts as coverage), [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md)

## Problem

Hunt queries come in XQL, KQL and Falcon only (`QueryDialects.All` in
[HuntQueries.cs](../../../src/Tide.Application/Actions/HuntQueries.cs)). Splunk and Elastic teams use hand-written or
saved queries with `{{values}}`, which keep the sweep flow but lose per-type generation. A behavioural query written
for one SIEM stays in its language ([SavedQueries.cs](../../../src/Tide.Application/Actions/SavedQueries.cs)). A
detection-coverage gap becomes an action ([DetectionService.cs](../../../src/Tide.Application/Detections/DetectionService.cs)),
but turning it into a rule is entirely manual, although TIDE already parses Sigma
([DetectionParsers.cs](../../../src/Tide.Application/Detections/DetectionParsers.cs)).

## Who it's for

Hunters and detection engineers; adopters on Splunk or Elastic; first-time contributors (a dialect is a good first
PR).

## Outcome and how we'll measure it

- Splunk and Elastic teams get generated sweeps. Measure: sweeps generated per dialect.
- Gap-to-rule time drops. Measure: days from a coverage gap action to a tagged rule, before and after 13.5.

## Add-ons

None. 13.3 to 13.5 use the pipeline ([16](16-guarded-suggestion-pipeline.md)) and, for AMBER context, the local
provider ([17](17-local-model-provider.md)).

## Dependencies

[09](09-indicator-lifecycle.md) for 13.2; [16](16-guarded-suggestion-pipeline.md), [17](17-local-model-provider.md)
and [18](18-ai-quality.md) for 13.3 to 13.5.

## Risks

- An AI-drafted query with a wrong field returns zero rows and records a false "no hits". Mitigation: KQL is parsed
  with Kusto.Language; XQL and FQL fields are checked against the admin's templates; a "no hits" on an AI-drafted
  query asks whether it returned data in a known-good test.

## Features

| Id | Feature | Size |
|---|---|---|
| 13.1 | SPL and Elastic dialects, and the contributor recipe | S |
| 13.2 | Sigma-style export of an indicator set | S |
| 13.3 | Translate a query between dialects | M |
| 13.4 | Draft a behavioural hunt | M |
| 13.5 | Draft a Sigma rule for a coverage gap | M |

## Example stories

### 13.1 SPL and Elastic dialects, and the contributor recipe

**As a** hunter on Splunk, **I want** TIDE to generate SPL for an article's indicators, **so that** I sweep without
rewriting a template.

- **Given** an administrator turns on the SPL dialect, **when** I open a sweep, **then** SPL is offered beside the
  others, filled from default templates the admin can edit.
- **Given** [recipes.md](../../development/recipes.md), **then** it shows how to add a dialect with its unit tests.

### 13.5 Draft a Sigma rule for a coverage gap

**As a** detection engineer, **I want** a draft Sigma rule on a gap action, **so that** I start from the technique and
the briefed behaviour.

- **Given** a gap action for T1566, **when** I ask for a draft, **then** a rule is attached that parses with the
  existing Sigma parser, carries `attack.t1566` and `status: experimental`, and is labelled "AI-drafted".
- **Given** the draft, **then** Coverage still shows the gap until a real rule is imported.

## Open questions

- Which SIEMs does the first adopter run?
