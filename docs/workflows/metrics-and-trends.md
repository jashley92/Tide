# Metrics and trends

The numbers the brief opens with, and the counts the team reports month on month: defining and entering opening
metrics, importing them from CSV (by upload or from a drop folder), locking a sent day, how they're charted in the
meeting and the email, the metrics history, threat trends, the board scorecard, the period report and the team commitments scorecard. It's for
developers and for the administrator who sets them up.

**Contents**
- [Opening metrics](#opening-metrics)
  - [Defining them](#defining-them)
  - [Entering the day's numbers](#entering-the-days-numbers)
  - [The comparison, thresholds and formats](#the-comparison-thresholds-and-formats)
  - [Locking a sent day](#locking-a-sent-day)
  - [Importing from CSV](#importing-from-csv)
  - [Where the numbers appear](#where-the-numbers-appear)
- [Threat trends and the board scorecard](#threat-trends-and-the-board-scorecard)
- [Reports](#reports)
  - [Team commitments](#team-commitments)
- [Permissions](#permissions)
- [Edge cases](#edge-cases)
- [Where it lives in code](#where-it-lives-in-code)

Decisions: [ADR 0013](../decisions/0013-trends-count-articles-by-first-brief.md) (trends count an article once, by its
first brief), [ADR 0014](../decisions/0014-metric-values-from-csv.md) (metric values from CSV),
[ADR 0018](../decisions/0018-holidays-are-days-off-like-weekends.md) (holidays).

## Opening metrics

Many teams open the brief with a round of operational numbers. TIDE holds the team's own groups of them; nothing is
built in.

```mermaid
erDiagram
    MetricGroup ||--o{ MetricDefinition : holds
    MetricDefinition ||--o{ MetricValue : "one per business day"
    MetricImport |o--o{ MetricValue : "imported by"
```

| Entity | Key fields |
|---|---|
| `MetricGroup` | `Key` (stable), `Name`, `SortOrder`, `IsRetired`, `Chart` (the slide's chart) |
| `MetricDefinition` | `Key` (stable, what a CSV names), `Name`, `Format`, `Direction`, `WarnThreshold`, `CriticalThreshold`, `FlagMissing`, `IsRetired` |
| `MetricValue` | `DefinitionId`, `BriefDate` (unique together), `Value` (decimal 18,4), `Note` (300), `NoteByPerson`, `EnteredById`/`Name`, `Source` (Manual or Imported), `ImportId`, `IsOverride` |
| `MetricImport` | `FileName`, `Origin` (DropFolder or Upload), `ReadAtUtc`, `Rows`, `Applied`, `Unchanged`, `Skipped`, `Rejected`, `Problems` |

### Defining them

Administration › Brief › Opening metrics (`/admin/metrics`, `MetricsService`), the groups as a list beside the chosen
one's inspector (`?item=<group id>`, `?item=new` for a new one), retired groups under their own chip:

- **Groups.** Add, rename (the key stays), move, retire, and pick the slide's chart (`MetricChart`: Trend, the default,
  a line per metric over 30 days; SmallMultiples; Stacked; Share, a donut; Bars; Bullet, today's value over its normal,
  warning and critical bands; None). Saving changes only the name or chart changed in the form, so a colleague's change
  to the other since it opened stands; one changed here that they have changed too is refused as stale
  (`UpdateGroupAsync`), and the page reads the groups again so Discard shows theirs. Retiring a group
  none of whose metrics has a value deletes it instead.
- **Metrics.** Name, key, format (`Count` "42", `Percent` "97.5%", `Hours` "3.5 h", `Number`), direction
  (`HigherIsBetter`, `LowerIsBetter`, `Neutral`), optional warning and critical thresholds, and whether a missing value
  is flagged. A rename keeps the key and the history. Retiring keeps the values; a metric that never had a value is
  deleted instead. An edit saves only the fields changed in its dialog, so a colleague's change to the others since the
  page loaded stands; a field changed here that they have changed too, or a threshold that no longer fits beside theirs,
  is refused as stale (`StaleEditException`), and the page reads the metrics again to show theirs.
- **Example set.** Under the list's first row, *Imports and examples*, "Start from an example?" adds a generic set of groups (a status breakdown, a queue with an ageing
  count, an SLA split) that aren't there yet, by key, naming no product (`ImportExampleSetAsync`).

Every change publishes the `metrics` topic, so every open numbers form re-reads.

### Entering the day's numbers

On the brief's page (Today's numbers, `MetricEntry.razor`), an analyst types each value. Each box saves when it
changes; a blank box clears the value; a box holding something that isn't a number is marked, with why, and not saved.
Before a value is typed the box shows the one it will be compared with.

- A number and its note save separately (`MetricsService.SaveNumberAsync`, `SaveNoteAsync`), so a colleague's change to
  the other a moment earlier stands. They're written together (`SaveValueAsync`) only when both were typed here and
  neither has saved yet. A note with no number (none typed yet, or it was cleared) is refused: it stays in
  its box, marked as not saved, and is saved with the next number. `SaveValueAsync` refuses one too, changing nothing.
- Values are kept for business days only: a weekend is refused. A holiday's value is kept if someone enters it, just not
  expected.
- Two people saving the day's first value at the same moment both find no row; the second insert hits the unique
  `(metric, day)` index, and the save reads again and saves once more as an update.
- Typing over an imported value makes it the analyst's: `Source` becomes Manual and `IsOverride` is set, so later imports
  leave it alone.
- A colleague's save re-reads the form in place (the `metrics-day:{date}` topic), keeping a box being typed in and
  saying on its row who changed it ([collaboration.md](../architecture/collaboration.md)). The toast naming them is at
  most one every 10 seconds (`ColleagueNews`): saves heard after one are told together as the 10 seconds end
  (*Sam and Robin updated the numbers.*).
- A save refused for any reason but the brief going out (the metric or its group retired meanwhile, say) keeps what was typed in the
  box, marked *Not saved* with why under it, until a save of that metric works.
- Finished groups fold to a summary line once focus leaves them (`MetricEntryProgress`), and the progress counts feed the
  brief's step strip and the Mark ready confirmation (`MetricDay.Missing`).

![Today's numbers](../screenshots/brief-todays-numbers.png)

### The comparison, thresholds and formats

`MetricMath` holds the rules, pure and unit-tested:

| Rule | Code |
|---|---|
| A value is compared with the most recent earlier business day that has one, looking back up to 120 days. Monday compares with Friday; a holiday with no value is skipped. | `MetricMath.PreviousWithValue`, `MetricsService.LookBackDays` |
| The day compared with is named by weekday when it's the business day before, else by date ("Oct 23"). | `MetricMath.ReferenceLabel` |
| No change is grey whatever the direction; a change on a Neutral metric is grey too. | `MetricMath.TrendOf` |
| Thresholds apply in the metric's direction: Higher is better trips at or below; Lower is better and Neutral trip at or above. Critical wins over warning, and must be past warning in the metric's direction. | `MetricMath.LevelOf`, `ThresholdProblem` |
| "1,204", "97.5%", "3.5h" and "-2" all read; the decimal point is a full stop. Values beyond 10^14 are refused. | `MetricMath.TryParseValue`, `Fits` |

### Locking a sent day

Once a day's brief is Sent (by email, marked distributed, or finished as Not sent), its numbers are fixed for everyone
but administrators (`MetricsService.IsLockedAsync`), so the page agrees with what went out. They fix as soon as a
real send of the brief starts, while it is still sending or its outcome is unknown, because its email already carries them. A save to a locked day is
refused ("An administrator can correct them"). A box whose typing hadn't saved when the form locked is named in a
toast with what was typed. Imports never touch a sent day either. A day finished as Not sent says its fixed numbers
never went out (`FinishedNotSentAsync`).

### Importing from CSV

Values can come from CSV ([ADR 0014](../decisions/0014-metric-values-from-csv.md)): an administrator's upload on
the Metric imports section of Administration › Brief › Opening metrics, or files a job elsewhere leaves in the drop folder.

**The file** (`MetricCsv.Read`): RFC 4180, UTF-8 (with or without a byte-order mark, else read as Latin-1), at most 1 MB
and 10,000 rows. The first row names the columns: `date`, `metric_key` and `value` are required, `note` is optional and
any other column is ignored, so the metrics page's own export reads back in. Each row sets one metric on one day by key
and date, so reading a file twice changes nothing.

**Per row** (`MetricImportService.ApplyAsync`), a row is skipped, with its reason recorded, when:

- the date isn't `yyyy-MM-dd`, is a weekend, or is after the current brief day (on a weekend or holiday, the next
  working day's numbers are taken, as on the Metrics page);
- no metric has the key, or it or its group is retired;
- the value is blank or isn't a number TIDE can keep, or the note is longer than 300 characters;
- the day's brief has been sent;
- an earlier row already set that metric on that day;
- the value there was typed by a person (Manual), and differs.

A row equal to what's stored counts as unchanged. Otherwise the value is written with `Source = Imported`, the import's
id, and "Import: {file}" as who entered it. The file's note replaces a note an earlier file wrote, and a blank cell clears
it; a note a person added to an imported value (`NoteByPerson`) stays, whatever the file says. The import's record
keeps the counts and the first 50 problems.

**The drop folder** (`MetricDropFolder`): `metrics-inbox` under `Files:RootPath`. When
`Metrics:Import:DropFolderEnabled` is on (an in-app setting in Opening metrics › Metric imports), `MetricImportHostedService` reads it every
`Metrics:Import:PollMinutes` (1 to 60, default 5; both read on each pass, so a change needs no restart). Only `*.csv`
files directly in the folder are read; links, hidden and temporary files are skipped, and a file is left until it has
been unchanged for 30 seconds and no other process holds it open. Each file is imported once and moved to `processed`,
`rejected` (the whole file was refused) or `failed` (importing threw for a reason that wouldn't pass), named with the
time it was read. A file the database couldn't take (a connection fault) waits for the next pass. Moved files are
deleted after 90 days.

```mermaid
sequenceDiagram
    participant J as Export job elsewhere
    participant F as metrics-inbox folder
    participant H as MetricImportHostedService
    participant D as MetricDropFolder
    participant S as MetricImportService
    participant DB as AppDbContext
    participant CF as ChangeFeed
    J->>F: write queue.csv
    loop every PollMinutes while DropFolderEnabled
        H->>D: list *.csv settled for 30 s and not held open
        D-->>H: queue.csv bytes
        H->>S: ImportDroppedAsync(name, bytes), as TIDE itself
        S->>S: wait on the import gate
        S->>S: MetricCsv.Read, refuse the whole file or parse rows
        S->>DB: sent days, existing values, metrics by key
        S->>S: per row: skip with a reason, unchanged, or apply
        S->>DB: MetricImport record and imported MetricValues
        DB-->>CF: metrics-day topics for each date touched
        S-->>H: the record
        H->>D: move to processed, rejected or failed
    end
```

An upload goes the same way through `UploadAsync`, which is administrators only. `ImportDroppedAsync` refuses a
signed-in caller: only the background service reads the drop folder. Imports run one at a time in the process (a static
semaphore). Each reads the sent days and values and saves its own in one serializable transaction (`SerializedAsync`), so
a number corrected, or a brief sent, while it runs waits for it and isn't written over; one that loses a race with a
first typed value on the unique index retries once.

### Where the numbers appear

| Where | What | Code |
|---|---|---|
| Present mode | A slide per group, keyed `metrics:{group key}` so a follower lands on the same group: its numbers as tiles, the day's note, over the group's chart. A group whose every metric has a value of 0 gets no slide; the first metrics slide lists it in a line. | `MetricSlides`, `MetricCharts` |
| The team email | A block at the top: each value, its change from the previous business day, and a sparkline of the last 20 business days. The web copy lists the same, and the send dialog's and the brief page's previews show that copy. A day's note isn't in any copy: the slides and the history show it. Never in the company-wide edition. | `MetricsService.GetDayAsync` (`SparkDays`) |
| Metrics history (`/metrics`) | A table and chart over a range (up to three years; *30 days*, *90 days* and *1 year* count both ends, and the range is kept in the address as `?from=&to=`, ignored when not a date, put in order, and cut at today and at three years; none is the last 30 days), retired metrics (and a retired group's) included and marked so, across the whole window (it isn't held to the usual page width, so a wide table scrolls only when it's wider than the screen). **Chart:** *Chart: …* opens a list of every metric under its group, each a box to tick, a box per group that ticks or clears its current metrics (mixed when some are charted), a find box, and retired metrics on request. The pick is kept in the address (`?chart=group:alert-queue,mttr`: a whole group is written as the group, so a metric added to it later is charted too; a retired group charts all its metrics). A few metrics in one unit (up to 6) share **one chart**; *A chart each* (`?view=grid`), forced for more or for mixed units, draws a small chart per metric on its own axis over the same days. Each line's key entry, or small chart's heading, shows its latest value and change, coloured by the metric's direction; a single metric's chart shades where its warning and critical thresholds trip. A filtered table offers *Chart the groups shown*. **Table:** the group filter (a pill per group in the filter bar, Clear for every group) is kept in the address (`?groups=`) and hides the days only hidden groups have. CSV at `/metrics/export.csv?from=&to=`, formulas neutralised. | `MetricsService.HistoryAsync`, `ToCsv`, `MetricHistoryColumns`, `MetricChartPicks`, `MetricBands` |
| The API | `GET /api/v1/metrics` | [API.md](../API.md) |

Missing days are gaps, never zeros. A group's trend chart plots its working days in the 30 days to the brief date, the
brief's own date, and any holiday on which one of its numbers was entered (`MetricMath.TrendDaysWithin`).

![Opening metrics slide](../screenshots/present-metrics-slide.png)

![Metrics history](../screenshots/metrics-history.png)

## Threat trends and the board scorecard

Trends (`/trends`, `TrendsService.ReportAsync`) counts, over consecutive weeks, months or quarters ending with a
chosen one, what the team briefed and what it did about it. Each `TrendRow` holds, for each period, the ids of the
articles or actions it counted, so every count opens to exactly what it counted, and a line that sums others counts an
article once.

**When an article counts** ([ADR 0013](../decisions/0013-trends-count-articles-by-first-brief.md)): in the period of its
first brief or its first flash, whichever came first (ADR [0032](../decisions/0032-a-flash-is-a-one-article-send.md)); one never
briefed or flashed counts in the period it was written, unless it's still a draft.

| Lines | Keys |
|---|---|
| Articles | `articles:all`, `articles:threat`, `articles:p1-p2`, `articles:informational`, `articles:flashed` (sent as a flash) |
| The board scorecard | `category:{key}` (a roll-up) over `tag:{key}` for each scorecard tag (retired ones only when used), and `tag:none` |
| ATT&CK | `tactic:{TA id}`, `technique:{T id}` (sub-techniques rolled up to their parent unless `subs=true`), `technique:none` |
| Actions raised | `actions:raised`, by kind (`raised-kind:`), by team (`raised-team:`) |
| Actions closed | `closed`, `done`, `on-time`, `late`, `no-due`, `cancelled` (Cancelled or Not applicable), `outcome:{outcome}` |
| Hunts | `hunted` (a result recorded), `hits`, `no-hits` |
| Backlog | `open-at-end`, `overdue-at-end` (as of today for the period still under way) |

Done on time and Done late are `ActionSla.StateOf`'s Met and Missed for a Done action (one with no due date is
neither), the rule Workload and [Team commitments](#team-commitments) use. The report also gives the share done on time
and the median days to close P1 and P2 actions (`TrendOutcome`).

| Period kind | Key | Default span | Spans offered |
|---|---|---|---|
| Week (ISO, Monday to Sunday) | `2026-W44` | 8 | 8, 13, 26 |
| Month | `2026-09` | 6 | 6, 12, 24 |
| Quarter | `2026-Q3` | 5 (so the same quarter a year back is in it) | 5, 8, 12 |

The default end is the last complete period. A period still under way is marked "to date". The scorecard's
categories and tags are administered on Scorecard tags (`ScorecardService`), the categories listed beside an inspector
as Opening metrics' groups are: with none chosen it shows the set in use, and a category's has its name and description,
its place and its tags (each edited in a dialog). Saving a category's or tag's name and description changes only what
was changed in its form, so another administrator's change to the other stands; one they changed since the form opened
is refused (`ScorecardService.UpdateCategoryAsync`, `UpdateTagAsync`) rather than put back. A tag or category in use is
retired, never deleted, so past articles keep their tags and the history holds; a tag no article has used, or a
category none of whose tags one has used, is deleted instead (a category with its tags).

**Using the page.** The page keeps its state in the address (`/trends?p=&view=&line=&at=&subs=&n=&chart=&tactic=`), so a
view can be bookmarked or sent. A period that can't be read says *Failed to load the trends*, never the last one's numbers
under its name. Chart any lines. Click a number to see what's behind it, or open the articles as a
pre-filtered Articles list (`ArticleFilter` via `TrendReport.ArticlesFilter`); opened from a tactic or technique, each row
shows the techniques it was counted for.

| Download | Endpoint |
|---|---|
| The table, every line, a column per period | `GET /trends/export.csv?p=&subs=&n=` |
| The articles one line counted in a period, with their tags, techniques and tactics. Each download is in the audit log, with the highest TLP in the file. | `GET /trends/articles.csv?p=&line=&subs=` |

Each article's `article_url` is built from `App:BaseUrl`; with that blank it's left empty, as the indicator CSV leaves it.

### What moved

A **What moved** strip at the top of Trends and Reports names the lines that changed most, so the reader doesn't have to
find them in the table: "T1190 Exploit Public-Facing Application: 12, up from 4", "Overdue at month end: 9, the highest
in 6 months", "Phishing tag: none this month, after 5". Each is a chip that opens Trends on its line and period, as every
Trends number does; a line with nothing this period opens to the period it was compared with.

`TrendHighlights.From(TrendReport, partial)` works them out from the report the page has already read, so the strip
costs no further reads:

| Rule | Detail |
|---|---|
| Compared with | The period before, and the same period a year back when the report reaches it (12 months, 4 quarters or 52 weeks back). With the default spans that's quarters only; the month and week spans would need 13 and 53 periods |
| Minimum count | A line under 3 in both periods it compares is left out: 1 to 2 is +100% and means nothing |
| Ranking | The change in count weighted by the change as a share of what it was, capped at tripling (a rise from none counts as tripling): 4 to 12 outranks 100 to 110, which outranks 3 to 4 |
| Lines read | Articles, scorecard categories and tags, tactics and techniques, and actions raised (overall, by kind, by team), done, done late, overdue at period end and hunts with hits. Not "No scorecard tag", "No technique", or the other action lines |
| How many | Up to 5, at most 2 from each of articles, tags, ATT&CK and actions, and none that counted exactly what one already shown did |
| A period under way | Only rises: a month to date is always short of a whole one |
| "The highest in N" | Said instead of "up from" when the count is above every earlier period in the report (of at least 3) |

The strip isn't in the trend table's CSV, the report's CSV or the printed report.

![Trends](../screenshots/trends.png)

## Reports

Reports (`/reports`, `ReportService.BuildAsync`) is the report a team lead owes for a week, a month or a quarter,
assembled from what TIDE already counts: headline numbers against the period before (and the articles briefed by
confidence), the outcomes, each opening
metric over the period (last value, average, lowest, highest, days with no value, days past a threshold), the topics
and techniques briefed most, and the actions raised by team. Every number comes from `TrendsService` or `MetricsService`,
so it can't disagree with Trends or Metrics. Above the report, the [What moved](#what-moved) strip names the lines that
changed most (`PeriodReport.Highlights`); it isn't printed or exported.

A metric's **days missing** are the working days in the period with no value, counted from the day it was added
(its `CreatedAtUtc`, or its first value's day when numbers were entered or imported for earlier days), and up to
yesterday until today's meeting starts: today's numbers aren't due before they're read out.

Each section has the team's **assessment**: what the numbers mean, in words. It's saved with its period and section
(`ReportService.SaveAssessmentAsync`, the `ReportAssessments` table), so next quarter's report can look back at this
one's, with a TLP of its own (a judgement may name the team's own gaps; AMBER unless changed) and an "Edited by Pat,
Nov 3" line under it. Opening a period loads its numbers and assessments; when *Earlier* or *Later* is clicked again
before they arrive, the page drops the period it moved on from (`ReadSequence`), so it never shows one period's numbers
or assessments under another's heading. Each assessment is saved with its own **Save assessment** button, as
the brief's opening note is, and clearing the text and saving removes it. Leaving with an unsaved assessment asks first.

- **Stale edits.** A save is checked against the assessment the box was filled from (`EditVersion`): if a colleague
  saved or cleared it meanwhile, theirs stands, the save is refused, and the page keeps what was typed and says who
  saved (`ChangedElsewhere`).
- **Live.** Every save is published on the period's topic (`ChangeFeed.Report`, `report:2026-10`), so an open Reports
  page shows a colleague's assessment without a reload (one heard while this page is saving its own shows once that's
  done); a box with unsaved changes keeps them.
- **Marking.** The report's title shows the highest marking it holds: AMBER for the numbers, raised by any assessment
  marked above that (`ReportService.Marking`).
- **Drafting one** ([ADR 0004](../decisions/0004-opt-in-ai-with-tlp-ceiling.md)). *Draft an assessment* under each box
  (`ProseAssistService`) drafts it with the AI provider from the section's numbers as shown (with the period before and
  the change) and, for Headlines and Topics and techniques, the titles and bottom lines of the articles counted, cut at
  the lower of `Ai:MaxTlp` and the team edition's ceiling. The numbers are AMBER on the page, so when that cut is below
  AMBER (`Ai:MaxTlp` is GREEN by default) nothing is sent or copied, and the control says so in place of its buttons
  (`ProseAssistService.ReportBlockedAsync`); an administrator can raise `Ai:MaxTlp`. With no provider, *Copy a prompt*
  copies the instructions, the answer's JSON schema and that material to run in an approved tool, and the JSON answer is
  pasted back. Either way every number the answer states is checked against the material (`ReportDraftChecks.Numbers`),
  and any it didn't give is named under the draft. A TLP marking written in a counted article's title or bottom line
  counts as it does in the editor (refused above the cut, quoted; raising the draft's TLP within it). *Use it* puts the
  draft in the box, unsaved, marked at least as high as the articles it read; the lead edits and saves it as their own.
  Each draft is recorded in `AiDrafts` (`Kind` ReportAssessment). Only whoever writes assessments can draft one.

`GET /reports/export.csv?p=` downloads it as one CSV: a row per number, and after each section's numbers its assessment
(the text in `text`, who edited it last in `name`). Every row has a `tlp` column, and the file's name carries the highest
marking it holds ([ADR 0012](../decisions/0012-exports-carry-tlp-and-stable-ids.md)): `tide-report-2026-10-amber.csv`,
or `-red.csv`, say, once an assessment marked above the numbers is in it. Each download is in the audit log, with that
marking.

### Confidence in the report

Under the headline numbers, *Articles briefed by confidence* counts the period's articles (the ones *Articles briefed*
counts, so the lines add up to it) by their confidence: one line per level and *Not set*, this period and the one
before (`PeriodReport.Confidence`, epic 02). The levels are named in the labels in force (`ConfidenceLabels`, renamed on
Organization settings; Low, Moderate and High by default). The CSV carries the same lines, in section `Confidence`.

They cost no query: `TrendsService.ReportAsync` reads each counted article's confidence with the rest of its row and
splits them by level in memory (`TrendReport.Confidence`), so the report stays within its query budget
(`Reports(month)` in `QueryBudgetTests`). The lines aren't on the Trends page and open nothing there.

### Team commitments

Team commitments (`/reports/teams`, `TeamScorecardService.BuildAsync`), a tab of Reports linked from Workload, is how each
team does against the due dates on the actions it owns: a row per team, internal and external (marked External), over
the last 30, 90 (the default), 180 or 365 days, today included. The rules are
[A20](../reference/business-rules.md#actions-and-sla).

| Column | What it counts |
|---|---|
| Actions due (Parts due with the parts filter) | The team's actions due in the window. One with no due date isn't counted: it made no commitment. |
| On time | Done on or before the due date, as a share of those on time or late, with the counts ("50% (2 of 4)"). Late is done after the due date, or still open past it. Cancelled and Not applicable are neither, nor is one due today and still open. "—" when nothing is either. |
| On time vs. original date | The same rule against the date each action was **first** given (`ActionItem.OriginalDueDate`), over the team's actions first due in the window: done on or before that first date, as a share of those on time or late against it ("40% (2 of 5)"). An action re-dated and then done by its new date is on time in *On time* and late here. |
| Average days late | Calendar days from the due date to the close, or to today while still open, averaged over the late ones. Calendar days, as `ActionSla.DaysLate` and an action's "3 days late" count them. |
| Dates moved | Of the team's actions first due in the window, how many had their due date moved, and how many moves in all ("4 of 5 (5 moves)"). "—" when none was first due in the window. |
| Open now, Overdue now | The team's open actions (Tracking included) today, and those past their due date, whatever the window. |

An action is in the window its due date falls in, not by when it was raised or closed, so a late action still open
counts as late in the window it fell due in, and one closed long after counts once. A deleted action (a mistake or a
duplicate, [deleting an action](actions-and-hunting.md#deleting-an-action)) isn't counted in any column, nor in Trends,
Workload or the reports.

**Why two on-time measures.** A due date can be moved with only a reason (Record an update,
[A21](../reference/business-rules.md#actions-and-sla)), and moving it restarts the escalation ladder
([A24](../reference/business-rules.md#actions-and-sla)), so *On time* alone would show a team that keeps re-dating its
work as 100% on time. *On time vs. original date* and *Dates moved* sit beside it so that's seen; the current measures
stay, as the date a team is held to now. An action keeps its first due date and a count of moves from the moment it's
first given one (`ActionItem.DueDate`'s setter, so every path that sets a date counts the same way); actions from
before this was kept start from the date they had at the upgrade, with no moves.

- **Filters**, kept in the address (`?days=`, `?parts=true`, `?external=true`): *Parts of splits only* counts only the
  parts a split made (actions with a parent), not the actions split or any other; *External teams only* lists only the
  external teams.
- **Each team** links to its open actions on the Actions list (`actions?view=open&team=&layout=list`), and its overdue
  count to the Overdue view.
- **Which teams.** Every team that isn't retired, in the teams' order; a retired team only while it has an action due
  (or first due) in the window or open now.
- **CSV.** `GET /reports/teams/export.csv?days=&parts=&external=`, a row per team with the window's dates, formulas
  neutralised (`TeamScorecardService.ToCsv`). The measures against the first date (`originally_due`,
  `on_time_vs_original`, `late_vs_original`, `on_time_vs_original_percent`, `dates_moved`, `moves`) come after the
  window's `from` and `to`, so a sheet reading the earlier columns by position still reads them. Team names and counts
  carry no TLP, as the other reports' CSVs carry none; the file name says the window and filters
  (`tide-team-commitments-2026-11-06-90d-parts.csv`).
- **Counted in the database.** Counts by team (due in the window, met, open, overdue; first due in the window, met and
  late against the first date, moved), each with the database's twin of `ActionSla.StateOf` (`ActionQueries.WhereMet`,
  `WhereLate`, `WhereOverdue`, `WhereMetOriginal`, `WhereLateOriginal`), so a count in SQL and a state on a page
  agree. Only the late actions come back, as their team and two dates, for `ActionSla.DaysLate` to give their days late, so
  neither provider is asked for a date difference, which SQLite and SQL Server write differently. The window starts at
  `ActionQueries.LastDaysFrom(today, days)`.

## Permissions

| Activity | Needs |
|---|---|
| Enter or clear the day's numbers | `EnterMetrics` (Analyst, Admin); on a sent day, `Administer` |
| See the numbers, the history and its export, Trends, Reports and their exports | `ReadTeamEdition` (the sidebar lists Metrics only for those who write articles, and Reports for them and for managers; the pages stay open) |
| Write the report's assessments | `EnterMetrics` or `WriteArticles` (Analyst, Admin; `ReportService.CanAssess`). A manager reads them |
| Team commitments and its CSV | `ReadActions` (a tab of Reports, and linked from Workload) |
| A team's commitments by person | `ReadActions` for one's own line; `ManagePeople` (Manager, Admin) for everyone's (`TeamScorecardService.PeopleAsync`) |
| Brief timeliness and its CSV | `PresentBriefs` for one's own days, `ManagePeople` (Manager, Admin) for everyone's (`Policies.BriefTimeliness`, then `BriefTimelinessService`) |
| Excuse a late brief day, or undo that | `ManagePeople` |
| Define groups and metrics, the example set | `Administer` |
| Upload a CSV, see the imports, change the drop folder settings | `Administer` |
| Read the drop folder | the background service only (a signed-in caller is refused) |
| Scorecard categories and tags | `Administer` |

## Edge cases

| Case | What happens |
|---|---|
| A number typed as the brief is sent | The save is refused; the toast names the box and what was typed. |
| A file dropped while still being written | Left until unchanged for 30 seconds and not held open. |
| Two administrators edit one metric | Changes to different fields both stand; the second to change the same field is refused. |
| The same file dropped twice | Every row is unchanged or already set; nothing changes. |
| A CSV row for a metric renamed since | Matched by key, which a rename keeps. |
| A group all zeros but one value missing | Keeps its slide: the gap is something the room should see. |
| An article first briefed in one month and again in the next | Counts once, in the first. |
| An article flashed on Aug 31 and on the brief of Sep 1 | Counts once, in August. |
| An article on the brief of Aug 28, then flashed on Sep 2 | Counts once, in August, on "Sent as a flash" too: every article line counts an article in its first send's period. |
| A trend line's article later deleted | It drops out of the counts; Trends reads live data. |

## Where it lives in code

| Concern | Code |
|---|---|
| Entities | `src/Tide.Domain/Entities/Metrics.cs`; enums in `src/Tide.Domain/Enums/AppEnums.cs` (`MetricDirection`, `MetricFormat`, `MetricChart`, `MetricSource`, `MetricImportOrigin`) |
| Defining and entering | `src/Tide.Application/Metrics/MetricsService.cs` (`SaveValueAsync`, `SaveNumberAsync`, `SaveNoteAsync`, `IsLockedAsync`, `GetDayAsync`, `HistoryAsync`, `ToCsv`) |
| Rules | `src/Tide.Application/Metrics/MetricMath.cs` |
| Slides and charts | `src/Tide.Application/Metrics/MetricSlides.cs`, `MetricCharts.cs` |
| Entry form progress, history columns and charts | `src/Tide.Application/Metrics/MetricEntryProgress.cs`, `MetricHistoryColumns.cs`, `MetricChartPicks.cs` (and `MetricBands`); `src/Tide.Web/Components/Shared/MetricChartPicker.razor` |
| CSV and import | `src/Tide.Application/Metrics/MetricCsv.cs`, `MetricImportService.cs` (`MetricImportOptions`) |
| Drop folder | `src/Tide.Infrastructure/Storage/MetricDropFolder.cs`, `src/Tide.Web/Services/MetricImportHostedService.cs` |
| Trends | `src/Tide.Application/Trends/TrendsService.cs`, `Period.cs`, `TrendChart.cs`, `TrendHighlights.cs` |
| Reports | `src/Tide.Application/Trends/ReportService.cs` |
| Team commitments | `src/Tide.Application/Trends/TeamScorecardService.cs` (`BuildAsync`, `ToCsv`) |
| Scorecard | `src/Tide.Application/Scorecard/ScorecardService.cs`, `ScorecardTagSearch.cs` |
| Pages | `src/Tide.Web/Components/Shared/MetricEntry.razor`, `Pages/MetricsHistory.razor`, `Pages/Trends.razor`, `Pages/Reports.razor`, `Shared/TrendHighlightsStrip.razor`, `Pages/TeamCommitments.razor`, `Pages/Admin/MetricsAdmin.razor`, `Pages/Admin/MetricImportsPanel.razor`, `Pages/Admin/ScorecardAdmin.razor` |
| Export endpoints | `src/Tide.Web/Program.cs` (`/metrics/export.csv`, `/trends/export.csv`, `/trends/articles.csv`, `/reports/export.csv`, `/reports/teams/export.csv`) |
