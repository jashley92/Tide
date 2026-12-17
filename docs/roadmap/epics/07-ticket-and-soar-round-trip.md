# 07. Ticket and SOAR round trip

- **Theme:** A. One cut, every channel
- **Horizon:** team **Next** (WSJF 3.2) · adoption **Next** (3.8)
- **Size:** M
- **Findings:** [S-06](../evaluation.md#security-operations-and-integrations), building on [P-02](../evaluation.md#product-and-analyst-workflow)
- **ADRs touched:** [0016](../../decisions/0016-api-tokens-scopes-and-signed-webhooks.md) (additive v1 changes),
  [0027](../../decisions/0027-external-teams-actions-show-their-ticket.md)

## Problem

Webhooks emit only `action.raised`, `action.overdue` and `brief.sent`
([Webhooks.cs](../../../src/Tide.Application/Api/Webhooks.cs)). A ServiceNow, Jira or XSOAR flow can open a ticket but
never learns the action was closed in TIDE. The other way, `PATCH /actions/{n}` takes only status, outcome and note,
and `ApiAction` doesn't return the ticket reference ([ApiService.cs](../../../src/Tide.Application/Api/ApiService.cs)),
although actions carry `TicketRef` and `TicketUrl` ([Actions.cs](../../../src/Tide.Domain/Entities/Actions.cs)). The
ticket number is typed by hand.

## Who it's for

Owning teams who work from a ticket queue; SOAR engineers; adopters whose change process runs through ServiceNow or
Jira.

## Outcome and how we'll measure it

- No ticket numbers typed by hand for teams with an integration. Measure: actions with a ticket set by API.
- Ticket and action close together. Measure: actions open in TIDE more than a day after their ticket closed (zero).

## Add-ons

None. Recipes are documentation for the receiving products.

## Dependencies

[06.1 per-hook ceiling](06-webhooks-with-their-own-ceiling.md) before 07.2; [26](26-guardrails-as-tests.md).

## Risks

- `POST /actions` from automation floods the board. Mitigation: it lands as a proposal an analyst accepts, like
  `triage:propose`.

## Features

| Id | Feature | Size |
|---|---|---|
| 07.1 | Ticket reference in API read and PATCH | S |
| 07.2 | Status, close, hand-off and publish events | M |
| 07.3 | `POST /actions` as a proposal | M |
| 07.4 | Hunt evidence over the API, and integration recipes | M |

## Example stories

### 07.1 Ticket reference in API read and PATCH

**As a** SOAR engineer, **I want** to read and set an action's ticket number over the API, **so that** our flow links
the ticket without anyone typing it.

- **Given** a token with `actions:write`, **when** it patches `ticketRef` and `ticketUrl`, **then** they're saved,
  audited and shown on the action as if typed.
- **Given** `GET /actions/{n}`, **then** the response includes `ticketRef` and `ticketUrl`.
- **Given** a `ticketUrl` that isn't https, **then** it's refused.

### 07.2 Status, close, hand-off and publish events

**As a** SOAR engineer, **I want** a webhook when an action changes status or closes, **so that** the ticket follows.

- **Given** a hook subscribed to `action.closed`, **when** an action is closed with an outcome, **then** the hook gets
  the action number, outcome and ticket reference, held to the hook's ceiling.

## Open questions

- Which ticketing and SOAR products do the team and the first adopter run?
