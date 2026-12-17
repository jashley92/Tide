# 09. Indicator lifecycle

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Next** (WSJF 2.4) · adoption **Next** (2.3). 09.1 is a quick win and an enabler.
- **Size:** M (job size 8)
- **Findings:** [P-05](../evaluation.md#product-and-analyst-workflow), [S-07](../evaluation.md#security-operations-and-integrations)
  (phase 3)
- **ADRs touched:** [0012](../../decisions/0012-exports-carry-tlp-and-stable-ids.md) (exports add `valid_until`,
  `confidence`, `revoked`), [0006](../../decisions/0006-query-dialects-are-templates.md) (generated hunts skip expired
  and warning-listed values)

## Problem

An `ArticleIndicator` is a type, a value and a note ([Article.cs](../../../src/Tide.Domain/Entities/Article.cs)). It
has no role, confidence, expiry or false-positive state, and STIX carries `valid_from` only
([Stix.cs](../../../src/Tide.Application/Exports/Stix.cs)). A CDN domain, a public resolver or an RFC1918 address
pasted from a vendor appendix goes into a generated sweep and the team edition unchallenged, and six-month-old IOCs are
swept like today's. MISP's [warninglists](https://circl.lu/doc/misp/warninglists/) and OpenCTI's
[indicator lifecycle](https://docs.opencti.io/latest/usage/indicators-lifecycle) are what a TIP user expects.

## Who it's for

Analysts writing indicators; hunters running sweeps; anyone consuming the future indicator feed ([10](10-indicator-feed.md)).

## Outcome and how we'll measure it

- No benign infrastructure in sweeps. Measure: warning-list hits flagged per month, and sweeps that included one (zero).
- Consumers can age out IOCs. Measure: share of exported indicators with `valid_until`.

## Add-ons

None.

## Dependencies

Unblocks [10](10-indicator-feed.md), [11](11-indicator-enrichment.md) and [13.2](13-hunts-for-every-siem.md).

## Risks

- Defaults expire something still live. Mitigation: per-type defaults are settings, and an analyst can extend one.

## Features

| Id | Feature | Size |
|---|---|---|
| 09.1 | Built-in warning list | S |
| 09.2 | Role, confidence and expiry on indicators | M |
| 09.3 | Sightings from hunt results | S |
| 09.4 | Expired left out; STIX `valid_until`, `confidence`, `revoked` | S |

## Example stories

### 09.1 Built-in warning list

**As a** writing analyst, **I want** TIDE to flag indicators that are almost certainly benign, **so that** a public
resolver doesn't end up in a sweep.

- **Given** an article with 8.8.8.8, 10.1.2.3 and a top-site domain among its indicators, **when** the indicator finder
  or I add them, **then** each is flagged "public DNS", "private range" or "common domain", and the hunt builder leaves
  them out unless I tick "include anyway".
- **Given** an administrator, **then** they can add and remove list entries, and the built-in list ships with TIDE and
  updates with releases.

Notes: no outbound calls; the list is data in the release. Unit tests for each range and type.

### 09.3 Sightings from hunt results

**As a** hunter, **I want** an action's hits or no-hits recorded on the indicators it swept, **so that** lookup shows
"swept 3 times, hit once".

- **Given** a sweep closed "No hits" over 30 days, **then** each swept indicator records a no-hit sighting with the
  window; lookup shows the count.

## Open questions

- Default expiry per type: what does the team use today (for example 30 days for IPs, 90 for domains, none for hashes)?
