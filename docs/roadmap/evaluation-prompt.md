# Prompt: evaluate TIDE and build the roadmap

> Paste everything below the line into a new Claude Code session in `C:\ClaudeCode\Tide`.
> It asks for a multi-agent workflow on purpose, so the run is opted in.

---

Use a workflow to evaluate TIDE and write a prioritised roadmap of epics, features and user stories. This is a
planning exercise: do **not** change product code. The only files you write are the roadmap documents below.

## Context you must read first

- `README.md`, `docs/README.md`, `docs/product/` (overview, screens), `docs/workflows/`, `docs/architecture/`,
  `docs/reference/` (business rules, known issues, performance), `docs/operations/`, `docs/API.md`.
- All ADRs in `docs/decisions/`. They record why things are the way they are; a proposal that contradicts one
  must name it and argue the change.
- `docs/whats-new/` (v1.13 → v1.18) for direction of travel, and `docs/analyst-walkthrough-2026-10.md`.
- The code: `src/Tide.Domain`, `Tide.Application`, `Tide.Infrastructure`, `Tide.Web`, `Tide.Migrations.SqlServer`,
  and `tests/`. Read code to confirm claims; never score from docs alone.
- History: `git log` (≈1,250 commits), merged PRs on GitHub (`gh pr list --state merged --limit 200`), and the
  bug-hunt record in the vault thread `C:\ClaudeCode\claude-notes\Channels\Cross-Project\Threads\Bug Hunt Rounds.md`.
  Clusters of past bugs are evidence of fragile areas.

## Boundaries

- **Platform is fixed:** on-prem Windows Server + IIS, Blazor Server, SQL Server, Active Directory sign-in.
  Do not propose replacing any of them.
- **Add-ons are allowed:** sidecar services (a background worker, a search engine, a vector store, a local LLM
  host, a message queue, a TAXII server…) are in scope if they install on the same Windows box or alongside it and
  degrade gracefully when absent. Each one must state its install/ops cost.
- TLP 2.0 handling, the AI-under-a-TLP-ceiling rule (ADR 0004) and "outreach is written, never sent" (ADR 0019)
  are safety properties. Proposals may extend them, never weaken them.
- The server has 4 CPUs and shares them with CaseBook. Keep parallel agents to what the workflow guideline
  allows, and do not run the full test suite or builds more than needed (reading code is enough for most claims).

## Two goals, scored separately

Every item is scored twice:

1. **Team depth:** the daily productivity of the TI team that uses TIDE, and the program's value to leadership.
2. **Open-source adoption:** how easily another team can install, adopt, trust and contribute to TIDE.

Do not blend the two into one number. We will choose the trade-off at planning.

## Phase 1: evaluate (one agent per lens, in parallel)

Each lens agent produces **findings**, each with: a title, evidence (file paths with line numbers, docs, PRs or
commits), severity or opportunity size, and which goal it serves. Opinion without evidence is dropped.

1. **Product & analyst workflow.** Walk the daily loop end to end — intake → triage → write → present → send →
   act → program views — as the rota analyst, a presenter, a reader, a team owning actions, an admin and a
   leadership consumer. Find friction (clicks, waits, dead ends, things done outside TIDE), missing capabilities
   and features that exist but are hard to discover. Compare with what TI teams get from OpenCTI, MISP, and
   commercial TIPs (Recorded Future, ThreatConnect, Anomali): what is table stakes we lack, and what is TIDE's
   distinctive edge that should be doubled down on (the daily brief, editions by TLP, owned follow-up actions).
   Use web research for the comparison; cite sources.
2. **AI & automation.** Map every step of the loop to what an LLM or agent could take on: triage ranking and
   relevance to *our* estate, clustering and deduplication, enrichment, first drafts, ATT&CK and actor tagging,
   hunt-query generation and translation between XQL/KQL/CrowdStrike, action follow-up, trend narratives for
   leadership, Q&A over the archive. Respect the TLP ceiling; prefer designs that work with a local model as well
   as a hosted one. Rate each idea for value, accuracy risk, and what human check it needs.
3. **Architecture & code health.** Layering and dependency direction, the biggest/most-changed files, duplicated
   logic, test coverage and gaps, flaky or slow tests, performance and scaling limits (see
   `docs/operations/perf-validation-2026-12.md`), Blazor Server circuit and concurrency risks, migration
   hygiene, and where the bug-hunt rounds clustered. Name the refactors that would make the next year of feature
   work cheaper, and the ones that are not worth it.
4. **Security, operations & integrations.** Threat-model the app (authN/Z, permissions-as-code, TLP leaks across
   editions, exports, API tokens and webhooks, file uploads, AI egress, email). Install, upgrade, backup, signing
   (ADR 0022), observability and supportability for an on-prem operator. Integrations other teams will expect:
   STIX/TAXII 2.1 in and out, MISP, SIEM/SOAR (Sentinel, Cortex XSIAM, Splunk), ticketing (ServiceNow, Jira),
   Teams/Slack, EDR (CrowdStrike), vulnerability management.

## Phase 2: challenge

A critic agent reviews every lens's findings, without seeing that lens's reasoning, only its findings and
evidence. For each finding it checks the evidence in the code, marks it confirmed / overstated / wrong, and
flags duplicates across lenses. Drop what is wrong; merge duplicates; keep a short list of what was rejected and
why.

## Phase 3: synthesise the roadmap

Turn the surviving findings into a backlog in agile shape:

- **Theme** (a few, e.g. "Intel that finds us", "AI co-analyst", "Trusted by other teams") →
- **Epic:** problem statement, who it is for, outcome and how we will measure it, ADRs it touches, add-ons it
  needs, dependencies and risks →
- **Feature:** a shippable slice of the epic, with T-shirt size (S/M/L/XL) →
- **User story:** `As a <role>, I want <capability>, so that <outcome>`, with acceptance criteria in
  Given/When/Then, and notes on TLP, permissions and tests where relevant.

Write stories for the **Now** horizon fully; for Next give features with one or two example stories; for Later
give epics only.

**Prioritise with WSJF**, separately for each goal:
`WSJF = (business value + time criticality + risk reduction/opportunity enablement) ÷ job size`, each on the
Fibonacci scale 1–20. Show the components, not just the result. Then place each epic in **Now / Next / Later**,
and say where the two goals disagree. Also list:

- **Quick wins:** S-sized items with high WSJF on either goal.
- **Enablers:** technical work (refactors, test infrastructure, add-ons) that unblocks several epics, sequenced
  before what depends on them.
- **Things we should stop or not build,** with the reason.
- **Open questions** the team must answer before an epic can start.

## Deliverables

On a new branch `roadmap/2026-12` from `main`:

1. `docs/roadmap/README.md`: one-page summary — the scorecard per lens (a 1–5 rating with a sentence each), the
   themes, the Now/Next/Later view for each goal, quick wins, enablers and open questions.
2. `docs/roadmap/evaluation.md`: the confirmed findings per lens with their evidence, and the rejected list.
3. `docs/roadmap/epics/<nn>-<slug>.md`: one file per epic, with its features and stories.
4. `docs/roadmap/wsjf.md`: the scoring table for every epic and feature, both goals.
5. Link the roadmap from `docs/README.md`, following `docs/MAINTAINING-DOCS.md`.

Commit, push and open a PR into `main`; do not merge it. Then publish the summary, scorecard and Now/Next/Later
views as a private shareable artifact page and give me its link alongside the PR.

## Style

Write in the project's own plain voice (see the existing docs). Short sentences, concrete nouns, no hype. Every
claim about the current product links to the file, doc, ADR or PR that shows it.
