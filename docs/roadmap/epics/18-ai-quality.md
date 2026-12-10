# 18. AI quality

- **Theme:** C. AI co-analyst under the ceiling
- **Horizon:** team **Now** (WSJF 3.2; placed Now as the gate for 17) · adoption **Next** (2.4)
- **Size:** M
- **Findings:** [A-05](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md) (no change in rule; adds a report on it)

## Problem

Every AI draft is recorded with its provider, model, prompt version, input hash, TLP, and accepted and rejected counts
([Assist.cs](../../../src/Tide.Domain/Entities/Assist.cs)). Nothing reads them: outside the two Assist services, no
code or page uses `AiDrafts`. Nobody can say whether a prompt change helped, whether a local model
([17](17-local-model-provider.md)) is good enough, how often bullets fail the quote check, or how much analyst time is
saved, which is the figure leadership will ask for.

## Who it's for

The TI lead deciding on providers and prompts; leadership asking what the AI is worth; adopters deciding whether to
turn it on.

## Outcome and how we'll measure it

- A provider or prompt change is decided on numbers. Measure: the decision to enable the local provider cites the
  evaluation-set results.
- Leadership sees "AI drafted N articles; X% of suggestions accepted" each month.

## Add-ons

None. The evaluation script runs on a developer's machine, never in CI or on the shared server.

## Dependencies

[16 Guarded suggestion pipeline](16-guarded-suggestion-pipeline.md) (one place to record check results).

## Risks

- Acceptance rate rewards bland suggestions. Mitigation: show the quote-check failures and dropped items beside it.
- The evaluation set ages. Mitigation: refresh it each quarter from public CLEAR articles.

## Features

| Id | Feature | Size |
|---|---|---|
| 18.1 | AI quality page | S |
| 18.2 | Store check results on each draft | S |
| 18.3 | Offline evaluation set | M |

## Stories

### 18.1 AI quality page

**As a** TI lead, **I want** an Administration page that summarises AI drafts, **so that** I can see whether the AI
helps.

- **Given** drafts in the last 90 days, **when** I open AI quality, **then** I see, per kind, provider, model and
  prompt version: drafts made, suggestions accepted and rejected, and the acceptance rate.
- **Given** a period, **then** the page shows the same figures by month, and a CSV like the other reports.
- **Given** a person without `Administer`, **then** the page isn't listed and its route is refused.

Notes: built from `AiDrafts` alone; no new collection of content. Add the page's read to the query budget.

### 18.2 Store check results on each draft

**As a** TI lead, **I want** each draft to keep how many quotes failed and how many items the checks dropped, **so
that** quality is measured without keeping the source text.

- **Given** a draft where 2 of 6 bullets fail the quote check and one technique is dropped, **when** it's recorded,
  **then** the `AiDraft` stores those counts.
- **Given** a report draft, **then** the count of numbers not found in the material is stored.
- **Given** the quality page, **then** it shows the share of bullets with an unsupported quote.

### 18.3 Offline evaluation set

**As a** developer, **I want** a fixed set of public articles with approved drafts and a script that scores any
provider, **so that** a model or prompt change is judged before it ships.

- **Given** about 30 public CLEAR articles with analyst-approved bullets, **when** I run the script against a
  provider, **then** it reports quote-check pass rate, dropped items and overlap with the approved bullets.
- **Given** the script, **then** it refuses to run in CI or with the `ASPNETCORE_ENVIRONMENT` of a server.

## Open questions

- Is time saved worth estimating (for example, minutes per accepted bullet), or is acceptance enough for leadership?
