# 20. Assistant read surface

- **Theme:** C. AI co-analyst under the ceiling
- **Horizon:** team **Later** (WSJF 0.9) · adoption **Next** (2.25)
- **Size:** M (job size 8)
- **Findings:** [A-15](../evaluation.md#ai-and-automation)
- **ADRs touched:** [0016](../../decisions/0016-api-tokens-scopes-and-signed-webhooks.md) (new scopes),
  [0012](../../decisions/0012-exports-carry-tlp-and-stable-ids.md), [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md)
  (an external assistant is held to its token's ceiling, which defaults to GREEN)

## Problem

API tokens have narrow scopes and a TLP ceiling each ([ApiTokens.cs](../../../src/Tide.Application/Api/ApiTokens.cs)).
The only reads are a day's brief, actions, files, the stack and metrics ([ApiEndpoints.cs](../../../src/Tide.Web/Api/ApiEndpoints.cs)).
There's no way to read articles, search, adversaries or coverage, so an organization's approved assistant can't
answer "what have we said about X", and no way to write a suggestion for an analyst to accept.

## Who it's for

Adopting teams that already have an approved assistant and want it to use TIDE, without TIDE adding providers.

## Outcome and how we'll measure it

- Teams bring their own AI. Measure: tokens with the new scopes in use.

## Add-ons

**Optional MCP server** (20.3): a small console app wrapping these routes, run beside the assistant. Ops cost: one
service and one token to rotate. Without it, the routes work over plain HTTP.

## Dependencies

[26](26-guardrails-as-tests.md); [22.3 security events](22-operable-by-a-soc.md) so every read is visible to the SOC.

## Risks

- Bulk reading by an assistant. Mitigation: GREEN default, paging limits, and every call audited.

## Features

| Id | Feature | Size |
|---|---|---|
| 20.1 | `articles:read` and `search:read` | M |
| 20.2 | `suggestions:write` into a review queue | M |
| 20.3 | Optional MCP server sidecar | M |

## Example stories

### 20.1 `articles:read` and `search:read`

**As an** adopting team's engineer, **I want** to read articles and search over the API at a GREEN ceiling, **so
that** our assistant can answer questions about our briefs.

- **Given** a token with `search:read` at GREEN, **when** it searches "Ivanti", **then** results include only articles
  and parts at or under GREEN, cut the way the editions cut.
- **Given** an indicator query, **then** the response says it's an exact lookup, and "not seen" means not seen.

## Open questions

- Is there an approved assistant in the organization that would use this first?
