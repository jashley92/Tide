# The brief and the meeting

How a day's brief is built, made ready, presented at the morning meeting and reopened when a meeting was ended by
mistake. It covers Today, the brief page, the team's opening note, present mode, the live meeting (joining, following,
hands, notes, attendance, handing over) and what ending the meeting changes. Sending the brief afterwards is on
[distribution.md](distribution.md); who presents on which day is on [rotation.md](rotation.md); the opening numbers
are on [metrics-and-trends.md](metrics-and-trends.md).

**Contents**

1. [The day at a glance](#the-day-at-a-glance)
2. [Today](#today)
3. [Starting a brief](#starting-a-brief)
4. [Building the running order](#building-the-running-order)
5. [The title slide line and the team's opening note](#the-title-slide-line-and-the-teams-opening-note)
6. [Brief status](#brief-status)
7. [Marking the brief ready](#marking-the-brief-ready)
8. [Present mode](#present-mode)
9. [The live meeting](#the-live-meeting)
10. [Ending the meeting](#ending-the-meeting)
11. [Back to ready: reopening a meeting](#back-to-ready-reopening-a-meeting)
12. [A past day's brief](#a-past-days-brief)
13. [Permissions](#permissions)
14. [Edge cases and the guards that handle them](#edge-cases-and-the-guards-that-handle-them)
15. [Where it lives in code](#where-it-lives-in-code)

## The day at a glance

```mermaid
flowchart LR
    Triage["Triage<br/>promote items"] --> Write["Write<br/>articles to Ready"]
    Write --> Order["Order<br/>running order, notes,<br/>Mark ready"]
    Order --> Present["Present<br/>live meeting,<br/>End the meeting"]
    Present --> Send["Send<br/>two editions,<br/>or Distribute or Not sent"]
    Present -.->|"undiscussed, ticked to carry"| Next["Next working day's brief"]
    Present -.->|"Back to ready"| Order
```

These are the five steps of `BriefSteps` (`Briefs/BriefProgress.cs`), shown as a strip at the top of Today and the brief
page. Each says where it stands ("2 of 5 need work"); the first still to do is Current, and one passed with something
left behind is Attention. Triage is never "done": the feed is never finished.

## Today

![Today](../screenshots/brief-todays-numbers.png)

![Today's step strip](../screenshots/doc-today-steps.png)

1. **Triage**: new items waiting in the feed.
2. **Write**: how many of the brief's articles are ready.
3. **Order**: the running order, marked *Now* when it's the next step, with what's still missing (not marked ready, a number not entered).
4. **Present**: the meeting time.
5. **Send**: the editions to send.
6. The one main button for whichever step is next (here *Mark ready*).

Today (`/`, `Components/Pages/Home.razor`) is where the presenting analyst starts. It's the brief page drawn for the
current brief date (`BriefPage` with `AsToday`, the date from `OrgClock.CurrentBriefDate` in the organization's time
zone). Left open overnight, it moves on to the new brief date at the organization's midnight (`BriefPage.DayMayHaveTurned`),
so Start the brief, Add and Present act on that day's brief; while one of the page's own actions runs, or the opening
note or the meeting's details are typed and not saved, it waits a minute at a time and shows the past-day note
meanwhile. Someone without the team edition (a Reader, a Visitor) is sent to `/published` instead. It shows:

- the step strip, with one main button for whichever step is next (`BriefSteps.Next`: Mark ready, Present, Send, Post
  to SharePoint, or read it as sent). The step it's on also shows in the top bar of every page, as a link back to
  Today ("Brief 10:30 AM · step 3 of 5 · Order"; see [the brief chip](../architecture/frontend.md#layout-and-navigation));
- a brief is Sent from its first real send, but while one of the two editions (security team and company-wide) has
  gone and the other is still to go, Today's header status, the note under it, the strip's Send step and the brief chip
  all say **1 of 2 sent**, and the next step is still Send (`BriefSteps.PartlySent`). They say **Sent** only once both
  have gone, or once the one that went is the only edition with anything in it;
- under the strip, from `Intake:PulledBy` on a working day, how many polled feeds haven't been pulled since (and aren't on
  schedule), with **Pull all** (see [intake-and-triage.md](intake-and-triage.md#feeds-not-pulled-since-the-morning));

  ![Today's word on feeds not pulled since the morning, under the step strip](../screenshots/today-feeds.png)

  *Under the step strip: the feeds not pulled since 8:00, one of them failing, with Pull all.*
- the running order, then the team's opening note (read-only until **Edit**), then **My actions**, **Not on a brief
  yet** (for whoever writes the brief: Ready articles never on a brief, then their own drafts, each with *Add*; on a
  day with no brief, *Add* starts it) or **Recently presented** for everyone else, and today's numbers.

The cards that sit beside the brief are in the context rail, "Beside the brief" (`Components/Today/`): the **edition
check**, **your teams' queue** (their teams' open actions that are theirs or nobody's, up to 8, with *Take it* on those
nobody holds; a colleague's take in the
meantime is refused and names who took it), **Escalated**, **reviews asked of you**, the **meeting** (when, the
presenter, and the title slide line, changed in place with *Change presenter* and *Title slide line*), **coming up**
and the brief's **history**. From 1500px wide the rail is docked beside the brief and `]` hides it; below that it's
shut, and **Context** in the top bar, or `]`, opens it over the page. A past day's brief (`/briefs/{day}`) has the same
rail. A colleague's save never replaces what you're typing in the meeting form or the opening note: a "changed
elsewhere" notice shows beside the form instead. Nor does your own action on the page (a move, add, remove, Mark
ready, a Fix, Take it, or saving the other of the two), or one in the Send dialog that leaves the brief open (*End the
meeting*, a send the relay refused, a send settled as not sent): only saving it, or Cancel, does. In the meeting form, the
presenter or the title slide line (with its marking) you haven't changed follows what's saved, so saving the line never
puts back a presenter a colleague or an approved swap changed. One you both changed stays flagged, and its save is
refused, until you reload or cancel. A save of the opening note over a colleague's newer one is refused too, as it is in
present mode; their change to the rest of the brief doesn't stop it.

## Starting a brief

There's at most one brief per `BriefDate` (a unique index). `BriefService.GetOrStartAsync(date)` returns it, or starts
it when an analyst first opens it:

| Field | Set to |
|---|---|
| `BriefDate` | The day. Refused on a weekend or holiday (`OrgClock.Days.DayOffReason`, ADR [0018](../decisions/0018-holidays-are-days-off-like-weekends.md)). |
| `AnalystId`, `AnalystName` | Who the rotation names for that day (`IPresenterLookup`), else the analyst starting it. A past day's brief is presented by whoever starts it. |
| `PresentedByName` | Whoever held the live meeting's presenter's seat ("Pat", or "Pat and Sam" when it changed hands): written as the meeting starts and each time it changes hands (`BriefService.RecordPresentersAsync`), so a meeting dropped once everyone left, or lost to a restart, and then ended from the brief page still names who ran it; and again as it ends, the final word. Not changed once the brief is sent. The brief page and the editions say "Presented by" this, else `AnalystName` (presented without a live meeting). Back to ready clears it, and so does choosing a presenter with *Change presenter* (`SetDetailsAsync`; the brief's own analyst can be chosen too) and the rota handing the day to someone else (`RotationService.FollowAsync`), so a meeting started by mistake and dropped doesn't keep naming its starter. Saving only the title slide line leaves it. |
| `TeamNote` | The latest earlier brief's note, so standing items roll forward. A note cleared on that brief stays cleared. |
| `Status` | Draft. |

Two analysts opening today's brief at once both try to insert; the unique date makes the second save fail, and it
reads the first one's brief.

## Building the running order

The brief page (`/briefs/{day}`, `Components/Pages/BriefPage.razor`) holds the running order: drag, or move up and down,
with removal you can undo.

| Action | Code | Rule |
|---|---|---|
| Add article (N ready, M drafts) | `BriefService.CandidatesAsync`, `AddArticleAsync` | Offers articles not on this brief: created in the last 14 days (`CandidateDays`), any Ready article, and a Draft that has been on a brief before. Ready first, then newest. An article that went out on a brief sent without a meeting shows as presented. Adding one already there does nothing. When one of several picked can't be added (deleted meanwhile), the rest still are, and the page says which wasn't and why. |
| Remove | `RemoveItemAsync` | Undo puts it back at its old position as it came off (`PutBackAsync(…, removed, at)`: its discussed tick, where it was carried from, and its status before the meeting), on the brief it came off even if the page has since moved to another day. |
| Move, reorder | `MoveItemAsync`, `ReorderAsync` | Positions are renumbered from 0. |
| Add to today's brief from the editor | `ArticleEditorPanel.AddToTodaysBrief` | Saves the article first if it has unsaved edits, then `GetOrStartAsync` and `AddArticleAsync`. |
| A flash went | `DistributionService.CarryFlashedAsync` | Once the relay takes a [flash](distribution.md#flashes), the article goes on the earliest brief dated today or later whose meeting hasn't been held (one presented but not yet sent is skipped); with none, today's, started, on a working day before the meeting time, or else the next working day's, started, unless it's on one already. Once, at the send: taken off, it isn't put back. The row says "Flashed Tue 15:04" (`DistributionService.FlashedAsync`). |

Every change to the brief or its items moves `Brief.EditVersion` (`BriefService.Touch`), which is how a send confirmed
before the change is refused. Once the brief is Sent, its running order, presenter and title slide line are fixed
(`BriefService.Editable`, `SetDetailsAsync`). The running order is also held while a real send is with the relay or
its outcome is unknown (`BriefService.SendPendingAsync`): that send finishes the brief with the articles on it when it
lands or is settled as gone, so they stay as the email froze them, and nothing can be carried onto it. Its articles stay editable; a mistake after a send is put right by a
[correction](distribution.md#corrections-after-a-send).

The running order shows each article's readiness gaps (`BriefService.Readiness`, which runs `ArticleChecks.For` with
the company-wide ceiling). A gap with a one-click fix has its button beside it: **Set to AMBER**, for a threat whose
"why it matters" would reach the company-wide edition, calls `ArticleService.MarkWhyItMattersAmberAsync` with the
article's edit version as the page showed it. Beside it, **Keep it** records that the paragraph is meant to reach the
company-wide edition at the marking it has (`ArticleService.KeepWhyItMattersAsync`): it changes no marking and no
edition, and stores the marking kept, a hash of that marking and the text, who and when (migration
`WhyItMattersKept`). The warning then stops showing, and returns by itself when the text or the marking changes. The
history reads "Kept “Why it matters” at TLP:CLEAR". Both are for people with `WriteArticles`, on a brief that isn't
Sent, refuse a stale edit version or an article not on that brief, and are audited and heard like any save of the
article.

A P1 or P2 threat with no confidence shows *No confidence set* with **Low**, **Moderate** and **High** buttons
(`ArticleService.SetConfidenceAsync`): one click saves that level, with the same rules (`WriteArticles`, a brief that
isn't Sent, the edit version the page showed), and only ever fills an empty value. See
[writing-articles.md](writing-articles.md#confidence).

The **edition check**, in the context rail, counts the articles each edition will carry and lists only the
exceptions (`EditionChecks.Exceptions`): what is partly included, left out, or goes out with a warning. How the
editions are cut is on [architecture/editions-and-tlp.md](../architecture/editions-and-tlp.md).

Colleagues see changes live: the brief's topic on `ChangeFeed` re-reads the page, the "Add article (N ready, M drafts)" count
and an open Add articles picker (which keeps what's ticked).

## The title slide line and the team's opening note

Two different notes, often confused:

| | Title slide line | Team's opening note |
|---|---|---|
| Field | `Brief.Intro`, `Brief.IntroTlp` | `Brief.TeamNote` |
| What | One optional line on the title slide | What's coming up and the week's phishing trends, in Markdown |
| Marking | Its own TLP; an edition whose ceiling is below it leaves it out, and one that carries it is marked at least that high | None: it belongs to the security team edition alone |
| Set by | `BriefService.SetDetailsAsync` (with the presenter) | `BriefService.SetTeamNoteAsync`, at most 4,000 characters (`TeamNoteMax`) |
| Rolls forward | No | Yes: a new brief starts with the latest earlier brief's note |
| Where it shows | Title slide, both editions within their ceilings | Its own slide straight after the title (key `note`), and a short section before the numbers in the team email |
| Never in | An edition below its TLP | The company-wide edition, its email, the SharePoint copy, the archive, the API |

The meeting form's save passes the details it started from (`BriefDetails`): what wasn't changed there keeps what's saved
now, and what someone else changed too is refused (`StaleEditException`).

Both are refused once the brief is Sent: the note went out in the team email as it was then. Every rendering asks the
edition whether to show the note (`BriefEdition.ShowTeamNote`), so there's one place that decides.

**Suggest a title slide line.** In the meeting card's form, under the line, an analyst can have the line drafted
([ADR 0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md), `ProseAssistService`) from the titles and bottom lines of
the brief's articles in the team edition cut at the lower of `Ai:MaxTlp` and that edition's ceiling. With no AI provider,
*Copy a prompt* copies the instructions, the JSON schema and that material for an approved tool, and the answer is pasted
back. The answer is checked as a report assessment's is (any number the articles don't state is named), and *Use it*
puts it in the box, unsaved, with its TLP set to the highest of the articles it read. A TLP marking written in an
article's title or bottom line counts as it does in the editor: above the cut nothing is sent or copied, and the message
quotes it; within it, it raises the line's TLP. Not once the brief is sent.

## Brief status

```mermaid
stateDiagram-v2
    [*] --> Draft: GetOrStartAsync, or a carry starts it
    Draft --> Ready: Mark ready, articles all ready
    Ready --> Draft: Back to draft
    Draft --> Presented: End the meeting
    Ready --> Presented: End the meeting
    Presented --> Ready: Back to ready, ReopenAsync
    Presented --> Sent: an edition's send the relay took
    Draft --> Sent: sent without a meeting
    Ready --> Sent: sent without a meeting
    Presented --> Sent: marked distributed, email off
    Presented --> Sent: finished as not sent, email on
    Draft --> Sent: distributed or not sent, without a meeting
    Ready --> Sent: distributed or not sent, without a meeting
    Sent --> Sent: a later real send of a brief finished as not sent
    Sent --> [*]
```

`BriefStatus` has four values: Draft, Ready, Presented, Sent. "Distributed" and "Not sent" are not statuses; they're a
Sent brief with `DistributedAtUtc` or `NotSentAtUtc` set. `BriefSteps.StatusLabel` reads them for people ("Distributed",
"Not sent", "SharePoint to post"). The transitions into Sent are on [distribution.md](distribution.md#brief-status-after-the-meeting).

## Marking the brief ready

`BriefService.MarkReadyAsync(briefId, true)` moves a Draft brief to Ready. It's refused with no articles ("Add an
article first.") or while any article on it has a blocking readiness gap ("Not ready yet: …", naming up to three).
`MarkReadyAsync(briefId, false)` puts it back to Draft. Either does nothing on a Presented or Sent brief. Ready is a
signal to the team, not a lock: the running order stays editable.

## Present mode

![Opening metrics slide](../screenshots/present-metrics-slide.png)

Present mode (`/present/{day}`, `Components/Pages/Present.razor`) is a full-screen, keyboard-driven deck
(`wwwroot/js/present.js` handles the keys and full screen). The slides, in order, each with a stable key so a follower
lands on the same one however many slides their page has loaded:

| Slide | Key | Shows |
|---|---|---|
| Title | `title` | The date, the presenter, the title slide line if the edition carries it, the articles in order (number, kind, priority, KEV where an article names a KEV-listed CVE), what comes first ("First: the opening note and the numbers.") and what comes after the articles ("After the articles: 4 actions that need review.") |
| Opening note | `note` | The team's opening note. Team edition only, and only when it isn't blank. |
| Metrics | `metrics:{group key}` | One slide per metric group: tiles and the group's chart. Team edition only. |
| One per article | `article:{id}` | The article as the edition carries it, with "Confidence: High" and its "based on" line (where the edition's ceiling allows) under the bottom line. Screenshots zoom. Its indicators as defanged chips (the first 10, then "+N more"; a chip opens the larger card), on the team edition only, and its CVEs. Each recommended line shows the action it became ("✓ A-2 · In progress · holder"); the article's other actions are listed below. |
| Actions that need review | `open` | The open actions the room should look at, from any brief (below), after the articles and just before the wrap-up. Team edition only, and only when there are any. |
| Wrap-up | `wrap` | Three lists, side by side from 1400px: the recommended lines no action has been raised from yet; who has what, the brief's actions by team and holder, with each team's unheld ones ("nobody yet") last; and the articles not marked discussed. Built from the edition, so nothing above its ceiling is named. |

**Actions that need review** (`ActionService.MeetingActionsAsync`) lists every open action the edition may show that is
overdue, escalated, or has gone too long without an update, each once, at most 8:

- **Too long without an update:** Open or In progress with no update for 2 business days, or Blocked for 5. An
  administrator sets both in Organization settings (**An open action needs review after**, `Org:StaleOpenDays`; **A
  blocked action needs review after**, `Org:StaleBlockedDays`; whole numbers from 1 to 30), and a change counts at once.
  Business days are the organization's: its time zone, weekends off, and its holidays, as due dates count them.
- **An update** is anything a person did: a comment, a status change, a checklist tick, a new holder or due date, any
  other edit. TIDE's own lines (the escalation ladder's, a skipped reminder's) and the emails it sends aren't. The action
  table's "no update for" counts from the same update.
- **Order, most pressing first:** escalated; then P1 and P2 overdue; then Blocked and quiet too long; then the other
  overdue, latest first; then the others quiet too long, quietest first.
- **Each row** names the action (the presenter opens it from there, over the slide or beside it as set), who has it and
  its status; under Waited, every reason it's there ("escalated", "3 days late", "quiet 6 business days (Blocked)") and
  its last update ("last: comment by Sam"); and the one thing the room can do (a quiet one is asked for an update, unless
  reassigning it, finding it a holder or asking what it's waiting on comes first). Closing the action puts focus back on
  its row.
- The title slide counts every action that needs review, not only the 8 shown. The rows are read again when the limits
  change, when the slide is come back to, and after the presenter changes an action from it, for the presenter and
  everyone following alike.
- **Under the table** how many are shown of how many in all, and what's counted; "N more under Actions" when there are
  more than 8 (a link, except for a Visitor).
- An action raised from an article above the meeting's ceiling is neither named nor counted. Everyone following sees
  the same slide; the company-wide edition has none.

The team email's "Still open from earlier briefs" keeps to the overdue and escalated actions.

![The Actions that need review slide](../screenshots/present-needs-review.png)

*Actions that need review: each row's reasons under Waited, its last update, and the one thing the room can do.*

The footer names each slide under its bar (Title, Opening note, each group of numbers, "1 · Edge VPN", Actions that
need review, Wrap-up), shortened to fit; the whole title is in its tooltip and what a screen reader hears. Who is
here and whose hands are up are in the top bar, for everyone: the presence dots, a count ("3 here · all on the same
slide") and the raised hands in the order they went up. A follower raises and lowers their own hand there.

A page without a slide another has (the company-wide edition has no note) shows the title instead. The edition can be
switched on screen; joining a live meeting switches to the team edition. Articles are ticked off as discussed
(`BriefService.SetDiscussedAsync`, `PresentBriefs`).

From an article's slide the presenter can open an action, an Our stack product's card or the article's indicators over
the slide for the room (`LiveMeetings.Open`, `Show`). Anyone who may write articles, presenting or following, can edit
an article's scorecard tags and techniques from **Edit tags** on its slide in the team edition (`PresentTagEditor`,
through `ArticleService.SaveTagsAsync`, so the same stale-edit rule applies); the editor opens on their own screen
only. Following the meeting doesn't take it away: an analyst following has it as the presenter does. Viewers,
Visitors and action owners never see the button, nor does the company-wide edition. Raising actions is on
[actions-and-hunting.md](actions-and-hunting.md).

The slides are the room's: they show what's being discussed and none of the presenter's controls. The presenter's
controls are in **the presenter's rail** beside the slide (docked from 1500px wide, over the slide below that; `]` or
**Rail** opens and shuts it). Over the slide it's a modal dialog, as the context rail's overlay is: the page under it is
inert behind a scrim, Tab stays in it, the slide's keys wait, and Escape, `]` or a click on the scrim shuts it and puts
focus back on **Rail**. It holds, for the slide on screen:

| Slide | The rail |
|---|---|
| Title | Ready to present? (the articles, an opening note not updated with Still current, a number missing with Enter, which goes to its box), and what comes first. |
| Opening note | The note's Edit, and Still current while it's carried over from the last brief. |
| Numbers | A box for each number not entered yet (nothing, once none is missing). |
| An article | Its actions, each its title and then its due date and holder side by side, with Take it (the holder offered as on the action page: the team's members, then, for an analyst, everyone else); its recommended lines, each with one Raise beside it and its kind and team as a chip ("Threat hunt · Identity & Access") that opens their two lists in place; the quick add, collapsed to *Another action* until it's opened (then its title, and a row of its kind and team chip, due date and Add); a meeting note on it, one line until it's written in, with Add note beside it; and Up next, a line at the foot. |
| Wrap-up | What's not raised yet, the articles not discussed (tick to carry each to the next brief), attendance, and End the meeting. |
| Any slide, in a meeting | At the foot, the hands (lower one, or clear them all) and everyone's view (bring everyone here, hand off: choose who, then **Hand off**). |

A bar is pinned at the top of the rail, under its head, and never scrolls away: **Mark discussed** with its `D` and
the slide's state ("Discussed" once it is) on an article's slide, and in a meeting **Lock to me** (on or off) and the
count of hands up, which opens the list of hands. The rest of the rail scrolls under it. One press of `D` is one tick:
holding it down doesn't tick and untick the article, and a press while the last one is still saving does nothing.

![An article's slide with the presenter's rail docked beside it](../screenshots/doc-present-rail.png)

1. The article's actions, each with its due date, holder and *Take it*.
2. A recommended line no action has been raised from yet: *Raise*, and its kind and team as a chip.
3. The quick add, *Another action*, for an action the article doesn't recommend.
4. Your note on the article (Ctrl+Enter adds it). *Mark discussed* (D) is pinned at the top of the rail.

The rail is drawn only on the presenting page (or, with no meeting, for someone who could present). It is never in a
follower's page, whatever the follower may do elsewhere: **raising and working actions during the meeting is the
presenter's, from the rail. Someone following, an analyst included, raises or works an action on the action pages.**
Each of the presenter's steps checks it where it's handled, not only by what's drawn: the page must be presenting the
meeting (or, with no meeting, be someone who could present). A follower's `D`, or any of the rail's steps sent by hand,
changes nothing.

**Rehearsing.** Help's **Learn to present**, for whoever can present, opens present mode on today's brief in
rehearsal: no meeting starts, nobody follows, nothing is shared or saved, and a short guide steps through the title
slide, the rail and `]`, raising an action (pointed at, not done), an action's card, Actions that need review (after
the articles), the wrap-up and ending the meeting. The rail's controls are there but disabled. It isn't offered, and refuses, while the
day's meeting is live. See [rehearsal](../architecture/frontend.md#rehearsal).

**An action beside the slide.** An action opened in the meeting (its title or number on a slide) opens over the slide.
With **In a meeting, an action opens beside the slide** ticked in Organization settings (`Org:ActionBesideSlide`, off
by default, to be turned on after a rehearsal in the meeting room), it opens beside the slide instead, and the slide
narrows for it, so the room reads the two together:

- From 1200px wide the action is a column of the page between the slide and the presenter's rail,
  `clamp(22em, 30vw, 30em)` wide. That's the same width for the presenter and everyone following at the same window
  width, so their slides narrow alike, fit alike (present.js's fit) and the shared scroll lands in the same place.
- With the presenter's rail docked (1500px and wider) the three share the width: the rail keeps its own, the action
  takes its column, and the slide fits in what's left (at least 560px at 1600px wide). The presenter's own slide is
  narrower than the room's by the rail, as it is without an action open. The rail open over the slide covers the action
  too, as a modal.
- Narrower than 1200px it opens over the slide, as without the setting.
- Turned on or off while an action is open, it moves there at once for everyone in the meeting.
- Only the action does: a product's card, the indicators, the CVEs and the tag panel open over the slide as ever.
- Whoever follows sees it where the presenter has it, as they see the card over the slide. It shows no more than that
  card: their own read of the action (a Visitor's only the one open for the room, without its page link or files), and,
  for an action raised from an article above the meeting's ceiling, only its number and title.

![An action open beside the slide, between the slide and the presenter's rail](../screenshots/present-action-beside.png)

*With the setting on, at 1920px: the slide, the action and the presenter's rail side by side.*

## The live meeting

**Start the meeting** makes it live for the team: a banner on every page and a Join button on the brief invite anyone
on the team edition in, or they paste the copied link. It can't start before the brief's day (`MeetingDay`): on a weekend
or holiday, when Today shows the next working day's brief, present mode shows Start the meeting disabled, with "The
meeting can start on Mon Nov 16, the brief's day." beside it and in the wrap-up's place for End the meeting. The brief
can still be prepared and rehearsed.

`LiveMeetings` (a singleton in `Tide.Web`, implementing `IMeetingsInProgress`) holds one live meeting per brief day, in
memory (ADR [0001](../decisions/0001-blazor-server-on-prem.md)): who presents, their slide and its key, how far they've
scrolled, who's on which slide, raised hands, the lock, and the action or card open for the room. **It isn't shared
across a pair of load-balanced servers, and a restart drops it.** What's kept is the database's: `MeetingAttendee` and
`MeetingNote` rows through `MeetingService`.

```mermaid
sequenceDiagram
    autonumber
    actor P as Presenter
    actor V as Colleague
    participant PP as Present page P
    participant VP as Present page V
    participant LM as LiveMeetings
    participant MS as MeetingService
    participant BS as BriefService
    participant Db as Database
    P->>PP: Start the meeting
    PP->>LM: Start(day, briefId, me, circuit)
    alt already started by someone else
        LM-->>PP: refused, so join theirs
    end
    PP->>MS: JoinedAsync, attendee row
    LM-->>VP: Changed, banner and Join button
    V->>VP: Join
    VP->>LM: Join(day, me, canPresent)
    VP->>MS: JoinedAsync, attendee row or back again
    P->>PP: next slide
    PP->>LM: At(slide, key)
    LM-->>VP: Changed, follow to the same key
    V->>VP: raise hand on this article
    VP->>LM: Hand(up, articleId)
    V->>VP: add a note
    VP->>MS: AddNoteAsync(briefId, articleId, text)
    MS->>Db: MeetingNote, publishes the meeting topic
    P->>PP: End the meeting
    PP->>BS: MarkPresentedAsync(briefId, held, carry)
    PP->>LM: End(seat), who left when
    PP->>MS: LeftAsync(briefId, left times)
    LM-->>VP: Changed, meeting over, land on wrap-up
```

What people in the meeting can do:

| Who | Can |
|---|---|
| Everyone in it | Follow the presenter's slide, browse off and come back (unless locked), show in the top bar with the slide they're on, raise a hand on an article or the meeting (`Hand`). |
| With `JoinMeetings` and the team edition (Analyst, Action owner, Viewer, Admin; never a Visitor) | Add someone who was there by name, from the box under *Attended* on the wrap-up slide (the presenter, from their rail), and take off a name they added (`MeetingService.AddAttendeeAsync`, `RemoveAttendeeAsync`). Not in a rehearsal, which has no seat in a meeting, nor on the company-wide edition, which shows no attendance. |
| With `MeetingNotes` and the team edition (Analyst, Action owner, Viewer, Admin) | Take notes, each their own, against the article on screen as they began writing or the meeting as a whole (`MeetingService.AddNoteAsync`, at most 2,000 characters). A note begun on one article stays on it if the slide moves on before it's added, and the box says which article it's on. Edit or delete only their own. |
| The presenter, with `WorkActions` | Raise actions from the rail, from the quick add or a recommended line, each assigned to whoever raises it when they're on that team, else the team's (they can hand it on), and for one of the security team's own teams: an external team's work is split off an action afterwards, so it has a parent to follow it up. Take them (when on their team) or assign them (a team that warns at its limit asks why first, `OverLimitDialog`). The quick add's title is kept per article as it's typed, so a slide moved by the presenter doesn't lose it. An assignee the service turns away (they left the team a moment ago) is said in a toast and that row's list is drawn afresh (`Present.AssignResets`), as the due box is. On the *Open actions* slides, a status that takes a team over a limit that warns asks why too; cancelled or refused, the action is read again and its status list shows the status it has (`Present.RollStatusResets`). |
| The presenter | Bring everyone here (`Summon`), lock everyone to their slide (`Lock`), clear hands, open an action or card for the room, hand presenting to another analyst who's there (`HandTo`; one who left a moment ago is refused in a toast and the list goes back to "Hand off to…"), take off anyone who attended, joined or added by name (`MeetingService.RemoveAttendeeAsync`), mark articles discussed, end the meeting. |
| An analyst, once the presenter has been gone 30 seconds | Take over (`TakeOver`, `LiveMeetings.Grace`). A lock doesn't outlast a presenter who dropped out. |
| A presenter who loses `PresentBriefs` mid-meeting (their Analyst mapping removed) | Nothing more as presenter, within the session's two-minute re-check: the seat asks for the permission each time it would present (`Present.MayPresent`), so they can't move the meeting, open an action or card, hand it on or end it, and the others can take over at once, without the grace. No one can start a meeting, take one over or be handed it without the permission either. Someone left a Visitor reads nothing through a seat they still present from (`MeetingAccess.Seats`). |

**Connections.** A circuit whose connection drops is "away": not shown and not presenting, so a presenter's drop starts
the grace period at once (`SetConnected`). A tab that closes without saying so is cleared with its circuit
(`RemoveCircuit`). A page open before the meeting started whose browser has gone since (a closed tab, a killed
browser) keeps its circuit for minutes, but is away too: the start doesn't seat it, record it as attending or show it as
here. If its connection comes back, it joins then, as anyone does. A meeting with nobody in it for 15 minutes is
dropped (`LiveMeetings.Abandoned`, swept every 10 seconds).

**Attendance.** `MeetingService.JoinedAsync` records a `MeetingAttendee` the first time someone joins (who and when);
joining again keeps the first join and clears the leaving time. Someone the presenter added by name before they joined
in TIDE becomes them, not a second entry. As the meeting ends, `LeftAsync` writes each person's last leaving time.
While the meeting is live, names are added and taken off only from a seat in it on the team edition
(`MeetingService.CanAddAttendees`, from `IMeetingsInProgress.SeatedIn`): each added row keeps who added it
(`AddedById`), and only they can take it off; whoever presents the meeting can take off anyone, joined or added
(`CanRemoveAttendee`). With no meeting of the brief live, before or after it, anyone with `PresentBriefs` corrects the
record from the rail: adding, or taking off anyone. A rehearsal changes none of it. Each add and removal is in the
audit log under whoever made it.

**Notes and attendance publish `ChangeFeed.Meeting(briefId)`**, not the brief's own topic, so a note doesn't show as an
edit to the brief.

**A Visitor** (`JoinMeetings` without `ReadTeamEdition`) sees team-edition content only from a seat in that brief's live
meeting. Present mode takes their seat (`LiveMeetings.Join`) before it reads anything, and the services ask
`MeetingAccess` (`IMeetingsInProgress.SeatedIn`) on every read. They get the attendees but none of the notes. The moment
the meeting ends or they leave, their reads are refused. See [architecture/security.md](../architecture/security.md).

## Ending the meeting

![The wrap-up's three lists, with Before you end in the presenter's rail](../screenshots/present-wrap-up.png)

*The wrap-up: not raised, who is doing what, and not discussed; in the presenter's rail, Before you end.*

**End the meeting** (`Present.EndMeeting`, after an "End the meeting now?" confirmation in a `ConfirmDialog`) calls `BriefService.MarkPresentedAsync(briefId, heldAtUtc, carry)`. The brief page's Send step also has an End
the meeting for a meeting held outside present mode (`DistributePanel.EndMeeting`, with the time it was
held: the meeting time unless it's typed, or now for today's meeting ended before that time).

The rail's *Not discussed* list, and what End carries, are the team edition's articles not ticked discussed, whichever
edition is on screen (`Present.Carryable`). With the company-wide edition shown, an AMBER article that edition leaves
out is still offered to carry, and End brings the wrap-up forward for it; the slide itself lists only what the room sees.

What `MarkPresentedAsync` does, in one save:

1. Does nothing for a Sent brief.
2. Works out the carry: the articles not ticked discussed whose carry tick is on.
3. Refuses if the next working day's brief is already Sent or Presented (its meeting is over, so nobody would present
   what was carried): "nothing can be carried to it".
4. Sets `Status = Presented`. Keeps two times, each only if not already set: `MeetingHeldAtUtc` (now, or for a past
   day's brief that day's meeting time unless the presenter picks another; a meeting opened on its own day and run
   past midnight is still now, as present mode passes it) and `PresentedAtUtc` (the clock). The meeting
   can't be held before the brief's day ("can't be held before the brief's day") or more than 5 minutes in the future.
5. Marks each article Presented, except carried ones and, when the meeting had already been ended, one also on a later
   unsent brief. It records the status before on the item (`BriefItem.StatusBeforeMeeting`), once.
6. Puts the carried articles at the end of the next working day's brief, starting that brief if there's none (with the
   rota's presenter and the opening note, as `GetOrStartAsync` would). Each carried item records `CarriedFromBriefId`.

A `DbUpdateException` (a colleague editing, starting or sending the next brief at that moment) fails the save whole; it's
read again and redone, up to three attempts, so the meeting never ends with its carry lost.

Then present mode ends the live meeting (`LiveMeetings.End`), everyone in it lands on the wrap-up, and `LeftAsync`
records when each person left. A meeting everyone left without ending still gets its left times: see the edge cases below. The brief page keeps who attended and the notes, by article (see [The meeting recap](#the-meeting-recap)). It says who attended once
the meeting has been held (`BriefService.MeetingHeld`), while it runs, or once the brief's day has gone (a meeting
that ran and was never ended, as after a restart, still had who it had); never before, so people recorded at a meeting
started ahead of its day and never ended (a version before 1.13 allowed that start) aren't shown as having attended
one that hasn't happened. Their rows are kept. Present mode's wrap-up and rail follow the same rule
(`BriefService.AttendanceShown`), and the rotation counts attendance as a sign of a meeting held only on a past day.
Someone who joined such a meeting before its day (`MeetingService.JoinedBefore`) isn't counted as attending at all,
even once the real meeting starts, unless they join that one: their join then counts from the brief's day. A name
added by hand has no join, and is kept as typed.

Before it marks anything, present mode reads the saved brief again. If it was put back to ready, or marked presented,
a moment ago from the brief page, it shows the wrap-up as it is now and asks to end again, rather than leave a reopened
brief unmarked or carry articles from one already presented. If the presenter came back from a drop, it isn't this page's
to end: "… is presenting again".

### The meeting recap

Once the meeting has been held (`BriefService.MeetingHeld`), the brief page's rail shows a **Meeting recap** card under
the Meeting card (`MeetingRecapCard`), and the Meeting card stops listing who attended and the notes, which the recap
lists instead. It's built by `WrapUp.Recap` from the team edition, as the wrap-up slide is, so nothing above that
edition's ceiling is named:

| List | From |
|---|---|
| Actions raised | `WrapUp.WhoHasWhat` over the team edition's actions: by team, then by holder (the team's own last), each with its status. The same list as the wrap-up slide's "Who is doing what". |
| Meeting notes | Every note, grouped by the article it was written against, each open or **Done**; the heading counts both. |
| Carried to a later brief | The team edition's articles the meeting carried on (`BriefService.CarriedAsync`, from `BriefItem.CarriedFromBriefId`), each with the day it went to. |
| Attended | Who attended, as the Meeting card listed them. |

**A note becomes a follow-up.** Notes are each person's own, so only a note's author sees its buttons, on the brief
page (the Meeting card before the meeting ends, the recap after):

- **Raise as action** (`MeetingService.RaiseFromNoteAsync`): the note's text, on one line and cut to an action's
  300 characters, becomes the title, on the article the note was written against (none for a note on the meeting as a
  whole). It's raised as present mode's Raise raises a recommended line, through `ActionService.QuickAddAsync` (and so
  `CreateAsync`): the kind guessed from its wording (`RecommendedActions.GuessKind`), the team that last took that kind
  if it's still in use, else the first internal team; held by whoever raises it when they're on that team; for the
  brief's day when it has gone. A team that warns at its limit asks why first (`OverLimitDialog`). The note keeps the
  action (`MeetingNote.ActionId`) and shows **Raised as A-14**, which opens it; it can't raise a second ("That note was
  raised already, as A-14."). An action that's been deleted no longer counts: the note offers Raise again, and the new
  action replaces the link. The note is checked and linked in the save that adds the action, one create at a time,
  so of two raises at once (two tabs) the second is refused and raises nothing. Only someone who may create actions
  raises (`MeetingService.CanRaiseNotes`: an analyst; a Viewer or an action owner takes notes but has no Raise).
- **Mark done**, and **Reopen** once done (`MeetingService.MarkNoteDoneAsync`, `MeetingNote.DoneAtUtc`). Anyone who
  takes notes marks their own.

Anyone else's note is refused in the service ("Only its author can raise a note as an action.", "Only its author can
mark a note done."), not only hidden in the page. A recap email is not built yet.

## Back to ready: reopening a meeting

A meeting ended by mistake or too soon can be reopened from the brief page: **Back to ready**
(`BriefService.ReopeningAsync` for the confirmation, `ReopenAsync` to do it).

```mermaid
sequenceDiagram
    autonumber
    actor A as Analyst
    participant BP as BriefPage
    participant BS as BriefService
    participant LM as LiveMeetings
    participant Db as Database
    A->>BP: Back to ready
    BP->>BS: ReopeningAsync(briefId)
    BS->>Db: brief, briefs it carried to, pending sends
    BS->>LM: IsLive(briefId)
    BS-->>BP: Reopening(carried, carriedTo, blocked)
    alt blocked
        BP->>A: toast with the reason
    else
        BP->>A: confirm, N articles come back from day
        A->>BP: Back to ready
        BP->>BS: ReopenAsync(briefId)
        BS->>Db: articles back to StatusBeforeMeeting
        BS->>Db: remove items with CarriedFromBriefId from later briefs
        BS->>Db: Status Ready, clear MeetingHeldAtUtc and PresentedAtUtc
        BS-->>BP: done, Start the meeting offered again
    end
```

It's refused (`BriefService.Plan`) when:

| Situation | Message |
|---|---|
| The brief is Sent | "This brief has been sent, so its meeting can't be reopened." |
| The brief was finished as not sent | "This brief was finished as not sent, so its meeting can't be reopened." |
| The brief isn't Presented | "The meeting hasn't been ended, so there's nothing to reopen." |
| Its meeting runs in present mode (`IMeetingsInProgress.IsLive`) | "This brief's meeting is running in present mode. End the meeting first." The button is held with the reason, and redrawn as the meeting starts and ends. |
| A real send is with the relay or its outcome is unknown (`BriefService.SendPendingAsync`) | "An edition of this brief is being sent, or whether it went isn't known yet…" That send would finish the brief when it lands. |
| A brief it carried articles to has been presented or sent | Names that day. |
| A brief it carried articles to has an edition being sent, or of unknown outcome (`BriefService.SendingOfAsync`) | Names that day. Taking the carried articles off it now would leave them missing from the brief that emailed them. |

What it does:

- Each article the meeting marked presented goes back to `StatusBeforeMeeting`, unless it has since been presented on a
  later brief (put there by hand).
- The items it carried come off the later brief(s), which are renumbered. What a colleague put on that brief by hand
  stays, as do that brief and its opening note.
- The brief goes back to Ready; both meeting times are cleared (the audit trail keeps them).
- The attendees, notes and discussed ticks are kept for when the meeting resumes.

A `DbUpdateConcurrencyException` is retried, up to three attempts. A send freezing after the read moves the brief's
edit version, so the reopen's save fails and is redone, then refused. Present mode and the brief page hear the change
and offer "Start the meeting" again.

## A past day's brief

A brief can be written after the fact for a past working day. It's started by and presented by the analyst starting
it, not the rota's choice; when the rota named someone else, or someone else ran its live meeting,
`RotationService.RecordPastCoverAsync` records an
already-approved cover (see [rotation.md](rotation.md)). Ending its meeting defaults `MeetingHeldAtUtc` to that day's
meeting time (`OrgClock.MeetingStart`), and the presenter can pick another time on that day.

## Permissions

| Activity | Needs | Checked in |
|---|---|---|
| Read briefs, the brief page, Today | `ReadTeamEdition`, or a seat in that brief's live meeting | `BriefPage.razor` policy; `BriefService.RequireRead` |
| Start a brief, change the running order, presenter, title slide line, opening note, mark ready | `WriteArticles` | `BriefService.RequireWrite` |
| Open present mode, join and follow, raise a hand | `JoinMeetings` | `Present.razor` policy; `MeetingService.JoinedAsync` |
| Take meeting notes; mark your own done | `ReadTeamEdition` and `MeetingNotes` | `MeetingService.CanNote` |
| Raise your own note as an action | `ReadTeamEdition`, `MeetingNotes` and `WriteArticles` | `MeetingService.CanRaiseNotes`; `ActionService.CreateAsync` |
| Start, run and end the meeting, mark discussed, add attendees by name, Back to ready | `PresentBriefs` (Analyst, Admin) | `BriefService.RequirePresent`; `MeetingService.RequirePresent`; `Present.razor` `_canPresent` |
| Carry articles on ending, or bring them back on reopening | `PresentBriefs` and `WriteArticles` | `MarkPresentedAsync`, `ReopenAsync` |

## Edge cases and the guards that handle them

| Situation | Guard |
|---|---|
| Two analysts start today's brief at once | Unique `BriefDate`; the second reads the first. |
| A brief for a weekend or holiday | `GetOrStartAsync` refuses it. |
| Two presenters press Start the meeting | `LiveMeetings.Start` refuses the second, which joins. |
| The presenter's laptop drops | Away at once; after 30 seconds another analyst can take over. |
| An action closed, moved past or replaced while a page is still reading it | The read is dropped: it doesn't open over what the page has gone on to. |
| Everyone leaves without ending | The meeting is dropped after 15 minutes; the brief stays as it was. Each attendee still marked there is given a left time, when the meeting last saw them (`AttendanceCloser`, as the system); one it has no time for stays open. |
| The server restarts mid-meeting | The live meeting is lost; attendees and notes are in the database; start it again. Attendees still marked there stay open (when they left went with the meeting) until they rejoin or a later End records it. |
| Ending while a colleague edits the next brief | One save; retried up to three times. |
| Carrying to a next brief that's already sent | Refused before anything changes. |
| Ending from present mode just after Back to ready on the brief page | Present mode re-reads the brief and asks again. |
| Reopening while a send is with the relay | Refused; the send would finish the brief. |
| Reopening after the next brief was presented | Refused, naming the day. |
| Reopening while the brief it carried to has a send with the relay | Refused, naming the day; the carried articles stay on the brief being sent. |
| An article carried and also put on the next brief by hand | `CarryAsync` adds it once; reopening takes off only the carried item. |
| An article presented again on a later brief | Reopening leaves it Presented. |
| A meeting time before the brief's day, or in the future | Refused. |
| A Visitor keeps a page open after the meeting | Their reads are refused; the page forgets what it showed. |
| A note against an article not on the brief | Refused. |
| A note raised as an action a second time (a double click, two tabs) | Refused, naming the action it raised. |
| A colleague's note raised or marked done | Refused in `MeetingService`: only its author does either. |

## Where it lives in code

| Concern | Code |
|---|---|
| Entities | `src/Tide.Domain/Entities/Brief.cs` (`Brief`, `BriefItem`, `MeetingAttendee`, `MeetingNote`) |
| Status | `src/Tide.Domain/Enums/AppEnums.cs` (`BriefStatus`) |
| Starting, running order, notes, ready, ending, carrying, reopening | `src/Tide.Application/Briefs/BriefService.cs` |
| The step strip and status labels | `src/Tide.Application/Briefs/BriefProgress.cs` (`BriefSteps`) |
| The editions | `src/Tide.Application/Briefs/BriefEdition.cs` (`BriefEditions.Build`, `BriefEdition.ShowTeamNote`) |
| Attendance and notes, a note raised or marked done | `src/Tide.Application/Briefs/MeetingService.cs` |
| The wrap-up's lists and the meeting recap | `src/Tide.Application/Briefs/WrapUp.cs` (`WhoHasWhat`, `Recap`); `src/Tide.Web/Components/Today/MeetingRecapCard.razor`, `MeetingNoteList.razor` |
| Live meetings seen from the services, the Visitor window | `src/Tide.Application/Briefs/MeetingsInProgress.cs` (`IMeetingsInProgress`, `MeetingAccess`) |
| The live meeting | `src/Tide.Web/Services/LiveMeetings.cs` |
| Metric slides | `src/Tide.Application/Metrics/MetricSlides.cs` |
| Who presents | `src/Tide.Application/Rotation/` (`IPresenterLookup`, `RotationService`) |
| Pages | `src/Tide.Web/Components/Pages/Home.razor`, `BriefPage.razor`, `Present.razor`, `BriefsArchive.razor` |
| Components | `src/Tide.Web/Components/Shared/StepStrip.razor`, `AddArticlesDialog.razor`, `EditionCheck.razor`, `ReviewsForYou.razor`, `LiveMeetingJoin.razor`, `PresentTagEditor.razor`, `PresentAction.razor`, `DistributePanel.razor` |
| Keys and full screen | `src/Tide.Web/wwwroot/js/present.js` |
