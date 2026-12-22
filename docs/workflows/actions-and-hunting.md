# Actions and hunting

How follow-up work leaves the brief and is tracked to the end: raising an action, who works it, its SLA, its files,
hunt queries and their dialects, the team's saved queries, outreach emails, reminders, people's own notification
choices and the personal digest. Also hand-offs, splits and parts, Tracking, active limits, the teams that work outside TIDE, and the escalation ladder. It's for developers changing this code, and for anyone who needs to know exactly
what a button does underneath.

**Contents**
- [The model in one picture](#the-model-in-one-picture)
- [Who may do what](#who-may-do-what)
- [Raising an action](#raising-an-action)
- [Status and outcomes](#status-and-outcomes)
- [Deleting an action](#deleting-an-action)
- [SLA and due dates](#sla-and-due-dates)
- [Working an action: assignee, checklist, comments, files](#working-an-action-assignee-checklist-comments-files)
- [Hunt queries](#hunt-queries)
- [Saved queries](#saved-queries)
- [Outreach](#outreach)
- [Hand-offs, splits, parts and tracking](#hand-offs-splits-parts-and-tracking)
- [External teams](#external-teams)
- [The escalation ladder](#the-escalation-ladder)
- [Reminders and digests](#reminders-and-digests)
- [My notifications and the personal digest](#my-notifications-and-the-personal-digest)
- [Lists, board, Today's queue and Workload](#lists-board-todays-queue-and-workload)
- [Edge cases](#edge-cases)
- [Where it lives in code](#where-it-lives-in-code)

Related: [ADR 0006](../decisions/0006-query-dialects-are-templates.md) (hunt queries are generated text),
[ADR 0008](../decisions/0008-teams-own-actions.md) (teams own actions),
[ADR 0019](../decisions/0019-outreach-emails-are-written-never-sent.md) (outreach emails are written, never sent),
[ADR 0020](../decisions/0020-external-teams-are-emailed-without-tide.md) (external teams, Tracking and active limits),
[ADR 0021](../decisions/0021-escalation-is-an-administered-ladder.md) (the escalation ladder).
The tables behind all of this are in [data-model.md](../architecture/data-model.md); the API's action endpoints are in
[API.md](../API.md).

## The model in one picture

```mermaid
erDiagram
    Team ||--o{ TeamMember : has
    Team ||--o{ ActionItem : owns
    Article |o--o{ ActionItem : "raised from"
    ActionItem |o--o{ ActionItem : "parts of"
    ActionItem ||--o{ ActionEvent : history
    ActionItem ||--o{ ActionComment : comments
    ActionComment ||--o{ ActionCommentFile : files
    ActionItem ||--o{ ActionFile : files
    ActionItem ||--o{ ActionChecklistItem : checklist
    ActionItem ||--o{ HuntQuery : hunts
    ActionItem ||--o{ ActionIndicator : "own indicators"
    ActionItem ||--o{ OutreachMessage : emails
    SavedQuery |o--o{ HuntQuery : "added from"
    OutreachTemplate |o--o{ OutreachMessage : "written from"
```

An `ActionItem` (`src/Tide.Domain/Entities/Actions.cs`) has a number shown as `A-12`, a title, a kind
(`ActionKind`), a priority (P1 to P4), an owning `Team`, an optional assignee, a due date, a status and an outcome. It
may link to the article it came from and, for a remediation split across teams, to a parent (one level deep). Every
change writes an `ActionEvent`, the readable history on the action's page, as well as the audit row the interceptor
writes for every save.

The kinds are IOC sweep, Threat hunt, Block, Patch / remediate, Config change, Awareness, Outreach and Other. Outreach
is stored as the number "Vendor inquiry" had, so old actions are Outreach actions now.

## Who may do what

Permissions are atoms held through roles (see [security.md](../architecture/security.md)). Pages check them with a
policy, and the services check again, so a page that forgets can't write.

| Activity | Needs | Checked in |
|---|---|---|
| Read actions, the board, Workload, Saved queries, Outreach templates, Playbooks, Board rules, My notifications | `ReadActions` (pages); `ReadTeamEdition` or `WorkActions` in `ActionService.RequireRead` | page policy, service |
| Create an action (form, article, meeting, Coverage) | `WriteArticles` | `ActionService.CreateAsync` |
| Edit, take, assign, move, close, hunt, write outreach, add files | `WriteArticles`, or `WorkActions` and membership of the owning team | `ActionService.CanWork` / `RequireWork` |
| Change an action's article link or parent | `WriteArticles` (a team member's save keeps them as they were) | `ActionService.SaveAsync` |
| Comment with text on any action | `ReadTeamEdition` and (`WorkActions` or `WriteArticles`); a Viewer can't | `ActionService.CanComment` |
| Files on a comment | whoever can work the action | `ActionService.AddCommentAsync` |
| Add indicators on an action raised from an article | working it **and** `WriteArticles` (they go on the article) | `ActionService.AddIndicatorsAsync` |
| Save, edit, retire, restore saved queries and outreach templates | `WorkActions` | `SavedQueryService.CanWrite`, `OutreachTemplateService` |
| Delete a saved query or outreach template | whoever saved it, or `Administer` | `CanDelete` |
| Remove a file | who added it, an analyst, or an administrator; restore: administrator | `ActionFileService.RemoveAsync`, `RestoreAsync` |
| Hand an action off (the button, or another team in the editor) | whoever can work it | `HandoffService.HandOffAsync`, `ActionService.SaveAsync` |
| Split an action to teams | `WriteArticles` | `HandoffService.SplitAsync` |
| Add, edit, retire external teams, and set an external team's escalation contact | `WorkActions` | `TeamService.AddExternalAsync`, `UpdateExternalAsync`, `SetRetiredAsync` |
| Set an internal team's escalation contact | `Administer` | `TeamService.UpdateAsync` (its form) |
| Turn an action's external reminders off | whoever can work it | `ActionService.SetNoRemindersAsync` |
| Add, edit, reorder, retire and restore playbooks; delete one you made (an administrator, any) | `WorkActions` | `PlaybookService` |
| Teams, members, SLA targets, reminder and escalation settings, card rules, query templates | `Administer` | `TeamService`, `SlaSettings`, `CardRuleService`, `HuntQueryBuilder` |
| A team's active limit | `Administer` | `TeamService.UpdateAsync` (Teams & SLA), `UpdateExternalAsync` (External teams), `SetLimitAsync` |
| Run a reminder scan now | `Administer` | `ReminderService.RunNowAsync` |
| Delete an action (a mistake or a duplicate) | `WriteArticles` or `Administer`, **and** able to work it | `ActionService.DeleteAsync` |
| See the deleted actions and restore one | `Administer` | `ActionService.DeletedAsync`, `RestoreAsync` |

An analyst (and an administrator, who holds every permission) works any action. An Action owner works only their
teams' actions. Membership is by user id in `TeamMember`, administered on Teams & SLA.

## Raising an action

There are four ways in, and all of them end in `ActionService.CreateAsync`:

| From | User steps | Service |
|---|---|---|
| The Actions page or `/actions/new` | *New action*: title, kind, priority, team, assignee, due date (blank takes the SLA's), ticket, article, parent, optional playbook | `CreateAsync` |
| An article | *Raise action* on the article's actions card, which fills in the article | `CreateAsync` |
| Present mode | One click on a recommended action line, or the quick form on the slide | `QuickAddAsync` |
| Coverage | *Raise action* on a gap row (a Config change linked to the latest article) | `DetectionService.RaiseAsync` → `CreateAsync` |

`CreateAsync` checks the form (`Apply`: a title, a live team, a due date in range, a parent one level deep), fills a
blank due date from the SLA targets, takes the next number (`max + 1`, retried up to three times if two actions take
the same number at once), adds the playbook's steps to the checklist when one was chosen, and writes the history line
"Created for {team}, due {date}". Before saving, the editor shows open actions the new one likely repeats (same kind,
same team, the article or its story: `LikelyDuplicatesAsync`); it warns and never refuses.

**In the meeting.** Present mode splits the article's recommended actions into lines (`RecommendedActions.Lines`),
guesses each line's kind from its wording (`RecommendedActions.GuessKind`, the first cue in the line wins), proposes
the team that last had an action of that kind (`ActionService.TeamsByKindAsync`), and counts a line as raised once an
action on the article has its title (`RecommendedActions.Raised`). The priority is the article's, except that
Awareness, Outreach and Other are never above P2; an article with no priority gives a sweep or a block P2 and the rest P3
(`ActionService.QuickPriority`). An action raised for a past day's brief records that day in `RaisedOn`, which reports
count it on (present mode asks as each one is raised, so a meeting run past midnight raises its actions for its own day); its SLA still runs from when it was recorded.

```mermaid
sequenceDiagram
    actor P as Presenter
    participant PM as Present mode
    participant AS as ActionService
    participant SLA as SlaSettings / ActionSla
    participant DB as AppDbContext
    participant CF as ChangeFeed
    P->>PM: Raise "Sweep for the indicators"
    PM->>AS: QuickAddAsync(article, title, kind, team, due, raisedOn)
    AS->>DB: read the article's priority
    AS->>AS: QuickPriority(article priority, kind)
    AS->>SLA: DaysFor(priority, kind)
    SLA-->>AS: business days, or none
    AS->>AS: DueDate(today, days, working days)
    AS->>DB: add ActionItem A-n, checklist, ActionEvent
    DB-->>CF: ChangeInterceptor publishes action:id and actions
    CF-->>PM: other seats and open lists reload
    AS-->>PM: A-n
    PM-->>P: the line shows as raised
```

## Status and outcomes

An action is open while it's Open, In progress, Blocked or Tracking, and closed when it's Done, Cancelled or Not applicable
(`ActionItem.IsOpen`, `IsClosedStatus`). Any status can move to any other through the status control or the board
(`SetStatusAsync`, `MoveAsync`); both go through `ApplyStatus`, which enforces the rules:

- **Done needs an outcome** that fits the kind (`ActionService.KindOutcomes`). Cancelled and Not applicable may have
  one, or none.
- **Closing** stamps `ClosedAtUtc` and `ClosedDate` (organization day) the first time it closes. Moving between closed
  statuses keeps them.
- **Reopening** clears the outcome, its note and the closing times. The history keeps the line that closed it, with
  its outcome and note. Besides the status control and the board, a closed action's rail on the list (Recently closed)
  has **Reopen**, for whoever may move it: a move back to Open through `ActionMover` and `MoveAsync`, checked, refused
  when it has moved since, and recorded as any move is.
- **An outcome the action already has stays a choice** even if its kind's list no longer includes it
  (`OutcomesFor`), so an action closed before a kind's list narrowed keeps what it was closed with.
- **Take it** assigns the action to the person and moves Open to In progress (`TakeAsync`). It's offered to, and
  allowed for, only a member of the action's team (`ActionGuide.CanTake`, with `ActionFacts.OnTeam`; the service
  refuses anyone else, "That person isn't on the action's team."). An analyst who isn't on the team still works the
  action, but doesn't take it on. Taking one a colleague holds asks first on its page. Wherever it's offered, the action
  is taken only from whoever the screen showed holding it, or nobody (`TakeAsync`'s `from`): if someone else took it
  meanwhile it's refused as stale ("Ann took A-12 on in the meantime.") and stays theirs.

```mermaid
stateDiagram-v2
    [*] --> Open: created
    Open --> InProgress: Take it, or moved
    Open --> Blocked
    InProgress --> Blocked
    Blocked --> InProgress
    InProgress --> Tracking: handed to others
    Tracking --> InProgress: limit checked
    Tracking --> Done: outcome required
    InProgress --> Open
    Open --> Done: outcome required
    InProgress --> Done: outcome required
    Blocked --> Done: outcome required
    Open --> Cancelled: outcome optional
    InProgress --> Cancelled
    Blocked --> Cancelled
    Open --> NotApplicable: outcome optional
    InProgress --> NotApplicable
    Blocked --> NotApplicable
    Done --> Open: reopen clears outcome
    Cancelled --> Open: reopen
    NotApplicable --> Open: reopen
    Done --> [*]
```

The diagram leaves out moves between the three closed statuses and from a closed status straight to In progress or
Blocked; all are allowed and follow the same rules.

**Outcomes by kind** (`ActionService.KindOutcomes`; Other is always last):

| Kind | Done may close with |
|---|---|
| IOC sweep, Threat hunt | No hits, Hits escalated, Other |
| Patch / remediate, Config change | Remediated, Not affected, Risk accepted, Other |
| Block | Blocked, Not affected, Risk accepted, Other |
| Awareness | Remediated (the notice went out), Not affected, Other |
| Outreach | Answered, Not affected, Other |
| Other | any outcome |

```mermaid
stateDiagram-v2
    state "Sweep or hunt Done" as H
    state "Patch or config change Done" as P
    state "Block Done" as B
    state "Outreach Done" as O
    H --> NoHits
    H --> HitsEscalated
    P --> Remediated
    P --> NotAffected
    P --> RiskAccepted
    B --> Blocked
    B --> NotAffected
    B --> RiskAccepted
    O --> Answered
    O --> NotAffected
```

**Concurrency.** `ActionItem.EditVersion` is a concurrency token and moves on every change. A form save from an older
copy is refused (`StaleEditException`, "Someone else changed this action since you opened it"). A board move names
the column the card was in, and is refused if the action has moved since ("Someone else moved A-12 to Done in the
meantime"). `ChangeOutcomeAsync` changes a closed action's outcome without moving it, and is refused the same way if
someone reopened it meanwhile, and as a stale form is if anything else changed since the prompt opened (a colleague's
outcome and note): the status control passes the edit version it opened with.

## Deleting an action

Cancelled and Not applicable close work that won't be done; it stays on the record and in the counts. **Delete** is
for an action that shouldn't exist at all: raised by mistake, or a duplicate. It's the last item under the action
page's *More*, for an analyst or an administrator who may work the action (`ActionGuide.More`, `ActionFacts.CanDelete`),
and asks why in a dialog that says which to use when (`ActionService.DeleteAsync`):

- **Refused** without a reason (up to 500 characters), for someone who isn't an analyst or administrator or can't work
  the action, and for a parent with open parts ("delete or close its parts first"). A parent whose parts are all
  closed may be deleted; its parts then stand alone (no parent number or lineage).
- **What it does.** It stamps `DeletedAtUtc`, `DeletedById`/`DeletedByName` and `DeleteReason`, moves the edit
  version, and adds "Deleted it: {why}" to its history. Nothing is removed: its number, comments, files, hunts, emails
  and history are kept. The save is audited as any change is, and heard on the actions feed (`ChangeFeed.Actions` and
  the action's own topic), so open lists, boards and the action's page update; the page then says *Action not found*.
- **Gone everywhere.** An EF global query filter (`AppDbContext.DeletedActionsLeftOut`) leaves a deleted action out of
  every read: the lists, the board, counts and rule counts, Workload, Team commitments, Today's queue and Escalated,
  the meeting's lists, reminders, the escalation ladder, digests, webhooks, the API, search and lookups, the brief's
  actions, Trends and reports, and duplicate detection. What's only its (comments and their files, history, files,
  checklist, hunts, indicators, emails, its detection gap) is filtered too, through a filter that asks for its action,
  because those are also read on their own (search reads comments, Trends reads hunts, the follow-up reminder reads
  emails, the file routes read files). No required relationship ends at a filtered row, so EF never hands back a
  comment without its action.
- **Seen only where it must be** (`IgnoreQueryFilters([ActionItem.DeletedFilter])`, lifting this named filter alone): numbering (a number is never reused), the guards that keep
  what an action refers to (an article, a team or a playbook a deleted action names isn't deleted from under it), the
  check that a stored file is still in use, taking someone off a team (their deleted open actions go back to the team
  too, `TeamService.RemoveMemberAsync`), a detection gap's row (raising a new gap action takes it over), the audit
  log's names ("A-12 … (deleted)", linked to the deleted list), and the administrator's list and restore. A filter
  ignored in a query is ignored in its subqueries too, so those ask for `DeletedAtUtc` outright where it matters.
- **Restore.** Administration › Deleted actions (`/admin/deleted-actions`) lists each deleted action, the latest first,
  with its team and status, who deleted it, when and why, and *Restore* (`RestoreAsync`, administrators only). It comes
  back as it was, with "Restored it (deleted … by …: why)." in its history, audited. If its holder was taken off the
  team while it was deleted, it comes back unassigned, and its history says so. If its recommended line was raised again
  meanwhile, the newer action keeps the line: the restored one is listed among the article's other actions, as a
  reopened one is, and its history says so. A part whose parent is deleted too
  waits for the parent. With `Files:PurgeRemovedAfterDays` set, the purge counts a deleted action's files as gone, so a
  file whose bytes it deleted comes back under *Removed files* ("Its bytes were purged while its action was deleted",
  with *Bytes purged …*), not as a live download; the history line and the toast say how many.

## SLA and due dates

A new action's due date is a number of business days from today: the kind's target when one is set, else the owning
team's own target for the priority (`Team.SlaP1Days` … `SlaP4Days`, set on its inspector on Teams & SLA), else the
organization's for the priority (`SlaTargets.DaysFor`). A kind's target wins over a team's because it says how urgent
that work is wherever it lands (an IOC sweep is a day on any team). The editor's suggested date, and the date it offers
when a saved action's priority changes, follow the team chosen (`ActionService.SuggestedDueAsync`). The defaults are in `Actions:Sla` (P1 1, P2 3, P3 10, P4 20 business days; no kind
overrides) and an administrator overrides them on Teams & SLA (`SlaSettings`, a `Settings` row per value, 260 business
days at most). The page saves only the targets changed on it, so another administrator's change to another target
since it opened stands, and a target left alone still follows the server's default; one changed here that someone else
has changed since is refused ("Someone else changed an SLA target you changed here since you opened this page…")
rather than put back. Business days are the organization's working days: Monday to Friday less the holidays
(`OrgClock.Days`, [ADR 0018](../decisions/0018-holidays-are-days-off-like-weekends.md)).

| State (`SlaState`) | Rule (`ActionSla.StateOf`) |
|---|---|
| No due | no due date, or closed Cancelled or Not applicable |
| On track | open, due after the next business day |
| Due soon | open, due today or the next business day |
| Overdue | open, due date before today |
| Met / Missed | closed Done on or before / after its due date |

"3 days late" counts calendar days (`ActionSla.LateText`). The "Mine" list groups by urgency (`ActionSla.UrgencyOf`):
Overdue, Due today, This week (to the end of the business week, and the weekend or holidays straight after it, as an
action due then must be done by the last business day before), Later, and Blocked whatever the date.

Changing a saved action's priority offers the new SLA date; it never moves the date by itself. A due date already on
an action is never re-checked, so an action overdue for over a year can still be edited.

**The original due date.** An action keeps the first due date it was given (`OriginalDueDate`, set once and never
moved) and counts every later change to its date (`DueDateMoves`), moved later or earlier, or cleared. Both are kept by
`ActionItem.DueDate`'s setter, so every path that sets a date counts alike: creating it (a date given, or the SLA's for
a blank one), the editor, Record an update, the meeting's due box, a split's parts and the meeting's quick add (a part's
first date is its own). Setting the date it already has, a hand-off, or an edit that keeps the date moves nothing.
Loading an action doesn't count (EF reads and writes the column through the backing field). Once the date has moved, the
action's facts say "Originally due Mon Nov 9 · moved 2 times" under the due date, and Team commitments judges it against
the first date as well as the current one ([metrics and trends](metrics-and-trends.md#team-commitments)). Actions from
before this was kept start from the date they had at the upgrade (the migration copies it), with no moves.

## Working an action: assignee, checklist, comments, files

![An action's page](../screenshots/doc-action-detail.png)

1. The header: its badges (status, priority, kind, the due date and its state, Escalated), who has it, the one
   primary button and *More*. The status badge opens the status row (outcomes are asked for when it's closed).
2. The facts, first in the context rail: team, assignee, kind, external ticket, when it was created, and its due date
   with how close it is (and, once the date has moved, "Originally due … · moved N times" under it).
3. The tool drawer, in the page's one column under the details: the checklist, each item ticked by name, and in tabs
   beside it the parts' timeline, hunt queries or outreach, where the action has them. On an IOC sweep or Threat hunt
   (`ActionGuide.IsHunt`) it opens on its hunt queries, and the Hunt tab comes first.
4. *What's happened*: its comments, in Markdown with screenshots or evidence, and its history, in one feed.
5. *From the article*, in the rail: the article it came from, with its CVEs.
6. Files, last in the rail: picked, dropped or pasted, each with its SHA-256.

**The page.** One column of work, with what you'd look up about the action in the context rail beside it
(`ActionPage`; the rail is "About this action"):

- **Header.** The title and number; one line of badges: the status (for whoever may work it, a button that opens the
  status row and its prompt under the line, `ActionStatusControl` with `AsBadge`), the priority, the kind, one badge for
  the due date and its SLA state, and *Escalated* while it is; then a muted line: team · assignee · "handed from {team}
  by {name}: {reason}" after a hand-off. An external team's action that nobody in TIDE holds names its ticket there
  ("INC-4411", a link when the ticket link is a web address), or "no ticket yet". On the right, **one primary button**
  chosen by the action's state and kind (`ActionGuide.Primary`, [business rule A27](../reference/business-rules.md#actions-and-sla)),
  and **More** (`MenuButton`, a menu with the arrow keys) for everything else whoever is looking may do: *Take it*,
  *Record an update* (when neither is the primary), *Hand off…*, *Split to teams…* and *Split off a part* (an analyst,
  on a top-level action), *Edit* and *Change status…*. A read-only viewer sees neither.
- **Next.** A line under the header when something needs doing, with links that do it (`ActionGuide.Next`,
  [business rule A28](../reference/business-rules.md#actions-and-sla)): a part overdue ("Branch IT is 3 days late on
  A-15", with *Chase them*, the part's page, and *Record their reply*, the part's page with Record an update open:
  `actions/15?do=recordupdate`), an email past its follow-up day with no reply, escalated, blocked, or past its own due
  date. Only the most important shows, and only to whoever may work it.
- **The column.** *Details*, with *Outcome* under it once it's closed; the **tool drawer** (`ActionToolDrawer`), a card
  of tabs over the existing panels: *Checklist* always, *Timeline* on a parent whose parts have a due date, *Hunt
  queries* for an IOC sweep or threat hunt (or one with hunts) and *Outreach* for an Outreach action (or one with
  emails). It opens on the kind's own tool (Outreach, else Hunt queries for a sweep or hunt, else Checklist), or the one
  the address asks for: `actions/12?tool=hunt`; choosing a tab puts it in the address, which shows it. A tool's panel is
  drawn the first time its tab shows and kept after, so a half-written query or email survives a look at another tab.
  Then the *Lineage* when it has parts or is one; and *What's happened*, one feed of its comments and history lines (a
  recorded reply is a comment, shown as a quote, and hand-offs, splits and escalations are history lines), oldest
  first, so the newest sits by the comment box at its foot (`ActionFeed`). The latest 10 show, with *Show N earlier*
  for the rest; a comment being edited is never folded away, and a file's *On a comment* link unfolds the feed. A
  comment carries its author's initials, a history line TIDE's mark. The comment box keeps its Markdown toolbar, its
  attachments and *Record a team's update*; Ctrl+Enter posts.
- **The context rail.** The facts; *From the article* (the source article's title, badges and summary, and its CVEs
  with KEV, CVSS and EPSS), for those who read the team edition; *Also raised from it*, the other actions raised from
  the same article, open ones first, each with its number, title and status (`ActionService.RaisedWithAsync`, which
  leaves out the action itself, its lineage and deleted actions, and lists nothing for someone who can't read actions
  in general, such as a Visitor seated in a meeting); the external team's contact card when its team is external; and
  *Files*, with *Add files* in its heading. From 1500px wide the rail is docked beside the page; below that **Context**
  in the top bar, or `]`, opens it over the page.
- **Files anywhere.** For someone who may add files, a file dropped anywhere on the page, or pasted with nothing
  focused, goes to the rail's Files box (opening the rail if it's shut), to be added with *Add*, as if picked there.
- **On a phone** the page is the same one column, and the rail opens over the whole window.

- **Assignee.** An assignee is a member of the action's team, everywhere one is given: the action editor (new or
  saved, `CreateAsync` and `SaveAsync`, which offers only the team's members), the meeting's assign (`AssignAsync`) and
  the meeting's quick add, which gives the action to whoever raises it only when they're on the team (otherwise it's
  the team's). The name is the one the team has for them. An external team has no members, so its actions are nobody's
  and show their ticket instead. Whoever holds an action already keeps it while it stays on its team, member or not
  (one given it before this rule, or an analyst who took it on before Take it was held to it): it still shows them,
  and saving the editor without
  changing the assignee keeps them. Only a change of holder must be a member. Moved to another team, an action keeps
  its holder only if they're on that team; otherwise it's the new team's to give out. The meeting's assignee and due
  boxes change only what they say (`AssignAsync`, `SetDueAsync`), so a due date set
  in the meeting doesn't take the action back from someone a colleague just gave it to.
- **Checklist.** Up to 50 items (`ActionChecklistItem`). A playbook (`Playbook`, the team's: see
  [Playbooks](#playbooks)) adds its steps that the checklist doesn't already have, at the end (`ApplyPlaybookAsync`),
  all or none: when they don't all fit within the 50, it's refused, saying how much room is left. Two people applying
  the same playbook at the same moment add its steps once. Items keep their order, by place and then by when each was
  added, so two added at once don't swap between loads. No checklist change makes the action's edit form stale.
- **Comments.** Text up to 8,000 characters, with screenshots or evidence files. Each comment has its own
  `EditVersion`: an edit from an older version is refused and names who changed it, and the page shows their text over
  the box while keeping what was typed. Deleting a comment keeps its files on the action as removed, with the reason
  "Its comment was deleted".
- **Files.** Files go on the action itself (`ActionFile`, up to 100, 10 per upload) by pick, drop or paste on its page
  or on the raise form, and on comments (`ActionCommentFile`, 10 per comment). Each is hashed (SHA-256) on arrival and
  judged by `Files/FileRisk` from its name, declared type and first bytes. An image shows inline only when all three
  agree. A file that can run downloads first as a zip with the password `infected` (`Files:ZipDownloads`: `RiskyOnly`
  by default, `Always`, `Never`, set on Teams & SLA). Removing needs a reason and keeps the bytes, hash and row; an
  administrator can restore. The download endpoints and their headers are described in
  [security.md](../architecture/security.md).

![An action with its hunt query](../screenshots/action-hunt.png)

## Hunt queries

A hunt query is text TIDE writes for the analyst to run in their own SIEM. TIDE never signs in to a SIEM
([ADR 0006](../decisions/0006-query-dialects-are-templates.md)). The Hunt queries card on an action offers four ways
to add one:

| Button | What it does | Service |
|---|---|---|
| *Generate from N indicators* (in the language picked) | Builds one from the action's indicators | `GenerateHuntAsync` |
| *Generate from N indicators, with the story's N articles* | The same, from every article in the article's story | `GenerateHuntAsync(fromStory: true)` |
| *Add a saved query* | One of the team's saved queries, filled from the action | `AddSavedHuntAsync` |
| *Write one by hand* | A query the analyst writes (a behavioural hunt) | `AddHandWrittenHuntAsync` |

### The preview on a sweep or hunt

An open IOC sweep or Threat hunt that has indicators and no query yet doesn't wait for *Generate*: the card shows
the generated query when the page opens, marked *Preview*, in the language picked (changing it rewrites the preview).
`ActionService.PreviewHuntAsync` builds it from the same inputs, templates and builder as `GenerateHuntAsync`
(`HuntInputsAsync`, `HuntQueryBuilder.BuildAsync`), for the same people (whoever may work the action; anyone else is
refused and sees the card as before), and writes nothing: no `HuntQuery`, no history line, no audit entry.

| On the preview | What it does |
|---|---|
| *Copy* | Copies the text and saves the query through `GenerateHuntAsync` (its permission check, its "Generated a … hunt query" history line). The page says "Copied. The query is now on the action." beside the query. The saved query counts as copied, so *No hits, close* is open to it: in one click when the query sets its own window, after the days are entered when it doesn't. |
| *Keep this query* | Saves it the same way without copying, to edit it first, say. A toast says "Query kept on the action." |
| *No hits, close*, *Record hits* | Disabled, with "Copy or keep the query first." |

A result is only ever recorded against a saved query, so an action's history always shows the query was produced
before its result. Copy saves because a copied query is about to be run outside TIDE, and the record of what was run
has to exist by then. If the indicators or templates changed between the preview being shown and the save, the saved
text differs from what was copied: the card says to copy it again, and the query doesn't count as copied.

With a query on the action (kept, hand-written or from a saved one), or on any other kind of action, there is no
preview and *Generate* is offered as before.

**What a hunt searches for** (`ActionService.HuntInputsAsync`): the indicators on the action's article (or on every
article in its story), plus any the action keeps itself, each once. **How far back** (`HuntQueryBuilder.WindowDays`):
a week before the earliest of those articles was published, at least 30 days and at most 180.

**How the query is written** (`HuntQueryBuilder.Build`):

1. The indicators are split into kinds (`HuntValues.KindOf`, `HuntValueKind`): each indicator type is a kind, except
   that IPv4 and IPv6, and MD5, SHA-1, SHA-256 and SHA-512 (told apart by length), are kinds of their own, because a
   SIEM keeps them in different fields.
2. Each kind gets one block from the dialect's template: the administrator's `QueryTemplate` if saved, else the
   dialect's default. A saved empty template turns the kind off; saving a
   template that's unchanged does nothing.
3. A kind with no template, or turned off, isn't dropped silently: a comment names it and how many values it left out.
4. Values are quoted and escaped as the dialect writes a list (`QueryDialects.Quote`). An international domain name
   ("bücher.example") is searched in its punycode form too ("xn--bcher-kva.example"), as DNS, proxy and endpoint logs
   record it; it still counts as one indicator (a saved query's `{{values}}` gets both too). Past 500 values
   (`MaxValuesPerBlock`) a kind's block repeats.
5. The first line says how many values it was built from and the window. A dialect whose templates don't all carry
   `{{days}}` (Falcon's default runs over the range picked in the console) says to set the range when it's run instead
   of claiming a window.

| Dialect key | Name | Notes |
|---|---|---|
| `xql` | Cortex XSIAM (XQL) | |
| `kql` | Microsoft Sentinel / Defender (KQL) | |
| `fql` | CrowdStrike Falcon / Next-Gen SIEM | no time range in the query |

Golden files in the unit tests pin each dialect's output. Adding a dialect is one more `IQueryDialect` in
`QueryDialects.All`; see [recipes.md](../development/recipes.md).

**Adding indicators from the card.** On an action raised from an article, indicators typed or found in pasted text go
on the article (`ArticleService.AddIndicators`, the editor's rules, at most 500), which needs `WriteArticles` as well as
working the action, and moves the article's `EditVersion` so an editor open on an older copy can't save over them.
Someone who can't is told so (`ActionService.OnTheArticle`). An action with no article keeps them as
`ActionIndicator` rows. CVEs aren't offered: a hunt doesn't search for them.

**Running and recording.** The analyst copies the query, runs it, and records hits (with a count) or no hits, notes and
optionally an evidence screenshot (`RecordHuntResultAsync`). A result, once recorded, stands: a second recording is
refused, and recording moves the action's `EditVersion` so two at once can't both land. Editing a query after its
result marks it "edited after the result" in its row and the history. A query with a result can't be removed.
Saving an edit carries the text the editor opened with (`SaveHuntTextAsync`): if a colleague saved another text since,
the save is refused as stale, the card reads the query again, and their lines aren't written over. Recording a result
carries the text too, as it was when *Record the result* was opened: a query edited since is refused as stale, so a
result isn't recorded against text nobody ran. The dialog stays open on what was entered and the card shows the new text;
saving again records the result against that. Picking another evidence file drops the one picked before it, even when
the new one is refused as too large; the reply's file (*Record the reply*, below) is picked the same way.

**How long a query is.** A person writes at most 20,000 characters (`HuntQuery.MaxWritten`): all of a hand-written
query, or added to one TIDE wrote. A query TIDE fills (generated, or a saved one with the action's indicators) grows
with the indicators, up to 200,000 (`HuntQuery.MaxText`), so a sweep over hundreds of hashes is added and its edits
saved; past that it's refused as too many indicators for one query.

### Closing a clean sweep in one step

*No hits, close* (`ActionService.CloseWithNoHitsAsync`) records the query as run with no hits and closes the action
Done (No hits) in one save and one history line that names the days searched. Its controls sit beside the query's *Copy*, the days box the next stop after it. The days are filled in only
when the query itself sets its window (`HuntQueryBuilder.WindowOf`, a KQL query's). A query whose language leaves the
range to the console (XQL, Falcon) leaves them blank, because TIDE can't know what was searched, and says "Enter the
days you searched: this query sets no time range of its own." The panel offers it only once the
query was copied from the card (or is hand-written). Once its text changes after the copy, whoever changed it, it asks
for the copy again: "The query changed since you copied it. Copy it and run it again first." It's refused when:

- the action isn't an open IOC sweep or Threat hunt;
- another query on the action found hits, or hasn't been run;
- the query left values out (`HuntQueryBuilder.LeftOut`) and the analyst hasn't ticked that they checked them another
  way;
- the query's text is no longer what the card showed;
- a colleague changed the action's queries at the same moment: adding one (generated, hand-written or saved), recording
  a result or removing one moves the action's edit version, so a close that read the queries before that change landed
  is refused as stale rather than closing with a query nobody ran. The same holds for no hits said any other way
  (Change status, the board, a team's update, the API), and an add that lands after the close is refused too.

```mermaid
sequenceDiagram
    actor A as Analyst
    participant HP as HuntPanel
    participant AS as ActionService
    participant HQ as HuntQueryBuilder
    participant DB as AppDbContext
    A->>HP: Open the sweep
    HP->>AS: PreviewHuntAsync(action, kql)
    AS->>DB: action, article and own indicators
    AS->>HQ: BuildAsync(kql, indicators, window days)
    HQ->>DB: saved QueryTemplates for kql
    HQ-->>AS: query text with header and left-out comments
    HP-->>A: preview shown with Copy, nothing saved
    A->>HP: Copy, then run it in the SIEM
    HP->>AS: GenerateHuntAsync(action, kql)
    AS->>HQ: BuildAsync, as for the preview
    AS->>DB: add HuntQuery, ActionEvent
    A->>HP: No hits, close (days searched, left-out checked)
    HP->>AS: CloseWithNoHitsAsync(hunt, days, checked)
    AS->>AS: refuse if not an open sweep or hunt, other hunts unrun or with hits, or left-out unchecked
    AS->>AS: ApplyStatus(Done, NoHits, "Searched 30 days.")
    AS->>DB: save, refused as stale if the action moved meanwhile
```

## Saved queries

The team's library of hunt queries (`SavedQuery`, `SavedQueryService`, the Library's Saved queries tab at `/library/queries`): a
name, a language, the text, an optional description, who saved it and last changed it, and whether it's retired. The
page sits under Team in the sidebar, after Brief rotation and Workload. It lists the queries by language, with how
many actions used each, 20 cards a page with the page in the address (`?page=`). A language that runs on to the next
page is headed there too, its heading counting every match; a page that a delete or retire took away shows the last.

- **Starters.** A new install, or an upgrade whose library is still empty, gets 13 starter queries saved by "TIDE"
  (`StarterSavedQueries`): IP, domain, file hash, URL and every-indicator sweeps in KQL and in XQL, and IP, domain and
  file hash sweeps for Falcon. Each is built on its dialect's own generation template and passes the same save
  checks as any other. `DatabaseInitializer` adds the set once, only to an empty library, and writes the setting
  `Data:StarterSavedQueries` with it; a library that already holds queries is only marked. So starters the team
  deletes or retires don't come back.

- **Saving.** On the page, or *Save for the team* on any hunt. For a hunt added from a saved query that still exists,
  that offers the saved query's own text with its placeholders (`DraftTextAsync`); for any other, the hunt's text
  without the first line TIDE wrote (`HuntQueryBuilder.WithoutHeader`).
- **Placeholders.** `{{days}}` becomes the window a generated query would use, and `{{values}}` every indicator on the
  article and the action, as the dialect writes a list. Added from the action's Hunt queries card, they're the card's:
  the *Last N days* set there and, with *Use the whole story's* on, every article's in the story. `{{values:domain}}`, `{{values:sha256}}` and so on (a
  `HuntValueKind` by name) take that kind only; the action's other kinds are then named in a "not included" comment,
  which `LeftOut` counts, so *No hits, close* asks about them. A kind TIDE doesn't know is refused when the query is
  saved.
- **Adding to an action** (`AddSavedHuntAsync`, `HuntQueryBuilder.FromSaved`). Refused for a retired query, for a
  closed action (Done, Cancelled or Not applicable: "A-12 is closed. Reopen it to add to it."; the action page doesn't
  offer it there), and when a placeholder would get no values (an empty list is a syntax error in every dialect). Past 500 values for a
  placeholder, the query is repeated a block each ("Part 2 of 3"). The first line names the query and, with `{{days}}`,
  the window, so `WindowOf` reads it back. The hunt keeps the saved query's name (`HuntQuery.SavedQueryName`) even after
  it's deleted.
- **Editing** carries the query's `EditVersion` and is refused once someone else has saved it since. Writes are audited
  and published on the `saved-queries` topic, so an open Saved queries page follows.
- **Not in the configuration bundle.** Saved queries are the team's working content, not installation settings.

## Playbooks

The team's checklists (`Playbook`, `PlaybookService`, the Library's Playbooks tab at `/library/playbooks`),
kept as saved queries are (EP-89, business rule A26). A playbook has a name, an optional description, the kind of
action it's for (or any kind), up to 40 steps, who made it and last changed it, and whether it's retired. A new action
can start its checklist from one for its kind or for any kind; an action already open applies one from its checklist.
The steps are copied, so a later edit doesn't change actions already started.

- **Applying one** (`ApplyPlaybookAsync`) is refused on a closed action, checked again inside its serialized save.
- **Who keeps them.** `WorkActions` adds, edits, reorders (the pickers' order) and retires or restores; whoever made
  one, or an administrator, deletes it. The 7 starters (`StarterPlaybooks`), one for each kind of action but Other,
  are made by "TIDE", so only an administrator deletes them; anyone who works actions can retire them. They're added
  once, only to an empty library, and marked by the setting `Data:StarterPlaybooks`.
- **Kept for history.** One an action was started from (`ActionItem.PlaybookId`, a restrict key) is never deleted:
  Delete is refused and the page offers Retire. A retired one isn't offered on actions; the actions keep its name.
- **Editing** carries the playbook's `EditVersion` and is refused once someone else has saved it since. The steps are
  written again only when they change. Writes are audited and published on the `playbooks` topic.
- **The page.** 20 cards a page (`?page=`), each with its kind, steps, how many actions were started from it and
  "Saved by …, changed by …". The filter bar has the search box (name, description, kind or a step), a pill per kind
  of action (one at a time: those offered on that kind, its own and those for any) and **Show retired**. Moving up and
  down is offered on the whole list, with no filter set and no form open: a playbook swaps places with the next one
  offered that way (a retired one between them stays put), and a move is a change like any other, so it moves the
  version and names who made it (an edit open on either would then be refused, so moving waits until it's saved or
  cancelled). An edit whose playbook leaves the page (a colleague retires, deletes or renames it, or a filter hides it)
  keeps its form above the list, with what's typed, as Saved queries and Outreach templates do. The old addresses,
  `/playbooks` and `/admin/playbooks`, redirect here.
- **Not in the configuration bundle**, as the other libraries aren't.

## Board rules

The administrators' card rules, read-only, for everyone with `ReadActions` (`BoardRulesPage`, the Library's Board rules tab at
`/library/board-rules`, linked from the Actions page): each rule turned on, in order, with its label in its colour,
what it matches (`ActionRules.Describe`), the colour's name and whether it's offered as a filter. Administrators keep
them on Administration › Card rules. Saving a rule there changes only what was changed in its editor, so another
administrator's change to the rest of it stands; a save that would undo a change they made since the editor opened, or
that edits a rule they've deleted since, is refused (`CardRuleService.SaveAsync`) rather than putting it back.

## Trying a library entry on an action

The Library (`/library`) shows the selected saved query, outreach template or playbook in full in the page and, in the
context rail ("About this query", "About this template", "About this playbook"), its facts, the placeholders it
fills, *Try it on an open action* and *Used on*. A search box on the tab row searches the whole library (`?q=`,
`LibrarySearch`), only over the tabs the person may open, and each tab shows its matches.

- **Try it** lists the open actions the person works, of the kind the entry suits, and previews the entry filled in
  for the one chosen. The preview only reads (`PreviewSavedHuntAsync`, `PreviewPlaybookAsync`), sharing its fill code
  with the real add, and refuses whoever the real step would. *Add to A-n* goes through `AddSavedHuntAsync` or
  `ApplyPlaybookAsync`, with their permission check, history and audit. A template offers *Copy filled in* and a link
  to write it on the action. With no suitable open action, Try it says so. If the action closes after the preview,
  *Add* writes nothing, says why and offers the next open action. Viewers and retired entries get no Try it.
- **Used on** lists the actions the entry was used on, with what each found, for those who may read actions
  (`ActionService.RequireRead`); deleted actions are left out.
- **Keys.** The list uses the shared row selection: `J`, `K` and the arrows (turning the page at the ends), `Enter`, and
  `?row=`, the entry's id, so old links keep working. A long grouped list folds after the selected entry's group.

## Outreach

An Outreach action asks someone (a vendor, a partner, an ISAC, an internal team, a site's owner) for information by
email. TIDE writes the email; the analyst sends it from their own mail
([ADR 0019](../decisions/0019-outreach-emails-are-written-never-sent.md)).

**Templates** (`OutreachTemplate`, `OutreachTemplateService`, the Library's Outreach templates tab at `/library/templates`)
are kept exactly as saved queries are: `WorkActions` adds, edits, retires and restores; whoever saved one, or an
administrator, deletes it; `ReadActions` reads; edits carry an `EditVersion`; writes are audited and published on
`outreach-templates`. A template has a name, description, subject (300), body (8,000) with `{{placeholders}}`, an
optional fixed To address and a TLP ceiling (CLEAR by default). `OutreachFill.Check` refuses an unknown placeholder or
kind on save, and double braces that don't parse as a placeholder at all (`{{today: +2}}`, `{{article_title}}`), which
would otherwise go out in every email as typed. The tab is in the Library (under Team in the sidebar) and lists 20 templates a page, as Saved queries does.

A new install, or an upgrade whose library is still empty, gets 5 starter templates saved by "TIDE"
(`StarterOutreachTemplates`), none with a fixed To address: *Vendor: are we affected?*, *Internal: action required*,
*ISAC / partner: share and ask*, *Follow-up / chase* and *Internal inquiry: are we impacted?*. They're added once and
marked by the setting `Data:StarterOutreachTemplates`, as the starter saved queries are.

| Placeholder group | Placeholders (`OutreachFill.All`) |
|---|---|
| Article | `article.title`, `article.bottom-line`, `article.why-it-matters`, `article.key-points`, `article.link` (the source), `article.other-links` (each other report added to the article, one a line), `article.cves` (the CVE numbers, one a line), `article.cve-links` (each CVE's NVD page, one a line), `article.cves-detailed` (a paragraph a CVE: CVSS, KEV dates, EPSS, vendor and product, the NVD's description and link), `article.tlp` |
| Indicators | `indicators` (every indicator on the article and action, defanged), `indicators:domain` and the like (one `HuntValueKind`) |
| Product | `product.name`, `product.versions`, `product.team`, `product.contact` |
| Action and sender | `action.number`, `action.link` (needs `App:BaseUrl`), `action.due`, `sender.name`, `sender.team`, `today`, `today:+N` and `today:-N` (N business days after or before today, 1 to 60, skipping weekends and holidays: "reply by {{today:+2}}", "since {{today:-2}}"), `tlp` |
| Each CVE (inside `{{#cve}} … {{/cve}}`) | `cve.id`, `cve.link` (its NVD page), `cve.cvss` ("9.8 critical"), `cve.epss` ("94.1%"), `cve.epss-percentile` ("99th percentile"), `cve.kev` ("Yes, since Nov 1, 2026, due Nov 22, 2026, used in ransomware", or "No"), `cve.exploited` ("Yes, per CISA's KEV list and the article", or "No known exploitation"), `cve.maturity` (CISA's SSVC exploitation: "Active exploitation", "Proof of concept public" or "None known", each with "(CISA SSVC)"), `cve.product`, `cve.description` |

**The CVE block.** `{{#cve}} … {{else}} … {{/cve}}` writes what's before `{{else}}` once for each of the article's CVEs, in
number order, with its `cve.` placeholders filled from that CVE's record (`CveRecord`); the other placeholders inside are
filled as anywhere else. With no CVEs, or the article above the ceiling, it writes what's after `{{else}}` (or nothing).
A tag alone on its line takes the line with it, once; a blank line before `{{/cve}}` puts one between the CVEs. A CVE
TIDE holds no record of (enrichment off, or not yet run for it) has its number and link only, so the starting layout
*Insert placeholder* puts in gives each other fact text for when it's empty (`{{cve.maturity|not assessed}}`). A CVE it
holds a record of says No for KEV (the catalog is read whole each run) and "No known exploitation" when nothing says it's
exploited, or "Not seen in the wild yet; a proof of concept is public" when CISA's SSVC says PoC: a public PoC isn't
exploitation, but isn't all clear either. Those Nos need KEV to have been read for the CVE (`CveRecord.KevCheckedAtUtc`,
set on every record each run the catalog is read): a record made while cisa.gov's feed couldn't be fetched leaves
`cve.kev` and `cve.exploited` empty, so their text for when it's empty applies, until a run reads the catalog.
`cve.exploited`'s No also needs the CVE's CVE.org record to have been read (`CveRecord.SsvcCheckedAtUtc`): a refresh by
hand asks CVE.org about only a few, and a run stops asking when it fails, so until then it's empty too. EPSS
never reads as certain, here or anywhere TIDE shows it (`Words.Epss`): above 99.9% it's ">99.9%", and below 0.05%
"<0.1%". `cve.exploited` counts CISA's KEV list, CISA's SSVC exploitation "active", and the article's *Actively
exploited* scorecard tag (key `actively-exploited`). The CVEs carry the article's marking. A value is put in after the
rest is filled, so a description quoting braces (`{{7*7}}`) is never read as a placeholder. `OutreachFill.Check` refuses
a `cve.` placeholder outside the block, `{{cve}}` on its own, and a section on a `cve.` placeholder (sections don't nest).

Any placeholder but `tlp` can be made optional with a closing `?` (`{{article.other-links?}}`, `{{indicators:domain?}}`).
With nothing to fill, or held back by the ceiling, an optional one is dropped rather than left as a `[[…]]` marker: its
line goes when nothing else is on it, else the gap closes. It isn't listed as unfilled, but what the ceiling held back
is still said. After a `|`, a placeholder carries the text written instead (`Hello {{product.contact|there}},`), which
has no marking.

A section, `{{#name}} … {{else}} … {{/name}}`, keeps what's before `{{else}}` when its placeholder has something to fill
and what's after it when it hasn't (held back by the ceiling counts as nothing). Without `{{else}}` the whole section
goes, so a heading goes with its list. A tag alone on its line takes the line with it. Keeping the first branch says
something about the part, so it carries the part's marking even when the placeholder isn't inside. Sections can't be
nested; `OutreachFill.Check` refuses one that's unclosed, closed by another name, or about a placeholder TIDE doesn't
fill, a stray `{{else}}`, a section on `{{tlp}}`, and a placeholder with both `?` and `|`. The starter templates write the
CVEs and (to an ISAC) indicators in sections and the article's links with `?`, so an article without them doesn't hold
the email back.

**Writing a template.** Above the subject, *Insert placeholder* lists every placeholder, found by typing, and puts the
one chosen where the cursor was in the subject or body: as it is, optional (`?`), with text for when it's empty (`|`), or
as a section round what's selected (on lines of its own in the body, inline in the subject). Typing `{{`, `{{#` or `{{/`
in either box opens a list of the names that match; Up and Down choose, Enter or Tab writes the name and closes the
braces, Escape closes it (`wwwroot/js/placeholder-editor.js`, wired by event delegation like the Markdown toolbar). Under
the body, `OutreachFill.Check` runs a moment after typing stops and says what's wrong, or how many placeholders TIDE
will fill; *Preview this draft on an action* fills the unsaved draft for one of the writer's open Outreach actions
(`OutreachService.PreviewAsync`, which saves nothing and refuses whom writing the email refuses).

**Writing the email** (`OutreachService.WriteAsync`, saves nothing):

1. The article is cut to the template's ceiling (`OutreachFill.Cut`, through `BriefEditions.BuildArticle`): an article
   above it is left out whole with its indicators; a key point or "why it matters" above it is left out alone. The
   action's own indicators, which carry no marking, count as AMBER (`OutreachFill.UnmarkedTlp`).
2. The indicators are the ones a hunt on the action would search, of those the cut kept, defanged.
3. The product is the first Our stack product the action is about: tagged on its article, else named in its title or
   description or its article's title or bottom line (`StackService.MatchAll`). The analyst can pick another.
4. `OutreachFill.Fill` returns the subject and body, the marking (the highest TLP of what it filled in, written as the
   body's first line unless the template places `{{tlp}}`), what the ceiling left out, and the placeholders with
   nothing to fill, which stay as `[[name: nothing to fill]]` markers.

The analyst edits the subject and body, copies each (`clipboard.js`), sends from their own mail, and marks it sent to
one or more checked addresses (at most 10). Opening the writer again (a follow-up email) fills the template chosen last
time, if it's still offered. The To line offers the template's fixed address, then each product's
contact (`StackProduct.ContactName`, `ContactEmail`).

```mermaid
sequenceDiagram
    actor A as Analyst
    participant OP as OutreachPanel
    participant OS as OutreachService
    participant OF as OutreachFill
    participant DB as AppDbContext
    participant M as Analyst's own mail
    A->>OP: Write the email (template, product)
    OP->>OS: WriteAsync(action, template, product)
    OS->>DB: action, article, indicators, products, CVE records
    OS->>OF: Cut(article, ceiling) then Fill(subject, body, facts)
    OF-->>OS: draft, marking, left out, unfilled markers
    OS-->>OP: draft and To choices
    A->>OP: edit, Copy subject, Copy body
    A->>M: paste and send
    A->>OP: Mark sent to checked addresses
    OP->>OS: MarkSentAsync(action, to, subject, body, tlp)
    OS->>OS: refuse a remaining marker or a bad address
    OS->>DB: add OutreachMessage, ActionEvent
    Note over OP: action shows Waiting for reply since and the follow-up day
    A->>OP: Record the reply (notes, file, close with Answered)
    OP->>OS: RecordReplyAsync(message, notes, close, outcome, file)
    OS->>OS: ApplyStatus(Done, outcome) in the same save
    OS->>DB: save, refused if someone recorded it first
```

**States of an email** (`OutreachMessage`):

```mermaid
stateDiagram-v2
    [*] --> Waiting: Mark sent
    Waiting --> Replied: Record the reply
    Waiting --> [*]: Not sent after all, row removed
    Waiting --> Waiting: follow-up reminder after N business days
    Replied --> [*]
```

- **Waiting.** The action shows "Waiting for reply since" from the oldest unanswered email
  (`OutreachState.Oldest`) and the day the follow-up reminder goes (`OutreachDates.FollowUpOn`).
- **Replied.** *Record the reply* keeps the notes and optionally a file already on the action's files, and either
  closes the action Done with an outcome in the same save (`ActionService.ApplyStatus`) or leaves it open (another email
  still waits). A file goes on the action's files before the reply is recorded; if recording is then refused (the
  action was closed meanwhile), trying again names that same file rather than adding it twice or dropping it. A reply already recorded is refused, naming who recorded it, and so is the second of two people recording it at the same moment (the email's `EditVersion`), so neither's notes are written over. The reply's file is referenced by
  `OutreachMessage.ReplyFileId` without a foreign key (SQL Server refuses a second cascade path to `StoredFile`), so the
  service checks it's a live file on the same action.
- **Not sent after all** (`WithdrawAsync`) removes an email marked by mistake while it still waits; the history keeps
  that it was. Taken back as a colleague records its reply, it's refused and stays.

Only an Outreach action keeps emails; on another kind the service refuses ("Change its kind first").

## Hand-offs, splits, parts and tracking

A team takes over work from another, splits it among the responsible teams, each with its own due date, and follows
it until it's done. Some of those teams work outside TIDE ([external teams](#external-teams)). ADR
[0020](../decisions/0020-external-teams-are-emailed-without-tide.md).

**Hand off.** *Hand off* on an action's page (anyone who may work it): choose the team and say why.
`HandoffService.HandOffAsync` changes the owning team, records who handed it, when and why (`HandedFromTeamId`,
`HandedByName`, `HandedAtUtc`, `HandoffReason`), writes "Handed from {team} to {team}: {reason}" in its history, and
shows "handed from {team} by {name}: {reason}" on the line under the action's badges. Its assignee stays only if they're on the
receiving team. The receiving team is emailed (the *Action handed to a team* template): its mailbox, or its members who
haven't turned *Hand-offs to your team* off in My notifications. An external team isn't emailed; its reminders tell it.
If someone else hands it on while the dialog is open, the hand-off is refused as stale (it names the team it went to),
so their hand-off and reason stand.
When the action's reminders are off (*Don't remind*), the dialog asks *Keep reminders off*, ticked: that was chosen for
the team it's leaving, so it isn't carried over unseen. Unticked, the hand-off turns them back on and its history line
ends "Its reminders are back on." The service keeps them as they are unless told to turn them on (`turnRemindersOn`,
false by default); while the reminders are on, it changes nothing.

Choosing another team in an action's editor is the same hand-off (`HandoffService.HandOverAsync`, from
`ActionService.SaveAsync`): the editor then offers *Why hand it to {team}?*, optional, and records "Changed the team
in the editor" when it's left blank. With the reminders off it offers *Keep reminders off* too, ticked
(`ActionForm.TurnRemindersOn`, false unless unticked, so a caller that doesn't say keeps them as they are). Either way the lineage, the history line, the receiving team's limit and its email
are the same, so an external team's Reply-To doesn't depend on which was used.

**Split to teams.** On an open top-level action, an analyst's *Split to teams* (under *More*, and under a parent's lineage) opens a dialog: tick the teams, give each
a due date (the parent's to start with; a later one is warned about) and an optional ticket link, and *Split* raises a
part for each, together (`HandoffService.SplitAsync`). Each is titled "{parent} – {team}" and takes the parent's
details, kind, priority and article, and the parent's own indicators when it has no article. None has an assignee or a
checklist. Someone who works actions can add an external team in the dialog with just a name and a contact email.

**A part one at a time.** *Split off a part* (under *More*) opens the new-action form prefilled from the parent: its title (to edit),
details, due date, article, kind and priority. The team is never chosen for you (the form says *Choose a team*), and
the assignee, ticket and checklist start blank. A due date after the parent's is warned about.

**Rollup.** A parent's lineage (below), its list row and its board card read "3 of 5 done · 1 overdue · next due Nov 20"
(`ActionRollup.Text`; a part closed in any way counts as done). Lists and the board count it in one grouped query; the
action's page counts the parts it has read already (`ActionRollup.Of`), by the same rule. Under the parent's lineage
is *Open its N actions on the board*: `actions?view=open&layout=board&parent=12`. The list and board take `parent=` as a filter ("Part of A-12"),
with the others. Closing a parent while parts are still open asks first, with *Close anyway (2 open)*; the parts stay
open.

**Lineage.** An action that has parts, or is one, shows a *Lineage* card (`ActionLineageFlow`, read by
`ActionService.GetAsync` into `ActionDetail.Lineage`, from the action and its parts as the page reads them, with one
more read for a part's siblings): left to right, the article it came from (its title and CVEs),
the parent (number, title, team, status, "From {team} → {team}" when it was handed over, and the rollup), and each
part (number, team, marked *external* when it is, status, and its due date, how late it is ("3 days late",
`ActionSla.LateText`), or when it closed). Every step links to its page. Each part's state is worked out once, as the
lineage is read (`LineageRules.StateOf`): done or closed, overdue, tracking, due soon (today or the next business day,
by the organization's calendar), on track, in that order, so an overdue part being tracked shows as overdue. It's
tinted in the SLA badge's tones (`LineageTones`: on track green, due soon amber, overdue red, closed blue, tracking
purple and dashed), and says its state on a badge; a legend shows the same badges. On the parent's page the lineage is
its Parts card: the parts aren't listed again, and *Split off a part for a team* and *Split to teams* sit under it. A
part's page shows its parent and every part, itself marked "(this action)". An action raised without an article
starts at the parent.

**Remediation timeline.** In the tool drawer's *Timeline* tab, on the parent only, *Remediation timeline* (`RemediationTimelineCard`,
`RemediationTimeline.Build`) puts the parts on one date scale, from the first part's creation (a split part's is the
split) to the latest due date, close or today. Each part has a bar from its creation to the end of its due day; an
open part past due runs on to today, and one closed late runs on to its close, hatched in the danger colour; the day
each closed is marked, so a part done early shows its close inside its bar; bars take the part's tone, and Tracking
bars are striped. Today, from the organization's clock (`OrgClock`), is a dashed line across each bar's track (not
the words under it), and the summary under the timeline says the date. Under each bar its dates are written out ("Started Nov 2 ·
due Nov 20 · closed Nov 18, 2 days early"). It isn't shown when no part has a due date.

**Record an update.** Whoever may work an action has *Record an update* (the primary button for Tracking, an external
team's action or a parent with open parts; otherwise under *More*, and beside the comment box), for what its team said
outside TIDE, most often an external team's emailed reply (`RecordUpdateDialog`, `ActionService.RecordUpdateAsync`).
In one dialog: paste their reply (optional), choose the status (any of them; a closing one asks for the
outcome and its note, as the status buttons do), set a new due date (optional, with why it moves) and add a short
note. It saves once, as one history line: "Update from Network Engineering: patched the edge routers. Due: Fri Nov 20
→ Fri Dec 4 (their change window moved). Their reply is kept as a comment. Status: Open → Tracking." The reply is kept
as a comment by the person who recorded it, headed "**Reply from Network Engineering**, recorded by email" and quoting
it line by line; no table was added for it. The move follows a move's rules: the team's active limit (asked why, or
refused, in the dialog), Done's outcome, and closing a parent with parts open asks first. A move made by someone else
since the dialog opened is refused, as a board move is. The save publishes on the action's `ChangeFeed` topic like any
other change to it.

**Tracking.** A status for work handed to others and followed: open, so its due date, SLA and the overdue counts still
apply, but not active, so it doesn't count toward its team's limit. It has a board column between Blocked and Done.

**Active limits.** An administrator may give a team a limit on its active actions (Open, In progress and Blocked,
top-level or part) and choose what happens at it: *Show* the count only, *Warn* (going over asks why, and the reason
goes in the history: "Over Network Engineering's limit (6 of 5 active): …") or *Refuse*. A team goes over when one of
its actions is created (on its page, in the meeting, or by a split), moved into an active status (from Tracking, or
reopened), or handed or moved to it. The count
("4 of 5 active") shows on the Actions page when it's filtered to the team, and on the team's Workload card. A team with
no limit sees no change.

## External teams

A team marked external (`Team.IsExternal`) is tracked in TIDE and works elsewhere. It has no members, so no assignee,
and it's left out wherever TIDE users are assumed: My teams, Workload's holders, the member digests, the meeting's "no
one to own". It's kept wherever a team is chosen or counted: the team pickers and filters, hand-offs, splits, trends
and the overdue counts.

Anyone with `WorkActions` keeps them on **External teams** (`/teams/external`, linked from the Actions page and Teams &
SLA): a name, what they do, a contact name and email (said to be outside the organization beside it when it is, and
confirmed the first time it's set and whenever it changes: *Save anyway?*; the split dialog's quick add asks too,
*Add anyway*), how to engage them (their ticket queue, say), and their
reminders: on or off, how many business days before the due date (0 to 10, default 2; 0 is the due day), and while
overdue every so many business days (1 to 20, default 3) or once. A new team's reminders start on, unless an
administrator has turned off *New external teams start with their reminders on* (Teams & SLA,
`Notifications:ExternalReminders:NewTeamsOn`): then the add form and the split dialog's quick add start them off, and
the team isn't emailed until someone turns them on. The schedule a new team starts with (2 days before, then every 3)
is an administrator's to change there too. Teams already added keep theirs. They can be retired like any team.

**Saying when one won't be emailed** (`ExternalCadence.NotEmailed`, `NotEmailedNote`). Wherever work is given to an
external team, TIDE says when that team won't hear about it, and why: the team's own reminders are off, or it has no
contact email. While external team reminders are off for everyone, the note says nothing: that's an administrator's
choice, not the team's gap, and *Not emailed* on External teams still says so, unless the escalation ladder is on with
a step that reminds (`EscalationOptions.RemindsExternalTeam`), as its contact is then emailed. It shows under the hand-off dialog's
team, the action editor's team (a new action, or a team change), each external part ticked in the split dialog, on an
external action's team card and under Coverage's *Raise action*, never on the meeting's slides. Each comes with its fix,
for whoever may make it: *Turn their reminders on* (`TeamService.TurnRemindersOnAsync`: audited, its schedule kept) or *Add a contact email*
(External teams opened on that team's form, `?edit={id}`) for whoever keeps the external teams. External teams marks
such a team *Not emailed*, the reason in its tooltip. Every change is
audited. An action owned by an external team shows the team's contact and *Don't remind {team} about this one*. The
page follows the `teams` topic: a colleague's change re-reads the list, keeping what's typed in the add and edit
forms; an edit of a team a colleague retired or removed closes and says so. An edit opened before a colleague's change
to that team (a save, its limit, retiring or bringing it back) shows the *changed elsewhere* banner, and its save is
refused ("Someone else changed Facilities since you opened it…"): the form stays to copy from, and Reload shows theirs.

**External reminders** (`ReminderKind.ExternalReminder`, `ReminderService.ExternalAsync`). At the reminder time on
business days, when an administrator has *External team reminders* on, each external team with its reminders on and a
contact email gets one email listing its open actions whose reminder is due by its cadence (`ExternalCadence.Step`,
counted in the organization's working days, holidays included). Each is listed with its title, its details as written
on the action, its due date and how many business days late, and its ticket link. The email has no TIDE link or
number, nothing from an article that wasn't written into the action, and closes asking for a reply. It's held to the
team edition's ceiling (`Distribution:TeamMaxTlp`), as the webhooks are: an action whose article is marked above it
isn't named, by title or details, and isn't in the email's marking. It still counts toward "{n} requests", the list
ends "1 more request is marked above what we share by email: ask {team name}", and its step is marked as any other's,
so it isn't tried again (`ReminderService.Held`, `WithheldText`). Its Reply-To is
whoever follows the work: a part's parent's assignee, else the parent's team mailbox; a top-level action's own
assignee, else the mailbox of the team that handed it over, else its creator (`ExternalCadence.ReplyTo`). Each step
(`before`, `late-0`, `late-1`…) is marked, so it goes once; moving the due date starts over. An action handed from
another team is marked for the team it's with now, so an external team it's handed to gets the step its last team
was already sent (it hears only through its reminders), and each team still gets each step once. The contact gets one
reminder about an action a day: when the escalation ladder's *Remind* step already reminded them about it today (the
organization's day), the cadence's step is skipped, marked done all the same (so it doesn't go the next day instead),
and the action's history says *Reminder skipped: {contact} was already reminded today.* The internal reminders are
unchanged.

## The escalation ladder

An administrator lists a few steps on Teams & SLA (*Escalation*) that run by themselves on an open action as it slips.
It's off until it's turned on there (`Notifications:Escalation:Enabled`), and it runs in the reminder sweep
(`ReminderKind.Escalation`, `ReminderService.EscalateAsync` in `EscalationScan.cs`) at the reminder time on business
days. ADR [0021](../decisions/0021-escalation-is-an-administered-ladder.md). An internal team can turn it on or off for its
own actions (`Team.EscalationOn`, on its inspector): its switch wins over the organization's either way, and null follows
it (`EscalationOptions.IsOnFor`). The steps, scope and time stay the organization's. Run now climbs every team but
one turned off, whatever the organization's switch (`RunNowClimbs`). Its people can then choose about the ladder's
reminders in My notifications (`NotificationKind.IsOnFor`, with their teams).

**A step** is a *when* and what it does (`EscalationStep`). When: so many business days before the due date, on the
due day, or so many business days after it, in the organization's working days with its holidays
(`EscalationLadder.DayOf`; a due date on a day off counts back from the working day before it, as an external
reminder does). What it does, from a fixed menu (`EscalationDoes`), any of:

| Does | What happens |
|---|---|
| Remind | The owning team is emailed as its reminders go. An external team gets its own reminder email (the *External team reminder* template), unless its reminders or the action's are off or it has no contact email, or its cadence already reminded the contact about that action today: then the step is skipped and done, its history line saying *reminder skipped: {contact} was already reminded today*. An internal one: the assignee, else the team mailbox, else its members, with the *Actions due soon* template before the due date and *Overdue actions* after it, leaving out whoever turned that kind off in My notifications. |
| Copy the escalation contact | The team's escalation contact (a name and email on the team, internal or external: Teams & SLA, External teams) gets the *Escalation contact* template listing the team's actions at the step, one email per team. For an external team it has no TIDE link or number; for an internal one each request links to its page. For an external team, or an internal team's contact outside the organization (`Email:OrganizationDomains`), it's held to the team edition's ceiling as the external reminders are, with no TIDE link: a request above it is counted, not named, and its step is done all the same. Reply-To is whoever follows the work (`ExternalCadence.ReplyTo`). A team with no escalation contact copies no one, said in the history. |
| Raise priority | Up one (P3 → P2), never above P1. |
| Flag | `ActionItem.EscalatedForDue` is set to its due date (and `EscalatedAtUtc` to now): an *Escalated* badge on its row, card and page, the *Escalated* card on Today for its team, its assignee and (for a part) its parent's assignee, and the meeting's overdue list. Flagging one already escalated changes nothing. |

The defaults, ready when it's turned on (`EscalationLadder.Defaults`): two business days before, remind; three after,
copy the escalation contact; seven after, raise priority and flag; fourteen after, flag (a no-op when it already is:
it puts the action in the meeting if an earlier step didn't). **Which actions** is one choice for the whole ladder:
all actions, only parts of a split, or only external teams' actions (`EscalationScope`).

**Rules.**

- Only open actions with a due date climb, Tracking included; a closed one gets no step.
- Each step runs once per action and due date: a `NotificationMark` (`escalation`, `{action}:{due}:{step}`), and a
  history line by *TIDE*, such as "Escalated, 7 business days late: priority P3 → P2; flagged escalated." The history
  names who was reminded by address, as the email went. A new due date starts the ladder again for that date.
- On a day, only the steps whose day is the latest to have come run (several, when they share it;
  `EscalationLadder.Plan`). Earlier ones it passed over (the ladder turned on, or the date moved, after their day)
  never run, and need no mark: for that due date they can't be the latest again. So turning it on doesn't send a
  backlog of emails at once.
- The sweep reads only the candidates' ids and due dates, plans them, leaves out what's marked, then reads in full just
  the actions with a step to run (no article but its marking). Where replies go is read once for all its emails.
- The emails go first, batched by recipient. If every email for an action failed, its step waits for the next poll,
  as a reminder does; with email turned off, the step still runs and the history says so.
- The actions' own changes (priority, flag), their history lines and their marks are saved in one save, on one fresh
  read of them all, so a colleague's edit isn't undone. If a colleague saved one at that moment, the whole save is
  lost, so each is read again and saved on its own (tried once more if it clashes again). An action that closed or
  moved its date meanwhile isn't changed.
- **Escalated is read, never cleared.** An action is escalated while it's open and still due on the date it was flagged
  for (`ActionItem.IsEscalated`, `EscalatedFor`; in the database `ActionQueries.WhereEscalated`, on a filtered index of
  `EscalatedForDue`). Closing it, or moving its due date either way, ends it with nothing to write, as the marks are
  kept per due date; a new date's own ladder flags it again if it slips that far.
- Steps that don't read (a hand-edited server value) climb nothing; the run's note on Teams & SLA says why, and it's
  logged.
- *Run now* (beside the section) runs it whatever the switch, as the other scans' do.

## Reminders and digests

`ReminderService` (`src/Tide.Application/Actions/Reminders.cs`) holds the scans. `ReminderHostedService` calls
`RunDueAsync` every five minutes; each enabled scan whose time of day has come runs, one at a time in the process
(a static semaphore). An internal team may have its own reminder time and team digest day and time
(`Team.ReminderTime`, `DigestDay`, `DigestTime`, read through `ReminderOptions.ReminderTimeFor` and `DigestAtFor`): the
due-soon and overdue reminders and the team digest are then due once any team's time has come (`ReminderService.IsDue`,
on the teams read once a pass), and a scheduled run sends to only the teams whose own time it is; the rest wait for a
later poll. The escalation ladder, the external teams' reminders and the other scans keep the organization's time. The marks below stop repeats as ever, so a team
whose time moves after its reminder went isn't sent it again. Run now sends to every team whatever its time. A scan that fails is logged and recorded in `ReminderLog` (memory only) without stopping the
others. An administrator can run any scan now from Teams & SLA.

| Scan (`ReminderKind`) | When | To | Mark key |
|---|---|---|---|
| Due soon | reminder time on business days (the team's own, if it has one) | assignee; unassigned: the team mailbox, else its members | `due-soon` per action per due date and recipient |
| Overdue | reminder time | as due soon | `overdue` |
| Weekly team digest | the digest's day and time (the team's own, if it has them), or the next poll that week (Monday to Sunday) if it was missed. A team added, brought back, first given a mailbox or member, or moved to another digest day after that week's time had passed hasn't missed one, nor has any when the digest is turned on, or the organization's day moved, after it (that setting's `UpdatedAtUtc`): the first goes on its next digest day (Run now still sends it) | team mailbox, else members | `digest` |
| Personal digest | daily at reminder time, or weekly as the team digest. Chosen, or offered again, after that day's or week's time (or the weekly day moved to one past), the first goes at the next | each person who chose one | `personal-digest`, `digest-seen` |
| Brief not ready | its time on business days, before the meeting | the presenting analyst, else the fallback recipients | per day |
| Presenting next | reminder time, the business day before a stretch | the analyst presenting next | per stretch |
| Outreach follow-up | reminder time, N business days after an email was marked sent (1 to 30, default 5) | whoever marked it sent | `outreach-follow-up` per email |
| External team reminders | reminder time, by each external team's cadence | the team's contact email, Reply-To whoever follows the work | `external-reminder` per action, due date and step (and, once handed over, the team it's with); `contact-reminded` per action, day and contact |
| Escalation ladder | reminder time on business days, by its steps ([above](#the-escalation-ladder)) | the owning team, its escalation contact | `escalation` per action, due date and step; `escalation-email` per step and address, as each email goes (so a run killed before it climbed doesn't send it again; pruned once the step is marked and the action has been closed 90 days); `contact-reminded` as above |

Each scan is off until an administrator enables it (`Notifications` section, set on Teams & SLA), except the
personal digest's offer, which is on and sends nothing until someone chooses a digest. Each batches one email per
recipient, marks the email with the highest TLP of the articles its actions came from (subject and first line), and
writes a `NotificationMark` as each email goes, so a scan stopped partway resumes with only those not reached. A
reminder's key includes the due date, so moving the date earns a new reminder. The wording of each is an email
template (see [administration.md](administration.md#email-templates)).

Once a day the reminder job prunes the marks that can't stop a send again (`ReminderService.PruneMarksAsync`): a past
period's, 90 days on, and, for an action closed (or closed and deleted) more than 90 days ago, the per-recipient marks
under a mark that stays: `due-soon` and `overdue` per recipient under the action's own, and `escalation-email` under its
step's `escalation` mark. An email mark whose step was never marked (a run stopped before it climbed) stays. An open
action keeps every mark, and a closed one keeps the marks its scans would read again, so reopening it sends nothing
twice. See [data-model.md](../architecture/data-model.md#notificationmarks-not-audited).

### Who's reminded

A person is reminded only while they still have access, as far as TIDE can tell (`ActiveRule`, passed to
`RecipientResolver.ResolveAsync`): their roles, as last seen at sign-in (`AppUser.RolesCsv`, read with `StoredRoles`),
still grant what the email shows, and they signed in (`AppUser.LastSeenUtc`) within `Notifications:ActiveWithinDays`
(1 to 365, default 30, set on Teams & SLA as *Remind people signed in within (days)*). Anyone else is inactive:

| Scan | Needs |
|---|---|
| Due soon, overdue, the escalation ladder's remind step, weekly team digest, personal digest, outreach follow-up | `ReadActions` |
| Presenting next, brief not ready | `PresentBriefs` |

- An inactive person is treated as having no address. An inactive assignee is passed over for the team (its mailbox,
  else its active members), as one with no address is; an inactive analyst's brief-not-ready nudge goes to the fallback
  recipients.
- A team mailbox, the brief-not-ready fallback recipients and an external team's contact are addresses, not people:
  never held to the rule.
- The run's note counts the people left out this way, each once: "2 skipped as inactive (no access now, or not signed
  in for 30 days)", beside any opted out. An escalation step that reminded no one for that reason says so in the
  action's history.
- Hand-off emails and rotation requests are sent when someone acts, not on a schedule, and aren't held to it.

## My notifications and the personal digest

An administrator turns each kind on or off for everyone. Each person then chooses for themselves on **My
notifications** (`/notifications`, from the account menu). The choices are `UserPreference` rows
(`UserPreferences`), not audited, and "since when" is the row's `UpdatedAtUtc`:

| Preference | Values | Needs |
|---|---|---|
| `notify.dueSoon`, `notify.overdue`, `notify.teamDigest` | `on` (default), `off` | `ReadActions` |
| `notify.outreachFollowUp` | `on`, `off` | `WorkActions` |
| `notify.rotationReminders`, `notify.rotationRequests`, `notify.articleHandoffs` | `on`, `off` | `WriteArticles` |
| `notify.digest` | `off` (default), `daily`, `weekly` | `ReadActions` |

`NotificationPreferenceService` reads and saves only the signed-in person's choices and refuses a change to a kind
an administrator has off. The senders apply them through `RecipientResolver` and `OptedOutAsync`:

- An assignee who opted out isn't emailed, and the action isn't handed to the team instead.
- A team mailbox, the brief-not-ready fallback recipients and the rotation's manager addresses are addresses, not
  people, and never opt out.
- The outreach follow-up leaves out a sender who opted out without marking their emails, so turning it back on brings
  them.
- The brief's distribution, test copies and corrections are never affected.
- When everyone was left out, nothing is sent and the run's note says "all recipients opted out" (or "2 opted out").

The **personal digest** lists a person's open actions (assigned to them, or unassigned on a team of theirs without a
mailbox) that are overdue or due soon, then the others not in an earlier digest of theirs (`digest-seen` marks). It
isn't sent to someone the user mirror says no longer reads actions, or who hasn't signed in lately ([who's
reminded](#whos-reminded)). Administrators see on Teams & SLA how many opted
out of each kind and who (`CountsAsync`, `PeopleAsync`, `Administer` only).

## Lists, board, Today's queue and Workload

- **Actions page** (`/actions`, `ActionsBoard.razor`). A board (`BoardAsync`: four lanes, Open, In progress, Blocked
  and Tracking, with the closed statuses in a strip under them) or a list (`PageAsync`). Views: Mine, My teams, All
  open, Overdue, Recently closed (last 90 days). Overdue and Recently closed are list-only. Each tab shows its count
  of open actions (Recently closed its closed ones), from one grouped query that applies the page's other filters and
  each view's own rule of who sees what (`ViewCountsAsync`); on the board a tab's count includes the actions behind
  the closed strip's chips, so it matches what the tab shows. The tabs stay on one row: when they don't fit, the row
  scrolls in itself, with a fade on the edge that has more. The layout is the
  `actions.layout` preference; a link's own `layout` wins for that visit. The tab an address without `view` opens
  is the `actions.view` preference (`mine`, the default, `myteams` or `open`), set with *Open here by default* by the
  tabs (*Opens here* on the tab that's theirs). A default that would always be empty opens All open instead
  (`ActionsBoard.OpeningView`): Mine for someone who can't be given actions (neither `WorkActions` nor `WriteArticles`: a Viewer), My teams for someone
  on no team. A link's own `view` (Today's, the sidebar's) wins. Card rules (administered) colour and label
  cards, and those shown as filters are offered in the filter bar.
- **Saved views** (`SavedViewService`, the `SavedActionViews` table). *Save view*, beside the tabs, asks for a name
  and keeps what's shown: the tab, the layout and every filter, as the address says them, but never the list's page.
  Each view is a pill after the tabs that opens `actions?{query}`; the one whose filters are what's shown is marked
  (`aria-current="page"`, the pills' accent tint), so one more filter on top unmarks it. Its menu (⋮) renames it,
  moves it earlier or later, or deletes it (asked first; the actions don't change). Views are each person's own:
  anyone who can open Actions may keep up to 12 (`SavedViewService.MaxViews`), Viewers too, and no one sees or changes
  another's. A name is at most 60 characters, trimmed, and once per person whatever its case. The query keeps only
  the page's own parameters (`view`, `layout`, `group`, `rule`, `team`, `assignee`, `q`, `kind`, `priority`, `due`,
  `status`, `parent`, `teams`, `raised`, `closed`, `on`), each within its length (`SavedViewPage.Actions`), in that order;
  anything else is refused and `page` is dropped. A view is a shortcut, not a filter of its own: one that names a team
  or rule since retired opens the page as any such link does.
- **Filters.** One bar for the list and the board (`FilterBar`; the filter is `ActionFilter`): the search box (title,
  A-number or the article's title), then these pills:

  | Pill | Address | Notes |
  |---|---|---|
  | Overdue | `due=overdue` | Takes turns with Due this week: `due` holds one value. |
  | Due this week | `due=week` | From today to the end of the business week, with its holidays, and the days off straight after it (`ActionDue.ThisWeek`). |
  | P1–P2 | `priority=p1,p2` | On while the priority filter is exactly P1 and P2. |
  | Blocked | `status=blocked` | Takes turns with Tracking: `status` holds one value. |
  | Tracking | `status=tracking` | |
  | Raised by me | `raised=me` | The actions you created, wherever they are now: what you asked others for (`ActionFilter.RaisedByMe`). |
  | No owner | `assignee=none` | The same value as *Held by: nobody*, so saved views and old links keep their meaning. Carries its count. `/actions?view=mine&assignee=none` opens My teams with it. |

  **+ Filter** lists them under Who (held by, raised by), Where (team, internal or external), What (kind, priority,
  status, rule) and When (due), and gives a long list (held by, in a big team) a find box. It holds team (`team`); held by (`assignee`: you, nobody, or anyone holding an open action, with how many,
  from `HoldersAsync`; a Workload link sets it too); internal or external teams (`teams=internal|external`,
  `ActionFilter.Teams`); raised by (`raised=me`); kind (`kind`), priority (`priority`, any of P1 to P4: `priority=p1,p3`;
  `ActionFilter.Priorities`), due (`due`, with `soon` for due today or the next working day, the SLA's Due soon, and `none` for no due date, and `escalated` for every open action the ladder flagged, due yet or not), status (`status`: the open ones, and on Recently closed the closed
  ones) and, when an administrator shows card rules as filters, the rule (`rule`, each with its count). Recently closed
  adds how far back (`closed=7` or `closed=30`, *Closed in the last 7 days*; `ActionFilter.ClosedDays`, never past its
  90) and only your teams' (`on=myteams`, `ActionFilter.OnMyTeams`). `on=me` (`ActionFilter.ToChase`, from Today's
  Escalated card) keeps yours, your teams' and parts of yours, on any view. Each is a chip while set, unless a
  pill says it. Held by stays when the view changes, except to Mine. Parent (`parent=12`, "Part of A-12": the parts
  of one action, from its page's link) is a chip only. They combine, and every filter, the view and the page are in the address.
  A filter change goes back to the first page; **Clear** removes every filter and the words, and keeps the view and
  layout. Filtered to a team with an active limit, the bar shows "4 of 5 active" (`TeamActiveAsync`).
- **The list** is sorted, grouped and paged in the database, 50 a page (`ActionService.ListPageSize`). Group headings
  count every matching action in the group, and each rule offered as a filter is counted there too (`RuleCountsAsync`); the board counts them from its cards, once each time it's read.
  All open and My teams are grouped by when actions are due (Overdue, Due today, This week, Later), each group saying
  how many have no owner. Each row has the title first, then the article's short title (with a KEV flag, for those who
  read the team edition); the kind; the team and who holds it; a **Progress** column (the checklist, then the hunt
  state, or "No update for N days" since a person last touched it); the due date; and the status. Where
  `ActionGuide.CanTake` allows, a row offers **Take it** (`TakeAsync`, refused if someone took the action, or it was
  closed or handed to an external team, since the list was read). For whoever may work the action, the status is a
  menu that moves it through `ActionMover` and `MoveAsync`, as the board does: checked, refused if stale, and in the
  history and audit log. When Mine is empty and the person's teams have actions nobody holds, one line says so, and
  *Show them* applies No owner.
- **Several actions at once** (the list only, for whoever works actions: `WorkActions` or `WriteArticles`). Each row
  has a checkbox; `Space` on a row chooses it or leaves it out, `Shift+J` and `Shift+K` (or `Shift` with the arrows)
  choose the selected row and the next or previous one, and `Esc` clears the choice. While any are chosen a selection
  bar over the list (`ActionSelectionBar`) takes the place of each row's *Take it* and Status menu: "N selected on this
  page", then **Take**, **Assign to…** (the members of the chosen actions' teams, or nobody), **Move to** (any status
  but Done), **Set due date**, **Hand off to team…**, **Record no hits and close** (when any chosen is a sweep or hunt)
  and **Clear**. Only the page shown is chosen, and the bar says so: turning the page or changing the filters clears
  it. `ActionService.ManyAsync(ids, op, editVersions)` makes the change to each action as the change to that one
  alone is made (`TakeAsync`, `AssignAsync`, `MoveAsync` and `HandoffService`'s hand-off share their code with it): the
  same permission, the same rules, its own history line and audit entry, and its own save. Each is refused when its
  edit version has moved since the list was read. They're independent, so one refused leaves the rest done, and the
  toast says which: "4 done, 1 refused: A-31 changed since you looked". Those refused stay chosen, read afresh, to try
  again. What a change needs is asked once for all: the person, the date, the team and why, and for **Cancelled** or
  **Not applicable** the reason, which each one's history keeps. Done says what came of each, so it isn't offered:
  those are closed one at a time, except that **Record no hits and close** closes each sweep or hunt Done (No hits)
  whose queries on record were all run and found nothing, as any other way of saying no hits requires (#243), and
  names each one that isn't. A move or hand-off that would take a team over a limit that asks why is refused for that
  action, to move on its own. At most a page (50) at once. Who may: exactly who may make that change to that one
  action, so an action owner may take, move, close or hand off their own team's actions together, and is refused
  another team's.
- **Who holds it.** Wherever an action's holder is named (the list, the board, Today's Escalated card, the slides, the
  team email and reminders, search, Our stack), an external team's action that nobody in TIDE holds is named by its
  ticket (`ActionItem.TicketRef`, linked to `TicketUrl` when that's a web address; plain words in emails and for a
  Visitor), or "With {team} · no ticket yet" (`HolderLabel`). Someone in TIDE holding it is named instead. Counting and
  filtering by "no assignee" (No owner, reminders, the meeting's "find someone to take it") still go by the assignee.
- **The selected action and the context rail.** On the list a row is selected (a click, `J` and `K` or the arrows,
  `?row=`), and on the board a card (`?card=<number>`; `←` and `→` move between lanes). `T` takes it and `Enter` opens
  it. The context rail (`ActionRowRail`) shows the selected action: its Next line; Take it, Assign… (list) or Move to
  (board), and Open; its kind, team, time in its status and checklist; its hunt query with Copy and its indicators;
  the source article with its CVE, KEV, CVSS and EPSS; and its last activity. A saved hunt query shows to anyone who
  reads the action; with none saved, a read-only preview (`PreviewHuntAsync`, which writes nothing) shows only to those
  who work it, and Copy saves it through `GenerateHuntAsync`. A closed action's rail on Recently closed has **Reopen**.
  The rail reads beyond the row only once the selection has rested for 150ms.
- **The board** loads every open card and caps each column on screen: its first 20 cards, then *Show N more*, 20 at a
  time. A card moved into a column (by you or a colleague) stays in view. In the team's own order, a card dropped under
  the last card a column shows goes there, before the cards still hidden, not after them. The four lanes fill the window's height and
  each scrolls on its own, with a drop area under its cards. A card shows its title, the article's short title (left
  off for anyone who can't read the team edition), a KEV flag, its checklist progress, a sweep's or hunt's hunt state,
  and how long it has been in its column (`ActionItem.StatusChangedAtUtc`, set whenever the status changes). Closed actions aren't drawn: a strip under the
  lanes counts what closed each way (Done, Cancelled, Not applicable) in the last 7 days (`BoardClosedDays`); *Show the
  last 30 days* takes it to 30 (`BoardOlderDays`) for that visit. Each chip is a drop target that closes a card that
  way, and a link to the actions it counts: Recently closed on the list at that status and reach, with the board's
  filters (`ActionsBoard.ClosedLink`; from Mine held by you, from My teams `on=myteams`). The list shows what it always
  shows that person, so the link never widens who sees an action.

  ![The Actions board, with the closed strip under the lanes](../screenshots/doc-actions-board.png)

  1. The view tabs, each with its count.
  2. The filter bar, shared with the list.
  3. The selected card (`?card=`): its priority, kind, article, holder and team, due date, and time in its column.
  4. The closed strip: what closed as Done, Cancelled and Not applicable in the last 7 days, each a drop target and a
     link to those actions.
- **Today's team queue** (`TeamQueueAsync`): the person's teams' open actions that are theirs or nobody's, theirs
  first, up to 8, with *Take it*. Without `WriteArticles` it leads Today in place of the producers' step strip.
- **Today's Escalated card** (`TeamQueue.Escalated`, read with the queue on its context): the
  escalated actions that are the person's to chase (assigned to them, on a team of theirs, or a part of an action
  assigned to them), soonest due first, up to 8, headed with how many there are in all (`TeamQueue.EscalatedTotal`) and,
  past 8, "N more". "N more" and *All escalated* open the Actions list's Escalated filter held to those same ones
  (`due=escalated&on=me`, `ActionFilter.ToChase`): every escalated action of theirs, overdue or not, not other teams'. Read while the ladder is on, or while anything is still escalated.
  Shown only when there are any: first on an action owner's Today, above the actions card on an analyst's.
- **Workload** (`/workload`, `WorkloadAsync`): each team's open, overdue, due soon and blocked counts, closed and met
  last week, and who holds what with per-person and P1 counts (not for an external team, which has no holders), and
  "4 of 5 active" for a team with a limit. Each count links to the Actions list filtered to it (the team, and `due=soon`,
  `status=blocked` or `priority=p1`). Over longer windows, each team against its due dates is on
  [Team commitments](metrics-and-trends.md#team-commitments).

![Workload](../screenshots/workload.png)

Every one of these follows colleagues' saves live through the `actions` and `action:{id}` topics (see
[collaboration.md](../architecture/collaboration.md)).

## Edge cases

| Case | What happens |
|---|---|
| Two actions created at the same moment | Both took the same number; the second save fails on the unique index and retries with the next number (three attempts). |
| A saved action edited by two people | The second save is refused as stale; the page offers a reload. |
| A colleague moves a card while you drag it | The move is refused, naming where it went. |
| Assigning someone not on the team (editor, meeting), or taking it on when you aren't | Refused: "That person isn't on the action's team." |
| Retired team | Can't be chosen for a new action or a move; an action already on it stays, and the team stays on Workload (marked Retired) while it has open actions. |
| Generate with no indicators | Refused, saying to add them on the article, on the card, or build from the story. |
| A saved query placeholder with no values | Refused when it's added. |
| A hunt's result recorded twice at once | The second is refused as stale (the action's version moved). |
| Recording a reply on a closed action with "close" ticked | Refused: record it without closing. |
| Record an update with nothing in it | Refused: "Paste their reply, write a note, or change its status or due date first." A new due date without a reason is refused too. |
| A part due before it was raised | Its timeline bar starts at its due date and runs past due from there. |
| An outreach body still holding `[[…]]` | Mark sent is refused until it's filled or removed. |
| An action's article deleted | Its hunts and outreach use the action's own indicators only. |
| Reminder relay down | Recipients not reached aren't marked, so the next scan tries them (without the standing copies that already have the same email); an action anyone got is marked whole. The run is a failure: its error says how many emails weren't sent and why (a relay that's down, refused the sign-in or isn't set), and Diagnostics shows the job failing, naming the scan. |
| Reminder relay timed out or dropped the connection | The email may have gone, so it's marked as sent and not tried again; the run's note and Diagnostics say to check it arrived. An escalation step's history says so too. |
| A team at its limit set to Warn | Creating (the meeting's quick add and recommended lines too), reopening, moving into an active status, or handing to it asks why; cancelled, nothing changes. |
| The ladder's run stopped partway (a shutdown, a send that threw) | The steps whose email went are kept (their marks, history and changes), so the next run doesn't email them again; the rest wait for it. |
| Handing off to an external team | Its assignee is cleared (nobody is on the team); no email: its reminders tell it. |
| Handing off an action whose reminders are off | Asked: *Keep reminders off*, ticked. Unticked, they're back on for the new team, said in the hand-off's history line. |
| An external team with no contact email | Its reminders have nowhere to go: none is sent until one is given. |
| The ladder's *Remind* and the team's cadence fall on the same day (by default, two business days before the due date) | The contact gets one email. Whichever runs second is skipped, says so in the history, and is marked done, so it doesn't go the next day. |
| A split to a team twice, or from a part | Refused: each team once; parts split one level deep. |
| The escalation ladder turned on with actions already weeks late | Each runs only its latest step that has come (flag, by the defaults); the earlier ones never run. |
| An escalated action's date moved, even to one still before today | It's no longer escalated; its ladder starts again for the new date at that date's latest step, which may flag it again. |
| A ladder step's emails all fail | Nothing is changed or marked; the next poll tries the step again. |
| Raise priority on a P1 | It stays P1; the history says "priority already P1". |
| Back, Forward or a link to another action while one is still loading | The one it left is dropped, so the action shown, and the edit form, comments and steps on the page, are always the one in the address. |
| Leaving a new action half-written (picked files included), or an Edit with changes | Asked first: *Discard and leave* or *Stay*; closing the tab gets the browser's own question. Another tool of the same action doesn't ask, as the edit stays open. |

## Where it lives in code

| Concern | Code |
|---|---|
| Entities | `src/Tide.Domain/Entities/Actions.cs` (`ActionItem`, `Team`, `ActionFile`, `HuntQuery`, `SavedQuery`, `OutreachTemplate`, `OutreachMessage`, `QueryTemplate`, `NotificationMark`) |
| Kinds, statuses, outcomes | `src/Tide.Domain/Enums/AppEnums.cs` (`ActionKind`, `ActionStatus`, `ActionOutcome`, `HuntResult`, `HuntValueKind`) |
| Create, edit, status, comments, hunts | `src/Tide.Application/Actions/ActionService.cs` (`CreateAsync`, `QuickAddAsync`, `ApplyStatus`, `KindOutcomes`, `CloseWithNoHitsAsync`, `HuntInputsAsync`) |
| SLA | `src/Tide.Application/Actions/ActionSla.cs` (`ActionSla`, `SlaSettings`, `SlaOptions`) |
| Hunt dialects and builder | `src/Tide.Application/Actions/HuntQueries.cs` (`IQueryDialect`, `QueryDialects`, `HuntValues`, `HuntQueryBuilder`) |
| Saved queries | `src/Tide.Application/Actions/SavedQueries.cs` (`SavedQueryService`) |
| Outreach | `src/Tide.Application/Actions/Outreach.cs` (`OutreachService`, `OutreachDates`), `OutreachFill.cs`, `OutreachTemplates.cs` |
| Files | `src/Tide.Application/Actions/ActionFiles.cs` (`ActionFileService`), `src/Tide.Application/Files/FileRisk.cs` |
| Meeting lines | `src/Tide.Application/Actions/RecommendedActions.cs` |
| Playbooks, card rules | `src/Tide.Application/Actions/Playbooks.cs`; the rules the team libraries share, `TeamLibrary.cs` |
| Starter saved queries, templates and playbooks | `src/Tide.Application/Actions/StarterSavedQueries.cs`, `StarterOutreachTemplates.cs`, `StarterPlaybooks.cs`; added by `src/Tide.Infrastructure/Persistence/DatabaseInitializer.cs` (`SeedStarterLibrariesAsync`) |
| Teams | `src/Tide.Application/Actions/TeamService.cs` (`ExternalTeamForm`) |
| Hand-offs, splits, limits, rollup | `src/Tide.Application/Actions/Handoffs.cs` (`HandoffService`), `ActiveLimits.cs`, `ActionRollup.cs` |
| Lineage, remediation timeline, recorded updates | `src/Tide.Application/Actions/ActionLineage.cs` (`ActionLineage`, `LineageRules`, `RemediationTimeline`), `TeamUpdates.cs` (`TeamUpdate`, `TeamUpdates`), `ActionService.RecordUpdateAsync` |
| External reminders | `src/Tide.Application/Actions/ExternalReminders.cs` (`ExternalCadence`, `ReminderService.ExternalAsync`) |
| Escalation ladder | `src/Tide.Application/Actions/Escalation.cs` (`EscalationLadder`, `EscalationStep`, `EscalationOptions`), `EscalationScan.cs` (`ReminderService.EscalateAsync`); the page's form `src/Tide.Web/Components/Pages/Admin/EscalationForm.cs` |
| Reminders | `src/Tide.Application/Actions/Reminders.cs` (`ReminderService`, `ReminderOptions`), `src/Tide.Web/Services/ReminderHostedService.cs` |
| Notification choices | `src/Tide.Application/Preferences/` (`NotificationKinds`, `NotificationPreferenceService`, `RecipientResolver`, `UserPreferenceService`) |
| The page's primary button, Next line, tools and feed | `src/Tide.Application/Actions/ActionGuide.cs` (`ActionFlow`, `ActionGuide.Primary`, `More`, `Next`, `Tools`, `Opening`), `ActionFeed.cs` (`ActionFeed.Of`, `Window`) |
| Deleting and restoring | `ActionService.DeleteAsync`, `DeletedAsync`, `RestoreAsync`; the query filters, `src/Tide.Infrastructure/Persistence/AppDbContext.cs` (`DeletedActionsLeftOut`); the list, `src/Tide.Web/Components/Pages/Admin/DeletedActionsAdmin.razor` |
| Pages | `src/Tide.Web/Components/Pages/ActionPage.razor`, `ActionsBoard.razor`, `Workload.razor`, `ExternalTeams.razor`, `SavedQueriesPage.razor`, `OutreachTemplatesPage.razor`, `MyNotifications.razor` |
| Panels | `src/Tide.Web/Components/Shared/HuntPanel.razor`, `OutreachPanel.razor`, `ActionFilesPanel.razor`, `ActionStatusControl.razor`, `ActionKanban.razor`, `SplitDialog.razor`, `OverLimitDialog.razor`, `ActionLineageFlow.razor`, `RemediationTimelineCard.razor`, `RecordUpdateDialog.razor`, `ActionToolDrawer.razor`, `ActionNextStrip.razor`, `MenuButton.razor` |
