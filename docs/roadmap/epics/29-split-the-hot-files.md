# 29. Split the hot files

- **Theme:** E. Cheaper to change
- **Horizon:** team **Later** (WSJF 0.9) · adoption **Later** (0.7). Done opportunistically, one file at a time, after
  a release.
- **Size:** L
- **Findings:** [C-03](../evaluation.md#architecture-and-code-health), [C-04](../evaluation.md#architecture-and-code-health),
  [C-17](../evaluation.md#architecture-and-code-health), [C-18](../evaluation.md#architecture-and-code-health)
- **ADRs touched:** none

## Problem

A few files take a large share of all changes and fixes:

- [Present.razor](../../../src/Tide.Web/Components/Pages/Present.razor) (3,931 lines, 21 injected services, a
  2,600-line `@code` block) and [Triage.razor](../../../src/Tide.Web/Components/Pages/Triage.razor) (2,548 lines),
  with 69 and 71 changes since June.
- [ActionService.cs](../../../src/Tide.Application/Actions/ActionService.cs) (3,112 lines) and
  [IntakeService.cs](../../../src/Tide.Application/Intake/IntakeService.cs) (1,987 lines), with 70 and 52 changes.
- [Program.cs](../../../src/Tide.Web/Program.cs) maps about 20 endpoints inline, and
  [DeployScriptTests.cs](../../../tests/Tide.UnitTests/DeployScriptTests.cs) parses its text.
- `OnModelCreating` in [AppDbContext.cs](../../../src/Tide.Infrastructure/Persistence/AppDbContext.cs) is about 875
  lines with no `IEntityTypeConfiguration` classes.

The critic couldn't reproduce the lens's fix-commit counts; change counts and sizes hold.

## Who it's for

Contributors working on the meeting, triage, actions and intake, which is where most planned features land.

## Outcome and how we'll measure it

- Changes to Present and Triage get smaller and land with fewer fixes. Measure: lines touched per PR and fix commits
  per quarter on those files.

## Add-ons

None.

## Dependencies

[27.4 Razor coverage](27-concurrency-kit.md) first, to see which branches of Present and Triage go unexercised.

## Risks

- A big refactor in the middle of feature work. Mitigation: one screen at a time, after a release, with the existing
  Present and Triage tests as the safety net; no public API changes; no repository layer.

## Features

| Id | Feature | Size |
|---|---|---|
| 29.1 | `PresentSession`: present-mode state in a plain, unit-testable class; notes and rail as child components | L |
| 29.2 | Triage selection, grouping and keyboard model out of the component | M |
| 29.3 | Partial classes by concern for ActionService and IntakeService | M |
| 29.4 | Endpoint extension methods; the deploy test reads endpoint metadata | S |
| 29.5 | Entity configuration per aggregate with `ApplyConfigurationsFromAssembly` | S |

## Open questions

None.
