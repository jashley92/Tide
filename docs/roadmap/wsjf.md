# WSJF scoring

Every epic and feature is scored twice: once for the **team** goal (the TI team's daily productivity and its value to
leadership) and once for the **adoption** goal (how easily another team can install, adopt, trust and contribute to
TIDE). The two are never added together.

`WSJF = (BV + TC + RR) ÷ Size`

- **BV**, business value: how much it helps that goal's people.
- **TC**, time criticality: how much worse it gets if we wait (a live leak path, a release that adopters are about to
  read, a decision already overdue).
- **RR**, risk reduction or opportunity enablement: what it protects, or what it unblocks.
- **Size**, job size: one number shared by both goals. S is 1 to 3, M is 5 or 8, L is 13, XL is 20.

All four use the Fibonacci scale 1, 2, 3, 5, 8, 13, 20. Scores are relative: they rank this backlog, they don't
estimate effort in days. The epic score is scored on its own, not summed from its features; a small feature inside a
Later epic can be pulled forward on its own score (see [quick wins](README.md#quick-wins)).

## Epics

Sorted by epic number. **H** is the horizon for that goal.

| Epic | Size | Team BV | TC | RR | **Team WSJF** | H | Adopt BV | TC | RR | **Adopt WSJF** | H |
|---|---|---|---|---|---|---|---|---|---|---|---|
| [01 Flash alerts](epics/01-flash-alerts.md) | 5 | 13 | 8 | 5 | **5.2** | Now | 3 | 1 | 2 | **1.2** | Later |
| [02 Confidence on the page](epics/02-confidence-on-the-page.md) | 2 | 8 | 3 | 3 | **7.0** | Now | 3 | 1 | 2 | **3.0** | Next |
| [03 Reader response](epics/03-reader-response.md) | 5 | 8 | 3 | 5 | **3.2** | Next | 2 | 1 | 1 | **0.8** | Later |
| [04 Requirements and RFIs](epics/04-requirements-and-rfis.md) | 13 | 13 | 3 | 8 | **1.8** | Later | 5 | 1 | 3 | **0.7** | Later |
| [05 Value reporting](epics/05-value-reporting.md) | 5 | 13 | 5 | 3 | **4.2** | Next | 3 | 1 | 1 | **1.0** | Later |
| [06 Webhooks with their own ceiling](epics/06-webhooks-with-their-own-ceiling.md) | 5 | 5 | 3 | 8 | **3.2** | Next | 8 | 5 | 8 | **4.2** | Now |
| [07 Ticket and SOAR round trip](epics/07-ticket-and-soar-round-trip.md) | 5 | 8 | 3 | 5 | **3.2** | Next | 8 | 3 | 8 | **3.8** | Next |
| [08 Private-source intake](epics/08-private-source-intake.md) | 13 | 13 | 5 | 5 | **1.8** | Next | 8 | 2 | 5 | **1.2** | Later |
| [09 Indicator lifecycle](epics/09-indicator-lifecycle.md) | 8 | 8 | 3 | 8 | **2.4** | Next | 8 | 2 | 8 | **2.3** | Next |
| [10 Indicator feed](epics/10-indicator-feed.md) | 13 | 8 | 3 | 5 | **1.2** | Later | 13 | 5 | 8 | **2.0** | Next |
| [11 Indicator enrichment](epics/11-indicator-enrichment.md) | 8 | 8 | 2 | 3 | **1.6** | Later | 5 | 1 | 2 | **1.0** | Later |
| [12 Estate matching](epics/12-estate-matching.md) | 5 | 13 | 3 | 5 | **4.2** | Now | 5 | 1 | 3 | **1.8** | Later |
| [13 Hunts for every SIEM](epics/13-hunts-for-every-siem.md) | 8 | 5 | 2 | 3 | **1.25** | Later | 8 | 2 | 8 | **2.25** | Next |
| [14 Metric connectors](epics/14-metric-connectors.md) | 5 | 8 | 2 | 3 | **2.6** | Next | 5 | 1 | 3 | **1.8** | Later |
| [15 Finding past work](epics/15-finding-past-work.md) | 13 | 8 | 1 | 3 | **0.9** | Later | 3 | 1 | 2 | **0.5** | Later |
| [16 Guarded suggestion pipeline](epics/16-guarded-suggestion-pipeline.md) | 3 | 5 | 8 | 13 | **8.7** | Now | 8 | 5 | 13 | **8.7** | Now |
| [17 Local model provider](epics/17-local-model-provider.md) | 5 | 13 | 5 | 8 | **5.2** | Now | 8 | 3 | 8 | **3.8** | Next |
| [18 AI quality](epics/18-ai-quality.md) | 5 | 5 | 3 | 8 | **3.2** | Now | 5 | 2 | 5 | **2.4** | Next |
| [19 AI across the loop](epics/19-ai-across-the-loop.md) | 13 | 13 | 2 | 3 | **1.4** | Later | 3 | 1 | 1 | **0.4** | Later |
| [20 Assistant read surface](epics/20-assistant-read-surface.md) | 8 | 3 | 1 | 3 | **0.9** | Later | 8 | 2 | 8 | **2.25** | Next |
| [21 Supply chain and disclosure](epics/21-supply-chain-and-disclosure.md) | 3 | 2 | 2 | 5 | **3.0** | Next | 13 | 8 | 13 | **11.3** | Now |
| [22 Operable by a SOC](epics/22-operable-by-a-soc.md) | 5 | 5 | 5 | 8 | **3.6** | Next | 8 | 5 | 8 | **4.2** | Now |
| [23 RED for named people](epics/23-red-for-named-people.md) | 13 | 5 | 3 | 8 | **1.2** | Later | 13 | 5 | 13 | **2.4** | Next |
| [24 Evidence at rest](epics/24-evidence-at-rest.md) | 5 | 3 | 2 | 8 | **2.6** | Next | 5 | 2 | 8 | **3.0** | Next |
| [25 Adoption on-ramp](epics/25-adoption-on-ramp.md) | 8 | 2 | 1 | 2 | **0.6** | Later | 13 | 3 | 8 | **3.0** | Next |
| [26 Guardrails as tests](epics/26-guardrails-as-tests.md) | 3 | 3 | 3 | 8 | **4.7** | Now | 5 | 3 | 8 | **5.3** | Now |
| [27 Concurrency kit](epics/27-concurrency-kit.md) | 5 | 5 | 3 | 8 | **3.2** | Next | 3 | 2 | 5 | **2.0** | Next |
| [28 Build friction](epics/28-build-friction.md) | 2 | 2 | 2 | 3 | **3.5** | Next | 5 | 2 | 5 | **6.0** | Now |
| [29 Split the hot files](epics/29-split-the-hot-files.md) | 13 | 3 | 1 | 8 | **0.9** | Later | 3 | 1 | 5 | **0.7** | Later |
| [30 Triage and brief reads](epics/30-triage-and-brief-reads.md) | 5 | 5 | 3 | 5 | **2.6** | Next | 2 | 1 | 3 | **1.2** | Later |

Horizons follow the WSJF order with two judgement calls, both noted in the epic files:

- **18 AI quality** is Now for the team, below some Next epics on score, because it is the gate for judging the local
  model in 17. Shipping 17 without it means trusting a model nobody has measured.
- **22 Operable by a SOC** is Next for the team on score, but its preload feature (22.1) is a quick win in both goals
  and goes first.

## Features

| Feature | Size | Team BV | TC | RR | **Team** | Adopt BV | TC | RR | **Adopt** |
|---|---|---|---|---|---|---|---|---|---|
| 01.1 Flash send of one article | 5 | 13 | 8 | 5 | **5.2** | 3 | 1 | 2 | **1.2** |
| 01.2 Urgent recipient list | 2 | 5 | 3 | 2 | **5.0** | 1 | 1 | 1 | **1.5** |
| 01.3 Carry a flashed article onto the next brief | 2 | 8 | 3 | 3 | **7.0** | 2 | 1 | 1 | **2.0** |
| 01.4 Flash in Published briefs, Trends and timeliness | 2 | 5 | 2 | 2 | **4.5** | 1 | 1 | 1 | **1.5** |
| 02.1 Article confidence and its "based on" line | 2 | 8 | 3 | 3 | **7.0** | 3 | 1 | 2 | **3.0** |
| 02.2 Default from the sources' Admiralty grades | 2 | 5 | 2 | 3 | **5.0** | 2 | 1 | 2 | **2.5** |
| 02.3 Confidence on the slide, editions and STIX; readiness check | 2 | 8 | 2 | 3 | **6.5** | 3 | 1 | 3 | **3.5** |
| 03.1 "Useful?" link and response page | 5 | 8 | 3 | 5 | **3.2** | 2 | 1 | 1 | **0.8** |
| 03.2 Reader response in the Monthly report and article history | 2 | 5 | 2 | 2 | **4.5** | 1 | 1 | 1 | **1.5** |
| 03.3 "Ask a question" raises an RFI | 2 | 5 | 1 | 2 | **4.0** | 1 | 1 | 1 | **1.5** |
| 04.1 Requirements list | 5 | 8 | 2 | 5 | **3.0** | 3 | 1 | 2 | **1.2** |
| 04.2 Triage lift and article tag by requirement | 5 | 8 | 2 | 3 | **2.6** | 2 | 1 | 1 | **0.8** |
| 04.3 "By requirement" in the Monthly report | 2 | 8 | 2 | 2 | **6.0** | 2 | 1 | 1 | **2.0** |
| 04.4 RFI as an action kind | 5 | 8 | 2 | 3 | **2.6** | 3 | 1 | 2 | **1.2** |
| 05.1 "Intelligence that led to action" | 5 | 13 | 5 | 3 | **4.2** | 3 | 1 | 1 | **1.0** |
| 05.2 Executive summary draft | 5 | 8 | 2 | 2 | **2.4** | 2 | 1 | 1 | **0.8** |
| 05.3 Reader response and requirement sections | 2 | 5 | 1 | 2 | **4.0** | 1 | 1 | 1 | **1.5** |
| 06.1 Per-hook TLP ceiling with redacted events | 5 | 5 | 5 | 13 | **4.6** | 8 | 5 | 13 | **5.2** |
| 06.2 Teams and Slack formats | 5 | 8 | 2 | 3 | **2.6** | 8 | 2 | 5 | **3.0** |
| 06.3 Team filter per hook | 2 | 3 | 1 | 2 | **3.0** | 5 | 1 | 2 | **4.0** |
| 07.1 Ticket reference in API read and PATCH | 2 | 5 | 2 | 3 | **5.0** | 8 | 2 | 5 | **7.5** |
| 07.2 Status, close, hand-off and publish events | 5 | 5 | 2 | 3 | **2.0** | 8 | 2 | 5 | **3.0** |
| 07.3 `POST /actions` as a proposal | 5 | 3 | 1 | 3 | **1.4** | 5 | 1 | 5 | **2.2** |
| 07.4 Hunt evidence over the API, and integration recipes | 5 | 5 | 1 | 3 | **1.8** | 5 | 1 | 5 | **2.2** |
| 08.1 "Add a report": upload into triage | 8 | 13 | 5 | 5 | **2.9** | 5 | 2 | 3 | **1.3** |
| 08.2 Per-source credential, encrypted | 2 | 3 | 2 | 8 | **6.5** | 5 | 2 | 8 | **7.5** |
| 08.3 TAXII 2.1 and STIX bundle sources | 5 | 5 | 2 | 3 | **2.0** | 8 | 2 | 5 | **3.0** |
| 08.4 MISP feed source | 5 | 5 | 1 | 3 | **1.8** | 8 | 2 | 5 | **3.0** |
| 08.5 Mailbox poller sidecar | 5 | 8 | 2 | 3 | **2.6** | 3 | 1 | 2 | **1.2** |
| 09.1 Built-in warning list | 2 | 8 | 3 | 8 | **9.5** | 5 | 2 | 5 | **6.0** |
| 09.2 Role, confidence and expiry on indicators | 5 | 5 | 2 | 5 | **2.4** | 5 | 2 | 5 | **2.4** |
| 09.3 Sightings from hunt results | 2 | 5 | 1 | 3 | **4.5** | 3 | 1 | 2 | **3.0** |
| 09.4 Expired left out; STIX `valid_until`, `confidence`, `revoked` | 2 | 3 | 1 | 5 | **4.5** | 5 | 1 | 5 | **5.5** |
| 10.1 `GET /api/v1/indicators` | 5 | 8 | 3 | 5 | **3.2** | 13 | 5 | 8 | **5.2** |
| 10.2 Plain-text EDL per type | 2 | 5 | 2 | 3 | **5.0** | 8 | 3 | 5 | **8.0** |
| 10.3 Read-only TAXII 2.1 server | 13 | 3 | 1 | 3 | **0.5** | 13 | 2 | 8 | **1.8** |
| 10.4 Indicators in `brief.sent` | 2 | 3 | 1 | 2 | **3.0** | 5 | 1 | 3 | **4.5** |
| 10.5 Push sidecar | 5 | 3 | 1 | 2 | **1.2** | 5 | 1 | 3 | **1.8** |
| 11.1 Click-to-enrich under a ceiling | 5 | 8 | 2 | 3 | **2.6** | 5 | 1 | 2 | **1.6** |
| 11.2 Enrichment providers | 5 | 5 | 1 | 2 | **1.6** | 5 | 1 | 3 | **1.8** |
| 12.1 CVE vendor and product matched to the stack | 2 | 13 | 3 | 5 | **10.5** | 5 | 1 | 3 | **4.5** |
| 12.2 Every matched product shown in triage | 2 | 5 | 1 | 2 | **4.0** | 2 | 1 | 1 | **2.0** |
| 12.3 CPE and version ranges on stack entries | 5 | 8 | 2 | 3 | **2.6** | 3 | 1 | 2 | **1.2** |
| 12.4 More rule-based reasons in "Likely used" | 2 | 8 | 2 | 3 | **6.5** | 3 | 1 | 2 | **3.0** |
| 13.1 SPL and Elastic dialects, and the contributor recipe | 3 | 3 | 1 | 2 | **2.0** | 8 | 2 | 8 | **6.0** |
| 13.2 Sigma-style export of an indicator set | 2 | 3 | 1 | 2 | **3.0** | 5 | 1 | 5 | **5.5** |
| 13.3 Translate a query between dialects | 5 | 8 | 1 | 3 | **2.4** | 5 | 1 | 2 | **1.6** |
| 13.4 Draft a behavioural hunt | 5 | 5 | 1 | 2 | **1.6** | 3 | 1 | 1 | **1.0** |
| 13.5 Draft a Sigma rule for a coverage gap | 5 | 8 | 1 | 3 | **2.4** | 3 | 1 | 2 | **1.2** |
| 14.1 Generic HTTP JSON connector | 5 | 8 | 2 | 3 | **2.6** | 5 | 1 | 3 | **1.8** |
| 14.2 Sample connector configs | 2 | 3 | 1 | 1 | **2.5** | 5 | 1 | 2 | **4.0** |
| 15.1 "In the feeds" search | 3 | 8 | 2 | 2 | **4.0** | 2 | 1 | 1 | **1.3** |
| 15.2 SQL Server full-text provider | 8 | 5 | 1 | 2 | **1.0** | 3 | 1 | 2 | **0.75** |
| 15.3 Ask the archive | 13 | 8 | 1 | 3 | **0.9** | 5 | 1 | 3 | **0.7** |
| 15.4 Embedding signal for grouping | 8 | 3 | 1 | 2 | **0.75** | 1 | 1 | 1 | **0.4** |
| 16.1 TLP markings in source text raise the input TLP | 2 | 8 | 8 | 13 | **14.5** | 8 | 5 | 13 | **13.0** |
| 16.2 RED is never sent to a model | 2 | 3 | 5 | 8 | **8.0** | 5 | 5 | 8 | **9.0** |
| 16.3 Per-paste TLP picker | 2 | 5 | 3 | 5 | **6.5** | 3 | 2 | 5 | **5.0** |
| 16.4 Reusable suggestion pipeline and ADR 0004 amendment | 5 | 3 | 2 | 8 | **2.6** | 5 | 2 | 8 | **3.0** |
| 17.1 OpenAI-compatible provider | 5 | 13 | 5 | 8 | **5.2** | 8 | 3 | 8 | **3.8** |
| 17.2 Per-provider ceilings and recorded locality | 2 | 8 | 3 | 8 | **9.5** | 5 | 2 | 8 | **7.5** |
| 17.3 Provider contract test | 2 | 2 | 2 | 5 | **4.5** | 3 | 2 | 5 | **5.0** |
| 17.4 Local host guide and health check | 2 | 3 | 2 | 3 | **4.0** | 5 | 2 | 3 | **5.0** |
| 18.1 AI quality page | 3 | 5 | 3 | 8 | **5.3** | 5 | 2 | 5 | **4.0** |
| 18.2 Store check results on each draft | 2 | 3 | 2 | 5 | **5.0** | 2 | 1 | 3 | **3.0** |
| 18.3 Offline evaluation set | 5 | 3 | 3 | 8 | **2.8** | 3 | 1 | 5 | **1.8** |
| 19.1 Rules for batch AI | 5 | 3 | 1 | 8 | **2.4** | 2 | 1 | 3 | **1.2** |
| 19.2 Draft on promote | 5 | 8 | 2 | 2 | **2.4** | 2 | 1 | 1 | **0.8** |
| 19.3 One-line summaries in triage | 5 | 8 | 2 | 2 | **2.4** | 2 | 1 | 1 | **0.8** |
| 19.4 Actors in the draft; a quote per technique | 2 | 5 | 1 | 3 | **4.5** | 1 | 1 | 1 | **1.5** |
| 19.5 Action follow-up suggestions | 5 | 5 | 1 | 2 | **1.6** | 1 | 1 | 1 | **0.6** |
| 20.1 `articles:read` and `search:read` | 5 | 3 | 1 | 3 | **1.4** | 8 | 2 | 8 | **3.6** |
| 20.2 `suggestions:write` into a review queue | 5 | 2 | 1 | 2 | **1.0** | 5 | 1 | 5 | **2.2** |
| 20.3 Optional MCP server sidecar | 5 | 2 | 1 | 2 | **1.0** | 8 | 2 | 3 | **2.6** |
| 21.1 SECURITY.md and private reporting | 1 | 1 | 2 | 3 | **6.0** | 13 | 8 | 13 | **34.0** |
| 21.2 Central package management and lock files | 2 | 2 | 2 | 5 | **4.5** | 8 | 5 | 8 | **10.5** |
| 21.3 Signed SBOM and build provenance | 2 | 1 | 1 | 2 | **2.0** | 8 | 3 | 8 | **9.5** |
| 21.4 Security doc refresh and doc-sync tests | 2 | 2 | 2 | 3 | **3.5** | 8 | 5 | 5 | **9.0** |
| 21.5 The operator's promise | 1 | 1 | 1 | 1 | **3.0** | 8 | 2 | 3 | **13.0** |
| 21.6 Authenticode-signed deploy scripts | 2 | 1 | 1 | 2 | **2.0** | 5 | 1 | 3 | **4.5** |
| 22.1 IIS preload | 2 | 8 | 8 | 8 | **12.0** | 8 | 5 | 8 | **10.5** |
| 22.2 Token expiry warnings and renew | 2 | 5 | 5 | 5 | **7.5** | 5 | 2 | 5 | **6.0** |
| 22.3 Security event log source | 5 | 3 | 3 | 8 | **2.8** | 8 | 5 | 8 | **4.2** |
| 22.4 Audit read API | 2 | 2 | 1 | 3 | **3.0** | 5 | 2 | 5 | **6.0** |
| 22.5 TIDE meters over OTLP | 3 | 3 | 1 | 3 | **2.3** | 5 | 1 | 3 | **3.0** |
| 22.6 Per-token addresses and team scoping | 5 | 3 | 1 | 5 | **1.8** | 5 | 1 | 5 | **2.2** |
| 23.1 Pin today's RED behaviour with a test | 1 | 2 | 3 | 5 | **10.0** | 3 | 3 | 8 | **14.0** |
| 23.2 Export-above-GREEN permission and reason | 2 | 3 | 2 | 8 | **6.5** | 8 | 3 | 8 | **9.5** |
| 23.3 Named-audience RED, chosen at install | 13 | 5 | 2 | 8 | **1.2** | 13 | 3 | 13 | **2.2** |
| 24.1 Antivirus guidance and nightly re-hash | 2 | 3 | 3 | 8 | **7.0** | 5 | 2 | 8 | **7.5** |
| 24.2 Risky files wrapped at rest | 5 | 3 | 1 | 5 | **1.8** | 3 | 1 | 5 | **1.8** |
| 24.3 Encrypted backups | 2 | 2 | 1 | 5 | **4.0** | 5 | 2 | 5 | **6.0** |
| 25.1 README leads with the edition cut and "useful with AI off" | 1 | 1 | 1 | 1 | **3.0** | 8 | 2 | 3 | **13.0** |
| 25.2 "First week with TIDE" per role | 2 | 2 | 1 | 1 | **2.0** | 8 | 2 | 3 | **6.5** |
| 25.3 Team packs and "Start from a pack" | 5 | 2 | 1 | 2 | **1.0** | 8 | 2 | 5 | **3.0** |
| 25.4 Features page with modules | 13 | 2 | 1 | 3 | **0.5** | 8 | 1 | 5 | **1.1** |
| 25.5 Supported email patterns in INSTALL.md | 1 | 1 | 1 | 1 | **3.0** | 5 | 2 | 2 | **9.0** |
| 25.6 Microsoft Graph sender | 5 | 1 | 1 | 2 | **0.8** | 5 | 1 | 3 | **1.8** |
| 26.1 `Tlp.Within` helper and a scan test | 2 | 3 | 3 | 8 | **7.0** | 5 | 3 | 8 | **8.0** |
| 26.2 Architecture rule tests | 2 | 2 | 1 | 5 | **4.0** | 3 | 1 | 5 | **4.5** |
| 26.3 Service-check and API-parity tests | 2 | 3 | 3 | 8 | **7.0** | 5 | 3 | 8 | **8.0** |
| 26.4 Architecture rules and non-goals written down | 1 | 1 | 1 | 3 | **5.0** | 3 | 1 | 3 | **7.0** |
| 27.1 Latest-load helper and a scan guard | 3 | 3 | 2 | 8 | **4.3** | 2 | 1 | 5 | **2.7** |
| 27.2 Concurrency kit docs and recipe | 1 | 1 | 1 | 3 | **5.0** | 3 | 1 | 3 | **7.0** |
| 27.3 Behaviour slice in the Playwright harness | 5 | 5 | 2 | 5 | **2.4** | 2 | 1 | 3 | **1.2** |
| 27.4 Razor coverage reported | 1 | 2 | 1 | 3 | **6.0** | 2 | 1 | 3 | **6.0** |
| 27.5 `StaleSave` on every settings page | 2 | 3 | 1 | 5 | **4.5** | 1 | 1 | 2 | **2.0** |
| 28.1 Static asset fingerprinting | 2 | 2 | 2 | 3 | **3.5** | 5 | 2 | 5 | **6.0** |
| 28.2 One command for a new migration | 1 | 1 | 1 | 2 | **4.0** | 3 | 1 | 2 | **6.0** |
| 28.3 Area traits on round-named test files | 1 | 1 | 1 | 1 | **3.0** | 3 | 1 | 2 | **6.0** |
| 29.1 `PresentSession` extraction | 13 | 3 | 1 | 8 | **0.9** | 1 | 1 | 3 | **0.4** |
| 29.2 Triage selection and grouping model | 8 | 3 | 1 | 5 | **1.1** | 1 | 1 | 2 | **0.5** |
| 29.3 Partial classes for ActionService and IntakeService | 5 | 2 | 1 | 3 | **1.2** | 2 | 1 | 3 | **1.2** |
| 29.4 Endpoint extension methods | 2 | 1 | 1 | 2 | **2.0** | 2 | 1 | 3 | **3.0** |
| 29.5 Entity configuration per aggregate | 2 | 1 | 1 | 1 | **1.5** | 2 | 1 | 2 | **2.5** |
| 30.1 Aged-out decision kept on the row | 5 | 5 | 2 | 5 | **2.4** | 2 | 1 | 3 | **1.2** |
| 30.2 Bounded brief candidates | 2 | 5 | 3 | 3 | **5.5** | 2 | 1 | 2 | **2.5** |
| 30.3 Query-budget entries with row ceilings | 1 | 2 | 1 | 5 | **8.0** | 2 | 1 | 5 | **8.0** |
| 30.4 Search-index rebuild cost on SQL Server | 5 | 3 | 1 | 3 | **1.4** | 2 | 1 | 2 | **1.0** |

## How to re-score

Re-score at each planning meeting, not mid-sprint. Change one component at a time and write down why in the epic's
open questions. Time criticality is the score most likely to move: a new leak report, an adopter waiting on a feature,
or a release date changes it, and the rest usually don't.
