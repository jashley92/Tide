# 17. Local model provider

- **Theme:** C. AI co-analyst under the ceiling
- **Horizon:** team **Now** (WSJF 5.2) · adoption **Next** (3.8)
- **Size:** M
- **Findings:** [A-02](../evaluation.md#ai-and-automation), [A-03](../evaluation.md#ai-and-automation),
  [S-16](../evaluation.md#security-operations-and-integrations), [P-16](../evaluation.md#product-and-analyst-workflow)
  (duplicates, merged)
- **ADRs touched:** [0004](../../decisions/0004-opt-in-ai-with-tlp-ceiling.md) (amend: a ceiling per provider, and
  the provider's locality recorded)

## Problem

Only Azure OpenAI over https can be called directly: `Configured` requires `Provider=AzureOpenAI`, an https endpoint,
a deployment and a key ([IThreatIntelAssistant.cs](../../../src/Tide.Application/Assist/IThreatIntelAssistant.cs)),
and only `AzureOpenAiAssistant` is registered ([DependencyInjection.cs](../../../src/Tide.Infrastructure/DependencyInjection.cs)).
`Ai:MaxTlp` defaults to GREEN because content leaves the organization. Most of what the team writes is AMBER, so the
most useful drafting is off-limits, or done by hand through "Copy a prompt" into a local tool. One global ceiling
can't say "AMBER may go to the model on our own GPU host, but only GREEN to the cloud".

## Who it's for

Writing analysts working on AMBER material; teams without Azure; air-gapped adopters.

## Outcome and how we'll measure it

- Drafting is used on AMBER articles. Measure: AI drafts by input TLP and provider, from `AiDrafts` (via
  [18](18-ai-quality.md)).
- Local drafts are good enough. Measure: acceptance rate and quote-check pass rate on the local provider within 10
  points of Azure's on the evaluation set (18.3) before the team turns it on.

## Add-ons

**A local LLM host** (Ollama, vLLM, llama.cpp server or LM Studio: all OpenAI-compatible), installed as a Windows
service on a separate GPU host or workstation, or a Linux VM beside the server.

- Ops cost: a GPU box or a large-RAM VM, model downloads and updates, its own access control, and monitoring
  (17.4). A 7B to 14B model on the shared 4-CPU server would take minutes per draft and compete with IIS, so not
  there.
- Graceful absence: no provider configured, or the host down, means "Copy a prompt", as today.

## Dependencies

- [16 Guarded suggestion pipeline](16-guarded-suggestion-pipeline.md), especially the RED stop and marking detection.
- [18 AI quality](18-ai-quality.md) to judge the local model before the team relies on it.

## Risks

- Lower quality from smaller models. Mitigation: the same `DraftChecks` apply; the evaluation set gates adoption.
- "Local" claimed for a host that isn't. Mitigation: locality is an administrator's statement, shown on every draft
  ("Sent to gpu01 (local) at AMBER") and recorded; http is allowed only to loopback or an admin-listed internal host.
- No web grounding. `FindArticleAsync` returns "not supported" on the local provider; that stays Azure-only.

## Features

| Id | Feature | Size |
|---|---|---|
| 17.1 | OpenAI-compatible provider | M |
| 17.2 | Per-provider ceilings and recorded locality | S |
| 17.3 | Provider contract test | S |
| 17.4 | Local host guide and health check | S |

## Stories

### 17.1 OpenAI-compatible provider

**As an** administrator, **I want** to point TIDE at an OpenAI-compatible endpoint, **so that** drafting uses a model
we host.

- **Given** `Ai:Providers:Local` with a base URL, a model name and an optional key, **when** an analyst asks for a
  draft, **then** TIDE calls Chat Completions with a strict JSON schema and applies the same checks as for Azure.
- **Given** an http base URL that is neither loopback nor on the admin's internal-host list, **when** TIDE starts,
  **then** the provider is not configured and Diagnostics says why.
- **Given** the host times out, **then** the analyst sees "The local model didn't answer; copy a prompt instead" and
  nothing is recorded as accepted.

Notes: Azure-specific settings move into `Ai:Providers:Azure`, with the old keys still read for one release (note in
[UPGRADE.md](../../UPGRADE.md)). The call goes through the guarded outbound handler with an exception for the listed
internal host.

### 17.2 Per-provider ceilings and recorded locality

**As a** TI lead, **I want** each provider to have its own TLP ceiling and a stated locality, **so that** AMBER can go
to our own host but not to the cloud.

- **Given** Local at AMBER and Azure at GREEN, **when** an AMBER article is drafted, **then** the Local provider
  answers, and the panel reads "Sent to Local (on our network) at AMBER".
- **Given** a GREEN article and both providers available, **then** the administrator's preferred provider answers.
- **Given** any provider, **then** its ceiling can't exceed `Ai:MaxTlp` or AMBER+STRICT, and AMBER+STRICT is
  allowed only for a provider marked local. The team edition's ceiling caps report and title line drafts for every
  provider; an article's own draft isn't held to it (ADR 0004).
- **Given** a draft, **then** the provider, its locality and the ceiling used are stored on the `AiDraft`.

### 17.3 Provider contract test

**As a** contributor, **I want** one set of tests every provider must pass, **so that** a new provider can't skip the
checks.

- **Given** the existing assist test fixtures, **when** the suite runs, **then** each registered provider is run
  against a fake endpoint and must produce the same checked output.

### 17.4 Local host guide and health check

**As an** operator, **I want** an install guide and a health line for the local host, **so that** I know what to
install and when it's down.

- **Given** a Local provider, **when** I open System diagnostics, **then** it shows the host's last answer time and
  model name, and "unreachable" after three failed probes.
- **Given** [integrations.md](../../operations/integrations.md), **then** it lists a minimum spec, the supported
  servers, and how to run one as a Windows service.

## Open questions

- Is there a GPU host, or budget for one, and who runs it?
- Which models does the organization approve for AMBER material?
- Should AMBER+STRICT ever go to a model, even a local one? (Proposed: only if the team says so explicitly.)
