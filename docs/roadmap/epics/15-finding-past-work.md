# 15. Finding past work

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Later** (WSJF 0.9; 15.1 can go earlier at 4.0) · adoption **Later** (0.5)
- **Size:** L
- **Findings:** [P-13](../evaluation.md#product-and-analyst-workflow), [A-09](../evaluation.md#ai-and-automation),
  [A-08](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0011](../../decisions/0011-search-with-portable-like-queries.md) (15.2 needs a new ADR that
  supersedes the matching, keeping LIKE as the fallback; exact indicator lookup is untouched),
  [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md), [0005](../../decisions/0005-editions-from-one-model.md)

## Problem

Search is substring LIKE with no stemming or ranking, capped at 50 hits per kind
([ADR 0011](../../decisions/0011-search-with-portable-like-queries.md), [known-issues.md](../../reference/known-issues.md)).
Feed items are searched only once promoted ([screens.md](../../product/screens.md)), so "did anything mention X last
week" works only in Triage's own filter. Related work is found by shared CVE, link or story only
([RelatedService.cs](../../../src/Tide.Application/Search/RelatedService.cs)). Narrative questions, such as "what have
we said about Scattered Spider since summer", can't be answered. Known-issues judges search fine at team scale today,
so most of this waits for a trigger.

## Who it's for

Analysts, new team members, and leadership asking retrospective questions.

## Outcome and how we'll measure it

- Retrospective questions answered in TIDE. Measure: searches with zero results, and "Ask the archive" answers with
  every sentence cited.

## Add-ons

- 15.2: SQL Server Full-Text Search on the existing instance. Ops cost: enabling the feature. Falls back to LIKE.
- 15.3 and 15.4: embeddings from a small ONNX model shipped in the release, or the local LLM host
  ([17](17-local-model-provider.md)). Off if the model file is missing.

## Dependencies

15.3 needs [16](16-guarded-suggestion-pipeline.md), [17](17-local-model-provider.md) and [18](18-ai-quality.md).
15.4 needs a measurement first: count "Not the same" splits and missed merges for a quarter.

## Risks

- Confident answers over thin data. Mitigation: show the retrieved count; drop any sentence whose quote isn't found;
  indicator questions stay on exact lookup and the model never says "not seen".

## Features

| Id | Feature | Size |
|---|---|---|
| 15.1 | "In the feeds" search over feed item titles and kept text | S |
| 15.2 | SQL Server full-text provider behind `SearchService` (new ADR) | M |
| 15.3 | Ask the archive, cut to the reader's edition, with checked citations | L |
| 15.4 | Embedding signal for "looks like one event" grouping, after measurement | M |

## Open questions

- What would trigger 15.2: a corpus size, or measured slow searches?
- Is SQL Server Full-Text installed on the production instance?
