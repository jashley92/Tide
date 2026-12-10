# 06. Webhooks with their own ceiling

- **Theme:** A. One cut, every channel
- **Horizon:** team **Next** (WSJF 3.2) · adoption **Now** (4.2)
- **Size:** M
- **Findings:** [S-05](../evaluation.md#security-operations-and-integrations), [S-10](../evaluation.md#security-operations-and-integrations),
  building on [S-02](../evaluation.md#security-operations-and-integrations)
- **ADRs touched:** [0016](../../decisions/0016-api-tokens-scopes-and-signed-webhooks.md) (amend: a webhook has its
  own ceiling), [0005](../../decisions/0005-editions-from-one-model.md)

## Problem

The webhook job holds every post to the team edition's ceiling, which the production template sets to AMBER+STRICT.
An `action.raised` or `action.overdue` post carries the action's title, team, priority and a link
([Webhooks.cs](../../../src/Tide.Application/Api/Webhooks.cs)). ADR 0016 assumes the receiver is at least as narrow as
the team list. The receivers other teams will wire up, such as Teams channels, partner ticket queues and cloud SOARs,
are often wider. API tokens default to GREEN ([ApiTokens.cs](../../../src/Tide.Application/Api/ApiTokens.cs));
webhooks have no ceiling. Separately, the generic JSON body fits neither a Teams Workflows card nor a Slack message, so
every adopter builds a transform flow. Webhooks were also the busiest integration area in recent fixes
([#542](https://github.com/jashley92/Tide/pull/542), [#546](https://github.com/jashley92/Tide/pull/546),
[#550](https://github.com/jashley92/Tide/pull/550), [#579](https://github.com/jashley92/Tide/pull/579)).

## Who it's for

Administrators wiring TIDE to other systems; teams who live in Teams or Slack; the TI lead answerable for where AMBER
material goes.

## Outcome and how we'll measure it

- No webhook post carries content above its hook's ceiling. Measure: contract tests per event and ceiling; zero
  findings in the next bug-hunt round.
- Teams or Slack notifications work without a transform flow. Measure: hooks configured with the Teams or Slack format.

## Add-ons

None. Teams Workflows and Slack incoming webhooks are https endpoints, posted through the existing guarded handler.

## Dependencies

- [26.1 `Tlp.Within`](26-guardrails-as-tests.md), so the new comparison isn't another raw one.
- Unblocks [07.2 new events](07-ticket-and-soar-round-trip.md) and [10.4 indicators in `brief.sent`](10-indicator-feed.md).

## Risks

- Existing hooks change behaviour on upgrade. Mitigation: existing hooks migrate with a ceiling equal to today's team
  ceiling, so nothing changes until an admin lowers it; new hooks default to GREEN.
- A redacted post is less useful. Mitigation: it still says which team, which number and where to look.

## Features

| Id | Feature | Size |
|---|---|---|
| 06.1 | Per-hook TLP ceiling with redacted events | M |
| 06.2 | Teams and Slack formats | M |
| 06.3 | Team filter per hook | S |

## Stories

### 06.1 Per-hook TLP ceiling with redacted events

**As an** administrator, **I want** each webhook to have its own TLP ceiling, **so that** a wide receiver never gets
AMBER titles.

- **Given** a new webhook, **when** I create it, **then** its ceiling defaults to GREEN, can be set no higher than the
  team edition's ceiling, and can never be RED.
- **Given** a hook at GREEN and an action raised from an AMBER article, **when** `action.raised` fires, **then** the
  post says "A-123 raised for Network, marked AMBER: open TIDE" with no title, or nothing at all, as the hook is set.
- **Given** a hook created before this change, **when** TIDE is upgraded, **then** its ceiling equals the team ceiling
  at upgrade time and the Webhooks page shows "Ceiling carried over from the team edition: review".
- **Given** `brief.sent`, **when** the hook's ceiling is below the edition sent, **then** the post names the day and
  edition without headlines.

Notes: the hook's ceiling is applied through `Tlp.Within`. Contract tests for every event's payload at each ceiling
go in the leak-test table in [testing.md](../../development/testing.md). Update [API.md](../../API.md),
[editions-and-tlp.md](../../architecture/editions-and-tlp.md) and the OpenAPI document.

### 06.2 Teams and Slack formats

**As a** TI lead, **I want** TIDE to post to a Teams or Slack channel in its native format, **so that** the team sees
"brief sent" and "action raised for your team" where it works.

- **Given** a hook with format Teams, **when** an event fires, **then** the body is an Adaptive Card that a Teams
  Workflows "post to channel" trigger accepts, with a link back to TIDE.
- **Given** format Slack, **then** the body is Slack blocks with the same content.
- **Given** either format, **then** the same ceiling and redaction as 06.1 apply, and TIDE links carry no content in
  the URL.

Notes: Teams and Slack receivers don't check TIDE's HMAC signature; the docs say so and recommend a secret URL plus
the receiver's own controls. The signature is still sent. Channel posts are notifications about TIDE's own records,
not outreach, so [ADR 0019](../../decisions/0019-outreach-emails-are-written-never-sent.md) is untouched.

### 06.3 Team filter per hook

**As an** administrator, **I want** a hook to fire only for chosen owning teams, **so that** the Network team's queue
gets only Network actions.

- **Given** a hook filtered to Network, **when** an action is raised for Identity, **then** the hook doesn't fire.
- **Given** no filter, **then** the hook fires for every team, as today.

## Open questions

- Should a hook above GREEN need a second administrator's approval, as a ceiling change elsewhere might?
- Redacted post or no post as the default below the ceiling? (Proposed: redacted.)
