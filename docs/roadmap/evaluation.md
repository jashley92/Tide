# Evaluation, December 2026

This is the evidence behind the [roadmap](README.md). Four lens agents read the docs, the code, the git history and
the merged PRs, and each wrote findings with evidence. A critic agent then checked every finding against the code
without seeing the lens's reasoning. It marked each one **confirmed**, **overstated** (true in part; the text below is
the corrected version) or **wrong** (dropped). The prompt that drove the run is [evaluation-prompt.md](evaluation-prompt.md).

Each finding has an id (P = product, A = AI, C = code health, S = security and operations), a kind, the goal it serves
(team, adoption or both), the critic's verdict, and the epic it lands in. Line numbers are as read on 2026-12-09 and
will drift; the file and member name are the stable part.

## Scorecard

| Lens | Rating | Why |
|---|---|---|
| Product and analyst workflow | 4 / 5 | The daily loop (triage, write, present, two TLP editions, corrections, owned actions) is complete and runs inside TIDE. It lacks intake beyond RSS and KEV, an indicator lifecycle and feed, requirements, analytic confidence, an out-of-cycle alert and reader feedback. |
| AI and automation | 3 / 5 | Three drafting uses, each well governed. AI reaches nothing else, only Azure OpenAI can be called, and nobody reads the accept and reject counts. |
| Architecture and code health | 4 / 5 | Clean layering and strong guardrail tests. A few very large hot files, conventions applied page by page, and some operational gaps hold it back. |
| Security, operations and integrations | 3.5 / 5 | Security engineering and on-prem operations are well above an internal tool's norm. Integrations are the weak side: everything leaves as files or copy-paste. |

## Product and analyst workflow

### Strengths

**P-01. One brief, two TLP-cut editions, frozen sends and corrections.** *Confirmed. Both goals.* Each part of an
article carries its own TLP 2.0 marking, and both editions are cut from one model, so nothing above an edition's
ceiling reaches its audience. Sends are frozen with their images, corrections diff against what went, and a TLP slip is
withdrawn from the Reader archive. The readiness rail offers "Set to AMBER" or "Keep it" for a why-it-matters line that
would reach company-wide. Evidence: [ADR 0005](../decisions/0005-editions-from-one-model.md),
[ADR 0007](../decisions/0007-frozen-sends-and-cid-email.md), [ADR 0015](../decisions/0015-corrections-after-send.md),
[Article.cs](../../src/Tide.Domain/Entities/Article.cs) (`Tlp`, `WhyItMattersTlp`, `WhyItMattersKept*`),
[screens.md](../product/screens.md), `tests/Tide.UnitTests/BriefEditionTests.cs`,
`tests/Tide.IntegrationTests/DistributionTests.cs` and `CorrectionTests.cs`. The comparison with OpenCTI and MISP, where
TLP is a marking on objects rather than a way to cut what an audience gets, is the reviewer's judgement.
Lands in: [23](epics/23-red-for-named-people.md) (the missing RED test), [25](epics/25-adoption-on-ramp.md) (README
framing), and as the single path for [01](epics/01-flash-alerts.md), [06](epics/06-webhooks-with-their-own-ceiling.md)
and [10](epics/10-indicator-feed.md).

**P-02. Owned follow-up actions close the loop from slide to hunt result.** *Confirmed. Team.* Actions are raised from
the presenter's rail, owned by a team, given an SLA, closed with an outcome that fits their kind, escalated by an
administered ladder, and reviewed on the meeting's "Actions that need review" slide. Sweeps generate XQL, KQL and Falcon
queries. Evidence: [ADR 0008](../decisions/0008-teams-own-actions.md),
[ADR 0021](../decisions/0021-escalation-is-an-administered-ladder.md),
[ADR 0026](../decisions/0026-actions-need-review-after-admin-set-quiet-limits.md),
[HuntQueries.cs](../../src/Tide.Application/Actions/HuntQueries.cs) (`QueryDialects.All`),
[EscalationScan.cs](../../src/Tide.Application/Actions/EscalationScan.cs), [screens.md](../product/screens.md).
Lands in: [05](epics/05-value-reporting.md) (outcomes as value) and [07](epics/07-ticket-and-soar-round-trip.md).

**P-03. Triage is a fast, team-aware inbox.** *Confirmed. Team.* Keyboard flows, "Promote and keep triaging", undo,
same-event grouping with "Not the same", "Attach to", the KEV round-up, "Likely used" ordering from 90 days of decisions,
"Missed this week", and live colleague changes that never move the selection. Evidence: [screens.md](../product/screens.md),
the Status block of [analyst-walkthrough-2026-10.md](../analyst-walkthrough-2026-10.md),
[Intake.cs](../../src/Tide.Domain/Entities/Intake.cs) (`TriageSplit`). The critic notes the walkthrough never calls triage
"the slowest part of the loop"; that wording was the reviewer's. Lands in: [19](epics/19-ai-across-the-loop.md)
(one-line summaries).

**P-19. Leadership reporting is built from the same records.** *Confirmed. Team.* Trends, "What moved" with
drill-through, the Monthly report with per-section TLP and checked drafts, Team commitments against original dates,
Brief timeliness, and Coverage that raises gap actions. CSV exports exist for each. Evidence:
[screens.md](../product/screens.md), [ADR 0013](../decisions/0013-trends-count-articles-by-first-brief.md),
[ADR 0017](../decisions/0017-detection-rules-are-referenced-and-tagged.md),
[Program.cs](../../src/Tide.Web/Program.cs) (CSV export endpoints). Lands in: [05](epics/05-value-reporting.md).

### Gaps, friction and risks

**P-04. Private-source intel can't enter TIDE except through a forwarder or by hand.** *Overstated. Team.* `SourceKind`
is only `Feed`, `CisaKev` and `Api` ([AppEnums.cs](../../src/Tide.Domain/Enums/AppEnums.cs)). There is no MISP, TAXII
intel or mailbox source, and an article can't hold a PDF, DOCX or .eml, only screenshots and links
([Article.cs](../../src/Tide.Domain/Entities/Article.cs)). Correction: "only by retyping" went too far, because
`POST /api/v1/triage` (`triage:propose`, [API.md](../API.md)) lets a site-written forwarder push items into triage.
Lands in: [08](epics/08-private-source-intake.md).

**P-05. Indicators have no lifecycle.** *Confirmed. Both.* `ArticleIndicator` holds a type, a value, a note and derived
keys; no role, confidence, expiry, warning-list check or sightings ([Article.cs](../../src/Tide.Domain/Entities/Article.cs)).
The STIX export writes `valid_from` only ([Stix.cs](../../src/Tide.Application/Exports/Stix.cs)). A grep finds no
warning list or allowlist in indicator code; the private-address checks are for outbound HTTP. Partial mitigation: hunt
windows are bounded by story age. Benchmarks: [MISP warninglists](https://circl.lu/doc/misp/warninglists/),
[OpenCTI indicator lifecycle](https://docs.opencti.io/latest/usage/indicators-lifecycle). Lands in:
[09](epics/09-indicator-lifecycle.md).

**P-06. No machine-readable indicator feed.** *Overstated. Both.* There is no indicators endpoint, TAXII server or EDL,
and webhook payloads carry no indicators ([ApiEndpoints.cs](../../src/Tide.Web/Api/ApiEndpoints.cs),
[API.md](../API.md)). Correction: `GET /api/v1/briefs/{day}` under `briefs:read` already returns
`articles[].indicators[]` cut to the token's TLP ([ApiService.cs](../../src/Tide.Application/Api/ApiService.cs)), so a
SOAR can pull a day's IOCs today, nested per article. Lands in: [10](epics/10-indicator-feed.md).

**P-07. No intelligence requirements or RFIs.** *Overstated. Team.* No requirement or RFI entity exists; a grep finds
only a SharePoint comment in [Brief.cs](../../src/Tide.Domain/Entities/Brief.cs). Correction: admin-configured board
scorecard tags, counted in Trends and Reports, are a coarse proxy for "topics leadership asked us to track". Benchmark:
[ThreatConnect intelligence requirements](https://knowledge.threatconnect.com/docs/intelligence-requirements-overview).
Lands in: [04](epics/04-requirements-and-rfis.md).

**P-08. No out-of-cycle flash alert.** *Confirmed. Team.* At most one brief per `BriefDate`
([Brief.cs](../../src/Tide.Domain/Entities/Brief.cs)), enforced by a unique index in
[AppDbContext.cs](../../src/Tide.Infrastructure/Persistence/AppDbContext.cs) (the lens cited the wrong line; the index is
on `BriefDate`). After a send, a promoted draft isn't added to the brief ([screens.md](../product/screens.md)), and only
a correction or a resend can follow ([ADR 0015](../decisions/0015-corrections-after-send.md)). No flash or urgent concept
exists. Lands in: [01](epics/01-flash-alerts.md).

**P-09. Readers can't respond.** *Confirmed. Team.* No feedback, rating or usefulness model exists in Domain or
Application. Published briefs is a read-only archive, and timeliness measures sending, not value
([screens.md](../product/screens.md)). Lands in: [03](epics/03-reader-response.md).

**P-10. No analytic confidence, and source reliability stops at triage.** *Confirmed. Team.* `SourceReliability` A to F
exists ([AppEnums.cs](../../src/Tide.Domain/Enums/AppEnums.cs)) and appears only in the Sources admin, Triage,
`IntakeService`, `StarterSources` and `ConfigBundle`. Article has no confidence field; `Classification` and `Priority`
express severity, not confidence. Lands in: [02](epics/02-confidence-on-the-page.md).

**P-11. Enrichment stops at CVEs.** *Confirmed. Team.* CVE chips carry NVD, FIRST EPSS and KEV. An IP, domain, URL or hash
gets only TIDE's own history; a grep for VirusTotal, WHOIS, Shodan, urlscan, GreyNoise or AbuseIPDB finds nothing.
Lands in: [11](epics/11-indicator-enrichment.md).

**P-12. Opening metrics are typed, dropped as CSV, or pushed by a site script.** *Overstated. Team.* No metric connector
exists, and the README roadmap lists one as unbuilt ([README.md](../../README.md),
[ADR 0014](../decisions/0014-metric-values-from-csv.md)). Correction: the polled drop folder and `POST /api/v1/metrics`
can be fed by a scheduled export, so keying by hand every morning applies only to sites that haven't scripted it.
Lands in: [14](epics/14-metric-connectors.md).

**P-13. Search can't find word forms or unpromoted feed items.** *Confirmed. Team.* Substring LIKE, no stemming or
ranking, 50 hits per kind ([ADR 0011](../decisions/0011-search-with-portable-like-queries.md),
[known-issues.md](../reference/known-issues.md)). Feed items are searched only once promoted
([screens.md](../product/screens.md)). Known-issues judges this fine at team scale, so the growth concern is partly
speculative. Lands in: [15](epics/15-finding-past-work.md).

**P-14. The feature surface is large and hard to discover for a new team.** *Overstated. Adoption.* 66 `@page` routes
and a 1,376-line [screens.md](../product/screens.md) are confirmed. Corrections: the 27 files in `Pages/Admin` include
helpers and panels, so there are fewer admin pages; and the walkthrough's discoverability gaps (past-day brief,
attaching reports) are fixed. Tour, tips and What's new mitigate. Lands in: [25](epics/25-adoption-on-ramp.md).

**P-15. Many bug fixes involve concurrent edits and stale reads.** *Confirmed. Both.* Settings that put back a
colleague's change ([#533](https://github.com/jashley92/Tide/pull/533), [#537](https://github.com/jashley92/Tide/pull/537),
[#539](https://github.com/jashley92/Tide/pull/539), [#540](https://github.com/jashley92/Tide/pull/540)), a hunt query
overwrite ([#538](https://github.com/jashley92/Tide/pull/538)), slow-read races
([#535](https://github.com/jashley92/Tide/pull/535), [#573](https://github.com/jashley92/Tide/pull/573),
[#574](https://github.com/jashley92/Tide/pull/574), [#576](https://github.com/jashley92/Tide/pull/576),
[#577](https://github.com/jashley92/Tide/pull/577)), the autosave stop ([#531](https://github.com/jashley92/Tide/pull/531))
and the Send dialog ticks ([#578](https://github.com/jashley92/Tide/pull/578)). All fixed with tests, so this is a risk
area, not an open defect. Lands in: [27](epics/27-concurrency-kit.md).

**P-16. AI is tied to Azure OpenAI.** *Overstated. Both.* `AzureOpenAiAssistant` is the only implementation. Correction:
`Ai:MaxTlp` can be raised to AMBER, and "Copy a prompt" lets analysts use any model by hand, so AMBER and air-gapped
teams don't get nothing. Duplicate of A-02 and S-16. Lands in: [17](epics/17-local-model-provider.md).

**P-17. Hunt queries cover XQL, KQL and Falcon only.** *Overstated. Adoption.* `QueryDialects.All` is XQL, KQL and FQL
([HuntQueries.cs](../../src/Tide.Application/Actions/HuntQueries.cs)). Correction: a new dialect is "a class plus its
default templates" ([ADR 0006](../decisions/0006-query-dialects-are-templates.md)), and Splunk and Elastic teams can
already use hand-written or saved queries with `{{values}}`. Lands in: [13](epics/13-hunts-for-every-siem.md).

**P-18. Config bundles and starter sources could become shareable team packs.** *Confirmed. Adoption.*
[ConfigBundle.cs](../../src/Tide.Application/Operations/ConfigBundle.cs),
[StarterSources.cs](../../src/Tide.Application/Intake/StarterSources.cs),
[StarterSavedQueries.cs](../../src/Tide.Application/Actions/StarterSavedQueries.cs), and starter playbooks and outreach
templates exist, presented as a System admin tool. Lands in: [25](epics/25-adoption-on-ramp.md).

## AI and automation

### Strengths

**A-01. Every AI use follows one guarded pipeline.** *Confirmed. Both.* The TLP check runs in `PrepareAsync` before both
the provider call and "Copy a prompt" ([AssistService.cs](../../src/Tide.Application/Assist/AssistService.cs)). Calls
use a strict JSON schema, no tools and `store:false`, and refuse redirects
([AzureOpenAiAssistant.cs](../../src/Tide.Infrastructure/Assist/AzureOpenAiAssistant.cs),
[#405](https://github.com/jashley92/Tide/pull/405)). Sources are fenced as untrusted
([DraftPrompt.cs](../../src/Tide.Application/Assist/DraftPrompt.cs)). `DraftChecks` verifies quotes, techniques, links and
indicators ([DraftChecks.cs](../../src/Tide.Application/Assist/DraftChecks.cs)); report prose gets a numbers check
([ReportDraftChecks.cs](../../src/Tide.Application/Assist/ReportDraftChecks.cs)). Every draft is recorded in `AiDrafts`
([Assist.cs](../../src/Tide.Domain/Entities/Assist.cs)), and an accepted why-it-matters is forced to AMBER
([DraftAssist.razor](../../src/Tide.Web/Components/Shared/DraftAssist.razor)). See
[ADR 0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md). Lands in: [16](epics/16-guarded-suggestion-pipeline.md).

**A-06. Triage ranking is explainable team history.** *Confirmed. Team.* `TriageLearning` counts promoted against
decided items over 90 days with Laplace smoothing and at least 3 decisions, and shows the counts. Nothing is trained or
stored ([TriageLearning.cs](../../src/Tide.Application/Intake/TriageLearning.cs), [#496](https://github.com/jashley92/Tide/pull/496)).
CVE enrichment suggests a priority with a stated reason ([CveService.cs](../../src/Tide.Application/Intake/CveService.cs)).
Lands in: [12](epics/12-estate-matching.md) (more rule-based reasons) and the not-to-build list (no AI auto-dismiss).

**A-17. The deterministic automation is strong and doubles as the AI validator.** *Confirmed. Both.*
[KevRoundup.cs](../../src/Tide.Application/Intake/KevRoundup.cs) ("no AI: these are facts TIDE keeps"),
[SponsoredFilter.cs](../../src/Tide.Application/Intake/SponsoredFilter.cs),
[AdversaryService.cs](../../src/Tide.Application/Adversaries/AdversaryService.cs) (suggestions never linked
automatically), and `DraftChecks` using the IOC extractor and ATT&CK catalog. ADR 0004's consequences require these to
stay good on their own. Lands in: [16](epics/16-guarded-suggestion-pipeline.md) and [25](epics/25-adoption-on-ramp.md)
("useful with AI off").

### Gaps, risks and opportunities

**A-02. Only Azure OpenAI over https can be called directly.** *Overstated. Both.* `Configured` requires
`Provider=AzureOpenAI`, an https endpoint, a deployment and a key
([IThreatIntelAssistant.cs](../../src/Tide.Application/Assist/IThreatIntelAssistant.cs)); only `AzureOpenAiAssistant` is
registered ([DependencyInjection.cs](../../src/Tide.Infrastructure/DependencyInjection.cs)). Correction: "Copy a prompt"
and "paste the answer back" already let an analyst use a local model by hand under the same checks. What's missing is
direct integration. Lands in: [17](epics/17-local-model-provider.md).

**A-03. `Ai:MaxTlp` is one global ceiling with no hard stop at RED.** *Overstated. Both.* `MaxTlp` is an unclamped
`TlpLevel` with no options validation, so RED is accepted for article drafts. Correction: report and title-line drafting
is clamped to the lower of `MaxTlp` and the team edition's ceiling
([ProseAssistService.cs](../../src/Tide.Application/Assist/ProseAssistService.cs)). The point that one ceiling can't
separate a local model from a hosted one stands. Lands in: [16](epics/16-guarded-suggestion-pipeline.md) (RED stop) and
[17](epics/17-local-model-provider.md) (per-provider ceilings).

**A-04. Pasted text is sent at the article's TLP.** *Confirmed. Team.* The editor says pasted text is "sent at the
article's TLP" ([DraftAssist.razor](../../src/Tide.Web/Components/Shared/DraftAssist.razor)). A pasted source has no URL,
so the feed-TLP lookup in `AssistService.PrepareAsync` doesn't apply, and nothing parses TLP markings out of source text.
A pasted TLP:AMBER vendor report in a CLEAR article goes to the hosted provider under a GREEN ceiling; "Copy a prompt"
has the same exposure. Lands in: [16](epics/16-guarded-suggestion-pipeline.md).

**A-05. Accept and reject counts are recorded but never shown.** *Confirmed. Both.* `AiDraft` stores `Accepted` and
`Rejected` ([Assist.cs](../../src/Tide.Domain/Entities/Assist.cs)); outside the two Assist services nothing reads
`AiDrafts`, and no page shows them. Lands in: [18](epics/18-ai-quality.md).

**A-07. Matching items to our estate is keyword-only.** *Overstated. Team.* Matching is normalised text over the title
and the first 400 characters of the summary, `Versions` is free text that is never compared, and CVE records aren't
joined to the stack ([StackService.cs](../../src/Tide.Application/Stack/StackService.cs)). Corrections: `MatchAll` exists
for outreach and article products, and KEV feed items carry vendor and product in their text
([FeedParsing.cs](../../src/Tide.Application/Intake/FeedParsing.cs)). The gap is real for third-party items that name
only a CVE. Lands in: [12](epics/12-estate-matching.md).

**A-08. Local embeddings as an extra grouping signal.** *Overstated. Team.* The facts about
[TriageGroups.cs](../../src/Tide.Application/Intake/TriageGroups.cs) hold. Correction: the cited PHP2Shell miss was
fixed by CVE grouping, so there is no current evidence of reworded coverage slipping through. Measure first. Lands in:
[15](epics/15-finding-past-work.md) (Later, behind a measurement).

**A-09. Q&A over the archive with checked citations.** *Confirmed. Team.* [ADR 0011](../decisions/0011-search-with-portable-like-queries.md)
keeps exact LIKE so "not seen" means not seen. Related work is found only by shared CVE, link or story
([RelatedService.cs](../../src/Tide.Application/Search/RelatedService.cs)); the API has no article or search read scope
([API.md](../API.md)). Lands in: [15](epics/15-finding-past-work.md).

**A-10. Translate and draft behavioural hunts.** *Confirmed. Both.* Dialects fill templates for IOC lists only; a
hand-written or saved behavioural query stays in its own language
([SavedQueries.cs](../../src/Tide.Application/Actions/SavedQueries.cs),
[ADR 0006](../decisions/0006-query-dialects-are-templates.md)). Lands in: [13](epics/13-hunts-for-every-siem.md).

**A-11. Draft a Sigma rule for a coverage gap.** *Confirmed. Team.* Gap actions exist
([DetectionService.cs](../../src/Tide.Application/Detections/DetectionService.cs)) and the importer reads Sigma
([DetectionParsers.cs](../../src/Tide.Application/Detections/DetectionParsers.cs)); turning a gap into a rule is manual.
Lands in: [13](epics/13-hunts-for-every-siem.md).

**A-12. A leadership narrative for the month or quarter.** *Overstated. Team.* `ReportDraftChecks` and
[TrendHighlights.cs](../../src/Tide.Application/Trends/TrendHighlights.cs) exist. Correction: report numbers are AMBER,
so under the default GREEN `Ai:MaxTlp` report drafting is blocked; this depends on a local provider or a policy change.
Lands in: [05](epics/05-value-reporting.md).

**A-13. Action follow-up: summarise threads and read pasted replies.** *Confirmed. Team.*
[NeedsUpdate.cs](../../src/Tide.Application/Actions/NeedsUpdate.cs), [ADR 0019](../decisions/0019-outreach-emails-are-written-never-sent.md)
(replies recorded by hand), [RecommendedActions.cs](../../src/Tide.Application/Actions/RecommendedActions.cs) (heuristic).
Lands in: [19](epics/19-ai-across-the-loop.md).

**A-14. Batch AI would compete with users in the IIS worker.** *Overstated. Both.* All hosted services run in the web
process ([Program.cs](../../src/Tide.Web/Program.cs)). Correction: the 4-vCPU shared host is the dev server measured in
[perf-validation-2026-12.md](../operations/perf-validation-2026-12.md), not a production spec, and hosted-model calls
are network I/O. The risk is real for a co-hosted local model or unbounded batch calls. Lands in:
[19](epics/19-ai-across-the-loop.md) (batch rules).

**A-15. A TLP-capped read surface for an approved assistant.** *Confirmed. Adoption.* Tokens carry a per-token TLP
ceiling ([ApiTokens.cs](../../src/Tide.Application/Api/ApiTokens.cs)); the only reads are briefs, actions, files, stack
and metrics ([ApiEndpoints.cs](../../src/Tide.Web/Api/ApiEndpoints.cs)). Lands in: [20](epics/20-assistant-read-surface.md).

**A-16. Queue a first draft when an item is promoted.** *Confirmed. Team.* Kept triage text feeds the editor
(`AssistService.KeptTextAsync`), but [TriagePromoter.cs](../../src/Tide.Application/Intake/TriagePromoter.cs) never
drafts, so drafting is a manual wait of up to two minutes. Lands in: [19](epics/19-ai-across-the-loop.md).

**A-18. AI tagging is limited to the editor and ignores adversary profiles.** *Confirmed. Team.* The draft schema has no
actors field ([DraftPrompt.cs](../../src/Tide.Application/Assist/DraftPrompt.cs)); actor suggestions are name and alias
matches only ([AdversaryService.cs](../../src/Tide.Application/Adversaries/AdversaryService.cs)). Lands in:
[19](epics/19-ai-across-the-loop.md).

## Architecture and code health

### Strengths

**C-01. Dependencies point one way, and Razor pages never touch the database.** *Confirmed. Both.* Domain has no
references, Application references only Domain, no `.razor` file injects `IAppDbContext(Factory)`
([Abstractions.cs](../../src/Tide.Application/Abstractions/Abstractions.cs),
[CapabilitiesTests.cs](../../tests/Tide.IntegrationTests/CapabilitiesTests.cs)). The critic counted 13 Web files using the
factory, not 15. Lands in: [26](epics/26-guardrails-as-tests.md).

**C-02. Guardrail tests are the project's best asset.** *Confirmed. Both.* Query budget
([QueryBudgetTests.cs](../../tests/Tide.IntegrationTests/Audit/QueryBudgetTests.cs)), provider theories, immutable
migrations ([check-migrations-immutable.sh](../../tools/ci/check-migrations-immutable.sh)), upgrade tests, removed-CSS
checks, and about 4,300 test attributes, documented in [testing.md](../development/testing.md). Full CI runs take 13 to
17 minutes. Lands in: [30](epics/30-triage-and-brief-reads.md) (more budget entries).

**C-07. Bug hunts have been turned into shared helpers.** *Confirmed. Both.* `StaleMerge` and `StaleSave`
([StaleMerge.cs](../../src/Tide.Application/Settings/StaleMerge.cs)), `LiveChanges`
([Together.cs](../../src/Tide.Web/Services/Together.cs)), `ReadSequence`; no `async void` in Tide.Web. Lands in:
[27](epics/27-concurrency-kit.md).

### Gaps, risks and debt

**C-03. Present.razor and Triage.razor are 3,931 and 2,548 lines.** *Overstated. Team.* Sizes and change counts (69 and
71 since June) hold ([Present.razor](../../src/Tide.Web/Components/Pages/Present.razor),
[Triage.razor](../../src/Tide.Web/Components/Pages/Triage.razor)). Correction: the fix-commit counts weren't reproducible;
13 to 24 and 6 to 16 depending on the pattern. 29 Present test files, not 32. Lands in:
[29](epics/29-split-the-hot-files.md).

**C-04. ActionService (3,112 lines) and IntakeService (1,987) are the most-fixed services.** *Overstated. Both.* Sizes and
change counts (70 and 52) hold ([ActionService.cs](../../src/Tide.Application/Actions/ActionService.cs),
[IntakeService.cs](../../src/Tide.Application/Intake/IntakeService.cs)); fix counts are 12 to 20 and 15 to 23, not 29
and 25. Lands in: [29](epics/29-split-the-hot-files.md).

**C-05. Hand-bumped `?v=` asset versions make App.razor the most-changed file.** *Overstated. Both.* Every CSS and JS link
in [App.razor](../../src/Tide.Web/Components/App.razor) carries a hand-written stamp, enforced by
[check-asset-versions.sh](../../tools/ci/check-asset-versions.sh); about 218 to 234 commits since June. Correction: only
PRs touching CSS or JS edit those lines, and fix counts are 31 to 40, not 49. Lands in: [28](epics/28-build-friction.md).

**C-06. Overlapping-load protection is hand-rolled per page.** *Overstated. Both.* 12 components use `ReadSequence`;
Present, Search, Trends, Stories, DistributePanel and HuntPanel have local guards. Correction: those pages are guarded,
just inconsistently; the risk is that an unguarded page is hard to spot. See [#535](https://github.com/jashley92/Tide/pull/535).
Lands in: [27](epics/27-concurrency-kit.md).

**C-08. After a recycle or reboot, background jobs may not run until someone opens TIDE.** *Confirmed. Both.*
[Install-Tide.ps1](../../deploy/Install-Tide.ps1) sets `startMode=AlwaysRunning` but never `preloadEnabled`, and nothing
installs Application Initialization. 16 hosted services. Perf-validation finding 6 saw no job run between a 02:58 reboot
and a 03:09 request, though the gMSA boot race confounds it ("Not proven",
[perf-validation-2026-12.md](../operations/perf-validation-2026-12.md)). Lands in: [22](epics/22-operable-by-a-soc.md).

**C-10. Finish the Triage aged-item fix and the remaining hot reads.** *Overstated. Team.* On a cache miss, `OlderCount`
still reads aged items in full ([IntakeService.cs](../../src/Tide.Application/Intake/IntakeService.cs),
[AgedCountCache.cs](../../src/Tide.Application/Intake/AgedCountCache.cs)). Correction: that happens only when the
past-cutoff count changes or the 30 s cache lapses, not on every visit. Still open in the perf doc: that read, the
43,000-page brief-candidate read and the 11.5 ms per article search-index rebuild. Lands in:
[30](epics/30-triage-and-brief-reads.md).

**C-11. TLP ceiling checks are raw enum comparisons in about 15 files.** *Confirmed. Both.* `article.Tlp <= ceiling` and
variants in `ActionService`, `ApiService`, `Webhooks` (with `Tlp == null ||`), `BriefEdition`, `ExportService`,
`ScreenshotService`, `StoryArticleService`, `ProseAssistService`, `StackService`, `ExternalReminders` and
`RunningOrder.razor`; [TlpLevel.cs](../../src/Tide.Domain/Enums/TlpLevel.cs) has no "within ceiling" helper. Many run
inside EF queries, so the helper must be an expression. Lands in: [26](epics/26-guardrails-as-tests.md).

**C-12. Two migration sets, two commands per schema change.** *Confirmed. Adoption.* 85 migrations per provider, about
600k generated lines against about 111k hand-written; [recipes.md](../development/recipes.md) shows two `dotnet ef`
commands and an env var. Don't squash. Lands in: [28](epics/28-build-friction.md).

**C-13. Coverage leaves out every Razor component.** *Confirmed. Both.* [ci.yml](../../.github/workflows/ci.yml)
excludes `**/*.razor` and `src/Tide.Web/Components/**` (and JS) from Sonar coverage. Fix counts per file weren't
reproducible; the ranking roughly is. Lands in: [27](epics/27-concurrency-kit.md).

**C-14. Browser JS behaviour has uneven automated coverage.** *Overstated. Team.* Correction:
[layout.mjs](../../tools/screenshots/layout.mjs) already asserts drag-to-close and J/K selection in CI with Playwright,
and 11 JS test classes run in Node. The "No automated browser tests" line in
[known-issues.md](../reference/known-issues.md) is stale. The gaps are a layout-named monolith and uneven coverage.
Lands in: [27](epics/27-concurrency-kit.md).

**C-15. Floating package versions and no lock files.** *Confirmed. Adoption.* Ten floating references (`10.*`, `11.*`),
including `System.Security.Cryptography.Pkcs`, which signs releases; no `packages.lock.json`, no central package
management ([Directory.Build.props](../../Directory.Build.props)). Duplicate of S-13. Lands in:
[21](epics/21-supply-chain-and-disclosure.md).

**C-16. Tests named after bug rounds hide what they cover.** *Confirmed. Adoption.* 37 files in
`tests/Tide.IntegrationTests` match `Round|BugPass|Bug`; the convention is in [testing.md](../development/testing.md).
Lands in: [28](epics/28-build-friction.md).

**C-17. Program.cs holds about 20 inline endpoints, and a deploy test parses it.** *Confirmed. Both.*
[Program.cs](../../src/Tide.Web/Program.cs) (593 lines) maps file, preview, export, ICS and bundle endpoints inline;
[DeployScriptTests.cs](../../tests/Tide.UnitTests/DeployScriptTests.cs) reads it as text. Lands in:
[29](epics/29-split-the-hot-files.md).

**C-18. `OnModelCreating` is an 875-line merge hotspot.** *Overstated. Adoption.* No `IEntityTypeConfiguration` classes
exist ([AppDbContext.cs](../../src/Tide.Infrastructure/Persistence/AppDbContext.cs), 1,016 lines). Correction: the method
is about 875 lines, and the fix count is 6 to 10, not 14. Lands in: [29](epics/29-split-the-hot-files.md).

**C-19. Refactors that are tempting but not worth doing next year.** *Confirmed. Both.* A repository or MediatR layer,
a scale-out backplane, full-text search now, squashing migrations, bUnit, per-feature assemblies. Backed by
[ADR 0001](../decisions/0001-blazor-server-on-prem.md), [ADR 0011](../decisions/0011-search-with-portable-like-queries.md),
[perf-validation-2026-12.md](../operations/perf-validation-2026-12.md) and
[ComponentHarness.cs](../../tests/Tide.IntegrationTests/ComponentHarness.cs). Lands in: the
[not-to-build list](README.md#stop-or-dont-build) and [26](epics/26-guardrails-as-tests.md) (write them down).

## Security, operations and integrations

### Strengths

**S-01. Permissions as code, service-level re-checks, one edition cut, a large adversarial suite.** *Confirmed. Both.*
Every policy is `RequireClaim(perm)` ([Program.cs](../../src/Tide.Web/Program.cs)), services check again
([ApiService.cs](../../src/Tide.Application/Api/ApiService.cs), [ExportService.cs](../../src/Tide.Application/Exports/ExportService.cs)),
the API takes the lower of the token's and team ceiling, circuits re-derive permissions every 2 minutes, and there are
134 adversarial, 47 security-audit and 47 API tests ([AdversarialTests.cs](../../tests/Tide.IntegrationTests/Audit/AdversarialTests.cs),
[ADR 0002](../decisions/0002-permissions-as-code.md)). The one TLP-relevant P2 of the December hunts was an API path
that skipped a UI-only restriction ([#528](https://github.com/jashley92/Tide/pull/528)). Lands in:
[26](epics/26-guardrails-as-tests.md) (service-check and API-parity tests).

**S-02. Egress is hardened.** *Confirmed. Both.* One outbound client with an SSRF guard on every hop and a connect-time
re-check ([AddressPolicy.cs](../../src/Tide.Infrastructure/Notifications/AddressPolicy.cs)); webhooks are https-only,
redirect-free and HMAC-signed, with encrypted secrets ([Webhooks.cs](../../src/Tide.Application/Api/Webhooks.cs),
[#307](https://github.com/jashley92/Tide/pull/307)); stored secrets are encrypted
([StoredSecrets.cs](../../src/Tide.Application/Settings/StoredSecrets.cs)); CSP is `script-src 'self'`. Lands in: every
connector epic as a rule ([06](epics/06-webhooks-with-their-own-ceiling.md), [08](epics/08-private-source-intake.md),
[10](epics/10-indicator-feed.md), [11](epics/11-indicator-enrichment.md)).

**S-03. Signed releases, self-verifying upgrades with rollback, and a restore drill.** *Confirmed. Adoption.*
[release.yml](../../.github/workflows/release.yml) refuses to publish without a pinned key and verifies the bundle;
upgrades back up, probe `/health` and roll back ([ADR 0022](../decisions/0022-releases-are-signed-with-a-pinned-key.md),
[backup-and-recovery.md](../operations/backup-and-recovery.md)). The 11-minute poll figure wasn't verified. Lands in:
[21](epics/21-supply-chain-and-disclosure.md) (operator's promise, SBOM).

### Gaps, risks and debt

**S-04. TLP:RED is readable and exportable by every `ReadTeamEdition` holder.** *Confirmed. Both.* An owner decision of
2026-11-03 ([editions-and-tlp.md](../architecture/editions-and-tlp.md)) lets Analyst, Manager, Action owner and Viewer
read RED in every in-app page. `ExportService.GatherAsync` checks only `ReadTeamEdition`, and the caller picks `?tlp=`;
downloads above GREEN are audited, never blocked. No test pins Action-owner-reads-RED. Lands in:
[23](epics/23-red-for-named-people.md).

**S-05. Webhooks have no TLP ceiling of their own.** *Confirmed. Both.* The webhook job uses the team edition's ceiling,
AMBER+STRICT in the production template, and the action payload carries title, team, priority and link
([Webhooks.cs](../../src/Tide.Application/Api/Webhooks.cs), [ADR 0016](../decisions/0016-api-tokens-scopes-and-signed-webhooks.md)).
API tokens default to GREEN; webhooks have no ceiling. Recent webhook fixes:
[#542](https://github.com/jashley92/Tide/pull/542), [#546](https://github.com/jashley92/Tide/pull/546),
[#550](https://github.com/jashley92/Tide/pull/550), [#579](https://github.com/jashley92/Tide/pull/579). Lands in:
[06](epics/06-webhooks-with-their-own-ceiling.md).

**S-06. The ticketing and SOAR round trip is half-built.** *Confirmed. Both.* Three webhook events only; `ApiAction` has
no ticket fields and `ApiActionUpdate` takes only status, outcome and note
([ApiService.cs](../../src/Tide.Application/Api/ApiService.cs)), although actions carry `TicketRef` and `TicketUrl`
([Actions.cs](../../src/Tide.Domain/Entities/Actions.cs), [ADR 0027](../decisions/0027-external-teams-actions-show-their-ticket.md)).
No `POST /actions`. ADR 0016 allows additive v1 changes. Lands in: [07](epics/07-ticket-and-soar-round-trip.md).

**S-07. No machine-pullable indicator feed.** *Confirmed. Both.* `ExportScope` is Article, Brief, Story and Lookup, served
outside `/api/v1` so a token can't reach it ([ExportService.cs](../../src/Tide.Application/Exports/ExportService.cs));
STIX carries `valid_from` only; no TAXII server. [ADR 0012](../decisions/0012-exports-carry-tlp-and-stable-ids.md) rules
out push, not pull. Lands in: [10](epics/10-indicator-feed.md) and [09](epics/09-indicator-lifecycle.md).

**S-08. Intake reads only RSS, Atom and KEV; source credentials live in the URL.** *Overstated. Both.* No TAXII, MISP or
indicator-STIX source kind, and the `Source` entity has no credential field, so keys are stored as typed
([Intake.cs](../../src/Tide.Domain/Entities/Intake.cs), [security.md](../architecture/security.md)). Correction:
`AdversaryService.ImportMitreAsync` ingests STIX for ATT&CK groups, and the `Api` kind lets an external poller push items.
Lands in: [08](epics/08-private-source-intake.md).

**S-09. Security telemetry isn't consumable by a SOC by default.** *Confirmed. Both.* Download records log at
Information to `Tide.Access`, which IIS drops ([INSTALL.md](../INSTALL.md),
[ExportEndpoints.cs](../../src/Tide.Web/Api/ExportEndpoints.cs)); the audit log is an admin page or a 10,000-row CSV;
OTLP carries only ASP.NET Core, Kestrel and runtime meters ([Telemetry.cs](../../src/Tide.Web/Services/Telemetry.cs)).
Lands in: [22](epics/22-operable-by-a-soc.md).

**S-10. No Teams or Slack notifications.** *Confirmed. Team.* No Teams, Slack or Adaptive Card code; the webhook body is
generic JSON. Lands in: [06](epics/06-webhooks-with-their-own-ceiling.md).

**S-11. SIEM, EDR and TIP delivery is copy-paste only.** *Confirmed. Both.* "TIDE has no SIEM connection"
([integrations.md](../operations/integrations.md)); no EDL, TAXII or threat-list endpoint. Lands in:
[10](epics/10-indicator-feed.md).

**S-12. Malware samples and RED evidence sit unencrypted, and backups are unencrypted.** *Confirmed. Both.*
[DiskFileStore.cs](../../src/Tide.Infrastructure/Storage/DiskFileStore.cs) writes plain `.bin` files;
[Backup-Tide.ps1](../../deploy/Backup-Tide.ps1) uses `CHECKSUM, INIT, COMPRESSION` without `ENCRYPTION`; no install or
ops doc gives antivirus guidance. Lands in: [24](epics/24-evidence-at-rest.md).

**S-13. Floating NuGet versions, no lock file, no SBOM or provenance.** *Confirmed. Adoption.* Duplicate of C-15, plus:
no SBOM or attestation step in [release.yml](../../.github/workflows/release.yml), a 7-day Dependabot cooldown
([dependabot.yml](../../.github/dependabot.yml)) that floating versions bypass, and unsigned scripts
([UPGRADE.md](../UPGRADE.md) uses `Unblock-File`). Lands in: [21](epics/21-supply-chain-and-disclosure.md).

**S-14. No security policy or disclosure channel.** *Confirmed. Adoption.* No `SECURITY.md` anywhere; GitHub private
vulnerability reporting is off. Lands in: [21](epics/21-supply-chain-and-disclosure.md).

**S-15. The security doc and ADR 0002 have drifted from the code.** *Confirmed. Adoption.*
[security.md](../architecture/security.md) says no in-app setting is a secret (contradicted by
[StoredSecrets.cs](../../src/Tide.Application/Settings/StoredSecrets.cs)) and lists two anonymous health endpoints
(`/health/jobs` is a third); [ADR 0002](../decisions/0002-permissions-as-code.md) says four roles where the code has
seven ([Security.cs](../../src/Tide.Application/Security/Security.cs)). Lands in:
[21](epics/21-supply-chain-and-disclosure.md).

**S-16. A local OpenAI-compatible provider would let on-prem teams draft from AMBER safely.** *Confirmed. Team.*
Duplicate of A-02 and P-16, with the ops note that the shared 4-CPU server won't run a useful model. Lands in:
[17](epics/17-local-model-provider.md).

**S-17. API tokens expire silently and are broad.** *Confirmed. Team.* Expiry is enforced only at sign-in and shown only as a
date; no Diagnostics warning, no address restriction, and `actions:write` grants `WriteArticles`
([ApiTokens.cs](../../src/Tide.Application/Api/ApiTokens.cs), [ADR 0016](../decisions/0016-api-tokens-scopes-and-signed-webhooks.md)
"Not done: per-team limits"). The Detections page does show an expired-token badge afterwards. Lands in:
[22](epics/22-operable-by-a-soc.md).

**S-18. Email has no modern-auth path.** *Overstated. Adoption.* `System.Net.Mail` with basic AUTH or Windows credentials
([SmtpClientFactory.cs](../../src/Tide.Infrastructure/Notifications/SmtpClientFactory.cs)). Correction: a pickup
directory and anonymous relay on port 25 are supported, so an Exchange Online organization can still send through an
IP connector or on-prem relay. Friction for some, not a blocker. Lands in: [25](epics/25-adoption-on-ramp.md).

## Rejected

| Id | Claim | Why it was dropped |
|---|---|---|
| C-09 | Single-process state is documented but not enforced, so scale-out breaks quietly | `BackgroundJobLease` lets one process run the jobs, and a second process raises `LeaseStatus.Alarm`, an error log, a Degraded job health, a Diagnostics problem and the admin `SecondProcessBanner`. Scale-out is reported, not quiet. What remains (lost live updates on the second process until an admin acts) is accepted by [ADR 0001](../decisions/0001-blazor-server-on-prem.md). The known-issues line "Every hosted service also runs in each process" looks stale; [21](epics/21-supply-chain-and-disclosure.md) fixes it with the other doc drift. |

No finding was marked wrong outright in the other three lenses; overstated findings are kept above in their corrected
form.
