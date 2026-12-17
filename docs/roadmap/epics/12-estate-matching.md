# 12. Estate matching

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Now** (WSJF 4.2) · adoption **Later** (1.8)
- **Size:** M
- **Findings:** [A-07](../evaluation.md#ai-and-automation), building on [A-06](../evaluation.md#ai-and-automation) and
  [A-17](../evaluation.md#ai-and-automation)
- **ADRs touched:** none. Rules only; no AI in this epic.

## Problem

Triage marks "We run it" by matching stack names and aliases against an item's title and the first 400 characters of
its summary ([StackService.cs](../../../src/Tide.Application/Stack/StackService.cs)). It doesn't join the item's CVEs
to their vendor and product, it shows only the first product matched, and a stack entry's `Versions` is free text
that is never compared. KEV items are mostly covered because their text names the vendor and product
([FeedParsing.cs](../../../src/Tide.Application/Intake/FeedParsing.cs)). A third-party advisory that names only
"CVE-2026-1234" is missed, and that's the item the rota analyst most needs flagged.

## Who it's for

The rota analyst in triage, and the owning teams whose products are named.

## Outcome and how we'll measure it

- Fewer missed "we run it" items. Measure: "Missed this week" entries that were stack matches by CVE, before and after
  (target: none from a CVE we hold).
- Reasons are clear. Measure: each match shows its reason; a sample review at the retrospective.

## Add-ons

None. NVD CPE data comes through the existing CVE enrichment client under
[ADR 0009](../../decisions/0009-intake-reaches-out-only-when-asked.md).

## Dependencies

None for 12.1, 12.2 and 12.4. 12.3 needs NVD CPE configurations stored on `CveRecord`.

## Risks

- Vendor and product names differ between NVD, KEV and our stack. Mitigation: match through the stack's aliases, and
  show the reason so a wrong match is easy to correct.
- Version ranges in NVD are messy. Mitigation: 12.3 says "may affect" when a range can't be parsed, never "not
  affected".

## Features

| Id | Feature | Size |
|---|---|---|
| 12.1 | CVE vendor and product matched to the stack | S |
| 12.2 | Every matched product shown in triage | S |
| 12.3 | CPE and version ranges on stack entries | M |
| 12.4 | More rule-based reasons in "Likely used" | S |

## Stories

### 12.1 CVE vendor and product matched to the stack

**As a** rota analyst, **I want** an item that names a CVE to be matched to our stack through that CVE's vendor and
product, **so that** a CVE-only advisory still shows "We run it".

- **Given** a stack entry "Ivanti Connect Secure" and an item whose text names only CVE-2026-1234, which KEV or NVD
  records as Ivanti Connect Secure, **when** triage loads, **then** the item shows "We run it" with the reason
  "CVE-2026-1234 is Ivanti Connect Secure".
- **Given** a CVE whose record we don't hold yet, **then** keyword matching applies as today, and the CVE match
  appears once the record arrives.
- **Given** an analyst marks the match wrong, **then** it's corrected the same way as a keyword match today.

Notes: `ReadTeamEdition` as for triage; stack notes are not shown in the reason. Add the triage list to the query
budget so the join doesn't add a read per item.

### 12.2 Every matched product shown in triage

**As a** rota analyst, **I want** to see every stack product an item matches, **so that** an advisory covering three
of our products isn't shown as one.

- **Given** an item matching two stack entries, **when** triage loads, **then** both are shown, first by match
  strength.
- **Given** more than three matches, **then** three are shown and "+2 more" opens the rest.

Notes: reuse `MatchAll`, already used for outreach and article products.

### 12.3 CPE and version ranges on stack entries

**As an** administrator, **I want** a stack entry to hold a CPE and a structured version range, **so that** triage can
say "affects 22.7R2, we run 22.7R2.3".

- **Given** a stack entry with CPE `cpe:2.3:a:ivanti:connect_secure` and versions "22.7R2.3", and a CVE whose NVD
  configuration covers up to 22.7R2.4, **when** triage loads, **then** the reason reads "affects up to 22.7R2.4; we run
  22.7R2.3".
- **Given** a range TIDE can't parse, **then** the reason reads "may affect; check versions".
- **Given** a stack entry with free-text versions only, **then** it works as today.

### 12.4 More rule-based reasons in "Likely used"

**As a** rota analyst, **I want** "Likely used" to show more reasons from facts we hold, **so that** I trust the order
without a model.

- **Given** an item naming a CVE on KEV with an EPSS percentile above 0.9, **when** triage orders items, **then** the
  reasons read "on KEV · EPSS 97th percentile" beside the existing counts.
- **Given** an item naming a watched adversary, **then** "names Scattered Spider (watched)" is a reason.
- **Given** no history and no facts, **then** the item is ordered as today, with no invented reason.

Notes: keep the counts from `TriageLearning` as the main explanation; these are added reasons, not a hidden score.

## Open questions

- Who keeps CPEs on stack entries up to date: the owning team, or the TI team?
