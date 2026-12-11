# 0004. AI help is opt-in, capped by TLP, and always accepted by a person

- **Status:** Accepted. Built in November 2026 (EP-70 Option A): drafting help in the article editor. Amended December
  2026 (epic 16.4): one suggestion pipeline; (epic 17): a local provider; and (2026-12-10): article drafts held to
  the team edition's ceiling, below.
- **Recorded:** 2026-10-25

## Context

Drafting bullets, suggesting ATT&CK techniques and scorecard tags, and pulling out indicators are where an LLM saves
an analyst the most time. But much of what TIDE holds is TLP:AMBER or licensed vendor content, which may only go to
a model the organization has approved, if at all.

## Decision

- **Pluggable, off by default.** An `IThreatIntelAssistant` sits behind the `Ai:Provider` setting. Azure OpenAI is
  the first implementation. With no provider set, nothing is ever sent.
- **TLP ceiling.** `Ai:MaxTlp`, GREEN by default, caps what's sent: content above it is never sent, and the button
  says why.
- **Validated suggestions.** Every suggestion is checked before it's shown. Techniques must exist in the ATT&CK
  catalog, tags must be configured ones, and indicators are cross-checked by the deterministic extractor. The analyst
  then accepts or rejects each one.
- **Recorded.** Every suggestion is stored with its provider, model, prompt version and the input's hash and TLP.
- **Bring your own.** For deployments with no approved API: copy a generated prompt, run it in an approved tool,
  and paste the JSON back. It goes through the same validation.

## As built (November 2026)

- **The provider.** `IThreatIntelAssistant`, with Azure OpenAI's v1 Responses API as the first implementation. A draft
  is one request with a strict JSON schema and no tools, so it can't reach the web; `store: false`.
- **The text to draft from.** TIDE keeps only a feed item's summary, so the editor gets the article's text in one of
  three ways:
  - **Pasted:** always available.
  - **Fetched by TIDE:** through intake's guarded client, the body found by `ArticleText` (a source's selector, the
    page's published `articleBody`, its `<article>` markup, then reader-mode scoring). Each source says whether its
    articles may be fetched: TIDE only, Open, or Never.
  - **Looked up by the provider:** only when TIDE's fetch fails, the source is Open, the article is TLP:CLEAR and
    `Ai:WebGrounding` is on. It's a separate request with only the web search tool, limited to the article's site, and
    sent only the address and title, so a hostile page never shares a request with our notes. Its text is used only
    when the provider cites that page. Azure has no direct page fetch, so this is a Bing-grounded search.
- **Our notes are AMBER.** Our stack's notes go with a draft only when `Ai:MaxTlp` allows AMBER, and the draft then
  counts as AMBER. Without them, no "why it matters" is suggested.
- **The checks** (`DraftChecks`) also reduce Markdown links to their text, so a page can't plant a link in a brief.
  Indicators are marked as in the text or not, and those that aren't are never added in bulk.
- **Cited sources (prompt v2, EP-77).** A draft can be made from several reports (an article's other links, their text
  read in triage or fetched). Each is fenced and numbered, the feed summary last, within a total of 60,000 characters
  shared equally. Every bullet must name its sources and quote a phrase from the first; `DraftChecks` keeps only source
  numbers that exist and looks for the quote in the cited text, so an unsupported or misquoted claim is flagged.
  Disagreements between sources are returned separately, never resolved by the model. The draft goes at the highest
  TLP among the sources' feeds.
- **The record.** Each draft is stored in `AiDrafts` with its provider, model, prompt version, input hash and TLP,
  what it was based on, and how many suggestions were offered, accepted and rejected. The source text isn't kept.
- **Markings in the text, and never RED (2026-12-10, epic 16.1 and 16.2).** A TLP marking written in the material counts:
  the title, every source's text (pasted, fetched or read in triage) and the feed summary are read for the marking forms
  (`TlpMarkings`: `TLP:AMBER`, `TLP AMBER`, `[TLP-AMBER]`, `TLP:AMBER+STRICT` and the like, in any case; the highest
  wins). One above `Ai:MaxTlp` refuses the draft, the copied prompt and a pasted answer, quoting the marking and its
  line; one within it raises the draft's recorded `InputTlp`. `Ai:MaxTlp` is clamped to AMBER+STRICT (`AiOptions.MaxTlp`),
  so RED is never sent to a model, by any AI use, whatever the setting; Diagnostics says so when it's set to RED. The
  fuller amendment (every AI output a recorded suggestion through one pipeline, epic 16.4) is below.
- **Quality, measured (2026-12-10, epic 18).** No change to the rule; a report on it.
  - *Check results on the record (18.2).* Each `AiDraft` also keeps how its checks went, as counts and never text:
    an article draft's bullets and how many were flagged (citing no source, or misquoting the one cited), and the items
    the checks dropped; a report assessment's or title slide line's numbers not found in the material. Each
    feature's check returns them with its answer (`Checked<T>.Counts`, built by `DraftCheckCounts.Of`), and
    `SuggestionPipeline` stores them in its one place that records a draft, for an answer from the provider or pasted
    back alike. Drafts from before have none (null).
  - *AI quality (18.1).* An Administration page, administrators only, sums the drafts of the last 30, 90, 180 or 365
    days per kind, provider, model and prompt version, and by month, with a CSV: drafts made, suggestions offered,
    accepted and rejected, the acceptance rate (accepted, of those decided on), and beside it the flagged bullets, the
    dropped items and the numbers not found, so a bland suggestion's easy acceptance isn't read alone. It reads the
    drafts' counts only: nothing new is collected, and no draft's suggestions or source text are read.
  - *The evaluation set (18.3).* Thirty TLP:CLEAR articles with approved bullets that a developer scores a provider
    or prompt on before it ships: each is drafted with the editor's own prompt and checks, and the run reports the
    quote-check pass rate, the items dropped and the overlap with the approved bullets. It holds nothing above
    TLP:CLEAR (the set is refused otherwise). The set and its code live in the test project, so they never ship and a
    server can't run them; the run is skipped unless asked for, and refused in CI and wherever the environment isn't
    Development. Tests score it with a fake provider. For now the articles and their approved bullets are synthetic,
    not reviewed by an analyst; replacing them with public CLEAR articles and analyst-approved bullets is still to do. See [testing.md](../development/testing.md#the-ai-evaluation-set).

## Amendment (November 2026): the report's assessments and the title slide line

AI help now covers two more pieces of prose written on a schedule. Everything above holds for them: off without a
provider (and *Copy a prompt* then works as in the editor), capped by TLP, checked, recorded, and used only when a person
chooses to.

- **The uses.**
  - *Draft an assessment*, beside each section's assessment on Reports. It's drafted from the section's numbers as the
    report shows them (with the period before and the change, so the model needn't work one out), and for Headlines and
    Topics and techniques the titles and bottom lines of the articles counted in the period, newest 40.
  - *Suggest a title slide line*, in the brief's meeting card where the line is edited. It's drafted from the titles and
    bottom lines of the brief's articles. A used line takes the highest TLP among them.
- **The cut.** The articles are read at the lower of `Ai:MaxTlp` and the team edition's ceiling, through the same cut
  the editions use (`BriefEditions`), so nothing above either is read. Only titles and bottom lines go, never bullets,
  "why it matters" or our notes. The report's numbers go at the marking the page gives them (`ReportService.Marking`,
  AMBER): when that's above the cut, nothing from the report is sent, by the provider or a copied prompt, and the Draft
  control says why (an administrator can raise `Ai:MaxTlp`). A number the page marks AMBER doesn't leave under a GREEN
  limit. The draft's recorded `InputTlp` is the highest of the numbers' marking and the articles sent.
- **The numbers check.** `ReportDraftChecks.Numbers` flags every number the answer states that the material doesn't
  (compared by value, so "1,204" matches "1204"). The draft is still shown, with the flagged numbers named, for the person
  to check before using it. A pasted answer goes through the same checks.
- **Who may draft.** Whoever may write the text: a report's assessments, `ReportService.CanAssess` (`EnterMetrics` or
  `WriteArticles`); the title slide line, `WriteArticles`, until the brief is sent. Neither is widened.
- **Nothing is saved by the draft.** *Use it* fills the box as an unsaved edit; the person edits it and saves as before.
- **The record.** `AiDrafts.Kind` says what a draft was for (`Article`, `ReportAssessment`, `TitleLine`); `ArticleId` is
  null for the new kinds, and `Subject` holds the report section (`2026-10/headlines`) or the brief's id. Each kind's
  prompt has its own version (`ProsePrompt`).

## Amended (December 2026): every AI output goes through one suggestion pipeline

The Decision above holds; this states it as a rule for every AI feature, present and future, and says where it lives.

- **Every AI output is a recorded suggestion that passes a deterministic check and a person accepts.** Nothing a model
  writes is saved, sent or acted on by itself: it's checked by code that doesn't use a model, stored as an `AiDraft`
  (its kind, provider, model, prompt version, the input's hash and TLP, what it was based on, and the suggestions that
  passed), and a person accepts or rejects it.
- **RED is never sent.** No setting, cap or marking lets RED material reach a model, by the provider or a copied prompt.
- **One route.** `SuggestionPipeline` (`src/Tide.Application/Assist/SuggestionPipeline.cs`) is the only code that calls
  `IThreatIntelAssistant`. A feature supplies a `SuggestionSpec`: its material already cut to the TLP cap (with any
  ceiling of its own below `Ai:MaxTlp`, as the report and title line use the team edition's), the texts to read for
  markings, a versioned prompt and JSON schema, a deterministic check, and a new `AiDraftKind`. The pipeline gives it
  the rest, the same way on all three routes (the provider, *Copy a prompt*, a pasted answer): the TLP guard (RED
  refused, nothing above the ceiling, a marking above it refused and quoted, one within it raising the recorded TLP),
  the provider call, the check and the record. Its routes are internal to the application layer, so a page can't
  reach them; the feature checks who may ask before it builds the spec.
- **Held by a test.** `ArchitectureTests.Only_the_suggestion_pipeline_calls_the_AI_provider` scans the source and fails
  if any file outside the pipeline, the interface, its implementation and their registration names
  `IThreatIntelAssistant`.
- **The existing uses moved onto it** with no change, except one tightening: a marking written in an article's title or
  bottom line now counts for a report assessment and the title slide line, as it already did in the editor.

## Amended (December 2026): a provider of our own

The Decision above holds for a second provider: an OpenAI-compatible server the organization runs (Ollama, vLLM,
llama.cpp's server, LM Studio), so drafting can use a model that never leaves our network.

- **Still off by default.** `Ai:Provider` now names the *preferred* provider, `AzureOpenAI` or `Local`; blank means
  none, and nothing is sent by any. Each provider has its own section, `Ai:Providers:Azure` and `Ai:Providers:Local`,
  and every one that's set up can answer. Azure's settings moved there from `Ai:Endpoint` and `Ai:Deployment`, which are
  read for one more release; Azure's key saved in the app stays under `Ai:ApiKey`.
- **The same route and the same checks.** `LocalModelAssistant` is registered as `IThreatIntelAssistant` and reached
  only through `SuggestionPipeline`; a draft is one Chat Completions request with a strict JSON schema and no tools, and
  its answer goes through the same deterministic checks and record. It has no web search, so looking an article up stays
  Azure's alone.
- **The same address rule.** The server is reached direct, with redirects off, through `AddressGuard`: loopback only
  when the base address names this machine, a private address only for a host the administrator lists in
  `Ai:Providers:Local:InternalHosts`, and plain `http` only to one of those. A base address that breaks the rule leaves
  the provider unconfigured, and Diagnostics says why.
- **A ceiling per provider, under the one ceiling (17.2).** `Ai:MaxTlp` stays the ceiling for everything, the copied
  prompt included, and RED is never sent. Each provider may have its own `MaxTlp`, which only lowers it for that
  provider (`AiOptions.Ceiling`). AMBER+STRICT goes only to a provider on our network: locality is the administrator's
  statement (`Ai:Providers:Local:OnOurNetwork`), honoured only for a host that is this machine or listed as internal,
  and Azure is never on it. `SuggestionPipeline` asks the preferred provider when its ceiling takes the draft's TLP,
  otherwise another that can, and otherwise sends nothing and says to copy a prompt. So AMBER can go to our own GPU host
  while only GREEN goes to the cloud, with `Ai:MaxTlp` AMBER and Azure's own ceiling GREEN.
- **Said on every draft.** The editor says where a draft will go and went ("Sent to gpu01 (on our network) at AMBER"),
  and the report and title line drafts say the same. Each `AiDraft` records the provider (`Local` or `AzureOpenAI`), the
  TLP sent, and the provider's locality and ceiling as they were when it answered (`OnOurNetwork`, `Ceiling`), so a later
  change of setting doesn't change what an old draft says. Our notes on what we run (AMBER) go with an article's draft
  only when the provider that would answer the article also takes AMBER: notes never move a draft to another provider.
- **The team edition's ceiling.** It caps the material of report and title line drafts (the pipeline's `Cap`), for
  every provider. *(Amended 2026-12-10, below: an article's own draft is held to it too.)*
- **Not decided here.** Whether a model of our own should ever be sent more than `Ai:MaxTlp` allows the cloud. There's
  no setting for it: a provider's ceiling never raises the global one.

## Amended (2026-12-10): article drafts are held to the team edition's ceiling

Decided by the owner on the epic 17 follow-up. The team edition's ceiling is the organization's statement of the
highest TLP its own team reads in TIDE's output; an article drafted above it was the one AI use not held to it.

- **One ceiling for every AI use.** An article's draft goes only at or under the lower of `Ai:MaxTlp`, the answering
  provider's own ceiling and the team edition's ceiling (`Distribution:TeamMaxTlp`), as report and title line drafts
  already did. `AssistService` reads the team edition's ceiling with the AI limit, and the draft's spec carries it as the
  pipeline's `Cap`, so the provider, *Copy a prompt* and a pasted answer refuse alike.
- **Said in place.** Above it, the Draft panel says so in the style it already used for the AI limit: "This article is
  TLP:AMBER, above the team edition's ceiling (TLP:GREEN), so nothing is sent." The AI limit is named first when it's
  the one that holds the article back.
- **Our notes follow it.** Our stack's notes (AMBER) go only when that lower ceiling takes AMBER.
- **The cost.** An install with a GREEN team edition can no longer draft AMBER articles; raising the team edition's
  ceiling, an administrator's decision with its own warnings, is the way back.

## Consequences

The deterministic helpers (the indicator finder, the CVE parser, the readiness checks) must stay good on their own,
since many installs will never turn AI on.
