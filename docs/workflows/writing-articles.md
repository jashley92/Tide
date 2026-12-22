# Writing articles

How an analyst turns a triage item (or a blank form) into an article ready for the brief: the editor, saving and
concurrent edits, screenshots, the indicator finder, AI drafting, the We run and Threat actors pickers, and review
before send. It's for developers changing the editor and for anyone who needs to know what an article holds and when
it's "ready". How an article is cut by TLP for each audience is on
[architecture/editions-and-tlp.md](../architecture/editions-and-tlp.md); the tables are on
[architecture/data-model.md](../architecture/data-model.md).

**Contents**

1. [Starting an article](#starting-an-article)
2. [What an article holds](#what-an-article-holds)
3. [The editor](#the-editor)
4. [Saving, and two people editing at once](#saving-and-two-people-editing-at-once)
5. [Article status](#article-status)
6. [Readiness checks](#readiness-checks)
7. [Confidence](#confidence)
8. [Screenshots](#screenshots)
9. [Indicators, CVEs and the indicator finder](#indicators-cves-and-the-indicator-finder)
10. [Draft from the sources (AI)](#draft-from-the-sources-ai)
11. [We run and Threat actors](#we-run-and-threat-actors)
12. [Reports, stories and similar articles](#reports-stories-and-similar-articles)
13. [Review before send](#review-before-send)
14. [History](#history)
15. [Deleting an article](#deleting-an-article)
16. [Permissions](#permissions)
17. [Edge cases and the guards that handle them](#edge-cases-and-the-guards-that-handle-them)
18. [Where it lives in code](#where-it-lives-in-code)

## Starting an article

An article starts in one of two ways:

| From | How | What it gets |
|---|---|---|
| Triage | Promote, Promote as one, or the brief's Add article picker linking a shortlisted item | Title, source, link, date, CVEs, TLP from the source, the chosen classification and priority. See [intake-and-triage.md](intake-and-triage.md#promoting-an-item). |
| The Articles list (`/articles`) | New article: title, source name, link, TLP | `ArticleService.CreateAsync`. The link must be http or https. |

Either way it's a **Draft** authored by the person who made it (`AuthorId`, `AuthorName`), who is also its writer
until they hand it on ([Handing an article on](#handing-an-article-on)).

To find your own again, the Articles list has a **Mine** pill (`?author=me`): the articles you're writing now, whoever
opens the link. That's your own until you hand one on, and any a colleague handed to you; a draft you handed on is the
new writer's to finish, so it leaves your Mine (ADR 0031). An article with no writer recorded reads as its author's.
**+ Filter → By** offers Mine first, then everyone who has started an article (you too), with how many, and narrows
the list to the articles that person authored (`?author=<their user id>`); a person nobody has written as lists
nothing, not everything. Both go with the other filters (Mine and Draft is your drafts in flight).
`ArticleService.Whose` holds the Mine rule in one place; By … keeps crediting the author.

A set of filters used often ("P1–P2 threats this quarter tagged Ransomware") can be kept as a **saved view**
(`SavedViewPills`, `SavedViewPage.Articles`), as on Actions: *Save view* over the list keeps the filters in the address
(never the page), and each view is a pill that opens them. A view of Mine keeps `author=me`, so it's whoever opens it.
Up to 12 a person, their own; anyone who reads the team edition may keep them.

## What an article holds

![Article editor](../screenshots/article-editor.png)

| Part | Field | Limits and rules |
|---|---|---|
| Title | `Title` | Required, 300 characters (`ArticleService.MaxTitle`). |
| Source | `SourceName`, `SourceUrl`, `PublishedAtUtc` | Name 200. The link is a citation, kept live; an indicator is never put here. http or https only. |
| Marking | `Tlp` | TLP 2.0. Every part counts at its own marking or the article's, whichever is higher (`Article.Effective`). |
| Assessment | `Classification`, `Priority` | Threat (P1 to P4) or Informational. Priority is cleared on an informational article. |
| Confidence | `Confidence`, `ConfidenceBasis`, `ConfidenceBasisTlp` | Low, Moderate or High (ICD 203's words), optional; how sure we are, where priority says how bad. The "based on" line is 300 characters (`Confidences.MaxBasis`) with its own TLP, so a sensitive source can be kept out of the company-wide edition. See [Confidence](#confidence). |
| Bottom line | `Bluf` | 600 characters. One sentence on what happened and why it matters. |
| Bullets | `ArticleBullet` (`Text`, `Tlp`, `SortOrder`) | Markdown, at most 30 (`Article.MaxBullets`), each 2,000. Blank bullets are dropped. |
| Why it matters to us | `WhyItMatters`, `WhyItMattersTlp` | Markdown, 8,000. Its own TLP. On a threat it starts at AMBER (see below). |
| We run | `ArticleProduct` | Products from Our stack. Saved as picked. |
| Recommended actions | `RecommendedActions` | Markdown, 8,000. Each line can be raised as an action in present mode. |
| Screenshots | `ArticleScreenshot` (`FileId`, `Caption`, `Tlp`) | At most 10, PNG, JPEG, GIF or WebP, up to `Files:MaxImageMB` (15) each. |
| Scorecard tags | `ArticleTag` | Configured tags only; a retired tag can't be added. |
| ATT&CK techniques | `ArticleTechnique` | From the embedded Enterprise catalog; a retired id is refused with its replacement named. |
| Threat actors | `ArticleAdversary` | Adversary profiles. Saved as picked. |
| Sectors | `Sectors` | Free text, comma-separated, 500. |
| Indicators | `ArticleIndicator` (`Type`, `Value`, `Note`) | Stored live (refanged, canonical), shown defanged. At most 500 (`IocExtractor.MaxIndicators`), each 2,000. |
| CVEs | `ArticleCve` | `CVE-YYYY-NNNN`, normalised. |
| Other reports | `ArticleLink` | Added from triage, or by hand in the editor. |
| Story | `StoryId` | The threat story it's part of. |

**Linking to something in TIDE from Markdown.** Write the address from the root, `[the action](/actions/12)`, in a
bullet, "why it matters", a comment, an action's details or a note. It works under a sub-path: on a page TIDE puts its
base path in front (`/tide/actions/12`; a link that already has it is left alone), and in the email and the SharePoint
copy it becomes the full address from `App:BaseUrl`. When `App:BaseUrl` isn't set, the email keeps the link's text
without the link. See [frontend.md](../architecture/frontend.md#markdown-rendering).

**"Why it matters" starts at AMBER on a threat.** It usually names our own systems and gaps.
`Article.DefaultWhyItMattersTlp` is AMBER for a threat (or the article's TLP when higher) and CLEAR for an
informational article. It's applied when an article is promoted as a threat, and when an informational article turns
into a threat while "why it matters" is still empty (`Article.Classify`, `ArticleForm.SetClassification`). It only ever
raises, never touches one already written, and isn't a column default, so saved articles keep what they have.

`Article.Actors` is the free-text "Threat actors" box from before the picker. The editor no longer writes it; see
[We run and Threat actors](#we-run-and-threat-actors).

## The editor

![The article editor](../screenshots/doc-article-editor.png)

1. Section pills, which jump to each part of the article.
2. Assessment: Threat or Informational, priority, the article's TLP, the confidence and what it's based on (with its
   own TLP), the source and its link, and other reports.
3. Each bullet's own TLP. A part can be marked higher than its article, never lower.
4. *What readers get*, in the context rail: switch between the team and company-wide editions to see the article as
   each carries it.
5. Readiness checks: what's missing before the article can be marked ready.
6. The sticky save bar: save state ("Saving…", "Saved at 10:12", or why it didn't save), *Save*, *Back to draft*,
   whether the article is on today's brief, and *Delete draft* or *Delete article*.

The article page (`/articles/{id}`, `Components/Pages/ArticleEdit.razor`) has two halves:

- **`ArticleEditorPanel`**: the form, one column in the order the sent brief reads: Assessment, Bottom line (with
  *Draft from the sources* above it), Bullets, Why it matters, Recommended actions, Screenshots, Indicators & CVEs, and
  last Tags & ATT&CK. Its text boxes keep a readable width on a wide screen. Section pills jump to each of these but
  Screenshots. A sticky save bar along the bottom holds Save, Discard, Save and mark
  ready (on a draft) or Back to draft (on a ready article), Add to today's brief, and
  [Delete](#deleting-an-article).
- **`ReaderPreview`**: in the context rail ("Context · what readers get", docked from 1500px wide; below that
  **Context** or `]` opens it over the page, and on a phone an Edit / Preview switch shows it), whether it's ready ("Ready to brief", or how many things are missing in the
  edition previewed and in the other, with Show, which goes to the first gap in the preview, focused), then three tabs (`?side=actions` or `?side=details`
  opens on one):
  - **Preview**, first: what readers get. The article as the team or company-wide edition carries it (`?edition=company`
    opens on the company-wide one), with what that edition leaves out marked, the readiness gaps, the story and similar
    articles. A gap's link focuses its field; a gap with a fix (`ArticleFix`) applies it to the form.
  - **Actions**, its count on the tab: the article's follow-up actions, title first (`ActionRef`), New action, and how many
    recommended lines aren't raised yet (`RecommendedActions.Raised`, as the meeting slide matches them).
  - **Details**: both editions' verdicts, the briefs it's on, and CVE context.

The section pills mark each part with ✓, a count, "Needed" or "check TLP".

**"Why it matters" carries its TLP fix.** When the paragraph would reach the company-wide edition, its card offers
**Set to AMBER** and **Keep it** beside the warning. On today's open brief with nothing unsaved in the form, they call
the same audited methods Today does (`ArticleService.MarkWhyItMattersAmberAsync` and `KeepWhyItMattersAsync`; see
[brief-and-meeting.md](brief-and-meeting.md#building-the-running-order)). Otherwise Set to AMBER changes the form, and
Save saves it.

On today's brief, `BriefStepper` walks to the article before or after this one in the running order. Stepped on again
before an article has loaded, the editor drops that load (`ReadSequence`) and shows only the article in the address.
Lines in *Paste several*, a report link not yet added and the indicator finder's text and finds belong to the article
they were entered on: on another one, those boxes are empty. The ATT&CK picker, *Hand to…* and *Send as flash…* close
when the editor moves to another article (the browser's Back, say), so none of them acts on an article it wasn't opened on.

### Keys

For someone who can edit (`wwwroot/js/editor.js` hears them, `ArticleEditorPanel.OnEditorKey` acts, `EditorKeys` says
where they go). All are listed in the `?` overlay under *Editing the article* (`Shortcuts.For(path, canEdit:)`).

| Keys | What they do |
|---|---|
| `G` then `B`, `U`, `W`, `R`, `I` or `T` | Go to the bottom line, the first bullet, why it matters, recommended actions, the new-indicator box or the scorecard tag search, focused. Bullets with none yet goes to its heading (nothing is added). Assessment and Screenshots have no letter. A `G` not followed by one of these within 1.5 seconds is dropped. |
| `N` | The next gap the readiness checks flag on what's on screen (the section index's *Needed* and *check TLP*), after the section focus is in, in the order the page runs (Screenshots after Recommended), round to the first. It goes to the gap's field as a gap's link in the preview does, so a missing bullet adds an empty one. None: a toast says *No gaps*. |
| `Ctrl Shift Enter` (`⌘ Shift Enter`) | *Save and mark ready* with its own checks (a blocking gap refuses it and says why, nothing saved), then the next article in today's running order, keeping the edition and tab the preview shows. A Ready article is saved if need be and moved on from. Not on today's brief, or the last on it: it stays, and the toast says so. |

The letters pause as Triage's do (`rows.js`): while typing in a field, with focus in a menu, a dialog or the context
rail, under an open confirmation, and when single-letter shortcuts are off (WCAG 2.1.4). `Ctrl Shift Enter` works from a
field too, but not in a dialog; `Ctrl Enter` (`submitkeys.js`) ignores it.

Leaving with unsaved changes asks first (`NavigationLock`, `LeaveDialog`). This is one of two prompts that stay the
browser's own, because it has to be answered during navigation.

## Saving, and two people editing at once

Articles carry an `EditVersion` (a GUID) that EF Core treats as a concurrency token. Every save writes a new one. The
form remembers the version it was loaded from.

```mermaid
sequenceDiagram
    autonumber
    actor A as Analyst A
    actor B as Analyst B
    participant EA as Editor A
    participant EB as Editor B
    participant S as ArticleService
    participant Db as Database
    participant F as ChangeFeed
    EA->>S: GetAsync, form at version v1
    EB->>S: GetAsync, form at version v1
    B->>EB: edit and Save
    EB->>S: SaveAsync(form v1)
    S->>Db: load, EditVersion is v1, apply, set v2, SaveChanges
    Db-->>S: saved
    S-->>EB: v2
    Db-->>F: ChangeInterceptor publishes article topic
    F-->>EA: change from B
    alt Editor A has no unsaved edits
        EA->>S: GetAsync, reload at v2
        EA->>A: toast, B updated this article
    else Editor A has unsaved edits
        EA->>A: ChangedElsewhere banner with Reload
        A->>EA: Save anyway
        EA->>S: SaveAsync(form v1)
        S->>Db: load, EditVersion is v2, not v1
        S-->>EA: StaleEditException
        EA->>A: someone else saved, reload to see their changes
    end
```

The check happens twice: `ArticleService.SaveAsync` compares the form's version with the stored one before applying,
and EF Core's concurrency token refuses the `UPDATE` if a save landed between the read and the write
(`DbUpdateConcurrencyException`, turned into the same `StaleEditException`). The refusal reads "Someone else saved this
article while you were editing. Reload it to see their changes." **Reload** on the banner drops the unsaved edits.

What else moves `EditVersion`:

| Change | Moves it? | Why |
|---|---|---|
| A save of the form, Save and mark ready, Back to draft | Yes | |
| Present mode's tag panel (`ArticleService.SaveTagsAsync`) | Yes | It goes through `SaveAsync` with only tags and techniques swapped in. |
| Triage attaching a report that adds a CVE (`IntakeService.AttachAsync`) | Yes | CVEs are part of the form. |
| Adding or removing a screenshot (`ScreenshotService`) | No | It sets `ScreenshotsChangedAtUtc` instead. |
| Tagging a product or adversary | No | Tags are their own rows, heard on `ChangeFeed.ArticleTags`, so a tag never makes an open editor stale. |
| Clearing the earlier actors note (`AdversaryService.ClearEarlierNoteAsync`) | No | Only that column changes. |

A change that leaves `EditVersion` alone is still heard by an editor open on the article. With unsaved edits there, it
shows what changed (a colleague's screenshot joins the form's, a removed one goes) and keeps the edits. There's no
banner, since saving would go through, and autosave carries on. Only a change that moved the version raises the banner.

**Autosave.** After a two-second pause in typing the editor saves the form, and the save bar says "Saving…", then
"Saved at 3:17 PM", or why it didn't. An analyst who closes the tab or loses the connection loses at most a few
seconds. It keeps the same safety properties as an explicit save:

- **Concurrency.** Every autosave goes through `ArticleService.SaveAsync`, with its permission, edit-version and audit
  checks. When a colleague's save has moved the edit version meanwhile, autosave stops and says who; it never overwrites or merges, and the
  typing stays in the form. A repeated save from the same copy is refused as stale.
- **Markings.** Nothing is autosaved while a change to any TLP marking is pending, or an edit that would put a part
  into the company-wide edition (a new bullet or screenshot, or a part written for the first time at or under its
  ceiling). It waits for **Save**, and the bar says so, so a slip of the hand can't widen an audience. Each bullet is
  saved as itself, so a bullet's changed marking waits even when it was moved, another bullet was taken out, or two
  bullets traded markings.
- **Audit and history.** The audit log keeps every save, each autosave marked `Autosaved`; the article's history shows
  one editing session as one entry.
- **When it's off.** An article on a sent brief is never autosaved (corrections stay deliberate), and it's off for
  anyone who can't edit the article. `UnsavedGuard` stays honest: with nothing unsaved, leaving doesn't ask.
- **Questions and busy steps.** No new autosave starts while Discard's question or the leave question is open
  (`UnsavedGuard`'s `Asking`); Cancel or Stay starts the pause again. Discard drops what isn't saved yet. A save that
  had already started when the question opened isn't stopped: it may still complete, and what it saved stays. Moving to
  another article cancels Discard's question, so it never reloads the next one. When the pause
  runs out during an upload or another save, it tries again after another pause, so what was typed meanwhile is saved
  without another keystroke.

**Marking ready while a colleague saved.** `ArticleService.SetStatusAsync` returns the version before and after. If the
version before is the form's, only the status changed and the form carries on at the new version. If not, a colleague
saved in between: with nothing unsaved, the editor reloads; with unsaved edits, it keeps the old version so the next
save is refused as stale rather than overwriting theirs.

## Article status

```mermaid
stateDiagram-v2
    [*] --> Draft: CreateAsync, from triage or the Articles list
    Draft --> Ready: Save and mark ready, no blocking gap
    Ready --> Draft: Back to draft
    Ready --> Draft: a save leaves a blocking gap
    Draft --> Presented: meeting ended, not carried
    Ready --> Presented: meeting ended, not carried
    Draft --> Presented: brief sent or finished without a meeting
    Ready --> Presented: brief sent or finished without a meeting
    Presented --> Draft: meeting reopened, was Draft
    Presented --> Ready: meeting reopened, was Ready
    Draft --> [*]: deleted, if not part of the record
    Ready --> [*]: deleted, if not part of the record
```

| Transition | Code | Rule |
|---|---|---|
| Draft → Ready | `ArticleService.SetStatusAsync(Ready)` | Refused while a blocking check fails: "It isn't ready yet: …". |
| Ready → Draft | `SetStatusAsync(Draft)`, or `SaveAsync` | A save that leaves a blocking gap moves a Ready article back to Draft by itself. |
| → Presented | `BriefService.MarkPresentedAsync` | Every article on the brief except the ones carried to the next brief, and except one also on a later unsent brief when the meeting had already been ended. The status before is kept on the `BriefItem` (`StatusBeforeMeeting`). See [brief-and-meeting.md](brief-and-meeting.md#ending-the-meeting). |
| → Presented | `DistributionService.FinishAsync` | A brief that went out without a meeting finishes its Draft and Ready articles, so they aren't offered on every later brief. |
| Presented → before | `BriefService.ReopenAsync` | Back to `StatusBeforeMeeting`, unless it has since been presented on a later brief. |

The editor offers only Draft ↔ Ready. `SetStatusAsync` refuses to move a Presented article back to Draft or Ready,
so an editor opened before the meeting ended (or the send finished) can't undo it; only `ReopenAsync` does. A Presented article stays editable: that's how a mistake is fixed before a
[correction](distribution.md#corrections-after-a-send).

## Readiness checks

`ArticleChecks.For(article, companyCeiling)` is pure, and the same list shows in the editor's preview, the brief's
running order and the edition check. A blocking check stops Mark ready on the article and Mark ready on a brief that
holds it (`BriefService.MarkReadyAsync`). In the editor, checked on what's on screen, it disables *Save and mark ready*
and says why beside it (`ArticleChecks.NotReady`: *It isn't ready yet: Add the bottom line (BLUF).*), so the button
never saves and then refuses; the service refuses with the same words.

| Check | Blocking |
|---|---|
| Add the bottom line (BLUF). | Yes |
| Add at least one bullet. | Yes |
| A threat needs a priority. | Yes |
| No confidence set (a P1 or P2 threat). Fix: a Low, Moderate or High button, which sets it. | No |
| A threat should say what to do (recommended actions). | No |
| Add a scorecard tag. | No |
| Say where it came from (source or link). | No |
| N screenshots have no caption. | No |
| Why it matters is TLP:X and will reach the company-wide edition (`WhyReachesCompany`, threats only). Fix: mark it AMBER, offered when AMBER is above the company-wide ceiling. | No |

## Confidence

How sure we are of the assessment, so a leadership reader can tell a single-source rumor from vendor-confirmed
exploitation (epic 02). Owner decision: ICD 203's three words, Low, Moderate and High (`Confidence`,
`src/Tide.Domain/Enums/Confidence.cs`), not the Admiralty letter and number pair. An administrator can rename the three
and edit what each means on Organization settings (`ConfidenceLabels`, see
[Administration](administration.md#confidence-levels)); every place below shows the words in force, and this page says
Low, Moderate and High for the defaults.

- **Setting it.** The *Confidence* list (Not set, Low, Moderate, High) in the Assessment card's first row, beside
  priority and the article's TLP. Once a level is set, a *Confidence based on* line shows under the row ("Vendor advisory
  plus two reports of exploitation"), with a TLP picker of its own; a line already written stays shown even if the level
  is cleared, so it's never hidden while it would still go out. Under the row, what the chosen level means, in the
  organization's words (each option's tooltip says it too). Both save with the article
  (`ArticleService.SaveAsync`, `WriteArticles`), under the usual stale-save rule: a colleague's save meanwhile is
  refused, not written over. The history lists them as *Confidence*, *Confidence based on* and *Based on marking*,
  the level by its name (Low, Moderate, High) whatever its label.
- **Optional.** An article saves without one. A P1 or P2 threat with none is warned about (below), never blocked.
- **The "based on" line's marking** counts like any other part's (`Article.Effective`): it starts at the article's,
  raising the article's TLP pulls it up, a marking change waits for an explicit Save, and an edition whose ceiling is
  below it leaves the line out and counts it as a withheld part. The level itself counts at the article's TLP, so it
  goes wherever the article goes.
- **The suggestion.** While no confidence is set, the list names one: it reads *Not set (suggested: High)*, the
  suggested level reads *High: suggested, 2 sources, best A*, and the list's tooltip gives the same
  (`ArticleService.SuggestConfidenceAsync`). It reads the reliability grade of every feed the
  article was promoted or attached from (each feed once), takes the best, and maps it through the administrator's
  table on Sources (`Intake:ConfidenceByGrade`, `ConfidenceTable`; by default A High, B and C Moderate, D, E and F Low).
  An article from no feed has no suggestion. It's only ever a suggestion: nothing is saved until the analyst picks, and
  it never replaces a value that's set.
- **The readiness check.** *No confidence set* on a P1 or P2 threat, with a Low, Moderate and High button: in the
  editor's preview they set the form (unsaved, like any edit); in the running order they save at once
  (`ArticleService.SetConfidenceAsync`, checked against the copy the page showed, only ever filling an empty value).
- **Where readers see it.** "Confidence: High" under the bottom line on the slide, in both editions' emails, the
  SharePoint copy, the previews and the API (`ApiArticle.Confidence`), with the "based on" line where its marking
  allows. A STIX report carries `confidence` (Low 15, Moderate 50, High 85, by level whatever the labels say); it never
  carries the "based on" line. The API gives the level's name (`Low`, `Moderate`, `High`), not the label.
- **The monthly report** counts the period's articles by confidence: see
  [Metrics and trends](metrics-and-trends.md#confidence-in-the-report).

## Screenshots

Paste anywhere on the page (Ctrl+V) or drop files (`wwwroot/js/paste-drop.js` hands them to a hidden `InputFile`).
`ScreenshotService.AddAsync`:

1. refuses more than 10 on the article (counted again in the transaction that adds them, so two uploads at once can't
   pass it), and anything that isn't a PNG, JPEG, GIF or WebP by its bytes
   (`ImageSniffer.RasterContentType`), or over `Files:MaxImageMB`;
2. writes each file to the on-disk store (`DiskFileStore`, under `Files:RootPath`, outside the web root) with its SHA-256
   in `StoredFile`;
3. adds an `ArticleScreenshot` at the end of the order, marked AMBER or the article's TLP when that's higher
   (`ArticleScreenshot.NewFloor`; owner decision 2026-11-11). Lowering it is a marking change, held for an explicit
   Save;
4. stamps `Article.ScreenshotsChangedAtUtc`, before the save, so a failed save leaves an approval out of date rather
   than one standing that shouldn't.

Stepping to another article doesn't wait for an upload or stop it: the images are saved on the article they were pasted
into, marked from its TLP, and the toast names it with a link back. Several uploads can run at once, on one article or
more: every file of a paste is started together (`BrowserFiles.ReadAllAsync`), because the browser's input forgets a
file not yet started when others are picked. *Uploading…* stays until the article's last one ends.

A failure deletes the files already written. Captions and per-screenshot TLP are saved with the form. Removing a
screenshot deletes its row, its `StoredFile` and the file. A frozen send keeps its own copy, so the archive is
unaffected (ADR [0007](../decisions/0007-frozen-sends-and-cid-email.md)). The inline image endpoint
(`/files/{id}/inline`) sniffs the bytes again before serving; who may fetch what is on
[architecture/security.md](../architecture/security.md).

## Indicators, CVEs and the indicator finder

Indicators are typed (`IndicatorType`: IP address, domain, URL, file hash, email address and others), stored live and
canonical (`IocObservable.Normalize`), and shown defanged. The **indicator finder** (`IndicatorAdd` component,
`ArticleService.Suggest`, `Indicators/IocExtractor`) takes pasted text (an article, a vendor's IOC appendix) and lists
candidate URLs, IP addresses, hashes, email addresses, domains and CVE ids, defanged or not, that the article doesn't
already carry. The analyst ticks the ones to keep. It leans towards finding things: a domain is kept when it was defanged
in the text, or when it ends in a common top-level domain and has a lower-case letter, so "ASP.NET" and "U.S." stay
prose. One extraction returns at most 500.

The team edition lists each article's indicators. They can be exported as STIX or CSV; see
[search-exports-and-adversaries.md](search-exports-and-adversaries.md).

## Draft from the sources (AI)

Optional, and off until an administrator sets up a provider (`Ai:Provider`: Azure OpenAI, or an OpenAI-compatible
model on a server of our own). ADR
[0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md) is the decision; the settings are on
[operations/configuration.md](../operations/configuration.md) and the provider on
[operations/integrations.md](../operations/integrations.md).

```mermaid
flowchart TD
    Start["Draft from the sources"] --> Status["AssistService.StatusAsync<br/>input TLP vs Ai:MaxTlp"]
    Status -->|"above the limit"| Blocked["Nothing is sent<br/>the editor says why"]
    Status -->|"within the limit"| Text{"Text to draft from"}
    Text -->|"kept from triage"| Kept["KeptTextAsync"]
    Text -->|"Fetch the article"| Fetch["FetchAsync<br/>IOutboundHttp and ArticleText"]
    Text -->|"pasted"| Pasted["Pasted text"]
    Fetch -->|"unreadable, source Open,<br/>TLP:CLEAR, grounding on"| Ground["Provider web search"]
    Kept --> Prep
    Fetch --> Prep
    Pasted --> Prep
    Ground --> Prep
    Prep["PrepareAsync<br/>up to 8 sources, strictest feed TLP,<br/>CVE records, our notes if AMBER allowed"] --> Ask{"Provider set up?"}
    Ask -->|"yes"| Draft["DraftAsync"]
    Ask -->|"no"| Copy["PromptAsync, copy a prompt<br/>FromPastedAsync, paste its answer"]
    Draft --> Checks["DraftChecks.Check"]
    Copy --> Checks
    Checks --> Stored["AiDraft row<br/>provider, model, prompt version, input hash"]
    Stored --> Accept["Analyst accepts or rejects<br/>each suggestion, RecordAsync counts"]
```

**The text.** `AssistService.KeptTextAsync` offers the text read in triage for the article's own link. **Fetch the
article** (`FetchAsync`) reads the page through intake's guarded client, and `ArticleText.ExtractAsync` finds the body:
the source's selector, the text the page publishes for search engines, its article markup, or reader-mode scoring. A
source set to Never isn't fetched. When that fails, and the source is marked Open, the article is TLP:CLEAR and
`Ai:WebGrounding` is on, the provider's web search may look it up.

**Several reports.** An article promoted from a group lists its other reports (`OtherSourcesAsync`), with text read in
triage where it's kept. Fetch it, Fetch all (one at a time) or Add another report fill the rest. Every report with text
is a numbered source, each cut to a fair share, at most 8 (`AssistService.MaxSources`).

**Moving on while it works.** A fetch or a draft can take many seconds. One that comes back after the editor has moved to
another article is dropped: it's never shown, or offered, as the next article's, whose buttons don't wait for it. A
draft dropped this way was still sent, so its `AiDraft` row is kept.

**The TLP limit.** Nothing above `Ai:MaxTlp` (GREEN by default) is sent. The input's marking is the highest of the
article's TLP, the source's default TLP, and the default TLP of every feed a source text came from; one AMBER report
keeps the whole draft at AMBER. Our notes on what we run (Our stack) are AMBER, so they go only when the limit allows
AMBER; the "based on" line says when they stayed behind.

**Which provider.** With more than one provider set up, the pane says which one the draft goes to and at what TLP
("Sent to gpu01 (on our network) at AMBER"), and the draft says it again. The preferred provider answers unless its own
ceiling is below the draft's TLP; then another that can take it answers, and when none can, the pane says so and
offers only *Copy a prompt* ([configuration.md](../operations/configuration.md#ai-drafting)).

**The text's TLP.** Once the article-text box has text, a picker (*The text's TLP*, the shared `TlpSelect`) says what
that text really is. It starts at the article's TLP (with its feed's), or at the highest TLP marking written in the text
when that's higher (`AssistService.TextFloor`), and offers nothing below that: the analyst can raise it for unmarked
text from a sensitive source, never lower it. The pick goes with the text (`DraftSource.Tlp`), and `PrepareAsync`
checks it again, so a hand-made request can't send it lower either. It raises the draft's input TLP, which is recorded
on the `AiDraft`; above the limit the draft, the copied prompt and a pasted answer are all refused ("You picked
TLP:AMBER for this text, above the GREEN ceiling, so nothing is sent."; RED is never sent). Emptying the box, or fetching
the article again, forgets the pick; once raised, the picker says what it was raised from.

**The checks** (`DraftChecks.Check`, before the analyst sees anything):

- text trimmed and cut to the editor's limits, Markdown links reduced to their text;
- techniques must be in the ATT&CK catalog (a retired one becomes its replacement);
- tags must be configured ones;
- indicators normalised and marked by whether they're in the source text;
- "why it matters" kept only when our notes went;
- each bullet keeps only the source numbers that exist; its quote is looked for in the sources it cites; one that cites
  nothing or misquotes is flagged and offered only as Add anyway;
- facts the sources disagree on are listed instead of settled;
- what the article already has isn't offered again;
- an answer that isn't the JSON asked for is refused. A pasted one that isn't valid JSON (`AnswerJson`) says, under the
  box, the line and column where it breaks and why, shows that line with the spot marked, and offers *Show where*,
  which selects and flashes it in the box. When the trouble is something TIDE can put right with certainty, a button
  does it and says what changed, for the analyst to check again: quote marks written raw inside a text (the usual one:
  the tool wrote `"` where it meant `\"`; *Fix the quotes*), line breaks, tabs or backslashes written raw (a Windows
  path such as `C:\temp\x.dll` is escaped whole; *Fix the escaping*), and curly quote marks round a name or text
  (*Straighten the quotes*). More after the object ends (a brace too many, or two answers pasted) is named as such,
  for the analyst to delete. The error, and its fix button, go as soon as the box's text changes or the editor moves
  to another article, so a fix never puts an old answer back over a new one. Comments and trailing commas, which some
  tools add anyway, are let pass. The copied prompt asks for `\"` and `\n` inside strings, and for the JSON alone. Reports'
  *Draft an assessment* and the title slide line's paste box do the same.

The `[1] [3]` citation markers are for the editor only; they never reach the emails. Each suggestion goes into the form
only when accepted, and at least at the TLP the draft was sent at, so text drafted from AMBER material isn't marked
lower: a bullet or "why it matters" takes that marking, and the bottom line and recommended actions, which count at the
article's TLP, raise the article to it (a toast says so). A bullet added when the article already has 30 doesn't go in: a
toast says so, and the suggestion stays to add once a bullet is removed, uncounted. Every draft is an `AiDraft` row: provider (or "Pasted"), model, `DraftPrompt.Version`, a SHA-256 of
what was sent, the input TLP, what it was based on, the suggestions, and counts offered, accepted and rejected. The
source text itself isn't kept.

## We run and Threat actors

Products ("We run", under why it matters) and threat actors (Tags & ATT&CK › Context) use one search picker,
`SearchCombobox`, answered the same way by `StackService` and `AdversaryService`. With nothing typed it offers what the
article's text names, then watched profiles, then what was tagged lately; typing finds a product or profile by any of its
names, best match first and retired ones last; "Add 'X'" makes a new one. How it ranks and paces its searches is on
[search-exports-and-adversaries.md](search-exports-and-adversaries.md#the-tag-pickers).

What matters to the editor: a tag is saved the moment it's picked (`TagArticleAsync`, `UntagArticleAsync`), as its own
row (`ArticleProduct`, `ArticleAdversary`), heard on `ChangeFeed.ArticleTags`, so it **never makes an open editor's save
stale**. A product's **Mention** writes it into the form's why it matters, which the analyst then saves.

**The earlier actors note.** `AdversaryService.ForArticleAsync` splits the old `Article.Actors` text on commas and
semicolons. A name a live profile goes by is offered as a one-click tag; a name already covered by a tag disappears; the
rest shows as "Earlier note" until **Clear** (`ClearEarlierNoteAsync`). No edition, email, slide, export or API field
ever carried that text.

## Reports, stories and similar articles

- **Other reports.** `ArticleLink` rows come from triage (attach, Promote as one) or by hand (`ArticleService.AddLinkAsync`,
  http or https only, refused when the canonical address is already the article's). They count as the article's links
  for triage's past coverage. Removing one (`RemoveLinkAsync`) puts the triage item it came from back in the inbox, so
  it can be attached again.
- **Story.** `StoryService.LinkAsync` sets `Article.StoryId`. A story's page (`/stories/{id}`) is the timeline of its
  articles. Analysts change stories.
- **Similar articles** (folded under the story picker): `RelatedService.ForArticleAsync` lists up to five other articles
  sharing a CVE, a link or the story, with their briefs and open actions, each one click from mentioning an action or
  joining the story. See [search-exports-and-adversaries.md](search-exports-and-adversaries.md#similar-articles).

## Review before send

Review is a second pair of eyes before an article goes out. It's optional unless an administrator requires it
(`Review:Required`, Access & distribution).

```mermaid
stateDiagram-v2
    [*] --> Asked: author asks a colleague
    Asked --> Approved: reviewer approves
    Asked --> ChangesAsked: reviewer asks for changes
    ChangesAsked --> Approved: reviewer approves after changes
    ChangesAsked --> ChangesAsked: author edits, resolves comments
    Asked --> Withdrawn: author or requester takes it back
    Asked --> Withdrawn: a new request replaces it
    Approved --> OutOfDate: content changes after approval
    OutOfDate --> [*]: a new request starts a new review
    ChangesAsked --> [*]: a new request starts a new review
```

Each request is its own `ArticleReview` row; the article's current review is its latest one that wasn't withdrawn
(`ForArticleAsync`). A new request withdraws only a request still `Asked`; a decided review stays as it was, for the
record. `OutOfDate` isn't stored: `ReviewState.OutOfDate` is worked out by comparing the review's `ReviewedVersion` with
`ReviewService.ContentVersion(article)`, a fingerprint of the article's words, markings, bullets, screenshots and
captions, indicators, CVEs and techniques. It's deliberately not `EditVersion`, which moves when the article is merely
marked Ready and doesn't move when a screenshot is added. A review decided before `ReviewedVersion` existed is out of
date once `ScreenshotsChangedAtUtc` is after its decision.

| Step | Who | Code | Rule |
|---|---|---|---|
| Ask | The writer, or any analyst | `ReviewService.AskAsync` | Reviewers are everyone who can write articles but the writer and you, this week's presenter first (`ReviewersAsync`). An author who handed the article on may review it. An earlier open request is withdrawn. Someone else's open request can only be replaced by the writer. |
| See it | The reviewer | Today (`AskedOfMeAsync`), `/articles/{id}/review` | The article as each edition will carry it. Back or Forward to another article's review while one is still loading drops the one it left, so the article shown and the review commented on or decided are always the same article's. |
| Comment | The reviewer and the writer | `CommentAsync` | On a part: title, bottom line, a bullet, why it matters, recommended actions, or general, optionally quoting the words selected. |
| Resolve | The reviewer and the writer | `ResolveAsync` | The writer sees comments in the editor and resolves them. |
| Decide | The reviewer only, and not while it is handed to them | `DecideAsync` | With the checklist: TLP right for every part, every claim sourced, nothing internal in the company-wide edition, the bottom line stands alone. **Approving is refused when the article changed since the reviewer opened it.** |
| Withdraw | The writer, or whoever asked | `WithdrawAsync` | Only an open request. |

**The rule** (`ReviewRule`): Off (default), AMBER and above, Threats, or AMBER or threats. "AMBER and above" looks at the
article's highest marking (`ReviewService.Marking`). While it's on, `ReviewService.RequireApprovedAsync` holds every
way an article can leave: an edition's send, the SharePoint copy, marking the brief distributed, finishing it as not
sent, and a correction whose "now" lines add words. The Send dialog lists the brief's articles without a current
approval (`GapsAsync`) whether or not the rule is on. See [distribution.md](distribution.md#review-holds). Saving the rule from a
page opened before another administrator changed it is refused (`StaleEditException`) rather than written over theirs.

## Handing an article on

An article has an **author**, who started it and keeps the credit (the archive, "By …" in the editor, the reports), and
a **writer**, who has it now (ADR [0031](../decisions/0031-an-article-has-an-author-and-a-writer.md)). They're the same
person until the article is handed on.

- **Hand to…** in the editor's head, while the article is a Draft or Ready, for anyone who may edit it: pick a colleague
  who can write articles (or yourself, to take it over) and add a note if you like (300 characters). The editor's line
  under the title then reads "By Pat · Sam is writing it now". `Ctrl+K` offers it as *Hand this draft to…* whenever
  the head does, opening the same dialog.
- It's saved by `ArticleHandoffService.HandToAsync` as the article's own save, so it's audited and the History reads
  "Handed from Pat to Sam" with the note. It leaves the edit version alone: an editor open on the article can still
  save. It's refused when someone else handed it on after the page was read.
- The new writer sees it first on Today's **Drafts in progress**, marked *Handed to you* with the note, and is told by a
  toast if Today is open. They're emailed too (`article-handoff`, marked with the article's TLP; an article above the
  team edition's ceiling isn't named, nor is the note), unless they turned *Articles handed to you* off in My notifications.
- "Mine" means the writer: the brief picker's *Only mine*, Today's drafts and the Articles list's **Mine** list the
  articles you're writing now. The Articles list's **By …** still goes by the author.
- Editing rights don't change: any analyst can still edit any article. **Reviews go by the writer**: whoever is
  writing it can't review it and takes the author's part in its review; an author who handed it on may review it.
- Taking a draft over (handing it to yourself) needs no waiting period. A presented article isn't handed on.

## History

Analysts can open **History** on an article (`HistoryService`, `WriteArticles` only, since the log holds every field at
every marking): who changed which field, and when, read from the audit log by the article's key and its tag, technique
and CVE link rows, 50 rows at a time. Edit versions, stamps and user ids are left out as noise. In the editor it's the
**History** button at the end of the save bar, and the list opens below the bar (`HistoryPanel`, `Compact`). See
[architecture/backend.md](../architecture/backend.md).

## Deleting an article

The save bar's *Delete draft* (*Delete article* on a ready one) deletes a Draft or Ready article that isn't part of the
record. When it is, the button is disabled and says why beside it (`ArticleService.KeptAsync`). An article is kept when:

- it was presented;
- it was on a brief that was presented or sent (one edition is enough, and so is a send under way or whose outcome isn't
  known);
- it was ticked off as discussed at a meeting;
- it was sent as a flash (a test copy doesn't count);
- a meeting note was taken on it;
- an action was raised from it, a deleted one included.

An article on other briefs comes off them in the same save (each running order closes up), and the confirmation names their
days. If it was put on another brief meanwhile, `ArticleService.DeleteAsync` refuses and names that day. A triage item
promoted into it goes back to New. The checks and the delete are one serializable transaction, and hold the lock a flash is
frozen under, so a send, a note, a tick or an action saved at the same moment either keeps the article or finds it gone. Its screenshot files are deleted after the save.

## Permissions

| Activity | Needs | Checked in |
|---|---|---|
| Open an article, read it, see related work and reviews | `ReadTeamEdition` | `ArticleEdit.razor` policy; `ArticleService.RequireRead`; `RelatedService` |
| Create, save, mark ready, delete, add screenshots, indicators, tags, reports, stories | `WriteArticles` | `ArticleService.RequireWrite`; `ScreenshotService`; `StackService`; `AdversaryService`; `StoryService` |
| Draft with AI, fetch the article, copy a prompt | `WriteArticles` | `AssistService.RequireWrite` |
| Ask for, comment on, decide a review; open the review page | `WriteArticles`, and for comments and decisions being the reviewer or the writer | `ReviewService`; `ReviewPage.razor` policy |
| Set the review rule | `Administer` | `ReviewService.SaveRuleAsync` |
| See History | `WriteArticles` | `HistoryService` |
| Hand an article on (Draft or Ready), to someone who can write articles | `WriteArticles` | `ArticleHandoffService` |

A Viewer and an Action owner read articles at every marking inside TIDE, as analysts do; see
[architecture/security.md](../architecture/security.md).

## Edge cases and the guards that handle them

| Situation | Guard |
|---|---|
| Two analysts save the same article | `EditVersion` check in `SaveAsync` plus the EF concurrency token; the second gets `StaleEditException`. |
| A colleague saves while you have unsaved edits | `ChangedElsewhere` banner; your edits are kept; your save is refused until you reload. |
| Marking ready just after a colleague's save | `SetStatusAsync` returns before and after versions; the editor keeps the old one when it has unsaved edits. |
| Typing during a save | Edits that didn't reach the save stay marked unsaved. |
| A Ready article loses its bottom line | The save moves it back to Draft. |
| A triage attach adds a CVE under an open editor | The attach bumps `EditVersion`; the editor is told. |
| A screenshot added after approval | `ContentVersion` includes screenshots; the approval is out of date. |
| A reviewer approves words they haven't seen | `DecideAsync` compares the version read with the current one and refuses. |
| A retired scorecard tag or ATT&CK technique | Refused on save, naming the replacement for a technique. |
| AI input above the limit | `AssistService.Status` blocks; nothing is sent. |
| A draft citing a source that doesn't say it | `DraftChecks` flags the bullet; Add anyway only. |
| A web page planting a link in the brief | Every Markdown link in a suggestion (inline, by reference, `<https://…>`, an image) is reduced to its text (`MarkdownService.WithoutLinks`); Markdig renders with raw HTML off and no autolinks. |
| Deleting an article that a brief just took | The delete sees it and refuses, naming the brief's day. |
| Deleting an article as its brief is presented or sent, or as it's flashed | Whichever is saved first stands: the article is kept, or the other finds it gone (`SerializedAsync`, `DistributionService.Flashing`). |

## Where it lives in code

| Concern | Code |
|---|---|
| Entities | `src/Tide.Domain/Entities/Article.cs`, `Review.cs`, `Assist.cs` (`AiDraft`) |
| Status and enums | `src/Tide.Domain/Enums/AppEnums.cs` (`ArticleStatus`, `Classification`, `Priority`, `IndicatorType`) |
| Create, save, status, delete, links | `src/Tide.Application/Articles/ArticleService.cs` |
| The form and readiness checks | `src/Tide.Application/Articles/ArticleForm.cs` (`ArticleForm`, `ArticleChecks`, `ArticleFix`) |
| Screenshots and the inline image endpoint | `src/Tide.Application/Files/ScreenshotService.cs`; `src/Tide.Web/Program.cs` (`/files/{id}/inline`) |
| Indicator finder | `src/Tide.Application/Indicators/IocExtractor.cs`; `src/Tide.Domain/Observables/IocObservable.cs` |
| AI drafting | `src/Tide.Application/Assist/AssistService.cs`, `DraftPrompt.cs`, `DraftChecks.cs`, `ArticleText.cs`, `IThreatIntelAssistant.cs` (`AiOptions`) |
| We run, Threat actors | `src/Tide.Application/Stack/StackService.cs`; `src/Tide.Application/Adversaries/AdversaryService.cs` |
| Similar articles | `src/Tide.Application/Search/RelatedService.cs` |
| Stories | `src/Tide.Application/Intake/StoryService.cs` |
| Review | `src/Tide.Application/Reviews/ReviewService.cs` |
| History | `src/Tide.Application/History/HistoryService.cs` |
| Pages and components | `src/Tide.Web/Components/Pages/ArticleEdit.razor`, `Articles.razor`, `ReviewPage.razor`; `src/Tide.Web/Components/Shared/ArticleEditorPanel.razor`, `ReaderPreview.razor`, `DraftAssist.razor`, `IndicatorAdd.razor`, `ReviewCard.razor` |
