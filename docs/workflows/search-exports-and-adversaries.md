# Search, exports, stories, adversaries, coverage and Our stack

The team's intelligence memory: finding anything already written (search and indicator lookup, the editor's Similar
articles), getting indicators out (STIX 2.1 and CSV), threading articles into stories, adversary profiles and the
ATT&CK import, detection coverage against the SOC's rules, and Our stack, the products the organization runs. It's for
developers and for analysts who want to know exactly what matches and what leaves.

**Contents**
- [Search and indicator lookup](#search-and-indicator-lookup)
- [Similar articles](#similar-articles)
- [Indicator exports](#indicator-exports)
- [Threat stories](#threat-stories)
- [Adversary profiles](#adversary-profiles)
- [Detection coverage](#detection-coverage)
- [Our stack](#our-stack)
- [The tag pickers](#the-tag-pickers)
- [Permissions](#permissions)
- [Edge cases](#edge-cases)
- [Where it lives in code](#where-it-lives-in-code)

Decisions: [ADR 0011](../decisions/0011-search-with-portable-like-queries.md) (search uses portable LIKE queries),
[ADR 0012](../decisions/0012-exports-carry-tlp-and-stable-ids.md) (exports carry TLP and stable ids),
[ADR 0017](../decisions/0017-detection-rules-are-referenced-and-tagged.md) (detection rules are referenced and tagged).
How editions cut by TLP is in [editions-and-tlp.md](../architecture/editions-and-tlp.md).

## Search and indicator lookup

One box at the top of every page (`TopSearch.razor`) opens `/search?q=`. Search is open to the team edition and shows
every TLP, as the article pages do; Readers have the published archive's own filter instead.

**Saved searches.** Under the box, *Save view* keeps the search shown (`q`) under a name, as Actions keeps its views
(`SavedViewPills`, `SavedViewPage.Search`): a pill each that runs it again, marked while it's the search shown, with a
⋮ menu to rename, move or delete it. Up to 12 a person, their own. Before a search there's nothing to keep.

**How a query matches** (`SearchService.SearchAsync`, `SearchText`):

1. The query is split into terms (`SearchText.Terms`): words or "quoted phrases", at least two characters each, without
   repeats. A lone digit is kept as the number of one of the first nine actions, and then only actions are searched. A query
   left with no terms (only one-letter words) searches nothing, and the page says words need two characters or more.
2. Every term must match one of an entity's fields. Matching is `LIKE '%term%'` with `%`, `_`, `[` and `\` escaped, so
   it runs the same on SQLite and SQL Server with no full-text index to install
   ([ADR 0011](../decisions/0011-search-with-portable-like-queries.md)).
3. A network indicator is looked for both live and defanged (`SearchText.Forms`): `evil[.]com` finds `evil.com` and the
   other way round.
4. A term of four characters or more that names ATT&CK techniques ("phishing", "T1566") also finds articles tagged with
   any of them (`AttackCatalog.Matches`), and one that names an adversary profile or alias finds articles tagged with it.

| Hits | Fields searched | Order |
|---|---|---|
| Articles | title, bottom line, why it matters, recommended actions, the earlier actors note, sectors, source name, bullets, indicators and their notes, CVEs, technique ids, screenshot captions | title matches first, among the newest 1,000 matches |
| Actions | title, description, outcome note, ticket, assignee, comments; `A-12` or `12` by number | open first, then newest |
| Stories | name, summary | by status, then newest |

Each kind is paged 50 at a time (`SearchPages`), up to 1,000 deep. The page of each kind is in the address (`articles`, `actions`, `stories`,
left out on page 1), so Back from a hit, a reload or a copied link opens the search on the same pages; a page past the
end reads the last one. Each kind's heading counts its hits ("51–100 of
132"). Articles are counted only as far as the pages go: matching them scans every article, so the search reads the
newest 1,001 matches once and counts those, and past 1,000 the heading reads "1–50 of 1,000+" with *The pages go to the
first 1,000; add a word to find the rest.* (`HitList.AtLeast`). Actions and stories are counted in full. Each hit has a snippet with the matches marked
(`SearchText.Snippet`, `Mark`); an indicator in a snippet is shown defanged, so a snippet never carries a live link.

**Lookup.** When the whole query is one indicator (`IocObservable.DetectType`) or one CVE, the page also shows a
lookup above the hits:

| Query | The lookup shows |
|---|---|
| An IP, domain, URL, hash or email address (defanged or not) | every article carrying it (exact, case-insensitive, on the stored live value in its type family; a domain is also looked for as a host and a file name as a process, as those are never detected) and when it was briefed; indicators on the same host (`SearchText.HostOf`: subdomains, URLs and email addresses on the domain, a URL's domain); the actions raised from those articles, or carrying the indicator themselves (`ActionIndicator`), with how their hunts went; the hunt query from `HuntQueryBuilder` |
| A CVE | its `CveRecord` set out in full once NVD has answered (`CveFacts`: affected product, CVSS and vector, EPSS and percentile, KEV dates and ransomware use, CISA's SSVC exploitation, NVD's publish date), **We run** for the Our stack products in use that the record's vendor and product name (`CveLookup.WeRun`, matched as Triage matches a title), the newest `SearchService.MaxTriageShown` (5) new items in Triage naming it for someone who triages (`CveLookup.InTriage`, each opening Triage at that item), the articles about it (newest first), and the actions raised from them; with no NVD data yet, **Look up now** for an analyst ([CVE enrichment](intake-and-triage.md#cve-enrichment)). Only stored records are read: the page calls no outside service |

The lookup is of the whole value, up to the 2,000 characters an indicator is kept with (`SearchText.OnlyTerm`), while the
word search under it looks for a term's first 200 (`SearchText.MaxTermLength`). A longer value gets no lookup.

Both lookups open with one line (`LookupSummary`): how many articles the value is on, the last brief any of them
was on, how many of the actions are open, and for an indicator how the hunts went. For someone who triages, a CVE's
line also counts the new items in Triage's inbox that name it ("Not on any article yet · no action raised · 1 new in
triage", linked to Triage's search for the id, which lists the same items). "Not seen before" is said only to someone who triages, and only when no article has the
value, no action was raised and nothing new in Triage names it; anyone else reads "Not on any article yet", since
Triage may have it. "Briefed" counts only a brief that was presented or sent
(`Lookups.BriefsAsync`); an article on a brief that hasn't been reads "on today's brief, not presented yet" or "on
the brief for Mon Nov 9, not presented yet", and one on no brief "not on a brief yet". "Today's brief" is the one
the editor's *Add to today's brief* adds to (`OrgClock.CurrentBriefDate`: Monday's on a weekend), and a day in another
year carries its year ("briefed Tue Sep 16, 2025"). A CVE's line states no hunt
result, because a hunt searches for indicators; the sweeps and hunts on its articles are named under it
(`CveLookup.Sweeps`). The answer stays in the page: the first line, the articles (a table of the article, which
value matched, when it was briefed and when it was written), *Actions raised* and *Seen with*. What you'd do with it is
in the context rail, "Do something with it": the hunt query, who is sweeping for it, and the export. A word search has
no rail. In detail:

- **Who is sweeping** (`IndicatorLookup.Sweeping`, in the rail): the open IOC sweeps and threat hunts raised from an
  article that carries the indicator, or carrying it themselves, each with its team, holder, status and hunt result,
  and *Open A-n*; "Nobody has swept for it yet" when there are none. *Take it* shows only to someone who may work that
  team's actions, and goes through `ActionService.TakeAsync`, which checks permission and staleness
  and records history.
- **Seen with** (`SeenWith`): the other indicators, CVEs, techniques and stories on the articles that carry the value
  (the newest 50 are read), the most shared first, at most 12 of each. Each is a link that looks that value up; a
  story opens its page. It costs one query each for indicators, CVEs and techniques, whatever the number of articles.
- **Each article once.** The page asks with `SearchPages.LookupOnce`, so the article hits leave out the articles the
  lookup lists and count only the rest ("Also mentioned in"). Other callers (the Go to palette) get every hit.
- **The hunt query** (in the rail, with XQL, KQL and Falcon) is built with the results, in memory
  (`HuntQueryBuilder.BuildAsync`), in the person's
  `hunt.dialect` preference (`UserPreferenceService`; the first dialect until they choose one on this page).
  Building it writes no `HuntQuery`, no action event and no preference; only changing the language saves the
  preference. Every value goes in as a quoted string literal (`QueryDialects.Quote`). When the dialect has no
  template for the value's kind (`HuntQueryBuilder.SearchesNothing`), the page says the language can't search for
  it and Copy is disabled. Copy puts the query on the clipboard as plain text with LF line breaks (`clipboard.js`).
  *Include what it travels with* adds the indicators on the same articles (what *Seen with* lists). Long lines wrap on
  screen; the copied text is exact.
- **Export** (in the rail): STIX 2.1 or CSV of the lookup's own articles (those carrying the value, or about the CVE;
  not those reached only through a related host), up to the TLP you choose. It's `ExportScope.Lookup` on the existing
  `/exports/{scope}/{key}` endpoint, with its rules unchanged: team edition only, articles above the ceiling left out
  whole, each STIX object marked with its article's TLP, and exports above GREEN audited (see
  [indicator exports](#indicator-exports)).

The lookup shows what the page shows: every TLP, to the team edition only (`ReadTeamEdition`), as the article pages
do. Nobody below it gets the summary, "Seen with" or the query.

```mermaid
sequenceDiagram
    actor U as Analyst
    participant P as Search page
    participant S as SearchService
    participant DB as AppDbContext
    participant H as HuntQueryBuilder
    U->>P: paste hxxps://evil[.]com/x
    P->>S: SearchAsync(query)
    S->>S: Terms, then one term: CVE or indicator?
    S->>DB: sightings by type family, same-host indicators
    S->>DB: actions on those articles, with hunt results
    S->>DB: articles, actions and stories by LIKE over every form
    S-->>P: lookup and paged hits
    P->>H: build a query for the indicator
    H-->>P: query text
    P-->>U: lookup, hits with marked snippets, a hunt query
```

![Indicator lookup](../screenshots/search-lookup.png)

**Go to** (`Ctrl+K`, `CommandPalette.razor`) is separate: it jumps to a page, starts an article or action, or opens one
by title or number. It lists an action it found only for someone who may read actions (`ReadActions`), as the search
page links them (`PaletteEntries.FromSearch`). It also runs the page's own commands (`PaletteCommands`; see
[screens](../product/screens.md)), and `>` lists only those. `?` lists the page's keyboard shortcuts.

## Similar articles

The article editor's Similar articles (folded under the threat story, `RelatedPanel.razor`) asks
`RelatedService.ForArticleAsync`. It lists other articles that share a CVE, a link (the source or another report,
compared as stored and canonical) or the story, newest first and at most five. With more, it says how many in all
and links a search for one shared CVE (or the story's name), worded as what it searches for ("Search for
CVE-2026-0101"), since that search needn't find every related article. Each shows why it's related, when it was last
briefed (as Search's lookup says it: only a brief that was presented or sent; one it's only planned for reads "Not
briefed yet"), its story, and its open actions with how late they are. It reuses Search's
queries (`Search/Lookups`). "Mention" puts an action's number and "(open)" into "why it matters", and only when that
part is TLP:AMBER or higher, since action status is internal. Open to the team edition, like Search.

## Indicator exports

The indicators of an article, a day's brief (in running order) or a story download as STIX 2.1 or CSV
(`ExportIndicators.razor` on the article editor, the brief page and a story's page). The user picks the highest TLP to
include.

`GET /exports/{article|brief|story|lookup}/{key}?format=stix|csv&tlp=` (the key is the article's or story's id, the
brief's `yyyy-MM-dd`, or a lookup's search as base64url, or, for an indicator too long for one segment of an address
(IIS refuses one over 260 characters), its type and its value's hash, `Url~{ValueKey}`; `tlp` is required, and the Export panel starts it at CLEAR;
no `format` is STIX, and another than stix or csv is refused):

1. `ExportService.GatherAsync` loads the articles with their indicators, CVEs and techniques and leaves out every article
   whose TLP is above the ceiling, whole, as the editions do.
2. **STIX** (`Stix.Write`): a bundle with an `identity` for the team, a `report` per article (`report--{article id}`),
   and the `indicator`, `vulnerability` and `attack-pattern` objects the reports point at. Each object carries the
   OASIS TLP 2.0 marking-definition id of its article; an object on several articles takes the highest. Those objects'
   ids are UUIDv5s (`Stix.Uuid5`, in the STIX namespace) of `type|value|tlp`: the value is the indicator's STIX
   pattern, the CVE id or the technique id, and the TLP is the object's marking in this export (`clear`, `green`,
   `amber`, `amber-strict`, `red`). The same indicator at the same TLP has the same id in every export, so a platform
   merges re-imports; at a different TLP it has a different id, so a platform never holds two versions of one object
   that disagree about how it may be shared. An indicator kind STIX has no clean observable for (a host name, a process, a hash of no
   known length, "other") goes in the CSV only.
3. **CSV** (`IndicatorCsv.Write`): a row per indicator per article: `type, value, defanged, note, tlp, article,
   article_url, source_url, written_utc, briefed, cves, techniques`, cells that a spreadsheet would read as a formula
   neutralised (`Csv.Cell`).

The file is named `tide-{article-slug|brief-date|story-slug}-{tlp}.stix.json` or `.csv`. Like every export endpoint it
needs `ReadTeamEdition`, is rate-limited and is sent `private, no-store` (`ExportEndpoints.AsExport`). Detection rule
names and counts never appear in an export.

![Export indicators](../screenshots/export-indicators.png)

## Threat stories

A `Story` threads articles across days: a campaign, a vulnerability being exploited, an actor followed over weeks.
Articles point at it (`Article.StoryId`). `StoryService`:

- **Stories list** (`/stories`): each story's status (Active, Monitoring, Closed), article count and last article.
- **A story's page** (`/stories/{id}`): the timeline of its articles oldest first, the CVEs, actors and techniques they
  add up to, when each was briefed, the actions, and the export. It updates in place when a colleague links an article
  to the story or takes one off, saves one of its articles, changes their CVEs, techniques or threat actors, or edits
  the story (the `story:{id}` topic, and each of its articles' `article-summary:` topic); a change to its articles'
  bullets, screenshots, indicators or links, which it doesn't show, or to any other article is silent, with no toast
  and no re-read. An open Edit form keeps what's typed
  ([collaboration.md](../architecture/collaboration.md#changefeed-and-its-topics)).
- **Joining.** The editor's story picker offers at most eight: with nothing typed, the open stories that had an
  article most recently; with words, every story whose name holds them, open ones first (`StoryService` pick list).
  Similar articles suggests the story of a related article.
- **Adding from the story** (`StoryArticleService`, analysts only). *New article on this story* creates a draft
  (`ArticleService.CreateAsync`), links it (`StoryService.LinkAsync`), saves the prefill through the editor's own save
  (`ArticleService.SaveAsync`) and tags its products (`StackService.TagArticleAsync`), so every step is checked and
  audited as it is elsewhere. The prefill is the CVEs, live scorecard tags and products in use named by the story's
  articles **at or below the new article's TLP**; what only a more restricted article names is never copied, so the
  draft can't carry more than its own marking allows. Threat actors and techniques aren't copied. *Add an existing
  article* lists, at most eight at a time, articles not on the story (an article on another story moves) and links
  the one picked.
- **Deleting** a story is allowed only with no articles (one with articles is closed instead). Linking and deleting
  run in a serializable transaction, so an article linked as its story is deleted is refused rather than silently
  unlinked.
- A hunt can be generated from every article in the story
  ([actions-and-hunting.md](actions-and-hunting.md#hunt-queries)).

## Adversary profiles

Intelligence › Adversaries (`/adversaries`) keeps one profile per threat actor or campaign under every name it goes
by (`Adversary`: name, kind, aliases separated by semicolons, MITRE id `G1234` or `C1234`, motivation, sectors, notes in
Markdown kept internal, watched, retired, merged into).

**A profile's page** (`AdversaryService.GetAsync`):

- a timeline of the articles tagged with it **or naming it** (in the title, the earlier actors note or the start of the
  bottom line, as whole words), with their actions and indicators, and how many briefs it was in this quarter;
- the ATT&CK techniques across those articles, each with how many show it (×2) and darker where more do, downloadable as an ATT&CK Navigator
  layer scored by count (`GET /adversaries/{id}/navigator.json`, `NavigatorLayerAsync`). With detection rules imported,
  each technique is also coloured by whether a current, enabled rule is tagged with it;
- the articles that name it but aren't tagged, for an analyst to check and tag (`LinkAsync`). Nothing is linked
  automatically.

**The context rail.** On the list (`/adversaries`) a row is selected as on Our stack (a click, `J` and `K` or the
arrows, `?row=`, `Enter` to open the profile; `DataTable.OnView` keeps the selection on what the table draws as it
filters, sorts and pages). Back from a profile, the list has the filter and sort it had, with that profile selected.
The rail is "About {name}": its badges (Watched, Retired or Merged, the MITRE id); *Open profile*, and *Watch* or *Stop watching* for analysts on a profile that isn't retired; kind, motivation and sectors;
*Lately*, the three newest articles with their dates, then "+N more" and "N named but not tagged"; *Open actions*, up
to three; *Top techniques*, up to five ("T1190 ×3"); and *We run*. On a profile's page the header's facts and buttons
move to the rail: *Facts* (kind, MITRE id, motivation, sectors, "N briefs this quarter · last reported …", merged
into), *Do* (Watch, the Navigator layer, Retire or Bring back), *To link* for analysts (the untagged articles that name
it, and a link to the timeline where *Tag the N* is), *We run* and, for analysts once detection rules are imported,
*Hunting* ("N of M techniques in its articles have an enabled detection rule tagged", linked to Coverage). The page
keeps the timeline, the actions, the techniques and About it; beside the docked rail up to about 1760px it's one
column.

- **Same reads.** Both rails take their data from `AdversaryService.GetAsync`, the profile page's own query, so they list
  the same articles and actions to the same people. The notes are AMBER and stay in About it; neither rail shows them.
- **We run** is worked out from the profile's articles (`StackService.RunByArticlesAsync`): a product counts when one of
  them is tagged with it or names it in its title or at the start of its bottom line, through `StackNames` as Our
  stack's list matches. Retired products are left out. Profiles aren't linked to products, so it says only what the
  articles say.
- **No new save paths.** Watch and Retire call `SetWatchedAsync` and `SetRetiredAsync`, with the page's permission rules,
  and are audited.

**Changing profiles** (analysts, `WriteArticles`): save (a name no other live profile uses), add by name from the
picker (`AddByNameAsync`), watch (triage marks items naming a watched profile), retire or bring back, and merge one into
another (`MergeAsync`: its tags move, its name and aliases become the other's aliases, and it's retired pointing at
it). When there are more names than a profile holds (40, or 1,000 characters), the merged profile's own name is kept
first, then the other's aliases, then the merged one's, and the page says which were left out. A merged profile brought
back takes the names and the MITRE id the merge gave off the profile it was merged into (and any that one was merged into
since), so two live profiles don't go by them and a MITRE import updates the right one. A name or id that profile had
before the merge (separate groups can share an alias), or that another profile merged into it has too, stays on it
(`MergeGaveNames`, `MergeGaveMitreId`; a merge from before they were kept gives back all its names, and leaves the MITRE id, which may have been the other's own). Its tags stay where the merge put them. A merge, a tag, an untag and a link each run in one serializable transaction, so a colleague tagging an article with
the old profile while it merges waits, and the tag lands on the profile it was merged into; a tag or link from a page
still showing a merged profile goes there too, and an untag there takes the tag off the profile it was merged into. A profile's form opened before a colleague's save, a merge into it, watching it
or a MITRE import that added its names is refused on save ("Someone else changed … since you opened it"), so the merged
names aren't saved away. A merge into a profile a colleague retired or merged since it was chosen is refused: the page
says so, keeps what's typed, and Merge waits for another choice.

**Live.** The list and a profile's page follow the `adversaries` topic (a profile changed, or an article tagged with
one or untagged), and re-read in place. A profile's form keeps what's typed in it, and one not touched takes a
colleague's change; when a colleague changes the profile someone has typed into, the form says who
(`ChangedElsewhere`, with Reload), and saving it is refused by the profile's `EditVersion`. Back, Forward or a link to
another profile while one is still loading drops the one it left, so the profile shown and its form are always the one
in the address; so does moving on while Watch or Retire is still saving, and what was typed on the one left goes.

**The earlier actors note.** `Article.Actors` was a free-text box before the picker. It's kept and no longer written.
`AdversaryService.ForArticleAsync` splits it on commas and semicolons: a name a live profile goes by is offered as a
one-click tag (`FromNote`); a name of a profile the article is already tagged with is covered by that tag; the rest
(`Leftover`) shows as "Earlier note" until `ClearEarlierNoteAsync` drops it.

**Importing MITRE ATT&CK's groups and campaigns.** On the Adversaries page, *Fetch from MITRE* fetches Enterprise
ATT&CK's groups and campaigns from MITRE's TAXII 2.1 server through intake's guarded outbound client
(`ImportFromMitreAsync`). A server with no internet uploads a saved copy instead (the TAXII server's answer, or
`enterprise-attack.json` from the attack-stix-data repository; `ImportMitreAsync`). A profile
with the same MITRE id, name or alias gains the names it lacks; any other is added, not watched. Revoked and deprecated
objects are skipped, and so is a group the team retired or merged into another profile here (a retired profile has its
MITRE id, or its name and no other id): bring a retired profile back to have it updated again. Notes, motivation and sectors
are never touched.

The technique catalogue itself (ATT&CK Enterprise v20.1) is embedded data in `src/Tide.Application/Mitre/`; refreshing
it is described in that folder's `README.md`.

## Detection coverage

Intelligence › Coverage (`/coverage`, `DetectionService.CoverageAsync`, analysts only) compares the ATT&CK techniques
on articles first briefed in the last 90 days with the SOC's detection rules. "Covered" means a current, enabled rule
is **tagged** with the technique, its parent or one of its sub-techniques (`DetectionService.Covers`). A retired
ATT&CK id counts as the technique that replaced it: a rule still tagged T1562.001 covers T1685. TIDE keeps each
rule's name, id, technique tags, platform and enabled flag; it never reads, stores or runs a query
([ADR 0017](../decisions/0017-detection-rules-are-referenced-and-tagged.md)).

**Rules get in** two ways:

| Way | Who | Code |
|---|---|---|
| Upload on Administration › Intelligence › Detection rules: a Sentinel analytics-rules export (ARM JSON), Sigma YAML (a file or a zip of a folder), or a CSV of name, techniques, platform and enabled | `Administer` | `DetectionService.ImportAsync`, `DetectionParsers` |
| Pushed by another tool through the API (`detections:write`): the caller's full set, replacing its last push | an API token | `DetectionService.PushAsync`, [API.md](../API.md) |

An upload adds new rules and refreshes known ones by their id in the source; the source's rules missing from the file
are kept but no longer count. Each API caller's rules are a set of their own; a set unpushed for 30 days is marked
quiet but still counts until its token can't push again. An administrator can remove a caller's set
(`RemoveCallerAsync`). Administration › Detection rules lists the rules 100 a page beside the chosen one's inspector
(its techniques, platform, source, id and whether it counts), with chips for enabled, disabled and no longer counted
rules; the upload, each source's latest import and the pushed sets are under its first row, *Imports*.

**The page.** Gaps first: techniques with no enabled rule, those a watched adversary uses at the top, each with how many
articles showed it. *Raise action* (`DetectionService.RaiseAsync`) opens a Config change action titled "Detection gap:
{technique}" for the chosen team, P2 when a watched adversary uses it and P3 otherwise, linked to the latest article that
shows it on a brief up to today (one only on a later day's brief isn't counted, as Coverage doesn't count it), and remembers it on the row (`DetectionGap`) until it's closed. Its details list up to five of the articles'
titles, only those within the linked article's TLP: the action is marked by that article wherever it goes (an external
team's reminders, the API, a Visitor's meeting), so a TLP:RED title doesn't go out on an action marked CLEAR. A second one is refused while the first is
open; the gap is checked and remembered in the save that adds the action, one create at a time, so of two analysts
raising it at once the second is refused and raises nothing. A team at its active limit that warns asks why first (`OverLimitDialog`, the reason going in the action's
history), as raising any action does; one that refuses refuses. The editor's technique chips and a profile's techniques say "2 rules", "1 disabled" or "no rule". Rule names and
counts never reach an edition, an export or a webhook.

## Our stack

Intelligence › Our stack (`/stack`, `StackService`) lists the products the organization runs (`StackProduct`: name,
other names it's reported under, versions, notes, owning team, vendor contact name and email, when last checked,
retired). Analysts keep it; the team edition reads it.

- **Matching.** Triage and the editor mark products named in an item or article (`StackService.MatchAll` over each
  product's names, `StackEntry`). An article is tagged with products through the We run picker (`ArticleProduct`).
- **A product's page** (`GetAsync`) lists the articles tagged with it and the actions raised from them, but names only
  articles at or below the team edition's ceiling and counts the rest ("2 articles above TLP:AMBER"). Present mode's
  product card (`CardAsync`) follows the same rule, and leaves out the notes (AMBER) when the team edition's ceiling is
  below AMBER ("Left out: above the meeting's TLP."). The list's counts name no titles, so they count every article.
- **The list** (`OverviewAsync`) puts the products that need a look first, the most pressing at the top
  (`StackService.MostPressingFirst`, by `StackRow.Urgency`: a CVE on KEV, any other CVE named or counted, new triage
  items, then housekeeping; within those the worst CVSS score, then the more triage items, then the name). `StackRow.NeedsLook` is the one
  definition, read by the order and by the page's "Needs a look" filter: the product is in use and has something in
  "Right now", a check that is missing or more than `CheckOldAfterDays` (90) old, or no owning team. "Right now"
  (`StackService.RightNow`) holds the CVEs on the product's articles from briefs of the last `RecentBriefDays` (7),
  the worst first, and the number of new triage items that name it. It follows the ceiling too: a CVE seen only on an
  article above it is counted and not named. The triage count is read only for someone with `WriteArticles`; for
  anyone else it is absent and doesn't order the list. An item counts for the first product it names, as its "We run"
  mark in Triage does.
- **Cost of the list.** It runs a fixed number of queries whatever the number of products: every article's title
  and the start of its bottom line are matched against all the names in one pass (`StackNames`, an index of the names
  by first word), and the new triage items once with `StackService.Matcher`.
  `StackListScaleTests` holds the query count. `ListAsync` (the API's read) is the same rows by name, without "Right now".
- **The selected product and the context rail.** A row is selected (a click, `J` and `K` or the arrows, `?row=`,
  `Enter` to open the product), and the rail, "About {product}", shows it once the selection settles, from the
  product page's own read plus what's in triage for it (`InTriageAsync`): its versions, team, last check and contact;
  *Edit*, *Start an outreach* and *Mark checked* for those with `WriteArticles`; *In triage now*; its articles (held to
  the team edition's ceiling: those above it are counted, never named); its open actions; and its notes. *Mark
  checked* (`StackService.MarkCheckedAsync`) refuses a stale edit version and is audited. *Start an outreach* opens a
  new Outreach action with `?product=`, its title "Ask {contact} about {product}", or "Reach out about {product}" when
  the product has no contact.
- **Add a product** is a button that opens the form, which takes focus, gives it back on close, and closes once the
  product is added.
- **Outreach.** A product's contact is offered on an Outreach action's To line
  ([actions-and-hunting.md](actions-and-hunting.md#outreach)).
- **Live.** The list and a product's page follow the `stack` topic; a product's edit form keeps what's typed in it and
  one not touched takes a colleague's change. When a colleague saves the product someone has typed into, the form says
  who (`ChangedElsewhere`, with Reload), and saving it is refused by the product's `EditVersion` rather than putting
  back what they changed. Back, Forward or a link to another product while one is still loading drops the one it left,
  so the product shown and its form are always the one in the address; so does moving on while Retire is still saving,
  and what was typed on the one left goes.

## The tag pickers

An article's products (We run, under why it matters) and threat actors (Tags & ATT&CK › Context) use the same picker,
`SearchCombobox`, an ARIA combobox. `StackService` and `AdversaryService` answer it the same way:

| Call | With | Returns |
|---|---|---|
| `OfferedAsync` | nothing typed | what the article's text names, then watched profiles, then what the audit trail says was tagged lately |
| `FindForArticleAsync` | words typed | a bounded `LIKE` query over name and other names (`NameRank.Patterns`), ranked in memory by `NameRank.Best`: exact, starts with, holds; retired last |
| `Matching` (internal) | one entry and the words | its rank, and the other name that matched ("APT29 (also Cozy Bear)") |

The picker waits 200 ms after a keystroke (`TypingPause.SearchMs`) and drops a slower answer to an earlier search. "Add
'X'" makes a new product or profile from the words typed. A tag is its own row, saved when picked and heard on the
`article-tags:{id}` topic, so it never makes an open editor's save stale.

## Permissions

| Activity | Needs |
|---|---|
| Search, lookup, Similar articles, stories (read), adversary profiles (read), Our stack (read), exports | `ReadTeamEdition` |
| Create, link and delete stories; change profiles, tag articles, import from MITRE; change Our stack | `WriteArticles` |
| Coverage page, raising a gap action | `WriteArticles` |
| Upload detection rules, see and remove API callers' sets | `Administer` |
| Push detection rules | an API token with `detections:write` |

## Edge cases

| Case | What happens |
|---|---|
| A one-letter word | Dropped from the terms; a single digit searches actions by number only. |
| A term with `%` or `_` | Matched literally. |
| An export above every article's TLP | An empty bundle or a CSV with only the header row. |
| The same indicator on two articles of different TLP | One STIX object carrying the higher marking. |
| MITRE's server unreachable | The import says so and offers the upload instead. |
| Two profiles turn out to be one | Merge; the merged one is retired and points at the other. |
| A coverage gap closed and the technique still uncovered | It can be raised again. |
| *Raise action* on a page read before a rule for the technique was imported | Refused: it isn't a gap now, and the message says to reload Coverage. |
| An article tagged with a retired product | Shown muted; the picker asks before tagging a retired one. |

## Where it lives in code

| Concern | Code |
|---|---|
| Search | `src/Tide.Application/Search/SearchService.cs`, `SearchText.cs`, `Lookups.cs`; page `src/Tide.Web/Components/Pages/Search.razor`, box `Components/Layout/TopSearch.razor` |
| Similar articles | `src/Tide.Application/Search/RelatedService.cs`; `Components/Shared/RelatedPanel.razor` |
| Name ranking and pickers | `src/Tide.Application/Search/NameRank.cs`, `NamedSearch.cs`; `Components/Shared/SearchCombobox.razor` |
| Exports | `src/Tide.Application/Exports/ExportService.cs` (`ExportService`, `IndicatorCsv`), `Stix.cs`; endpoint in `src/Tide.Web/Program.cs` (`/exports/{scope}/{key}`); `Components/Shared/ExportIndicators.razor` |
| Stories | `src/Tide.Application/Intake/StoryService.cs`; `Components/Pages/Stories.razor` |
| Adversaries | `src/Tide.Domain/Entities/Adversary.cs`; `src/Tide.Application/Adversaries/AdversaryService.cs`; `Components/Pages/AdversariesPage.razor`, `Components/Shared/ArticleAdversaryCard.razor` |
| ATT&CK catalogue | `src/Tide.Application/Mitre/AttackCatalog.cs`, `AttackMatrix.cs` |
| Detection coverage | `src/Tide.Domain/Entities/Detection.cs`; `src/Tide.Application/Detections/DetectionService.cs`, `DetectionParsers.cs`; `Components/Pages/CoveragePage.razor`, `Pages/Admin/DetectionsAdmin.razor` |
| Our stack | `src/Tide.Domain/Entities/Stack.cs`; `src/Tide.Application/Stack/StackService.cs`; `Components/Pages/StackPage.razor`, `Components/Shared/ArticleStackCard.razor` |
