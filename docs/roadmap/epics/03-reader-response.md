# 03. Reader response

- **Theme:** A. One cut, every channel
- **Horizon:** team **Next** (WSJF 3.2) · adoption **Later** (0.8)
- **Size:** M
- **Findings:** [P-09](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0007](../../decisions/0007-frozen-sends-and-cid-email.md) (kept: no tracking in the frozen email;
  a link only)

## Problem

Both editions are one-way. A reader's only page is the read-only Published archive
([screens.md](../../product/screens.md)), and nothing in Domain or Application models feedback. The team can show it
sent every brief on time, but not that anyone found one useful, and that's what leadership asks when funding a TI team.

## Who it's for

Readers of both editions; the TI lead reporting value upward.

## Outcome and how we'll measure it

- Readers answer. Measure: responses per send; target one in twenty sends getting at least one answer in the first
  quarter.
- The Monthly report shows reader response next to output.

## Add-ons

None.

## Dependencies

[27 Concurrency kit](27-concurrency-kit.md) for a new multi-user page. 03.3 needs [04.4 RFIs](04-requirements-and-rfis.md).

## Risks

- Privacy: answers stored under a person's AD identity. See open questions.
- Low response rates mislead. Mitigation: report counts, not percentages, below a threshold.

## Features

| Id | Feature | Size |
|---|---|---|
| 03.1 | "Useful?" link and response page | M |
| 03.2 | Reader response in the Monthly report and article history | S |
| 03.3 | "Ask a question" raises an RFI | S |

## Example stories

### 03.1 "Useful?" link and response page

**As a** reader, **I want** a "Useful? Yes · No · Ask a question" line under each article in the email, **so that** I
can tell the team in one click.

- **Given** a sent edition, **when** I click "Yes" under an article, **then** a TIDE page records my answer against
  that send and article under my sign-in, and thanks me.
- **Given** I click again, **then** my answer is updated, not duplicated.
- **Given** a Visitor or Reader, **then** the page shows only the article as cut for my edition, never more.

Notes: the link carries the send id and article id only, no personal data in the URL. `ReadPublished` to answer. A
leak test that the response page renders the reader's edition cut.

### 03.2 Reader response in the Monthly report

**As a** TI lead, **I want** reader answers summarised in the Monthly report, **so that** leadership sees value, not
just volume.

- **Given** a month with answers, **then** the report lists the most-useful articles and the "No" count by section.

## Open questions

- May answers be stored under AD identity, or must they be anonymous? Who signs that off?
