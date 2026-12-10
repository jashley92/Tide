# 19. AI across the loop

- **Theme:** C. AI co-analyst under the ceiling
- **Horizon:** team **Later** (WSJF 1.4; 19.4 can go earlier at 4.5) · adoption **Later** (0.4)
- **Size:** L
- **Findings:** [A-16](../evaluation.md#ai-and-automation), [A-18](../evaluation.md#ai-and-automation),
  [A-13](../evaluation.md#ai-and-automation), [A-14](../evaluation.md#ai-and-automation), and the triage summaries in
  [P-03](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md),
  [0019](../../decisions/0019-outreach-emails-are-written-never-sent.md) (kept: chaser drafts are copied, never sent),
  [0021](../../decisions/0021-escalation-is-an-administered-ladder.md) (kept: rules decide when to chase),
  [0001](../../decisions/0001-blazor-server-on-prem.md) (batch work stays in-process, bounded)

## Problem

AI reaches three writing steps. The rest of the loop is manual where a checked suggestion would help:

- Drafting waits until an analyst opens the editor after promote, although triage already kept the text
  ([AssistService.cs](../../../src/Tide.Application/Assist/AssistService.cs), [TriagePromoter.cs](../../../src/Tide.Application/Intake/TriagePromoter.cs)).
- Triage has no one-line summary per item (on the README roadmap, [README.md](../../../README.md)).
- The draft schema has no actors field, and techniques need no quote ([DraftPrompt.cs](../../../src/Tide.Application/Assist/DraftPrompt.cs)).
- Someone reads a long action history to say where it stands, and outreach replies are recorded by hand
  ([NeedsUpdate.cs](../../../src/Tide.Application/Actions/NeedsUpdate.cs)).
- All background work runs inside the IIS worker ([Program.cs](../../../src/Tide.Web/Program.cs)); unbounded batch AI
  would compete with users.

## Who it's for

The rota analyst, writing analysts, and presenters.

## Outcome and how we'll measure it

- Drafting moves off the path to the 10:30 brief. Measure: time from promote to ready, before and after.
- Each suggestion's quality is on the AI quality page ([18](18-ai-quality.md)).

## Add-ons

The local LLM host from [17](17-local-model-provider.md), since stack notes, comments and kept text are often AMBER.

## Dependencies

[16](16-guarded-suggestion-pipeline.md), [17](17-local-model-provider.md), [18](18-ai-quality.md). 19.1 goes before
19.2 and 19.3.

## Risks

- Cost and load from batch calls. Mitigation: 19.1's budgets, only on promote (never on intake), one at a time.
- Actor attribution is contested. Mitigation: suggestions only; "new alias for X?" for a person to confirm.

## Features

| Id | Feature | Size |
|---|---|---|
| 19.1 | Rules for batch AI: lease job, per-run and daily budgets, status on System › Jobs | M |
| 19.2 | Draft on promote (`Ai:DraftOnPromote`, off by default) | M |
| 19.3 | One-line summaries in triage, labelled and never hiding an item | M |
| 19.4 | Actors in the draft schema; a quote per technique | S |
| 19.5 | Action follow-up: summarise a thread, read a pasted reply, draft a chaser to copy | M |

## Open questions

- What daily call budget is acceptable for a hosted provider, if one is used for GREEN items?
