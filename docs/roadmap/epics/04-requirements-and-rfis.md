# 04. Requirements and RFIs

- **Theme:** A. One cut, every channel
- **Horizon:** team **Later** (WSJF 1.8) · adoption **Later** (0.7)
- **Size:** L
- **Findings:** [P-07](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0008](../../decisions/0008-teams-own-actions.md) (an RFI is an action kind, reusing the action
  machinery)

## Problem

There are no intelligence requirements (PIRs) and no requests for information. A grep finds no requirement or RFI
entity ([Brief.cs](../../../src/Tide.Domain/Entities/Brief.cs) holds only a SharePoint comment). Admin-configured board
scorecard tags, counted in Trends and Reports, are a coarse proxy. The team can't show what it was asked against what
it answered, which is the core of the intelligence cycle and of ThreatConnect's
[intelligence requirements](https://knowledge.threatconnect.com/docs/intelligence-requirements-overview).

## Who it's for

The TI lead and the stakeholders who set requirements; anyone with a question for the team.

## Outcome and how we'll measure it

- Each Monthly report shows coverage by requirement. Measure: requirements with no article in the period, listed.
- Questions come in through TIDE. Measure: RFIs per month and their on-time rate against SLA.

## Add-ons

None.

## Dependencies

[27 Concurrency kit](27-concurrency-kit.md) for the new pages. Feeds [03.3](03-reader-response.md) and
[05.3](05-value-reporting.md).

## Risks

- A requirements list nobody maintains. Mitigation: each requirement has an owner and a review date shown on the list.

## Features

| Id | Feature | Size |
|---|---|---|
| 04.1 | Requirements list (keywords, CVEs, stack products, watched adversaries, owner) | M |
| 04.2 | Triage lift and article tag by requirement | M |
| 04.3 | "By requirement" in the Monthly report | S |
| 04.4 | RFI as an action kind, with an SLA, answered by linking an article | M |

## Open questions

- Does the organization already keep a list of intelligence requirements, and who owns it?
- May anyone with `ReadPublished` raise an RFI, or only named stakeholders?
