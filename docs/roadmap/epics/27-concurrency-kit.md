# 27. Concurrency kit

- **Theme:** E. Cheaper to change
- **Horizon:** team **Next** (WSJF 3.2) · adoption **Next** (2.0)
- **Size:** M
- **Findings:** [P-15](../evaluation.md#product-and-analyst-workflow), [C-06](../evaluation.md#architecture-and-code-health),
  [C-13](../evaluation.md#architecture-and-code-health), [C-14](../evaluation.md#architecture-and-code-health),
  building on [C-07](../evaluation.md#architecture-and-code-health)
- **ADRs touched:** [0029](../../decisions/0029-the-layout-check-runs-in-slices-and-waits-for-stillness.md) (a
  behaviour slice beside the layout slices)

## Problem

Concurrent edits and stale reads are the most common class of bug fixed since November: settings that put back a
colleague's change ([#533](https://github.com/jashley92/Tide/pull/533), [#537](https://github.com/jashley92/Tide/pull/537),
[#539](https://github.com/jashley92/Tide/pull/539), [#540](https://github.com/jashley92/Tide/pull/540)), slow-read
races ([#535](https://github.com/jashley92/Tide/pull/535), [#573](https://github.com/jashley92/Tide/pull/573),
[#577](https://github.com/jashley92/Tide/pull/577)) and the Send dialog ([#578](https://github.com/jashley92/Tide/pull/578)).
Each was fixed with a test, and shared helpers came out of it (`StaleMerge` and `StaleSave` in
[StaleMerge.cs](../../../src/Tide.Application/Settings/StaleMerge.cs), `LiveChanges` in
[Together.cs](../../../src/Tide.Web/Services/Together.cs), `ReadSequence`). But 12 pages use `ReadSequence` and others
hand-roll their own guard, so an unguarded page is hard to spot. Razor components are excluded from coverage
([ci.yml](../../../.github/workflows/ci.yml)), and browser behaviour checks live inside a layout-named script
([layout.mjs](../../../tools/screenshots/layout.mjs)).

## Who it's for

Analysts working the same inbox and brief at once; contributors writing a new page.

## Outcome and how we'll measure it

- Fewer concurrency bugs. Measure: concurrency-class findings per bug-hunt round, down to zero.

## Add-ons

None. The Playwright harness already runs in CI.

## Dependencies

None. Should land before [03](03-reader-response.md) and [04](04-requirements-and-rfis.md).

## Risks

- A scan test with many exceptions is ignored. Mitigation: each exception carries a reason, reviewed like code.

## Features

| Id | Feature | Size |
|---|---|---|
| 27.1 | Latest-load helper and a scan guard | S |
| 27.2 | Concurrency kit docs and recipe | S |
| 27.3 | Behaviour slice in the Playwright harness | M |
| 27.4 | Razor coverage reported | S |
| 27.5 | `StaleSave` on every settings page | S |

## Example stories

### 27.1 Latest-load helper and a scan guard

**As a** contributor, **I want** one helper for "the latest load wins" and a test that requires it, **so that** a new
page can't show an earlier, slower read.

- **Given** a `.razor` or `.razor.cs` file that awaits in `OnParametersSetAsync` without the helper, **when** the unit
  tests run, **then** a scan test fails, unless the file is on the allow-list with a reason.
- **Given** the pages with hand-rolled guards (Present, Search, Trends, Stories), **then** they move to the helper when
  next touched.

### 27.3 Behaviour slice in the Playwright harness

**As a** maintainer, **I want** about ten scripted journeys checked in CI, **so that** keyboard and drag behaviour is
covered beyond layout.

- **Given** the behaviour slice, **then** it covers J/K/O/P in Triage, present-mode arrows, a board drag, a paste into
  the editor, the unsaved-changes guard, and two analysts in Triage at once.
- **Given** known-issues.md, **then** its "No automated browser tests" line is replaced with what is covered.

## Open questions

None.
