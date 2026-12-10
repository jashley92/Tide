# 26. Guardrails as tests

- **Theme:** E. Cheaper to change
- **Horizon:** team **Now** (WSJF 4.7) · adoption **Now** (5.3). Enabler: goes first.
- **Size:** S (job size 3)
- **Findings:** [C-11](../evaluation.md#architecture-and-code-health), [C-01](../evaluation.md#architecture-and-code-health),
  [C-19](../evaluation.md#architecture-and-code-health), building on [S-01](../evaluation.md#security-operations-and-integrations)
- **ADRs touched:** [0002](../../decisions/0002-permissions-as-code.md), [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md),
  [0005](../../decisions/0005-editions-from-one-model.md), [0012](../../decisions/0012-exports-carry-tlp-and-stable-ids.md):
  all made stricter, none changed

## Problem

TIDE's safety rules are well tested after the fact, but the code doesn't make them easy to follow.

- Each exit compares TLP markings with its own operator: `article.Tlp <= ceiling`, `a.Tlp > ceiling`,
  `a.Tlp == null || a.Tlp <= ceiling`, in about 15 files including `ActionService`, `ApiService`, `Webhooks`,
  `BriefEdition`, `ExportService` and `RunningOrder.razor`. Correctness depends on the order of `TlpLevel`
  ([TlpLevel.cs](../../../src/Tide.Domain/Enums/TlpLevel.cs)) and on remembering what null means.
- Every service checks permissions again ([S-01](../evaluation.md#security-operations-and-integrations)), and no Razor
  page touches the database ([C-01](../evaluation.md#architecture-and-code-health)). Both are conventions, not tests.
  The one TLP-relevant P2 of December was an API path that skipped a UI-only restriction
  ([#528](https://github.com/jashley92/Tide/pull/528)).
- The refactors not worth doing ([C-19](../evaluation.md#architecture-and-code-health)) aren't written anywhere, so a
  future simplify pass may reopen them.

Most of the epics in this roadmap add a new exit (flash alerts, webhook ceilings, an indicator feed, API reads). Each
would add another raw comparison.

## Who it's for

Contributors, reviewers, and adopting teams' auditors who want to see where the confidentiality rule lives.

## Outcome and how we'll measure it

- One TLP comparison in the codebase. Measure: the scan test finds no raw `.Tlp <` or `.Tlp >` outside the helper.
- A new endpoint that forgets a check fails CI. Measure: the parity and service-check tests catch a planted mistake.

## Add-ons

None.

## Dependencies

None. Unblocks [01](01-flash-alerts.md), [06](06-webhooks-with-their-own-ceiling.md), [07](07-ticket-and-soar-round-trip.md),
[10](10-indicator-feed.md), [20](20-assistant-read-surface.md) and [23](23-red-for-named-people.md).

## Risks

- EF can't translate an ordinary method call. Mitigation: the helper comes in two forms, a method and an
  `Expression<Func<…, bool>>` for queries, and the query budget proves the SQL didn't change.

## Features

| Id | Feature | Size |
|---|---|---|
| 26.1 | `Tlp.Within` helper and a scan test | S |
| 26.2 | Architecture rule tests | S |
| 26.3 | Service-check and API-parity tests | S |
| 26.4 | Architecture rules and non-goals written down | S |

## Stories

### 26.1 `Tlp.Within` helper and a scan test

**As a** contributor, **I want** one way to ask "is this marking within that ceiling", **so that** I can't get the
operator or null wrong.

- **Given** `Tlp.Within(marking, ceiling)` and its expression form, **when** the existing comparisons are replaced,
  **then** every leak test and query-budget entry passes unchanged.
- **Given** an unmarked part, **then** the helper's rule for null is stated once, in its doc comment, and matches what
  each call site did before (any site that differed is listed in the PR).
- **Given** a raw relational comparison on a `Tlp` property outside `Tide.Domain/Enums`, **when** the unit tests run,
  **then** a source-scan test fails and names the file.

### 26.2 Architecture rule tests

**As a** reviewer, **I want** the layering rules checked by tests, **so that** I don't have to spot a violation by eye.

- **Given** a Razor component that injects `IAppDbContext` or `IAppDbContextFactory`, **when** the tests run, **then**
  a reflection test fails.
- **Given** `Tide.Application` referencing an Infrastructure or Web type, **then** a test fails.

Notes: reflection over the assemblies; no new package.

### 26.3 Service-check and API-parity tests

**As a** security reviewer, **I want** proof that every service method checks permissions and that the API refuses
what the page refuses, **so that** #528's kind of bug can't recur.

- **Given** a public method on a service that reads or writes articles or actions, **when** the tests run, **then** a
  test fails if the method doesn't reach an `ICurrentUser` check (or isn't on a reviewed allow-list with a reason).
- **Given** each `/api/v1` endpoint, **then** a test calls it as a Visitor-equivalent token and as an Action owner from
  another team, and expects the same refusals as the page.
- **Given** an Action owner, **then** a test pins that they read a RED article in the team edition today
  ([23.1](23-red-for-named-people.md) is the same test, done once).

### 26.4 Architecture rules and non-goals written down

**As a** contributor, **I want** the rules and the deliberate non-goals in one place, **so that** I don't propose a
repository layer or a backplane.

- **Given** [codebase-map.md](../../architecture/codebase-map.md) and [overview.md](../../architecture/overview.md),
  **then** they state the dependency rule, "pages never touch the database", "one TLP helper", and the non-goals from
  the [not-to-build list](../README.md#stop-or-dont-build), each with its reason.

## Open questions

None.
