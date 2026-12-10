# 16. Guarded suggestion pipeline

- **Theme:** C. AI co-analyst under the ceiling
- **Horizon:** team **Now** (WSJF 8.7) · adoption **Now** (8.7)
- **Size:** S (job size 3)
- **Findings:** [A-04](../evaluation.md#ai-and-automation), [A-03](../evaluation.md#ai-and-automation) (the RED part),
  building on [A-01](../evaluation.md#ai-and-automation) and [A-17](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md) (amend: "every AI output is a recorded
  suggestion that passes a deterministic check", and "RED is never sent")

## Problem

The AI path is well guarded ([A-01](../evaluation.md#ai-and-automation)), with one gap and one missing hard stop.

- **Pasted text is sent at the article's TLP.** The editor says so ([DraftAssist.razor](../../../src/Tide.Web/Components/Shared/DraftAssist.razor)).
  A pasted source has no URL, so `AssistService.PrepareAsync` can't look up a feed TLP for it, and nothing reads TLP
  markings out of source text ([AssistService.cs](../../../src/Tide.Application/Assist/AssistService.cs)). A vendor
  PDF marked TLP:AMBER, pasted into a new CLEAR article, goes to the hosted provider under a GREEN ceiling. "Copy a
  prompt" has the same exposure.
- **RED is accepted.** `Ai:MaxTlp` is an unclamped `TlpLevel`, so an administrator can set RED for article drafting.
  (Report and title-line drafting are already clamped to the team ceiling in
  [ProseAssistService.cs](../../../src/Tide.Application/Assist/ProseAssistService.cs).)

The pattern itself lives in code, not in a rule. A contributor adding an AI feature could call the provider directly.

## Who it's for

Writing analysts, the TI lead who answers for where AMBER goes, and adopting teams deciding whether to trust TIDE's AI.

## Outcome and how we'll measure it

- No source text above the ceiling reaches a provider. Measure: a test per marking form; zero findings in the next
  bug-hunt round.
- Every future AI feature uses the pipeline. Measure: a source-scan test that only the pipeline calls
  `IThreatIntelAssistant`.

## Add-ons

None.

## Dependencies

None. It unblocks [17](17-local-model-provider.md), [18](18-ai-quality.md), [05.2](05-value-reporting.md),
[13.3 to 13.5](13-hunts-for-every-siem.md), [15.3](15-finding-past-work.md) and [19](19-ai-across-the-loop.md).

## Risks

- False positives: "TLP" in a sentence about TLP. Mitigation: match the marking forms only, quote the match, and let
  the analyst raise (never lower) the TLP.
- The paste picker adds a click. Mitigation: it defaults to the article's TLP, or to a detected marking.

## Features

| Id | Feature | Size |
|---|---|---|
| 16.1 | TLP markings in source text raise the input TLP | S |
| 16.2 | RED is never sent to a model | S |
| 16.3 | Per-paste TLP picker | S |
| 16.4 | Reusable suggestion pipeline and ADR 0004 amendment | M |

## Stories

### 16.1 TLP markings in source text raise the input TLP

**As a** writing analyst, **I want** TIDE to read TLP markings in the text I give the assistant, **so that** a marked
report can't go to a model above its ceiling by mistake.

- **Given** a CLEAR article, a GREEN ceiling, and pasted text containing "TLP:AMBER", **when** I ask for a draft,
  **then** the request is blocked with "This text is marked TLP:AMBER ('…TLP:AMBER…', line 3), above the GREEN
  ceiling" and nothing is sent.
- **Given** the same text, **when** I choose "Copy a prompt", **then** it is blocked the same way.
- **Given** markings written "TLP: AMBER", "TLP AMBER", "TLP:AMBER+STRICT" or "TLP:RED", in any case, **then** each is
  detected, and the highest one wins.
- **Given** a fetched article page that carries a marking, **then** the same check applies to the fetched text.

Notes: pure code in `AssistService.PrepareAsync`, no AI. The detected TLP is stored as `InputTlp` on the `AiDraft`.
Unit tests per marking form, and a leak test that the copy-a-prompt route is blocked too.

### 16.2 RED is never sent to a model

**As a** TI lead, **I want** RED material to be unsendable to any model whatever the setting, **so that** a
misconfiguration can't leak it.

- **Given** `Ai:MaxTlp` set to RED, **when** TIDE starts, **then** the effective ceiling is AMBER+STRICT, and System
  diagnostics shows "Ai:MaxTlp RED isn't allowed; using AMBER+STRICT".
- **Given** a RED article, **when** anyone asks for a draft or a prompt, **then** it is refused.

Notes: the clamp lives with the options, so every AI route gets it. Update
[configuration.md](../../operations/configuration.md).

### 16.3 Per-paste TLP picker

**As a** writing analyst, **I want** to say what marking pasted text carries, **so that** unmarked text from a
sensitive source is handled at its real level.

- **Given** I paste text, **when** the paste box opens, **then** a TLP picker defaults to the article's TLP, or to the
  detected marking if higher.
- **Given** a detected marking, **then** I can raise the picker but not lower it below the marking.
- **Given** a draft is made, **then** the chosen TLP is recorded on the `AiDraft`.

### 16.4 Reusable suggestion pipeline and ADR 0004 amendment

**As a** contributor, **I want** one pipeline every AI feature goes through, **so that** I can't add an unguarded call
by accident.

- **Given** a new AI feature, **when** it's built, **then** it supplies an input cut to the TLP cap, a versioned
  prompt and schema, a deterministic checker and a new `AiDraftKind`, and gets the provider call, recording and
  refusal for free.
- **Given** code outside the pipeline calls `IThreatIntelAssistant`, **when** the tests run, **then** a source-scan test
  fails.
- **Given** the ADR 0004 amendment, **then** it states: every AI output is a recorded suggestion that passes a
  deterministic check and a person accepts; RED is never sent.

Notes: the three existing uses (article draft, report assessment, title line) move onto it with no behaviour change;
their tests are the safety net.

## Open questions

- Should text with a detected marking above the ceiling still be usable for the copy-a-prompt route if the analyst
  confirms an approved local tool? (Proposed: no until [17](17-local-model-provider.md) gives that tool its own
  ceiling.)
