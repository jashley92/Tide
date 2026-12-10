# 01. Flash alerts

- **Theme:** A. One cut, every channel
- **Horizon:** team **Now** (WSJF 5.2) · adoption **Later** (1.2)
- **Size:** M
- **Findings:** [P-08](../evaluation.md#product-and-analyst-workflow), building on [P-01](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0005](../../decisions/0005-editions-from-one-model.md) (extended: a third thing cut from the
  model), [0007](../../decisions/0007-frozen-sends-and-cid-email.md), [0013](../../decisions/0013-trends-count-articles-by-first-brief.md)
  (amend: what counts as "first sent"), [0015](../../decisions/0015-corrections-after-send.md). Needs a new ADR: "A
  flash is a one-article send".

## Problem

A brief is one business day's brief, at most one per `BriefDate`, enforced by a unique index
([Brief.cs](../../../src/Tide.Domain/Entities/Brief.cs), `AppDbContext`). Once today's brief has gone, a promoted
draft isn't added to it ([screens.md](../../product/screens.md)), and only a correction or a resend can follow. An
actively exploited edge-device CVE at 3 pm has no TIDE path. It goes as a hand-written email, outside the TLP cut,
frozen-send records, the Reader archive, Trends and the actions it should raise.

## Who it's for

The rota analyst who has to warn people today; the readers and on-call engineers who need the warning; the presenter
who wants it discussed at the next meeting.

## Outcome and how we'll measure it

- Urgent warnings go through TIDE. Measure: flashes sent per quarter, and hand-written urgent emails the team admits
  to (ask at the retrospective), aiming for none.
- Time from promote to flash sent, from the send records. Target: under 30 minutes for a short article.
- Every flash is on the next brief. Measure: flashed articles that reached no brief within two business days (zero).

## Add-ons

None.

## Dependencies

- [26 Guardrails as tests](26-guardrails-as-tests.md): the flash is a new exit and must use `Tlp.Within` and get a
  leak test in the same table.
- [28.1 Static asset fingerprinting](28-build-friction.md) avoids conflicts in the editor and distribution UI.

## Risks

- Flash fatigue: readers start ignoring flashes. Mitigation: a flash needs a stated reason, and Trends shows the count.
- A second send path could drift from the brief's. Mitigation: no new cutting code; the flash calls
  `BriefEditions.Build` and the existing distribution service with a one-article selection.

## Features

| Id | Feature | Size |
|---|---|---|
| 01.1 | Flash send of one article | M |
| 01.2 | Urgent recipient list | S |
| 01.3 | Carry a flashed article onto the next brief | S |
| 01.4 | Flash in Published briefs, Trends and timeliness | S |

## Stories

### 01.1 Flash send of one article

**As a** rota analyst, **I want** to send one ready article as a flash after today's brief has gone, **so that** an
urgent warning reaches readers today with the same TLP cut, freezing and records as the brief.

- **Given** a ready article and today's brief already sent, **when** I choose "Send as flash", give a reason and
  confirm, **then** each ticked edition receives an email holding only that article, cut to that edition's ceiling,
  and the send is frozen with its images.
- **Given** an article where nothing is at or under the company-wide ceiling, **when** I open the flash dialog,
  **then** the company-wide edition shows "Nothing in this edition" and can't be ticked.
- **Given** a flash has gone, **when** I correct the article, **then** "Send a correction" diffs against the flash as
  sent and goes to the flash's recipients, as for a brief.
- **Given** a person without `PresentBriefs`, **when** they open the article, **then** they see no flash button, and a
  crafted call to the service is refused.

Notes: TLP through `BriefEditions.Build`, never a second cut. The readiness rail's checks (why-it-matters marking,
unreviewed parts) run before the dialog opens. Tests: a leak test per edition in the testing.md table, a correction
test, and an audit row per flash.

### 01.2 Urgent recipient list

**As a** manager, **I want** an optional urgent list per edition, **so that** on-call people get flashes without
subscribing to the daily brief.

- **Given** an urgent list on the team edition, **when** a flash is sent, **then** the team edition goes to the team
  list and the urgent list, each address once.
- **Given** no urgent list, **when** a flash is sent, **then** it goes to the edition's usual list.
- **Given** an urgent list, **when** a daily brief is sent, **then** the urgent list doesn't receive it.

Notes: the urgent list inherits its edition's ceiling; it can't have its own, higher one. Administer permission to
edit.

### 01.3 Carry a flashed article onto the next brief

**As a** presenter, **I want** a flashed article on the next brief marked "Flashed", **so that** the meeting still
discusses it and raises actions.

- **Given** an article flashed on Tuesday afternoon, **when** Wednesday's brief is built, **then** the article is on it
  with "Flashed Tue 15:04" beside the title.
- **Given** the presenter removes it from Wednesday's brief, **when** the brief is rebuilt, **then** it isn't added back.
- **Given** the next brief is sent, **when** a reader opens it, **then** the article appears once with a "first sent as
  a flash" line, not as new.

### 01.4 Flash in Published briefs, Trends and timeliness

**As a** reader, **I want** flashes in the Published archive, **so that** I can find the warning later.
**As a** manager, **I want** flashes counted with their own label, **so that** Trends shows how often we warned out of
cycle.

- **Given** a flash sent to my edition, **when** I open Published briefs, **then** it is listed on its day, labelled
  "Flash", cut to my edition.
- **Given** a TLP slip withdraws a flash, **then** it leaves the archive as a brief would.
- **Given** an article first sent as a flash, **when** Trends counts it, **then** it counts once, in the period of the
  flash. (One briefed before it was flashed counts in its first brief's period, on "Sent as a flash" too: every article
  line counts an article in one period.)

## Open questions

- May any analyst send a flash, or does it need a Manager's second click?
- Is there an urgent list, and who is on it? Does the company-wide edition get flashes at all?
- ADR 0013 counts an article by its first brief. Should a flash count as the first send? (Proposed: yes.)
