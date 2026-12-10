# TIDE roadmap, December 2026

This is a prioritised backlog for the next year of TIDE. It's a plan, not a description of what TIDE does today; the
rest of the docs describe the product as built.

## How this was produced

The run followed [evaluation-prompt.md](evaluation-prompt.md).

1. **Four lenses, in parallel.** Product and analyst workflow, AI and automation, architecture and code health, and
   security, operations and integrations. Each read the docs, the ADRs, the code, the git history, the merged PRs and
   the bug-hunt record, and wrote findings with evidence.
2. **A critic pass.** A separate agent checked each finding against the code without seeing the lens's reasoning. It
   marked findings confirmed, overstated (kept in corrected form) or wrong (dropped), and merged duplicates.
3. **Synthesis.** The surviving findings became themes, epics, features and stories, scored with WSJF once for each
   goal.

The findings, their evidence and the critic's verdicts are in [evaluation.md](evaluation.md). The scores are in
[wsjf.md](wsjf.md).

Two goals are scored separately and never blended:

- **Team:** the daily productivity of the TI team that uses TIDE, and its value to leadership.
- **Adoption:** how easily another team can install, adopt, trust and contribute to TIDE.

The boundaries were fixed: Windows Server and IIS, Blazor Server, SQL Server and Active Directory stay. Sidecars are
allowed if they state their ops cost and TIDE works without them. TLP 2.0 handling, the AI TLP ceiling
([ADR 0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md)) and "outreach is written, never sent"
([ADR 0019](../decisions/0019-outreach-emails-are-written-never-sent.md)) may be extended, never weakened.

## Scorecard

| Lens | Rating | In one sentence |
|---|---|---|
| Product and analyst workflow | **4 / 5** | The daily loop from triage to owned follow-up is complete and distinctive, but intake stops at RSS and KEV, indicators have no lifecycle or feed, and leadership gets activity counts rather than requirements, confidence or reader response. |
| AI and automation | **3 / 5** | Three drafting uses are unusually well governed, but AI reaches nothing else, only Azure OpenAI can be called, and nobody reads the accept and reject counts. |
| Architecture and code health | **4 / 5** | Clean layering and strong guardrail tests keep bugs small, while a few very large hot files and page-by-page conventions make change slower than it needs to be. |
| Security, operations and integrations | **3.5 / 5** | Permissions, egress, signing and upgrades are well above an internal tool's norm, but everything leaves as files or copy-paste, webhooks have no ceiling of their own, and a SOC can't see TIDE's own security events. |

## What to build on

These strengths are the base, and several epics extend them rather than adding something new:

- **One model, two TLP-cut editions, frozen sends and corrections** ([ADR 0005](../decisions/0005-editions-from-one-model.md),
  [ADR 0007](../decisions/0007-frozen-sends-and-cid-email.md), [ADR 0015](../decisions/0015-corrections-after-send.md)).
  Every new outbound channel uses the same cut: flash alerts, webhooks, the indicator feed.
- **Owned follow-up actions** ([ADR 0008](../decisions/0008-teams-own-actions.md),
  [ADR 0021](../decisions/0021-escalation-is-an-administered-ladder.md)). Their outcomes become the value story for
  leadership.
- **One guarded AI path** ([ADR 0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md)) and rule-based helpers that
  check the model's output. Every new AI use goes through it.
- **Guardrail tests**: the query budget, leak tests, immutable migrations and upgrade tests
  ([testing.md](../development/testing.md)).

## Themes

| Theme | The problem in a line | Epics |
|---|---|---|
| **A. One cut, every channel** | The brief is the product, but urgent news, reader response, confidence and requirements have no path through it. | 01 to 07 |
| **B. Intel in, indicators out** | Private-source intel comes in by hand, and indicators leave only as files, with no lifecycle. | 08 to 15 |
| **C. AI co-analyst under the ceiling** | The AI is well guarded but narrow, cloud-only, and unmeasured. | 16 to 20 |
| **D. Trusted by other teams** | An adopting security team's first questions (disclosure, supply chain, RED handling, SOC visibility) have weak answers. | 21 to 25 |
| **E. Cheaper to change** | Conventions live in reviewers' heads and a few files take every change. | 26 to 30 |

## Now, Next, Later: team goal

Ordered by team WSJF within each horizon.

| Horizon | Epic | Team WSJF | Size |
|---|---|---|---|
| **Now** | [16 Guarded suggestion pipeline](epics/16-guarded-suggestion-pipeline.md) | 8.7 | 3 |
| | [02 Confidence on the page](epics/02-confidence-on-the-page.md) | 7.0 | 2 |
| | [01 Flash alerts](epics/01-flash-alerts.md) | 5.2 | 5 |
| | [17 Local model provider](epics/17-local-model-provider.md) | 5.2 | 5 |
| | [26 Guardrails as tests](epics/26-guardrails-as-tests.md) | 4.7 | 3 |
| | [12 Estate matching](epics/12-estate-matching.md) | 4.2 | 5 |
| | [18 AI quality](epics/18-ai-quality.md) (gate for 17) | 3.2 | 5 |
| **Next** | [05 Value reporting](epics/05-value-reporting.md) | 4.2 | 5 |
| | [22 Operable by a SOC](epics/22-operable-by-a-soc.md) (preload goes first, as a quick win) | 3.6 | 5 |
| | [28 Build friction](epics/28-build-friction.md) | 3.5 | 2 |
| | [03 Reader response](epics/03-reader-response.md) | 3.2 | 5 |
| | [06 Webhooks with their own ceiling](epics/06-webhooks-with-their-own-ceiling.md) | 3.2 | 5 |
| | [07 Ticket and SOAR round trip](epics/07-ticket-and-soar-round-trip.md) | 3.2 | 5 |
| | [27 Concurrency kit](epics/27-concurrency-kit.md) | 3.2 | 5 |
| | [21 Supply chain and disclosure](epics/21-supply-chain-and-disclosure.md) | 3.0 | 3 |
| | [14 Metric connectors](epics/14-metric-connectors.md) | 2.6 | 5 |
| | [24 Evidence at rest](epics/24-evidence-at-rest.md) | 2.6 | 5 |
| | [30 Triage and brief reads](epics/30-triage-and-brief-reads.md) | 2.6 | 5 |
| | [09 Indicator lifecycle](epics/09-indicator-lifecycle.md) | 2.4 | 8 |
| | [08 Private-source intake](epics/08-private-source-intake.md) | 1.8 | 13 |
| **Later** | [04 Requirements and RFIs](epics/04-requirements-and-rfis.md) | 1.8 | 13 |
| | [11 Indicator enrichment](epics/11-indicator-enrichment.md) | 1.6 | 8 |
| | [19 AI across the loop](epics/19-ai-across-the-loop.md) | 1.4 | 13 |
| | [13 Hunts for every SIEM](epics/13-hunts-for-every-siem.md) | 1.25 | 8 |
| | [10 Indicator feed](epics/10-indicator-feed.md) | 1.2 | 13 |
| | [23 RED for named people](epics/23-red-for-named-people.md) | 1.2 | 13 |
| | [15 Finding past work](epics/15-finding-past-work.md) | 0.9 | 13 |
| | [20 Assistant read surface](epics/20-assistant-read-surface.md) | 0.9 | 8 |
| | [29 Split the hot files](epics/29-split-the-hot-files.md) | 0.9 | 13 |
| | [25 Adoption on-ramp](epics/25-adoption-on-ramp.md) | 0.6 | 8 |

## Now, Next, Later: adoption goal

| Horizon | Epic | Adoption WSJF | Size |
|---|---|---|---|
| **Now** | [21 Supply chain and disclosure](epics/21-supply-chain-and-disclosure.md) | 11.3 | 3 |
| | [16 Guarded suggestion pipeline](epics/16-guarded-suggestion-pipeline.md) | 8.7 | 3 |
| | [28 Build friction](epics/28-build-friction.md) | 6.0 | 2 |
| | [26 Guardrails as tests](epics/26-guardrails-as-tests.md) | 5.3 | 3 |
| | [06 Webhooks with their own ceiling](epics/06-webhooks-with-their-own-ceiling.md) | 4.2 | 5 |
| | [22 Operable by a SOC](epics/22-operable-by-a-soc.md) | 4.2 | 5 |
| **Next** | [07 Ticket and SOAR round trip](epics/07-ticket-and-soar-round-trip.md) | 3.8 | 5 |
| | [17 Local model provider](epics/17-local-model-provider.md) | 3.8 | 5 |
| | [02 Confidence on the page](epics/02-confidence-on-the-page.md) | 3.0 | 2 |
| | [24 Evidence at rest](epics/24-evidence-at-rest.md) | 3.0 | 5 |
| | [25 Adoption on-ramp](epics/25-adoption-on-ramp.md) | 3.0 | 8 |
| | [18 AI quality](epics/18-ai-quality.md) | 2.4 | 5 |
| | [23 RED for named people](epics/23-red-for-named-people.md) | 2.4 | 13 |
| | [09 Indicator lifecycle](epics/09-indicator-lifecycle.md) | 2.3 | 8 |
| | [13 Hunts for every SIEM](epics/13-hunts-for-every-siem.md) | 2.25 | 8 |
| | [20 Assistant read surface](epics/20-assistant-read-surface.md) | 2.25 | 8 |
| | [10 Indicator feed](epics/10-indicator-feed.md) | 2.0 | 13 |
| | [27 Concurrency kit](epics/27-concurrency-kit.md) | 2.0 | 5 |
| **Later** | [12 Estate matching](epics/12-estate-matching.md) | 1.8 | 5 |
| | [14 Metric connectors](epics/14-metric-connectors.md) | 1.8 | 5 |
| | [01 Flash alerts](epics/01-flash-alerts.md) | 1.2 | 5 |
| | [08 Private-source intake](epics/08-private-source-intake.md) | 1.2 | 13 |
| | [30 Triage and brief reads](epics/30-triage-and-brief-reads.md) | 1.2 | 5 |
| | [05 Value reporting](epics/05-value-reporting.md) | 1.0 | 5 |
| | [11 Indicator enrichment](epics/11-indicator-enrichment.md) | 1.0 | 8 |
| | [03 Reader response](epics/03-reader-response.md) | 0.8 | 5 |
| | [04 Requirements and RFIs](epics/04-requirements-and-rfis.md) | 0.7 | 13 |
| | [29 Split the hot files](epics/29-split-the-hot-files.md) | 0.7 | 13 |
| | [15 Finding past work](epics/15-finding-past-work.md) | 0.5 | 13 |
| | [19 AI across the loop](epics/19-ai-across-the-loop.md) | 0.4 | 13 |

## Where the goals disagree

They agree on two things: the AI guard ([16](epics/16-guarded-suggestion-pipeline.md)) and the guardrail tests
([26](epics/26-guardrails-as-tests.md)) are Now for both.

| Epic | Team | Adoption | Why they differ |
|---|---|---|---|
| 01 Flash alerts | Now | Later | The team's biggest daily gap; another team only notices it after it has adopted. |
| 12 Estate matching | Now | Later | Pays off only once a team has entered its stack. |
| 17 Local model, 18 AI quality | Now | Next | The team holds AMBER material it can't draft from today; an adopter first needs to trust the guard. |
| 02 Confidence | Now | Next | Leadership readers need it; adopters see it as a nice extra. |
| 21 Supply chain, 28 Build friction | Next | Now | Procurement reviews and contributors hit these first; the team barely notices. |
| 06 Webhook ceiling, 22 SOC operability | Next | Now | Other teams will wire webhooks to wider receivers and will be asked how TIDE is monitored. |
| 23 RED for named people | Later | Next | The owner chose "RED is team-wide" for this team; another organization's policy may forbid it. |
| 25 On-ramp, 10 Indicator feed, 13 Hunts, 20 Read surface | Later | Next | These are what an outside team evaluates TIDE on, and what an outside contributor can add. |
| 05 Value reporting, 03 Reader response, 14 Metrics, 30 Reads, 08 Intake | Next | Later | Daily and monthly value for this team's leadership; invisible to an evaluator. |

A planning choice that keeps both goals moving: take the team's Now list, plus the adoption quick wins below. Those
are all size 1 or 2 and don't compete for the same people.

## Quick wins

S-sized features with a WSJF of 7 or more on either goal and no unbuilt dependency. Several sit inside Next or Later
epics and can be pulled forward on their own.

| Feature | Team | Adoption | What it is |
|---|---|---|---|
| [16.1](epics/16-guarded-suggestion-pipeline.md) TLP markings in source text | 14.5 | 13.0 | A pasted TLP:AMBER report raises the AI input TLP and is blocked above the ceiling. |
| [21.1](epics/21-supply-chain-and-disclosure.md) SECURITY.md | 6.0 | 34.0 | A disclosure route and supported versions. |
| [23.1](epics/23-red-for-named-people.md) Pin today's RED behaviour | 10.0 | 14.0 | The missing test that an Action owner reads RED. |
| [22.1](epics/22-operable-by-a-soc.md) IIS preload | 12.0 | 10.5 | Jobs run after a reboot without a visitor. |
| [12.1](epics/12-estate-matching.md) CVE vendor and product matched to the stack | 10.5 | 4.5 | A CVE-only advisory shows "We run it". |
| [25.1](epics/25-adoption-on-ramp.md) README leads with the edition cut | 3.0 | 13.0 | Say what's distinctive, and that TIDE is useful with AI off. |
| [21.5](epics/21-supply-chain-and-disclosure.md) The operator's promise | 3.0 | 13.0 | What an upgrade guarantees, on one page. |
| [21.2](epics/21-supply-chain-and-disclosure.md) Lock files | 4.5 | 10.5 | Reproducible signed releases. |
| [09.1](epics/09-indicator-lifecycle.md) Built-in warning list | 9.5 | 6.0 | Flag RFC1918, public DNS and CDN values before they reach a sweep. |
| [21.3](epics/21-supply-chain-and-disclosure.md) Signed SBOM | 2.0 | 9.5 | What's in the bundle, signed with the release key. |
| [23.2](epics/23-red-for-named-people.md) Export-above-GREEN permission | 6.5 | 9.5 | Exports above GREEN need a permission and a reason. |
| [16.2](epics/16-guarded-suggestion-pipeline.md) RED never goes to a model | 8.0 | 9.0 | A hard stop in code. |
| [21.4](epics/21-supply-chain-and-disclosure.md) Security doc refresh | 3.5 | 9.0 | Fix the drift in security.md, ADR 0002 and known-issues. |
| [25.5](epics/25-adoption-on-ramp.md) Supported email patterns | 3.0 | 9.0 | Document relay and connector setups. |
| [26.1](epics/26-guardrails-as-tests.md), [26.3](epics/26-guardrails-as-tests.md) TLP helper, parity tests | 7.0 | 8.0 | One TLP comparison; API and page refuse alike. |
| [30.3](epics/30-triage-and-brief-reads.md) Query-budget row ceilings | 8.0 | 8.0 | The perf fixes can't regress. |
| [08.2](epics/08-private-source-intake.md) Per-source credential | 6.5 | 7.5 | Feed keys out of the URL and encrypted. |
| [07.1](epics/07-ticket-and-soar-round-trip.md) Ticket reference over the API | 5.0 | 7.5 | SOAR reads and writes the ticket number. |
| [22.2](epics/22-operable-by-a-soc.md) Token expiry warnings | 7.5 | 6.0 | No more silent weekend expiry. |
| [24.1](epics/24-evidence-at-rest.md) Antivirus guidance and re-hash | 7.0 | 7.5 | Samples don't silently vanish. |
| [02.1](epics/02-confidence-on-the-page.md) Article confidence | 7.0 | 3.0 | Low, Moderate or High with a "based on" line. |

## Enablers, in order

Technical work that unblocks several epics. Each goes before what depends on it.

1. **[26 Guardrails as tests](epics/26-guardrails-as-tests.md)**: one `Tlp.Within` helper, a service-check test and API
   parity tests. Every epic that adds a new exit depends on it: 01, 06, 07, 10, 20, 23.
2. **[28.1 Static asset fingerprinting](epics/28-build-friction.md)**: ends the `?v=` conflicts before the UI-heavy
   epics (01, 02, 03, 12) run in parallel.
3. **[16 Guarded suggestion pipeline](epics/16-guarded-suggestion-pipeline.md)**: closes the paste leak and makes the
   one route every later AI feature uses (05.2, 13.3 to 13.5, 15.3, 17, 19).
4. **[17 Local model provider](epics/17-local-model-provider.md) with [18 AI quality](epics/18-ai-quality.md)**: AI on
   AMBER content needs both a local destination and a way to judge it. Unblocks 05.2, 13.3 to 13.5, 15.3, 19.
5. **[06.1 Per-hook ceiling](epics/06-webhooks-with-their-own-ceiling.md)**: before any new webhook event or format
   (06.2, 07.2, 10.4).
6. **[09.1 and 09.2 Warning list and indicator fields](epics/09-indicator-lifecycle.md)**: before the indicator feed
   (10), enrichment (11) and Sigma export (13.2), so nothing stale or benign is pushed out.
7. **[22.3 Security event source](epics/22-operable-by-a-soc.md)**: before named-audience RED (23.3) and the assistant
   read surface (20), which both need their reads seen by a SOC.
8. **[27 Concurrency kit](epics/27-concurrency-kit.md)**: before new multi-user pages (03, 04).
9. **[29.1 PresentSession](epics/29-split-the-hot-files.md)** is not a gate. Do it after a release, when a Present
   change is next planned.

## Stop, or don't build

| Don't | Why |
|---|---|
| A repository, CQRS or MediatR layer over `IAppDbContext` | Services already use one short-lived context per operation, and a layer would hide the LINQ that the query budget measures ([C-19](evaluation.md#architecture-and-code-health)). |
| Scale-out, a backplane, or a separate Windows-service worker | [ADR 0001](../decisions/0001-blazor-server-on-prem.md) is single-process, one server handled 48 to 50 requests a second after the badge fix ([perf-validation-2026-12.md](../operations/perf-validation-2026-12.md)), and a second process is already detected (C-09, rejected). IIS preload (22.1) solves the start-up gap more cheaply. |
| Full-text search now | [ADR 0011](../decisions/0011-search-with-portable-like-queries.md) holds at team scale. 15.2 waits for a trigger (corpus size or measured slow searches) and needs its own ADR. |
| Squashing or trimming migrations | The immutable-migration check and the upgrade-from-first-release test depend on them ([C-12](evaluation.md#architecture-and-code-health)). |
| bUnit, or per-feature assemblies | `ComponentHarness` works with no extra package, and more projects slow the build on a shared 4-CPU server. |
| Letting AI hide, dismiss or reorder triage items on its own | "Likely used" is trusted because its counts are visible ([A-06](evaluation.md#ai-and-automation)). A model may add a labelled reason, never remove an item. |
| AI that sends, or a mail relay for outreach | [ADR 0019](../decisions/0019-outreach-emails-are-written-never-sent.md). Chaser drafts in 19.5 are copied by the analyst, as today. |
| Raising the hosted-model default above GREEN | [ADR 0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md). AMBER goes to a local provider with its own ceiling (17.2), never to the cloud by default. |
| Pushing indicators to controls from inside TIDE | [ADR 0012](../decisions/0012-exports-carry-tlp-and-stable-ids.md) says no push. Controls pull (10.1, 10.2); push, if wanted, is an optional sidecar (10.5) under an amended ADR. |
| Tracking pixels or read receipts in editions | Frozen sends carry no tracking ([ADR 0007](../decisions/0007-frozen-sends-and-cid-email.md)). Reader response (03) is an explicit click. |
| Auto-creating adversary profiles or aliases | Attribution is contested; 19.4 offers "new alias for X?" for a person to confirm. |
| Becoming a full TIP object graph (OpenCTI-style entities and relationships) | TIDE's edge is the brief, the editions and owned actions. Indicators get a lifecycle (09), not a knowledge graph. |

## Open questions

The team should answer these before the epic starts. Each epic file lists its own in full.

| Epic | Question |
|---|---|
| 01 | Who may send a flash: any Analyst, or a Manager's approval? Is there a separate urgent list, and who is on it? |
| 02 | Which confidence standard: Low, Moderate, High (ICD 203 style), or the Admiralty letters and numbers? |
| 03 | Can a reader's answer be stored under their AD identity, or must it be anonymous? Who agrees that (HR, works council)? |
| 04 | Does the organization already keep a list of intelligence requirements, and who owns it? |
| 08, 11 | Which ISACs and vendors send what format? Is mailbox access approved? Which enrichment services are licensed, and what may be sent to them? |
| 10, 13, 07 | Which SIEM, EDR, firewall and ticketing products does the team (and the first adopter) actually run? |
| 17 | Is there a GPU host, or budget for one? Which models are approved by the organization? |
| 21 | Which versions will we support with security fixes, and what response time can one maintainer promise? |
| 23 | Does "RED is team-wide" (owner decision 2026-11-03) stay the default? |
| 25 | Which team packs can we publish without naming the organization or its sources? |

## Findings left out

Every confirmed and overstated finding lands in an epic or in the not-to-build list; [evaluation.md](evaluation.md)
gives the epic for each. The strengths (P-01, P-02, P-03, P-19, A-01, A-06, A-17, C-01, C-02, C-07, S-01, S-02, S-03)
aren't work items; their "build on it" recommendations are folded into the epics named there. C-09 was rejected by the
critic; only its stale known-issues line is picked up, in 21.4.

## Epic index

| # | Epic | Theme | Size |
|---|---|---|---|
| 01 | [Flash alerts](epics/01-flash-alerts.md) | A | M |
| 02 | [Confidence on the page](epics/02-confidence-on-the-page.md) | A | S |
| 03 | [Reader response](epics/03-reader-response.md) | A | M |
| 04 | [Requirements and RFIs](epics/04-requirements-and-rfis.md) | A | L |
| 05 | [Value reporting](epics/05-value-reporting.md) | A | M |
| 06 | [Webhooks with their own ceiling](epics/06-webhooks-with-their-own-ceiling.md) | A | M |
| 07 | [Ticket and SOAR round trip](epics/07-ticket-and-soar-round-trip.md) | A | M |
| 08 | [Private-source intake](epics/08-private-source-intake.md) | B | L |
| 09 | [Indicator lifecycle](epics/09-indicator-lifecycle.md) | B | M |
| 10 | [Indicator feed](epics/10-indicator-feed.md) | B | L |
| 11 | [Indicator enrichment](epics/11-indicator-enrichment.md) | B | M |
| 12 | [Estate matching](epics/12-estate-matching.md) | B | M |
| 13 | [Hunts for every SIEM](epics/13-hunts-for-every-siem.md) | B | M |
| 14 | [Metric connectors](epics/14-metric-connectors.md) | B | M |
| 15 | [Finding past work](epics/15-finding-past-work.md) | B | L |
| 16 | [Guarded suggestion pipeline](epics/16-guarded-suggestion-pipeline.md) | C | S |
| 17 | [Local model provider](epics/17-local-model-provider.md) | C | M |
| 18 | [AI quality](epics/18-ai-quality.md) | C | M |
| 19 | [AI across the loop](epics/19-ai-across-the-loop.md) | C | L |
| 20 | [Assistant read surface](epics/20-assistant-read-surface.md) | C | M |
| 21 | [Supply chain and disclosure](epics/21-supply-chain-and-disclosure.md) | D | S |
| 22 | [Operable by a SOC](epics/22-operable-by-a-soc.md) | D | M |
| 23 | [RED for named people](epics/23-red-for-named-people.md) | D | L |
| 24 | [Evidence at rest](epics/24-evidence-at-rest.md) | D | M |
| 25 | [Adoption on-ramp](epics/25-adoption-on-ramp.md) | D | M |
| 26 | [Guardrails as tests](epics/26-guardrails-as-tests.md) | E | S |
| 27 | [Concurrency kit](epics/27-concurrency-kit.md) | E | M |
| 28 | [Build friction](epics/28-build-friction.md) | E | S |
| 29 | [Split the hot files](epics/29-split-the-hot-files.md) | E | L |
| 30 | [Triage and brief reads](epics/30-triage-and-brief-reads.md) | E | M |

How much is written per epic follows its earliest horizon across the two goals: Now epics have full stories with
acceptance criteria, Next epics have features and one or two example stories, Later epics have the epic and its
features only.
