# Intake and triage

How items reach TIDE from the sources, and how the analysts decide what to do with them. It's for developers and
operators who need to know what the poller does, and for analysts who want to know why the inbox behaves as it does.
Setting up sources is on [administration.md](administration.md); the settings themselves are listed in
[operations/configuration.md](../operations/configuration.md).

**Contents**

1. [The pipeline at a glance](#the-pipeline-at-a-glance)
2. [Sources](#sources)
3. [Polling a source](#polling-a-source)
4. [What happens to each item as it comes in](#what-happens-to-each-item-as-it-comes-in)
5. [CVE enrichment](#cve-enrichment)
6. [The triage inbox](#the-triage-inbox)
7. [Triage decisions and the item lifecycle](#triage-decisions-and-the-item-lifecycle)
8. [Promoting an item](#promoting-an-item)
9. [Several reports of one event](#several-reports-of-one-event)
10. [Reading the article in triage](#reading-the-article-in-triage)
11. [Learning from the team's decisions](#learning-from-the-teams-decisions)
12. [Retention and pruning](#retention-and-pruning)
13. [Permissions](#permissions)
14. [Edge cases and the guards that handle them](#edge-cases-and-the-guards-that-handle-them)
15. [Where it lives in code](#where-it-lives-in-code)

## The pipeline at a glance

```mermaid
flowchart LR
    Src["Sources<br/>RSS, Atom, CISA KEV"] -->|"poll, every minute when due"| Http["IOutboundHttp<br/>proxy, limits, AddressPolicy"]
    Api["API proposals<br/>POST triage items"] --> Store
    Http --> Parse["FeedParser"]
    Parse --> Filter["FeedFilter<br/>tags and title words"]
    Filter --> Sponsored["SponsoredFilter"]
    Sponsored --> Store["Store new items<br/>canonical URL hash, TitleMatch"]
    Store --> Inbox["Triage inbox"]
    Cve["CveService<br/>KEV, EPSS, NVD"] -.->|"CVE chips, suggested priority"| Inbox
    Inbox -->|"promote"| Draft["Draft article"]
    Inbox -->|"attach"| Existing["Existing article<br/>another report"]
    Inbox -->|"shortlist, dismiss, duplicate"| Decided["Decided item"]
    Decided -->|"after RetentionDays"| Pruned["Pruned"]
```

Intake is off until an administrator turns it on (`Intake:Enabled`, ADR
[0009](../decisions/0009-intake-reaches-out-only-when-asked.md)). TIDE never reaches out to the internet unless asked.

## Sources

A `Source` is one of three kinds (`SourceKind`):

| Kind | What it is | Polled? |
|---|---|---|
| `Feed` | An RSS 2.0, RSS 1.0 or Atom feed. | Yes, on its own interval. |
| `CisaKev` | The CISA Known Exploited Vulnerabilities catalog (JSON). Each newly listed CVE is an item. | Yes. |
| `Api` | Items another system proposes through the API. Made the first time a caller proposes, named "{caller} (API)". It can be renamed; its address, which names the caller, and its kind stay as made. | Never, so its form has no polling settings and it never counts as paused. Retiring it stops its proposals. |

Each source carries what triage and drafting need from it:

| Field | Used for |
|---|---|
| `DefaultTlp` | The marking an article promoted from it starts with. |
| `Reliability` | The Admiralty grade (A to F), shown in triage. The best grade among an article's sources suggests its confidence, through the table on Sources (`Intake:ConfidenceByGrade`; see [writing-articles.md](writing-articles.md#confidence)). |
| `LicenseNote` | What its terms allow, shown to the analyst. |
| `PollMinutes` | Its interval (never under `Intake:MinPollMinutes`, itself never under 5). |
| `Enabled`, `IsRetired` | Paused sources aren't polled. A retired source's New items leave the inbox; a source with items is retired, never deleted. |
| `OnlyCategories`, `SkipCategories`, `OnlyTitleWords`, `SkipTitleWords` | The feed filter (`FeedFilter`). |
| `ArticleFetch`, `ArticleBodySelector`, `ArticleRemoveSelector` | Whether and how its article pages may be fetched, by the reading pane and by drafting. |
| `LastPolledAtUtc`, `LastSuccessAtUtc`, `LastError`, `ConsecutiveFailures`, `LastNewItems`, `LastFilteredOut`, `ETag`, `LastModified`, `SeenCategories` | Poll bookkeeping. Written without the audit trail. |
| `EditVersion` | The edit form's guard: a form opened before another administrator's save, a pause from Source health, a retirement or a bundle import is refused on save ("Someone else changed … since you opened it"), and stays on the page with Reload. A poll doesn't move it. |

Administrators manage sources at Administration › Sources (`/admin/sources`): a list of them beside the chosen one's
inspector (`?item=<id>`), its fields saved there, with its last poll and health; Add source (`?item=new`) adds one by
hand or from the starter sources (`StarterSources`) in a click. A source added by hand with polling on is polled at once;
its form empties as soon as it's stored, so the page can be left while the poll runs. The settings for every source and
the Source health table (`/admin/sources#source-health`) are under the list's first row, Defaults for every source. See [administration.md](administration.md).

## Polling a source

`IntakeHostedService` runs a pass every minute. Each pass reads its settings afresh, so turning intake or CVE
enrichment on or off takes effect at the next pass without a restart. A pass does three things in order, each reported
to `JobMonitor` for Diagnostics, and each failing on its own without stopping the others:

1. `IntakeService.PollDueAsync`: polls the sources that are due, when `Intake:Enabled`.
2. `CveService.EnrichDueAsync`: refreshes CVE data when `Cve:Enabled` and `Cve:RefreshHours` have passed since the
   last full run that worked. A run that failed is tried again 15 minutes later (`CveService.RetryAfterFailure`). An
   administrator's **Refresh CVE data now** (a few lookups) doesn't move the schedule.
3. Once a day, `IntakeService.PruneAsync` and `ReadingService.PruneAsync`.

A source is due when it has never been polled or when `now - LastPolledAtUtc >= Interval(source)`. The interval is
`max(MinPollMinutes, PollMinutes)` doubled for each failure in a row, up to 16 times (`IntakeService.Interval`), so a
dead feed is asked less often.

```mermaid
sequenceDiagram
    autonumber
    participant Host as IntakeHostedService
    participant Svc as IntakeService
    participant Guard as SourcePollGuard
    participant Http as IOutboundHttp
    participant Parser as FeedParser
    participant Db as Database
    participant Feed as ChangeFeed
    Host->>Svc: PollDueAsync
    Svc->>Db: read enabled, unretired, non-API sources
    loop each due source
        Svc->>Guard: TryStart(sourceId)
        alt already being pulled by hand
            Guard-->>Svc: false, skip it
        else free
            Svc->>Db: still due? (read again)
            Svc->>Http: GET url with ETag and Last-Modified
            alt 304 Not Modified
                Http-->>Svc: NotModified
            else fetched
                Http-->>Svc: bytes
                Svc->>Parser: ParseFeed or ParseKev
                Svc->>Svc: FeedFilter, then SponsoredFilter
                Svc->>Db: add unseen items by URL hash, flag SimilarToId
            else failed
                Http-->>Svc: error
            end
            Svc->>Db: ExecuteUpdate bookkeeping, no audit row
            Svc->>Guard: Finished(sourceId)
        end
    end
    Svc-->>Host: new item count
    Host->>Feed: Publish triage topic when items came in
```

### The outbound client

Every fetch goes through `IOutboundHttp` (`Infrastructure/Notifications/OutboundHttp`): the configured proxy, a time
limit (`Intake:TimeoutSeconds`, 20), a size limit (`Intake:MaxResponseKB`, 8192), conditional GETs, a per-host back-off,
and `AddressPolicy`, which refuses loopback and link-local addresses, and private ranges unless
`Intake:AllowPrivateNetworks`. The policy is checked on each redirect hop and each connection. See
[architecture/security.md](../architecture/security.md).

### Pull now and Poll now

| | Who | Window | Where |
|---|---|---|---|
| **Pull now** (`IntakeService.PullNowAsync`) | Analysts (`WriteArticles`) | Refused within `Intake:PullNowMinutes` (15) of the source's last poll, scheduled or forced, for everyone, administrators too. The refusal (`PullTooSoonException`) says when it can be pulled again. | Triage › Sources tab |
| **Pull all** (`IntakeService.PullAllAsync`) | Analysts (`WriteArticles`) | Every polled source outside the pull-now window, by name, **one at a time** (never side by side), each through Pull now's own checks and guard. Sources inside the window, and those being pulled, are skipped. One run at a time, whoever starts it: a second is refused (`SourcePollGuard.TryStartAll`). | Triage › Sources tab, and Today's Triage step |
| **Poll now** (`IntakeService.PollNowAsync`) | Administrators | No window. Works on a paused source and with intake off. | Administration › Sources |

![The Sources tab, with Pull all at its head](../screenshots/triage-pull-all.png)

*Triage's Sources tab: each polled source's last pull, when it's next due and how it went, with Pull now; Pull all at
its head.*

Both are refused for an `Api` source ("there's no feed to poll") and while the same source is being polled. Pull now
is also refused for a paused or retired source. A pull is bookkeeping, like a poll, and leaves no audit row.

Pull all says which source it's on ("Pulling 3 of 9: Sample news…"), then what it did ("Pulled 7 · 12 new items · 2
skipped (pulled in the last 15 min) · 1 failed: Sample news"), in a toast that's a confirmation when every pull worked,
a warning when some failed, and an error only when all did. Its run belongs to the page that started it: **leaving the
page, or the browser's connection dropping (a crash, lost Wi-Fi: `CircuitConnection`), stops it cleanly**. The source
being pulled is finished (a poll is never cut short, so nothing is left half-pulled), no other is started, and the
run's guard is let go. The sources it didn't reach stay as they were, and a second Pull all takes them, the ones already
pulled now being inside the window. A run that outlived its page would keep asking publishers for feeds nobody is
waiting for.

Every open page hears when a source's poll or someone's run starts and ends (`SourcePollGuard.Changed`): a colleague's
Pull all shows as "Pulling every source…" with the button disabled, and the button comes back, and the Sources tab's
rows stop saying "Pulling…", when it ends, without a reload. When a run ends, Today's Triage step and the sidebar's
Triage count read the new items again, as Triage's New tab does. On a server standing by under the job lease, Pull all
is disabled and says why.

### Feeds not pulled since the morning

From `Intake:PulledBy` (08:00, in the organization's time zone) on each working day, Today's Triage step says, under
the step strip, how many polled feeds haven't been pulled since (on schedule or by hand), how many of those are failing
(a failing feed was tried but brought nothing, so it counts as not pulled, and is never hidden), and when the last pull
was: "8 of 9 feeds not pulled since 8:00 AM (1 failing) · last pull 6:40 PM yesterday", with **Pull all**
(`IntakeService.FreshnessAsync`, `FeedFreshness`). A feed pulled earlier the same day isn't counted until its next poll
is 10 minutes overdue: an hourly feed pulled at 7:55 is on schedule until 9:05. The last pull is that of the feeds
counted, never another's. An open page reads it again each minute, so a poll that brought nothing new counts too. When
the only feeds left are ones that failed since the cutoff (everything else was pulled), pulling again is no help: it
names them, "1 feed failing: Sample news · see Sources", linking to Triage's Sources tab, with no Pull all. It's shown
only to those who may pull sources (`WriteArticles`), and only while polling is on and some source is polled. On a weekend or holiday nothing is
said, and **before the cutoff nothing is said either**: the morning's scheduled polls haven't had their chance yet, and
measuring against the previous working day's cutoff would only nag about feeds the next poll takes anyway.

![Today's word on feeds not pulled since the morning](../screenshots/today-feeds.png)

*Today, under the step strip: three feeds not pulled since 8:00 AM, one failing, with Pull all.*

The Sources tab (`IntakeService.PolledSourcesAsync`) lists the polled sources: last pull ("12 min ago"), when the next is
due, how the last went (items added, or the error), and when Pull now opens again. Its tab count is the number of
sources whose last poll failed.

### One poll at a time per source

`SourcePollGuard` is a singleton holding the ids of the sources being polled (ADR
[0001](../decisions/0001-blazor-server-on-prem.md): one process). The scheduled pass skips a source being pulled by
hand. A second Pull now or Poll now on the same source is refused with "This source is being pulled now". So two
pulls never add the same items. Because it's in memory, it holds only within one server process.

### When a poll fails

Any failure is the source's own: a fetch error, a feed the parser can't read (`FormatException`), or an unexpected
exception. It's recorded in `LastError` (scrubbed by `SecretMask.Scrub`, since an exception can quote the URL and its
key), `ConsecutiveFailures` goes up by one, and the interval doubles. The other sources still run. A database that
can't be reached to record the failure leaves it unrecorded; the source is tried again next pass.

## What happens to each item as it comes in

| Step | Code | Rule |
|---|---|---|
| Parse | `FeedParser.ParseFeed`, `ParseKev`, `KevItems` | At most 200 items a fetch (`FeedParser.MaxItems`). DOCTYPE skipped unread, so a declared entity stays undeclared. A control character XML forbids becomes a space. Summaries are reduced to plain text: feed HTML is never rendered anywhere. The WordPress "The post … appeared first on …" footer is stripped. Each item keeps its own tags. A date whose day name isn't its weekday ("Mon, 07 Nov 2026") is read without the day name; a date before 1995 (the epoch a feed writes for an undated item) is no date. A KEV entry, which gives only the day it was added, is dated at the end of that day (UTC), or when it was fetched if sooner, so one listed after a meeting held that day counts as since the last brief. |
| Feed filter | `FeedFilter.For(source).Keeps` | Feeds only. With an "only" list, an item passes with an only-tag or an only-word in its title. A skip-tag or skip-word leaves it out. Tags match ignoring case; title words match as whole words. The tags the last read carried are kept in `SeenCategories` to choose from. |
| Sponsored filter | `SponsoredFilter.For(options).Match` | While `Intake:SkipSponsored` is on (the default). See below. |
| Retention cut | `IntakeService.StoreAsync` | An item published before the retention cutoff isn't taken in, so a feed that still lists a pruned item (the KEV catalog lists a year or more) doesn't bring it back as new. Nor is one published before the last prune's cutoff, so raising `RetentionDays` doesn't bring back what was already pruned: it applies to items fetched from then on. An item dated after the fetch is dated when it was fetched, so a wrong year can't hold it at the top of New. |
| Canonical address | `UrlCanonicalizer.Canonicalize`, `Hash` | Tracking parameters (`utm_*`, `fbclid`, `gclid` and others) removed, the remaining query sorted, a trailing slash dropped. The SHA-256 of that is `FeedItem.UrlHash`, unique (and `Article.SourceUrlHash` and `ArticleLink.UrlHash`, for past coverage). The same story from two feeds, or polled twice, is one item. |
| Repeat check | `TitleMatch.Key`, `Similarity` | The title reduced to its significant words (`TitleKey`), compared with items fetched in the last 7 days (`IntakeService.SimilarWindow`). A Jaccard similarity of 0.75 or more sets `SimilarToId` to the first match. Set once, at intake. |
| CVEs | `FeedParser.CvesIn` | CVE ids in the title and summary, comma-separated in `FeedItem.Cves` (at most 40 when the list is long). |

Items the filters leave out count toward the source's `LastFilteredOut`.

### The sponsored filter

`SponsoredFilter` leaves out an item that reads as sponsored. Its markers (`Intake:SponsoredMarkers`, default
"Sponsored; Sponsored by; Sponsored content; Sponsored post; Partner content; Paid post; Paid content; Advertorial")
and exceptions (`Intake:SponsoredExceptions`, default "state-sponsored; nation-state sponsored; government-sponsored;
regime-sponsored") are in-app settings, edited on Sources, at most 50 phrases each.

- A phrase matches as whole words, ignoring case, with hyphens, dashes and spaces treated alike.
- It's looked for in the author (RSS `<author>` or `dc:creator`, Atom `author/name`), the RSS `<source>`, any tag, the
  title, and the first 120 characters of the summary (`SponsoredFilter.SummaryStart`).
- A marker inside an exception doesn't count.
- Whatever the exceptions say, a marker starting "sponsored" doesn't count where the news names a state as the sponsor:
  joined with a hyphen or dash ("Iran-sponsored"), a state word just before ("Chinese sponsored"), or one in the next few
  words ("sponsored by Beijing's MSS").

`SponsoredLog` (a singleton) keeps, per source, how many items the last poll left out as sponsored and the first five,
with the marker and field. The Sources list shows them. A restart clears it. The Sources page has a Test box that says
whether a title or byline would be skipped and by which marker.

### Items proposed through the API

Another system (a SIEM rule, a SOAR playbook) can propose an item with an API token holding the `triage:propose` scope
(`IntakeService.ProposeAsync`). It lands in New under a source named after the caller, made the first time and never
polled. The source is found by its address, which names the caller, so renaming it changes nothing for the caller. When
an earlier rename left the caller two sources, the one with the caller's name takes its proposals, else the one last made
or proposed to. The same address twice is one item. A proposal is refused when an administrator has retired the caller's
source, or when a non-API source already has that name. See [API.md](../API.md).

## CVE enrichment

`CveService` keeps one `CveRecord` per CVE: CVSS from NVD, EPSS from FIRST, the KEV flag, dates and ransomware
use from CISA, and CISA's SSVC exploitation (none, PoC or active) from the CVE's record on CVE.org. It runs when `Cve:Enabled`, every `Cve:RefreshHours` (24). The time of the last run is a `Settings` row,
so the schedule survives a restart. An administrator can refresh now (`CveService.EnrichNowAsync`), which makes at most
5 NVD lookups and 5 CVE.org lookups so the page isn't held. One run goes at a time (`CveRunLog.TryStart`).

Which CVEs it looks at: every CVE on an article, and every CVE on a feed item from the last 14 days.

**Look up now.** Searching for a CVE TIDE has no NVD data for (on no article, or only on KEV) shows its card with
**Look up now** for an analyst (CveService.LookupAsync, WriteArticles). It asks EPSS, NVD and CVE.org about that one
CVE at once, whatever the schedule, and stores the answers as a run does. KEV isn't fetched: every KEV CVE has a record
from the catalog as last read, so a new record takes that read's KevCheckedAtUtc and isn't on KEV. What a source
couldn't answer is said, and the rest is kept. While a refresh or another lookup runs, it is refused, as both would add the record.

**What's stored.** Under the last run, **Sources** says what the records hold (CveService.CoverageAsync): how many,
how many are on KEV, have a CVSS, have an EPSS score and were read from CVE.org, and of the CVEs above how many are due
their weekly NVD and CVE.org checks. A run's counts say only what it fetched.

| Step | Source | How |
|---|---|---|
| 1. KEV | `Cve:KevUrl` | The whole catalog, every run. A CVE on it is `IsKev`; one no longer on it is cleared. Once it is read, every record (those the run makes too) gets `KevCheckedAtUtc`; while it can't be fetched, a new record has none, and the outreach templates don't call it not on KEV. |
| 2. EPSS | `Cve:EpssUrl` | 100 CVEs a request, for those not checked within `RefreshHours`. |
| 3. NVD | `Cve:NvdUrl` | One CVE a request, missing ones first and then the stalest (older than 7 days), at most `Cve:MaxNvdPerRun` (40). Paced at 6.5 s without an API key, 0.7 s with one (`Cve:NvdApiKey`). Each request may take `Cve:NvdTimeoutSeconds` (60); one that times out or is answered 5xx or 429 is tried twice more (after 10 s, then 30 s) before the NVD part stops for the run. |
| 4. CISA SSVC | `Cve:CveOrgUrl` | One CVE record a request (`…/api/cve/CVE-2026-1234`), missing ones first and then the stalest (older than 7 days), at most `Cve:MaxSsvcPerRun` (100). The "Exploitation" option of the `ssvc` metric in the `CISA-ADP` container is kept as `SsvcExploitation`. A 404 (a reserved, rejected or mistyped CVE) is marked checked; any other failure, or an answer that isn't JSON, stops this part for the run. |

An NVD answer for one CVE that can't be read is set aside and marked checked once the next reads fine, so it can't
block the queue. Two unreadable answers in a row, or one that isn't JSON at all (a proxy's error page), stop the run.
Pages only read `CveRecord`. A KEV source's poll writes a newly listed CVE's listing too; if it stores a record the run
added meanwhile (a CVE new to both), the run updates that record as it saves, keeping the poll's listing, rather than
losing what it read. If the run stores that record first, between the poll's read and its save, the poll reads the
records again and marks them, as the run's catalog may be older, rather than dropping the whole poll's listing.

What triage does with it:

- **CVE chips** show CVSS, EPSS and KEV, on the row and in the context rail's CVE section.
- **Suggested priority** (`CveService.SuggestedPriority`), preselected in the promote form with its reason, and shown
  in the context rail before any promote ("Promote would suggest P1"):

  | Suggestion | When |
  |---|---|
  | P1 | Any CVE is on KEV ("on KEV", or "on KEV since Mar 2024" when listed over 30 days ago), or CVSS ≥ 9 with "exploit" in the title (not "not exploited", "no known exploit" and the like). |
  | P2 | EPSS ≥ 10%, or CVSS ≥ 9. |
  | none | Otherwise; the form's own default stands. |

- **Threat hints** (`CveService.ThreatHints`) in the editor: on KEV, or EPSS ≥ 10% when not on KEV.
- **Ageing exemption**: a New item naming a KEV-listed CVE, or one with EPSS ≥ 10% (`IntakeService.AgeExemptEpss`), never
  folds into Older.

## The triage inbox

![Triage inbox](../screenshots/triage-inbox.png)

![The triage inbox with the reading pane open](../screenshots/doc-triage-reading.png)

1. The tabs (New, Shortlisted, Promoted, Dismissed, Duplicates), each with its count.
2. The filter bar (`FilterBar`): words in titles and CVEs (a CVE id alone finds the items naming that id whole, so
   `CVE-2024-1234` doesn't find `CVE-2024-12345`; `IntakeService.SearchMatch`), the pills *Since last brief* (`since=true`), *Names a CVE*
   (`cve=any`), *KEV* (`cve=kev`) and *We run it* (`named=true`), the source under *+ Filter* (`source=`, a chip
   while chosen), the *Newest* / *Likely used* order, and the count. *Names a CVE* and *KEV* are one filter, so they
   take turns. Over it, the person's own **saved views** (`SavedViewPills`, `SavedViewPage.Triage`), as on Actions:
   *Save view* keeps the tab and filters (`tab`, `source`, `q`, `since`, `cve`, `named`, `older`), never the item
   selected (`at=`, `row=`), the page or a promote form, and each view's pill opens it in place (`Triage.OpenView`:
   the page writes its own address as it goes, so a plain link to the address the router last saw would change
   nothing). Up to 12 a person; anyone who can triage may keep them.
3. The selected item: its source with its Admiralty grade, its TLP and its excerpt.
4. CVE chips: the CVSS score, the EPSS percentage and, where it applies, KEV.
5. The item's decisions: *Promote* (P) or, on a covered report, *Attach to “…”*, *Shortlist* (S), *Dismiss* (X) with a
   reason, and *Attach to…*. With the reading pane open they sit in a bar under it; otherwise in the selected row.
6. The reading pane (V): the article's text, read once and kept for a week, with its CVEs and indicators marked.

Triage (`/triage`, `Components/Pages/Triage.razor`) is a keyboard-driven inbox. Its tabs are the item states (New,
Shortlisted, Dismissed, Duplicate, Promoted) and, set apart at the end, Sources. The tab, filters, page and selected
row are kept in the address (`triage?tab=…&cve=kev&named=true&page=2&at=…`), so a reload or a copied link opens the
same view. The page stays open when a link changes only the query, and shows what the new address says: a pager link
its page, the sidebar's Triage the New tab, Back the tab and filters it returns to.

**Pages.** Each tab shows 50 items a page (`InboxFilter.PageSize`), with numbered pages (`Pager`) and a count ("1–50
of 213"). There's no hidden cap: every matching item is on some page. `IntakeService.InboxPageAsync` counts the matches
and cuts the page in the database wherever it can. New, *Likely used*, *Names what we run* and the KEV filter depend on
what only the app knows (ageing into Older, the Our stack matcher, the CVE records' KEV flag, the learned counts), so
for those it reads every matching item light and pages that in memory. A page past the end shows the last page, and
the address is rewritten to say so. Tab counts stay totals, and Older pages too.

`IntakeService.InboxAsync(InboxFilter)` builds each row (`InboxRow`):

| Part | What it says | How |
|---|---|---|
| Source | Name, TLP, reliability, licence note | The item's `Source`. |
| Similar | "Looks like" a recent item | `SimilarToId`. |
| Past coverage | Articles with the same CVE or link, the brief each was first on, and their open actions ("Follow-up to Thu Oct 22: A-13, A-14 open") | `CoverageAsync`: `ArticleCves`, and the canonical `SourceUrl` or `ArticleLink` of articles from the last 120 days, looked up by the stored hash of the canonical address (`SourceUrlHash`, `UrlHash`); after an upgrade, until the job filling older rows' hashes has finished (`Data:UrlHashesToFill`), by reading every recent address. At most 5. `Coverage.Attachable` says whether a report can still be added. |
| Same CVE | Other New items sharing a CVE: one story from several outlets | New tab only, read over every New item, not just the page shown. |
| Group | "Looks like one event" | `TriageGroups.Find`, New and Shortlisted, over the page shown. See below. |
| We run | A product on Our stack the item names | `StackService.Matcher`. Items naming one sort first in New and never age. |
| Watching | A watched adversary profile the item names | `AdversaryService.WatchedAsync`. |
| Likely | How often the team promoted items like it | Only when sorted that way. See [learning](#learning-from-the-teams-decisions). |

Filters: source, words (matched with `LIKE` over title and CVEs, ADR
[0011](../decisions/0011-search-with-portable-like-queries.md)), "since the last brief" (`LastBriefAtAsync`: the latest
meeting held), CVEs (`InboxCves`: `Any` keeps items naming a CVE, `Kev` those naming one that TIDE's CVE records mark
KEV-listed), and *Names what we run* (`Named`: items naming a product on Our stack). They combine.

**Older.** A New item untouched for `Intake:AgeDays` (7) folds into Older: kept and searchable, out of the way. An item
put back in New (Put back, Missed this week's Put back, its draft deleted or its attached link removed) counts its days
from then (`StatusAtUtc`, stamped by no one), so it shows in New. Undo of a shortlist or dismissal leaves it as it was. Items
naming a KEV-listed CVE, a CVE with EPSS ≥ 10%, or a product on Our stack never age. Older is a button under New, not a
state: the items are still `New`.

### The reading pane, the decision bar and the context rail

- **The reading pane** (V) sits beside a list about 440px wide. From 1400px wide it opens by itself until the person
  closes it; that choice is a per-person preference kept on the server, so the first paint is right. Opening by itself
  shows only text already kept: an article is fetched from its site only on V or *Read it here* (see
  [reading the article in triage](#reading-the-article-in-triage)). *Read it here*, *Read again* and *Open the site* sit
  in the pane's head. The pane is as tall as its text, never shorter than about 26rem so the buttons under it stay put
  while J and K move through unread items, and a longer text scrolls inside it. It stays below the top bar when the
  page scrolls.
- **The decision bar** sits under the pane while it's shown. It opens with a line saying why the suggested step is
  suggested ("Already covered by “X” (briefed Mon Nov 9), so the suggested step is to attach it as another report."),
  naming only articles the row's flags already show. Then one row of buttons, the suggested step as the primary one:
  Promote, or on a report an article already covers and can still take, *Attach to “<title>”* (on a covered group,
  *Attach all N to “<title>”*), then Promote, Shortlist, Duplicate or Put back, Attach to…, and the dismiss reason with
  Dismiss. The extras (*Add as a source of…*, *Dismiss the N others with its CVE*, a group's Split and Show) take a
  second row. With the pane closed, or too narrow to show, the same decision is drawn in the selected row. Tab runs
  from the selected row's controls, to the pane's head, to the bar, to the next row.
- **The context rail** ("What TIDE knows", on the inbox tabs) shows what's stored about the selected item: its CVE's
  CVSS, EPSS, KEV and the priority a promote would suggest; *Already covered*, the covering article and its open
  actions (only when the row's flags already show that coverage); *Same event*, the other reports with *Attach both* or
  *Attach all* and *Not the same* (the group paths the page uses); the story; and what it names (*We run it*, a
  watched adversary), with *Add to what we run…* (`StackService.AddByNameAsync`). It reads nothing from a source site.
  Docked from 1500px; below that `]` or Context opens it over the page, and Escape then closes only the rail.
- **A row's coverage** is one line: "Covered Nov 11 · <article title>", the title a link cut with an ellipsis, naming
  the CVE only when the row names several. The whole text is the flag's tooltip and the link's name. *We run* and
  *Watching* stay at the end of the CVEs' line.

### Keyboard

Keys are handled by `wwwroot/js/triage.js` (on the shared `rows.js`), which calls `Triage.OnTriageKey`. Letters work in either case and pause
while a confirmation is open or letter shortcuts are turned off (WCAG 2.1.4).

| Key | Does |
|---|---|
| J / ↓, K / ↑ | Next, previous row. J on a page's last row goes on to the next page's first; K on a page's first row goes back to the previous page's last. |
| S | Shortlist (a new item: Undo on the toast, or Alt+Z) |
| X | Dismiss (a new item: Undo on the toast, or Alt+Z) |
| D | Mark duplicate (of the item it looks like) |
| P | Promote (opens the promote form) |
| Enter (in the promote form) | Promote and write: make the draft and open it |
| Shift+Enter (in the promote form) | Promote and keep triaging: make the draft, stay, and select the next item (Undo on the toast, or Alt+Z) |
| R | Restore to New |
| O | Open the item's link in a new tab |
| V | Read it in the reading pane, or close the pane (a held key doesn't repeat it) |
| Enter, → , ← | Open or expand a group, collapse it |
| Space (on a row) | Choose the item (or a group's line: all its reports), or leave it out, to decide several at once |
| Shift+J / Shift+↓, Shift+K / Shift+↑ | Choose the selected item and the next (or previous) one too; never past the page |
| S, X, P (with items chosen) | Shortlist them, dismiss them (the reason asked once), or promote them as one |
| Esc | Cancel the promote form, clear the items chosen, or close the reading pane |

### Several at once, and the KEV round-up

Space on a row (only with focus on the row, so Space still scrolls the page anywhere else), Shift+J or Shift+K, or a
row's checkbox chooses items to decide together. While any are chosen, the **selection bar** stands where the decision
bar was (under the reading pane, or in the selected row): "3 selected on this page", then **Promote as one** (P),
**Shortlist** (S) and **Dismiss…** (X, its reason chosen in the confirmation) in New, **Attach to…**, and **Clear**
(Esc). The choice is the page's: turning the page, or changing the tab or filters, clears it, and the bar says so. An
item a colleague decides meanwhile drops out of it. D and R wait while items are chosen; they act on one item.

- *Promote as one* takes 2 to 8 items (a suggested group's size, `TriageGroups.MaxSize`) whatever their feeds, through
  the same promote form and `PromoteOrJoinAsync` as a group: claimed all or none, the newest making the article, at
  the most restrictive TLP, with both ways out and Undo.
- *Shortlist* and *Dismiss* change only items still new (`ShortlistManyAsync`, `DismissManyAsync`), so they're New's.

**The KEV round-up.** The day's KEV additions often come from one feed, so they never group (`TriageGroups.Find` needs
two feeds). On the **KEV** filter in New, a button offers *Promote the N KEV items since the last brief as one…*
(`IntakeService.KevRoundupAsync`: new items naming a CVE that TIDE's records list as known exploited, published since
the last brief, newest first). Its form opens prefilled as a threat with the suggested priority; the draft gets a
bullet per KEV-listed CVE from TIDE's own `CveRecord` data (vendor and product, CVSS, EPSS, the KEV due date,
ransomware use; `KevRoundup.Bullets`, no AI) and the recommended action *Patch the KEV additions we run*. A round-up
takes up to 20 items (`KevRoundup.MaxItems`); past that the button names the 20 newest of how many. The service checks
the size and that every item names a KEV-listed CVE (`PromoteForm.AsKevRoundup`). Nothing is fetched.

### Two analysts at once

Every triage decision publishes the `triage` topic on `ChangeFeed` with who made it; a poll that brought items
publishes it too. An open inbox re-reads and shows the difference through `LiveMarks`: arrivals slide in with a "New"
marker, changed rows are highlighted, and a row a colleague took leaves a ghost line ("Sam dismissed …") before it
folds away. The tab counts tick, and one toast (`TriageNews`) sums it up. The selected row stays selected (or the next
one is, with a note). While a promote form or the attach picker is open, changes wait behind an "Updates waiting" pill. Showing them
keeps a group's form open when the group still holds its reports; a report that joined from a stricter source
raises the form's TLP to that source's.
See [architecture/collaboration.md](../architecture/collaboration.md).

## Triage decisions and the item lifecycle

```mermaid
stateDiagram-v2
    [*] --> New: stored by a poll or an API proposal
    New --> Shortlisted: Shortlist (S)
    New --> Dismissed: Dismiss with a reason (X)
    New --> Duplicate: Mark duplicate (D)
    Shortlisted --> Dismissed: Dismiss
    Shortlisted --> Duplicate: Mark duplicate
    Dismissed --> Shortlisted: Shortlist
    Duplicate --> Shortlisted: Shortlist
    Dismissed --> Duplicate: Mark duplicate
    Duplicate --> Dismissed: Dismiss
    Shortlisted --> New: Restore (R)
    Dismissed --> New: Restore, or Put back in New
    Duplicate --> New: Restore
    New --> Promoted: Promote, Promote as one, Attach
    Shortlisted --> Promoted: Promote, Promote as one, Attach
    Dismissed --> Promoted: Promote, Attach
    Duplicate --> Promoted: Promote, Attach
    Promoted --> New: its article is deleted, or Undo
    Promoted --> Shortlisted: Undo, when it was shortlisted
    New --> [*]: pruned after RetentionDays
    Dismissed --> [*]: pruned after RetentionDays
    Duplicate --> [*]: pruned after RetentionDays
```

Notes on the diagram:

- Any decision except promotion can be made from any state but Promoted (`IntakeService.SetAsync` excludes Promoted).
  A decision on a promoted item is refused: "That item is already an article."
- **Promoted is final** except in two cases: deleting the article it made (`ArticleService.DeleteAsync`) puts
  each item back in New with no article; and the toast's Undo after *Promote and keep triaging*
  (`IntakeService.UndoPromoteAsync`) puts each item back exactly as it was before the promote (see below).
- **Shortlisted and Promoted items are never pruned.**
- A promotion that failed after the claim gives every item back as it was (see below). A claim that never finished
  (the server stopped part way) can be taken over after 5 minutes (`IntakeService.ClaimTimeout`).

| Decision | Method | What's written |
|---|---|---|
| Shortlist | `ShortlistAsync`, `ShortlistManyAsync` (a group's "Shortlist the N", only items still New) | `Status`, `StatusByName`, `StatusAtUtc` |
| Dismiss | `DismissAsync`, `DismissManyAsync` ("dismiss the rest", only items still New) | The reason (any short text; offered: Not relevant, Already covered, Out of scope, Low quality, Paywalled) in `DismissReason` |
| Duplicate | `MarkDuplicateAsync(id, ofId)` | `DuplicateOfId`: the item named, or by default its `SimilarToId`. An item can't repeat itself. |
| Restore | `RestoreAsync` | Back to New, the stamps cleared |
| Undo a shortlist or dismissal | `UndoDecisionAsync(id, decided, at, before)` (the toast's Undo after S or X on a new item) | Back to New as it was: no one's stamp, and the time it had in New (`TriageDecision.Before`: none, or when it was put back in New, so an old item put back doesn't drop into Older or get pruned), only while the item still carries this person's decision stamped `at` (the `TriageDecision` that `ShortlistAsync` and `DismissAsync` return), so a colleague's decision since stands, the same one made again included. Offered only when the decision replaced New, which the service checks as it writes (`TriageDecision.FromNew`): a stale row may still show New after a colleague's decision, and putting that item in New would be wrong. |
| Dismiss the same story | `DismissSameCveAsync(id, shown)` | Dismisses as "Already covered" the rows shown as sharing a CVE, only those still New |

Every decision is one `ExecuteUpdate` statement whose `WHERE` clause re-checks the state as it writes. A dismissal that
lands a moment after a colleague's promotion therefore changes nothing, rather than marking the promoted item
dismissed with its article still pointing at it. **Feed items aren't audited**: who decided and when is kept on the
item itself.

## Promoting an item

Clicking a title, or pressing P, opens the inline promote form (`PromoteForm`): title, classification, priority (the
suggested one preselected, with its reason), TLP, and a tick, **Add to today's brief**. The form has two ways out:

- **Promote and write** (Enter, the form's submit and its main button) promotes and opens the draft. Before it
  navigates, `rows.js` (`remember`) rewrites the current history entry with the tab, filters and row, so Back returns
  to the same place.
- **Promote and keep triaging** (Shift+Enter, which `triage.js` turns into a press of the button) promotes and stays on
  the inbox. The row leaves the tab and the next line is selected, as after S or X, with focus on it. An open reading
  pane follows the new selection with text already kept; nothing is fetched. A toast says what was made, with
  **Write it** (a link to the draft) and **Undo** (Alt+Z too). Triaging a whole inbox first and writing afterwards
  costs no page changes; the drafts are on the Promoted tab, on Articles, and on the brief if ticked.

Both go through `TriagePromoter.PromoteAsync`, which calls `IntakeService.PromoteOrJoinAsync` unchanged, so the
permission (`WriteArticles`), the TLP rules, the claim and the audit are the same as before.

**Add to today's brief.** With the tick, the draft goes on the end of the running order of the brief for
`BriefService.CurrentDate` (today, or the next working day on a weekend or holiday), started if there's none, as the
editor's *Add to today's brief* does (`GetOrStartAsync`, then `AddArticleAsync`). Building a brief needs
`WriteArticles`, checked before anything is claimed. The tick starts **on for the brief's presenter** (the rotation's,
for that day, with cover and swaps) and off for everyone else. Whatever the analyst then chooses is kept as they left
it, separately for days they present and days they don't (`UserPreferences.TriagePromoteToBriefPresenting` and
`TriagePromoteToBrief`), so a presenting week's choice doesn't carry into the next week. It's two steps, not one transaction, on purpose: the promote is what
was asked for and stands on its own. If the brief can't take the draft (it has been sent, or a colleague changed it at
that moment), the draft is kept and the toast says why it isn't on the brief. Adding is one save that re-checks the
brief as it writes, so a draft is never half on a brief. A draft a colleague made first (the promote joined theirs) isn't
put on the brief: it's theirs to place.

**Undo** (`IntakeService.UndoPromoteAsync`, with the `PromoteUndo` the promote returned) deletes the draft, takes it off
the brief the tick put it on (the running order closes up), and puts each report back exactly as it was before the
claim: its status (New or Shortlisted), who decided it and when, and any dismiss reason or duplicate link. If the
promote started that brief, and nothing else has changed it or been put on it since, the brief goes too; a brief that
was there already, or one someone has changed since, stays, just without this article.

Undo is refused ("Nothing to undo: the draft has been worked on since") once the draft is someone's work, so a tag or
an AI draft made after *Write it* opened it in another tab is never deleted by Alt+Z. The promote keeps a snapshot of
the draft as it left it: its edit version, when it was last changed, and how many rows of every table that points at
an article refer to it. That list of tables is read from the data model's foreign keys (`Intake/Referrers.cs`), not
kept by hand, so tags, adversaries, products, links, AI drafts, reviews, actions, screenshots and any table added later
all count. Undo goes ahead only while all of that is unchanged, its reports are still the ones this promote claimed,
and it's on no brief but the one this step put it on, which hasn't been sent. A test lists today's tables
(`TriagePromoteUndoTests`), so a new one gets a look. Everything happens in one save, so it's all or nothing, and the
article's deletion and the brief's change are audited as they are from their own pages. An Undo pressed while another
step on the page is still saving waits for it (up to 10 seconds), and otherwise says it wasn't done, rather than
dropping it. *Promote and write* offers no Undo: the editor's *Delete draft* is the way back there, which puts the items
in New.

The toast's *Write it* link, like any toast link (`ToastService.ToastLink`), may only be a path in TIDE ("/articles/…");
anything else is refused as it's made.

What the draft gets (`IntakeService.PromoteManyAsync`, then `ArticleService.CreateAsync`):

- the chosen title, or the item's (cut to the article's maximum);
- the source's name and the item's link as `SourceName` and `SourceUrl`, and its published date;
- the chosen TLP, or the source's `DefaultTlp` (for a group, the most restrictive of the sources');
- the chosen classification and priority (`Article.Classify`, so a threat's empty "why it matters" starts at AMBER);
- the item's CVEs (up to 50).

The feed summary is **not** copied into the bottom line: it's the publisher's words, easy to leave in a brief by
accident. The editor shows it beside the bottom line to rewrite from, with a button to start from it on purpose.

### Claiming the item

```mermaid
sequenceDiagram
    autonumber
    actor A as Analyst
    participant T as Triage.razor
    participant I as IntakeService
    participant Db as Database
    participant Ar as ArticleService
    A->>T: Promote and write, or Promote and keep triaging
    T->>I: PromoteAsync(id, form)
    I->>I: check the form as a save would
    I->>Db: read the items
    alt every item already made one article
        I-->>T: that article's id
    else
        I->>Db: BEGIN, claim in one UPDATE where not Promoted
        alt fewer rows claimed than asked
            I->>Db: ROLLBACK
            I-->>T: refused, someone else is promoting it
        else all claimed
            I->>Db: COMMIT
            I->>Ar: CreateAsync(title, source, url, tlp)
            I->>Db: classify, CVEs, other reports as ArticleLinks, item.ArticleId
            alt anything after the claim fails
                I->>Db: delete the half-made article, give the items back
                I-->>T: error
            else
                I-->>T: article id
            end
        end
    end
    alt Promote and write
        T->>T: remember the triage address
        T->>A: open /articles/id
    else Promote and keep triaging
        T->>T: re-read the inbox, select the next line
        T->>A: toast: Write it, Undo
    end
```

Two analysts promoting the same item at once make one article: the second is told who is promoting it, or, once
that's done, is sent to the same article.

## Several reports of one event

### Same CVE

New items sharing a CVE are shown as one story (`InboxRow.SameCve`, `SharedCve`). Once one is promoted or attached, the
rest can be dismissed as already covered in one click (`DismissSameCveAsync`).

### Attach to…

Any item still to decide can be kept as another report of an existing article instead of becoming a new one
(`IntakeService.AttachAsync`). The picker (`AttachTargetsAsync`) offers drafts from the last 14 days
(`BriefService.CandidateDays`), ready articles of any age, and articles on today's brief, never one already presented or
on a brief that was presented or sent.

Attaching:

- adds an `ArticleLink` (its link, title, outlet, date, who added it), unless the article already has that canonical
  address;
- copies the item's CVEs the article doesn't have, up to 50 in all, and then bumps the article's `EditVersion`, so an
  editor open on it is told rather than saving over them;
- raises the article's TLP to the strictest of the items' sources' default TLPs when it is lower (as Promote as one
  would have set it), so a report's link never goes out at a lower marking than its source's; this bumps the
  `EditVersion` too;
- marks the item Promoted with `ArticleId` set to that article, in one transaction with the link.

An article already presented, or on a brief that was presented or sent, is refused ("Promote this item as a follow-up
instead") unless the caller passes `evenIfPresented`. Coverage on the row says which it is (`Coverage.Attachable`).

**Attach in one step.** When an article already covers a report and can still take it, the decision's main button is
*Attach to “<title>”* (the title cut short on screen, whole in the button's name), and P still promotes. A covered
same-event group gets *Attach all N to “<title>”*, and the context rail's *Same event* has *Attach both* or *Attach
all*. These go through `IntakeService.AttachAllAsync`, which shares `AttachAsync`'s permission check, link and CVE
writes and audited save: every report attaches, or none does. Its claim takes only reports nobody has claimed and must
take all N; otherwise it rolls back and names the report and who took it. A promote that loses the same race says so
("Not promoted: … already put it in this article."), and two attaches at once never link a report twice.

### Looks like one event

`TriageGroups.Find` suggests groups each time the inbox loads, in New and Shortlisted, over the items shown. **It stores
no group.**

- Two items join when they were published within `Intake:GroupWindowHours` (48, 12 to 96) of each other and share a
  CVE, or at least two distinctive headline tokens of which one is a name. Distinctive means capitalised or product-like
  words and amounts (money counts by its scale, since outlets round it differently). Common words, the words every
  security headline uses (hack, breach, flaw, critical, patch…), the administrator's extra words
  (`Intake:GroupIgnoredWords`) and the publisher's own name don't count.
- Groups are connected runs of such pairs, joined tightest pair first, held to 8 items (`TriageGroups.MaxSize`).
- A group is offered only with two or more items from two or more feeds.

Triage shows a group as one line that opens to its reports' own rows. *Shortlist the N* and *Dismiss the N* (S and X
on the group's line) act on every report still New, once confirmed. The single item's dismiss reason isn't on a
group's line, so dismissing a group asks for the reason in its confirmation, the same dialog as *Dismiss all*.

![A same-event group selected and opened in Triage](../screenshots/doc-triage-same-event.png)

1. The group, as one line ("Looks like one event: 2 reports · 2 feeds"), opened to its reports' rows.
2. The decision bar for the group: here an article already covers it, so *Attach all 2 to "…"* comes first, then
   *Promote as one*, and *Not the same: split*.
3. *Same event* in the context rail: each report with its source, *Attach both* and *Not the same*.

**Not the same** (`IntakeService.SplitAsync`) splits a group for everyone: a `TriageSplit` row per report under one
`Batch`. Two reports sharing a batch never pair again; each can still group with others. The newest report notes who
split it, with **Undo** (`UndoSplitAsync`, deletes the batch; anyone who triages can). Both are audited and heard on
the triage topic. A report's split rows go with it when it's pruned (cascade).

**Promote as one article** (`IntakeService.PromoteOrJoinAsync`, 2 to 8 reports):

```mermaid
sequenceDiagram
    autonumber
    actor A as Analyst
    participant I as IntakeService
    participant Db as Database
    participant Ar as ArticleService
    A->>I: PromoteOrJoinAsync(ids, form)
    I->>Db: BEGIN transaction inside the execution strategy
    I->>Db: UPDATE FeedItems SET Promoted WHERE id IN ids AND claimable
    alt claimed fewer than all
        I->>Db: ROLLBACK
        I-->>A: none promoted, look at the group again
    else claimed all
        I->>Db: COMMIT
        I->>Ar: CreateAsync from the newest report, strictest source TLP
        loop the other reports, newest first
            I->>Db: ArticleLink and missing CVEs, item.ArticleId
        end
        I->>Db: SaveChanges
        I-->>A: article id
    end
```

Every report is claimed whole or not at all. A failure after the claim removes the article and gives every report back.

## Reading the article in triage

V opens the selected item's article in a pane beside the list (`ReadingService.ReadAsync`). It's fetched once through
`IOutboundHttp`, the body found by `Assist/ArticleText` with the source's selector, and adverts taken out
(`ArticleCleanup`: ad-slot classes and ids, `Intake:AdSelectors`, `Intake:AdLabels`, and the source's
`ArticleRemoveSelector`). CVEs, indicators and products on Our stack are marked. A source set to `ArticleFetch.Never`
isn't fetched. The AI provider is never asked: this is TIDE's own fetch.

The text is kept as a `FeedItemText` for `Intake:ReadingDays` (7), so a colleague reads it without fetching again and
the editor's "Draft from the sources" starts with it. It's for reading inside TIDE only: never sent, exported or shown
to readers. It goes with its item.

## Learning from the team's decisions

- **Likely used.** New and Shortlisted can be sorted by what the team promoted from items like each one, over the last
  90 days (`TriageLearning.WindowDays`) or as long as dismissed items are kept, with at least 3 decisions of history
  (`MinHistory`). Each row says why in counts. Items naming what we run, a watched adversary or a KEV-listed CVE stay on
  top. Nothing is trained or stored: the counts are worked out from the items still kept. The sort choice is kept in the
  browser (`triage.js` `pref`); a link to an item (`at=`) shows the page that holds it in that order.
- **Missed this week?** (`IntakeService.MissedAsync`) Dismissed items from the last 7 days that name a KEV-listed CVE no
  article covers, or a watched adversary no recent article is tagged with, five at a time, each with "Put back in New"
  and "Right to dismiss" (`KeepDismissedAsync`, with "All N were right to dismiss" for every item listed). Right to
  dismiss stamps the item (`DismissKeptByName`, `DismissKeptAtUtc`), so the check stops asking about it for everyone,
  and colleagues' open pages hear it; the toast's Undo is `UndoKeepDismissedAsync`, which takes back only that keep. The
  stamp counts only while it's newer than the item's last decision (`FeedItem.DismissKept`), so an item put back and
  dismissed again is asked about again.
- **Source health** (`IntakeService.SourceHealthAsync`, administrators) shows items a week, how many were decided and
  promoted, the last promoted, and the median time to triage. A source with 10 or more items in 60 days and none
  promoted or shortlisted is suggested for pausing.

## Retention and pruning

Once a day, `IntakeService.PruneAsync` deletes items fetched more than `Intake:RetentionDays` (90, at least 7) ago that
are still New, Dismissed or Duplicate. A New item put back in New within that time is kept until that long after it
was put back. An item the feed gave no date is kept, New or decided: with no date to keep it out, a feed still listing
it would bring it back at the top of New. So is a dismissed or duplicate one dated when it was fetched. Items that pointed at a pruned one (`SimilarToId`, `DuplicateOfId`) keep standing
with the link dropped. The delete re-checks the state as it runs, so an item a colleague promoted, attached or
shortlisted since it was read stays. Its `FeedItemText` and `TriageSplit` rows go with it (cascade). Each prune keeps
its cutoff in the `Intake:PrunedBefore` setting (it never moves back), which the poll uses as above.
`ReadingService.PruneAsync` drops kept texts older than `ReadingDays`.

## Permissions

| Activity | Needs | Checked in |
|---|---|---|
| Open Triage, read the inbox, decide, promote, attach, split, read in the pane, Pull now | `WriteArticles` (Analyst, Admin) | `Triage.razor` policy; `IntakeService.RequireTriage`; `ReadingService` |
| Read CVE records | `ReadTeamEdition`, or a seat in a live meeting | `CveService.GetAsync` |
| Poll now, change sources, refresh CVE data now, source health | `Administer` | `IntakeService.RequireAdmin`; `CveService.EnrichNowAsync` |
| Propose an item through the API | An API token with `triage:propose` | `Api/` and `IntakeService.ProposeAsync` |

## Edge cases and the guards that handle them

| Situation | Guard |
|---|---|
| Two analysts promote the same item at once | One-statement claim inside a transaction; the second is sent to the article or told who's promoting it. |
| A colleague dismisses an item just as you promote it | Decisions are conditional `ExecuteUpdate`s that skip Promoted items. |
| A promotion fails after the claim | The catch deletes the half-made article and restores each item's status, stamps and reason. |
| The server stops mid-promotion | The claim is stale after 5 minutes and can be taken over. |
| Attaching while a colleague promotes the same item | The attach claim checks the item isn't someone else's article, in one transaction with the link. |
| Attaching to an article open in an editor | The article's `EditVersion` moves when a CVE is added; the editor's save is refused as stale. |
| Two pulls of one source | `SourcePollGuard`; the scheduled pass skips it, a second manual pull is refused. |
| Two sources polled at once that list the same new link | The unique `UrlHash`; the poll that saves second skips that item as a repeat and keeps the rest. |
| A feed with a hostile DOCTYPE or bad characters | Parsed without the DTD; bad control characters become spaces. |
| A redirect to an internal address | `AddressPolicy` is checked on every hop and connection. |
| A long-dead feed | Interval doubles per failure, up to 16 times. |
| A feed that still lists pruned items | Items published before the retention cutoff, or before the last prune's cutoff, aren't taken in. Items with no date aren't pruned, so they're still known. |
| Feed items kept raised after a prune | The last prune's cutoff still holds, so pruned items don't come back as New. |
| A feed with impossible dates | A wrong day name is ignored, a date before 1995 is no date (so the item isn't dropped as old), and a date after the fetch becomes the fetch time. |
| Two first proposals from one API caller at once | The unique source name; the loser reads the winner's source. |
| The same address proposed twice at once | The unique `UrlHash`; the second returns null. |
| An ETag longer than its column | Dropped rather than cut, so the next poll is a plain one. |
| A source's address or filter changed while it's being polled | That poll doesn't store the feed's ETag and Last-Modified (the source's `EditVersion` moved), so the next one reads the feed whole. |
| An NVD answer that isn't JSON | The run stops with nothing marked, and the error says so. |
| An invalid setting hand-edited into the server's file | The pass logs it and tries again in a minute; the app keeps running. |
| Pruning races a promotion | The delete re-checks the state as it runs. |

## Where it lives in code

| Concern | Code |
|---|---|
| Entities | `src/Tide.Domain/Entities/Intake.cs` (`Source`, `FeedItem`, `FeedItemText`, `TriageSplit`, `Story`, `CveRecord`) |
| States and kinds | `src/Tide.Domain/Enums/AppEnums.cs` (`FeedItemStatus`, `SourceKind`, `SourceReliability`, `ArticleFetch`) |
| The pipeline, inbox, decisions, promotion, attach, splits, API proposals, pruning | `src/Tide.Application/Intake/IntakeService.cs` |
| Settings | `src/Tide.Application/Intake/IOutboundHttp.cs` (`IntakeOptions`); `src/Tide.Application/Intake/CveService.cs` (`CveOptions`) |
| Parsing, canonical URLs, title matching | `src/Tide.Application/Intake/FeedParsing.cs` (`FeedParser`, `TitleMatch`), `src/Tide.Domain/Common/UrlCanonicalizer.cs` |
| Feed filter | `src/Tide.Application/Intake/FeedFilter.cs` |
| Sponsored filter and its log | `src/Tide.Application/Intake/SponsoredFilter.cs` (`SponsoredFilter`, `SponsoredLog`) |
| Grouping | `src/Tide.Application/Intake/TriageGroups.cs` |
| Likely used, source health, missed | `src/Tide.Application/Intake/TriageLearning.cs`; `IntakeService.SourceHealthAsync`, `MissedAsync` |
| Pull now, one poll at a time | `src/Tide.Application/Intake/SourcePulls.cs` (`SourcePollGuard`, `PolledSource`, `PullTooSoonException`) |
| Reading pane | `src/Tide.Application/Intake/ReadingService.cs`; `src/Tide.Application/Assist/ArticleText.cs`, `ArticleCleanup.cs` |
| CVE enrichment and suggestions | `src/Tide.Application/Intake/CveService.cs` |
| Promote form | `src/Tide.Application/Intake/PromoteForm.cs` |
| Background poller | `src/Tide.Web/Services/IntakeHostedService.cs` |
| Outbound client | `src/Tide.Infrastructure/Notifications/OutboundHttp.cs` |
| Triage page and keys | `src/Tide.Web/Components/Pages/Triage.razor`; `src/Tide.Web/wwwroot/js/triage.js`, `rows.js` |
| Sources administration | `src/Tide.Web/Components/Pages/Admin/SourcesAdmin.razor`, `SourceHealthPanel.razor` |
