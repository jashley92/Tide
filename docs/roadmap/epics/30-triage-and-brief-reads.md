# 30. Triage and brief reads

- **Theme:** E. Cheaper to change
- **Horizon:** team **Next** (WSJF 2.6) · adoption **Later** (1.2). 30.3 is a quick win.
- **Size:** M
- **Findings:** [C-10](../evaluation.md#architecture-and-code-health), building on [C-02](../evaluation.md#architecture-and-code-health)
- **ADRs touched:** [0011](../../decisions/0011-search-with-portable-like-queries.md) (30.4 only: the rebuild cost,
  not the matching)

## Problem

The December perf run fixed the Triage badge (an index count plus a 30-second cache,
[AgedCountCache.cs](../../../src/Tide.Application/Intake/AgedCountCache.cs)). Three reads are still open in
[perf-validation-2026-12.md](../../operations/perf-validation-2026-12.md): on a cache miss, `OlderCount` still reads
every aged item in full ([IntakeService.cs](../../../src/Tide.Application/Intake/IntakeService.cs)); Today's brief
candidates read about 43,000 pages; and the search-index rebuild costs 11.5 ms per article on SQL Server. None is in
the query budget with a row ceiling, so the fixed one could regress quietly.

## Who it's for

Every analyst on Triage and Today; operators on a shared server.

## Outcome and how we'll measure it

- Triage and Today read in bounded rows. Measure: query-budget `rowsRead` for both, and the perf harness at volume.

## Add-ons

None. One migration per provider.

## Dependencies

None.

## Risks

- A stored aged-out flag drifts from the rule. Mitigation: the intake pass sets it and a test compares it with the
  computed rule.

## Features

| Id | Feature | Size |
|---|---|---|
| 30.1 | Aged-out decision kept on the row | M |
| 30.2 | Bounded brief candidates | S |
| 30.3 | Query-budget entries with row ceilings | S |
| 30.4 | Search-index rebuild cost on SQL Server | M |

## Example stories

### 30.3 Query-budget entries with row ceilings

**As a** maintainer, **I want** Triage's badge and Today's candidates in the query budget with a `rowsRead` ceiling,
**so that** the perf fixes can't regress.

- **Given** the golden budget file, **when** a change makes the Triage badge read more rows than its ceiling, **then**
  `QueryBudgetTests` fails on both providers.

### 30.1 Aged-out decision kept on the row

**As a** rota analyst, **I want** the Triage badge to be a plain count, **so that** it's instant at any volume.

- **Given** the intake pass marks an item aged out with `AgedOutAtUtc`, **then** the badge and tabs count by index
  with no full read, and the counts match today's.

## Open questions

None.
