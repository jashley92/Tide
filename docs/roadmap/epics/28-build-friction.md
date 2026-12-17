# 28. Build friction

- **Theme:** E. Cheaper to change
- **Horizon:** team **Next** (WSJF 3.5) · adoption **Now** (6.0). 28.1 is an enabler for the UI-heavy epics.
- **Size:** S (job size 2)
- **Findings:** [C-05](../evaluation.md#architecture-and-code-health), [C-12](../evaluation.md#architecture-and-code-health),
  [C-16](../evaluation.md#architecture-and-code-health)
- **ADRs touched:** none

## Problem

Three small frictions that every contributor meets.

- Every CSS or JS link in [App.razor](../../../src/Tide.Web/Components/App.razor) carries a hand-written `?v=` stamp,
  enforced by [check-asset-versions.sh](../../../tools/ci/check-asset-versions.sh). App.razor is the most-changed file
  in the repository (about 218 to 234 commits since June), and parallel branches touching CSS or JS conflict there.
- A schema change runs two `dotnet ef` commands with an environment variable set and then cleared
  ([recipes.md](../../development/recipes.md)).
- 37 integration test files are named after review rounds, not features (`ActionsRound1BugTests`, `BugPass7Tests`),
  so finding the tests that pin a feature means searching across rounds ([testing.md](../../development/testing.md)).

## Who it's for

Contributors and the maintainer.

## Outcome and how we'll measure it

- No more `?v=` conflicts. Measure: App.razor changes per month drop to near zero.
- `dotnet test --filter Area=Actions` runs every actions test.

## Add-ons

None.

## Dependencies

None.

## Risks

- A tab left open across a release runs old JavaScript. Mitigation: keep `StaleScriptTests` and the reload prompt;
  fingerprinting changes URLs, not that behaviour.

## Features

| Id | Feature | Size |
|---|---|---|
| 28.1 | Static asset fingerprinting | S |
| 28.2 | One command for a new migration | S |
| 28.3 | Area traits on round-named test files | S |

## Stories

### 28.1 Static asset fingerprinting

**As a** contributor, **I want** asset URLs versioned by the build, **so that** I never bump a `?v=` stamp or resolve a
conflict on one.

- **Given** `app.MapStaticAssets()` and `@Assets["…"]` in App.razor, **when** a CSS file changes, **then** its URL
  changes with no edit to App.razor.
- **Given** the change, **then** `check-asset-versions.sh` and the `?v=` check in `StylesheetSplitTests` are removed,
  and `StaleScriptTests` still passes.
- **Given** an IIS install, **then** assets are served with long cache lifetimes and the right content types, checked
  on dev after an upgrade.

### 28.2 One command for a new migration

**As a** contributor, **I want** one command that adds a migration for both providers, **so that** I can't forget one
or leave the environment variable set.

- **Given** `tools/new-migration.ps1 -Name AddFlash` (and a `.sh` twin), **when** it runs, **then** it adds the SQLite
  and SQL Server migrations with that name, clears the variable, and runs the "no un-migrated model changes" check.
- **Given** [recipes.md](../../development/recipes.md), **then** it shows the one command.

Notes: no squashing or trimming of old migrations (see the [not-to-build list](../README.md#stop-or-dont-build)).

### 28.3 Area traits on round-named test files

**As a** contributor, **I want** to run all the tests for one area, **so that** I know what pins the code I'm changing.

- **Given** each round-named file, **then** it carries `[Trait("Area", "…")]` per class or test.
- **Given** `dotnet test --filter Area=Distribution`, **then** it runs the feature file and every round test for that
  area.
- **Given** testing.md, **then** it holds a short "which tests cover what" index, and says round tests move into
  feature files when next touched, not in one big rename.

## Open questions

None.
