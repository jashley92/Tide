# 14. Metric connectors

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Next** (WSJF 2.6) · adoption **Later** (1.8)
- **Size:** M
- **Findings:** [P-12](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0014](../../decisions/0014-metric-values-from-csv.md) (extended: a third way in),
  [0009](../../decisions/0009-intake-reaches-out-only-when-asked.md) (a connector is off until an admin adds it)

## Problem

Opening metrics come from the Today form, a CSV upload, a polled drop folder or `POST /api/v1/metrics`
([ADR 0014](../../decisions/0014-metric-values-from-csv.md)). Sites that have scripted an export are fine; the rest
key numbers by hand each morning. The README roadmap lists metric connectors as unbuilt ([README.md](../../../README.md)).

## Who it's for

The rota analyst; sites without a scripting habit.

## Outcome and how we'll measure it

- Fewer hand-typed metrics. Measure: share of metric values with a "pulled" source.

## Add-ons

None. Calls go through the guarded outbound client; Windows (gMSA) or header-token auth.

## Dependencies

None.

## Risks

- A wrong JSONPath silently pulls the wrong number. Mitigation: a "test pull" in the admin, and a "pulled at" stamp on
  each tile.

## Features

| Id | Feature | Size |
|---|---|---|
| 14.1 | Generic HTTP JSON connector | M |
| 14.2 | Sample connector configs | S |

## Example stories

### 14.1 Generic HTTP JSON connector

**As an** administrator, **I want** a metric to pull its value from a JSON URL before the meeting, **so that** nobody
types it.

- **Given** a metric with a URL, auth, a JSONPath and a pull time of 09:45, **when** 09:45 passes, **then** the value is
  stored with "pulled at 09:45" on the tile.
- **Given** the pull fails, **then** the tile says so and the analyst can type the value, as today.
- **Given** an analyst overrides a pulled value, **then** the override wins and is labelled.

### 14.2 Sample connector configs

**As an** adopter, **I want** worked examples for common sources, **so that** I don't start from a blank form.

- **Given** [integrations.md](../../operations/integrations.md), **then** it holds sample configs (Sentinel incident
  count through the Log Analytics API, a Defender count) in the docs, not in code.

## Open questions

- Which of today's metrics have an API behind them?
