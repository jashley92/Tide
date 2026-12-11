# 0016. The API: scoped, expiring tokens through the pages' own services, and signed webhooks

- **Status:** Accepted
- **Recorded:** 2026-11-02
- **Accepted:** 2026-11-02. The owner approved EP-75 Option A (reads, narrow writes and webhooks) and its tables.

## Context

Work raised in TIDE is done in other tools (Sentinel, XSOAR, ServiceNow), and someone has to come back and close the
action by hand; leadership numbers leave as CSV. TIDE had file and CSV endpoints for a signed-in person, and nothing a
machine could drive. Every new way in is attack surface, and TLP has to hold exactly as it does on the pages.

## Decision

- **One versioned API, `/api/v1`, described by a hand-kept OpenAPI document** at `/api/v1/openapi.json`. Reads: a brief,
  actions, Our stack, metrics. Writes, each narrow: an action's status and a note; a day's metric value; a proposed
  triage item (an analyst still decides it).
- **Every endpoint goes through the service the pages use**, so the same permission checks and the same audit apply. A
  brief is cut by `BriefEditions.Build`, the team edition's code, at the lower of the team edition's ceiling and the
  caller's. Our stack's notes (internal, AMBER) go only to a caller whose ceiling allows AMBER.
- **Two ways to sign in.** A person or a server's gMSA signs in with Windows as anywhere else, held to its roles. Or an
  API token, `Authorization: Bearer tide_pat_…`: issued by an administrator under Administration > API access, shown
  once, stored only as its SHA-256, with an expiry (at most 366 days), a TLP ceiling (GREEN by default) and scopes. A
  bearer header picks the token scheme; the AD-group transformer never gives a token a role.
- **Scopes are checked at the endpoint, permissions in the service.** Each scope grants the permissions its endpoints'
  services check (`actions:write` works an action as an analyst would), but a token reaches nothing outside `/api/v1`,
  and each endpoint refuses a token without its scope (403, naming it). The scopes: `briefs:read`, `actions:read`,
  `actions:write`, `metrics:read`, `metrics:write`, `stack:read`, `triage:propose`, and (EP-79, ADR 0017) `detections:write`.
- **Every call is counted on its token** (calls and last used), and every write is in the audit log under the token
  (`api:<id>`) and its caller's name. Calls are rate-limited per caller (120 a minute).
- **Webhooks are polled from the database, not raised by the services.** Once a minute the job posts, per webhook, the
  actions raised and briefs sent since its last successful run, and once a day the actions that became overdue. A
  failed post stops that webhook's run and is tried again next time, so nothing is lost and nothing in the services
  changed. Each post is signed: `X-Tide-Signature: sha256=` the HMAC-SHA256, with the webhook's secret, of the
  `X-Tide-Timestamp` value, a dot and the body. Each event has a stable id (`id` in the body, `X-Tide-Event-Id`),
  the same when it's posted again, so a receiver drops repeats. The secret is shown once and kept encrypted with the server's data
  protection keys. Addresses must be https; redirects aren't followed. A webhook is held to the team edition's
  ceiling: an action raised from an article above it is never posted, and each action posted carries its article's
  TLP as `marking` (null when it has no article), as the reminder emails mark their lists. *(Amended 2026-12-10, below:
  a webhook also has its own ceiling.)*

## Amended 2026-12-10: a webhook has its own ceiling

The decision assumed a receiver is at least as narrow as the team edition's list. The receivers other teams wire up
(a Teams channel, a partner's ticket queue, a cloud SOAR) are often wider, and an `action.raised` post carries the
action's title. So, as an API token does:

- **Each webhook has its own TLP ceiling** (`Webhook.MaxTlp`): GREEN for a new one, set by an administrator no higher
  than the team edition's ceiling, and never RED. It's applied with `Tlp.Within`/`Tlp.Above`, and a webhook is held to
  the lower of its own and the team edition's should that be lowered later.
- **An event above it is redacted, or not posted**, as the webhook is set: a redacted post says which team, which
  number and where to look ("A-123 raised for Network, marked AMBER: open TIDE"), with `redacted: true` and without the
  action's title and priority or the brief's subject. Redacted is the default, so the receiver still learns something
  happened. Above the team edition's ceiling, nothing is posted, as before.
- **Existing webhooks carry over** with a ceiling equal to the team edition's at upgrade time, so nothing changes until
  an administrator lowers it; the page asks for a review until the webhook is saved. The exception is a RED team
  edition: a webhook can't carry RED, so it carries over at AMBER+STRICT, and an action from a RED article, posted
  whole before, is now posted redacted.
- **A webhook can post as a Microsoft Teams Adaptive Card or as Slack blocks**, besides TIDE's JSON, and can be filtered
  to owning teams. The channel formats are built from the same redacted notice as the JSON, and their links name only a
  record. Teams and Slack don't check the signature; it's still sent, and the docs advise a secret address and the
  channel's own access controls. These are notifications about TIDE's own records, not outreach, so
  [ADR 0019](0019-outreach-emails-are-written-never-sent.md) is unaffected.
- Not done: a second administrator's approval for a webhook above GREEN.

## Consequences

- v1 is a promise: a field or endpoint can be added, never changed or removed, without a v2.
- Losing the data protection keys makes webhook secrets unreadable; the page says so, and the webhook is added again.
- A proposed triage item comes in under a source named after its caller ("Sentinel automation (API)"), of kind Api,
  which is never polled.
- Not done: a read of articles outside a brief. It can be added within v1.
- Amended (roadmap 22, additive under "v1 is additive"): a token may be held to source addresses and to the teams
  whose actions it changes (22.6); an `audit:read` scope reads the audit log without its values (22.4).
- Decided 2026-12-10 (the owner, on the roadmap 22.6 follow-up): **a token held to teams works their actions with
  `WorkActions` alone.** Its `actions:write` no longer grants `WriteArticles`, and `ActionService.CanWork` treats it
  as a member of each of its teams. A token held to no team keeps today's rule: `actions:write` grants `WriteArticles`
  and works any team's action, as an analyst would, so no integration already issued changes. Another team's action is
  still refused (403, a security event) before the service is asked, so a team-scoped token that holds
  `WriteArticles` from another scope (`triage:propose`, `detections:write`) is held to its teams just the same.
