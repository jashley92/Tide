# 02. Confidence on the page

- **Theme:** A. One cut, every channel
- **Horizon:** team **Now** (WSJF 7.0) · adoption **Next** (3.0)
- **Size:** S
- **Findings:** [P-10](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0005](../../decisions/0005-editions-from-one-model.md) (a new field each edition shows),
  [0012](../../decisions/0012-exports-carry-tlp-and-stable-ids.md) (STIX `confidence`)

## Problem

Sources carry an Admiralty reliability grade, A to F (`SourceReliability` in
[AppEnums.cs](../../../src/Tide.Domain/Enums/AppEnums.cs)). It's used in the Sources admin and Triage, and stops
there. An article has a classification and a priority, which say how bad, but nothing says how sure we are
([Article.cs](../../../src/Tide.Domain/Entities/Article.cs)). A leadership reader can't tell a single-source rumour
from vendor-confirmed exploitation, and that's the first thing they need from the brief.

## Who it's for

Leadership readers of the company-wide edition, the presenter, and the writing analyst.

## Outcome and how we'll measure it

- Articles rated P1 or P2 carry a confidence. Measure: share of sent P1 and P2 articles with one (target: all, after a
  month).
- Readers notice it. Measure: in [03 Reader response](03-reader-response.md), once built, "Was this clear?" answers.
  Before then, ask leadership at the quarterly review.

## Add-ons

None.

## Dependencies

None. It's a field, a default and three renderings.

## Risks

- A default from source grades can look more certain than the analyst is. Mitigation: the default is a suggestion
  with its reason shown, and the analyst sets the final value.
- Confidence language varies between organizations. Mitigation: labels are settings (see open questions).

## Features

| Id | Feature | Size |
|---|---|---|
| 02.1 | Article confidence and its "based on" line | S |
| 02.2 | Default from the sources' Admiralty grades | S |
| 02.3 | Confidence on the slide, editions and STIX; readiness check | S |

## Stories

### 02.1 Article confidence and its "based on" line

**As a** writing analyst, **I want** to set Low, Moderate or High confidence with a short "based on" line, **so that**
readers know how sure we are and why.

- **Given** an article in the editor, **when** I pick a confidence and type "Vendor advisory plus two reports of
  exploitation", **then** both save with the article and show in its history.
- **Given** an article with no confidence, **when** it's saved, **then** it saves; confidence is optional except as
  02.3 says.
- **Given** a colleague changes the confidence while I have the article open, **when** I save, **then** the usual
  stale-save rule applies and I'm told.

Notes: `WriteArticles` to set. The "based on" line carries its own TLP marking, defaulting to the article's, like
other article parts, so a sensitive source can be kept out of the company-wide edition. Migration on both providers.

### 02.2 Default from the sources' Admiralty grades

**As a** writing analyst, **I want** a suggested confidence from my sources' reliability grades, **so that** I start
from something sensible.

- **Given** an article promoted from a B-graded source plus a linked report from an A-graded source, **when** I open
  the confidence field, **then** it suggests a value with the reason ("2 sources, best A").
- **Given** only an F-graded (cannot be judged) source, **then** it suggests Low with that reason.
- **Given** I've set a value, **then** the suggestion never overwrites it.

Notes: the mapping from grades to a suggestion is a small table in settings, shown on the Sources admin page.

### 02.3 Confidence on the slide, editions and STIX; readiness check

**As a** leadership reader, **I want** to see confidence beside the bottom line, **so that** I weigh the article
correctly.

- **Given** an article with High confidence, **when** it's presented or sent, **then** the slide and both editions show
  "Confidence: High" beside the bottom line, and the "based on" line where its marking allows.
- **Given** a P1 or P2 threat with no confidence, **when** the readiness rail runs, **then** it flags "No confidence
  set" with a one-click picker.
- **Given** a STIX export, **then** the report object carries `confidence` (Low 15, Moderate 50, High 85, per the STIX
  2.1 scale guidance).

Notes: a leak test that the "based on" line above an edition's ceiling never appears in it. Update
[editions-and-tlp.md](../../architecture/editions-and-tlp.md) and [business-rules.md](../../reference/business-rules.md).

## Open questions

- Low, Moderate, High (ICD 203 style), or the Admiralty letter and number pair? **Decided:** the three words, with
  their labels and descriptions as operational settings an administrator edits on Organization settings
  ([administration.md](../../workflows/administration.md#confidence-levels)).
- Should Monthly report sections carry a confidence too? **Decided:** the report counts the period's articles by
  confidence under its headlines
  ([metrics-and-trends.md](../../workflows/metrics-and-trends.md#confidence-in-the-report)); its sections don't carry one.
