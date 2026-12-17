# Flaky tests, December 2026

What failed in CI or a local full run and then passed on a rerun or alone, why, and what was done about it. The evidence
is every failed CI run on jashley92/Tide from 2026-11-27 to 2026-12-16 (`gh run list`, `gh run view --log-failed`, and
attempt 1 of every run that passed on attempt 2), plus the local full run of 2026-12-16. The rules these lead to are
in [testing.md](testing.md), "Conventions for tests".

Most of the 39 failed runs and attempts were not flaky: a branch's own regression fixed by its next commit (a new rule, a query
budget, a contrast or target-size problem a feature brought, a Sonar gate). Those are left out. One was SonarCloud
itself (HTTP 500, run 47291106578).

## Fixed here

### `PresentDiscussedKeyTests.D_PressedAgainBeforeItsSaveLands_TicksOnce_AndTheSlideSaysWhatWasSaved`

- **Symptom.** Failed in a full local run on 2026-12-16; passed alone straight after.
- **Evidence.** Alone it passed 30 of 30, and 60 of 60 six at a time. Tracing every read `HeldReads` held showed the
  app's statistics job (`SystemStatsHostedService`, through `SystemStats.TakeAsync` → `DataUsage`) reading
  `BriefItems` about 0.7 s before the test arms its hold on that table. In a full run with the trace on, the same job's
  read took the hold `TeamCommitmentsOvertakenReadTests` had armed on `Teams`.
- **Cause.** The test holds "the next read of `BriefItems`" so that a second D arrives while the first D's save is
  still reading. `HeldReads` is on every context in the app, the background jobs' included, and the statistics job reads
  every table as the app starts. On a loaded machine that read lands after the arm and takes the hold: the first D's save
  then runs unheld and finishes, the second D toggles the tick back off, and the saved brief says not discussed. The
  product is right; the test's hold caught the wrong read. Every class on `HeldMeetingReadApp` (ten of them) had the
  same exposure; most pass anyway because their unheld read happens to finish in the right order.
- **Fix.** `HeldReads` never holds a read made by the app's background jobs: `HeldMeetingReadApp.CreateHost` starts
  the host through `HeldReads.StartingBackgroundJobs`, an `AsyncLocal` mark every hosted service's loop carries from
  its start.
  The jobs still run; they just read past the hold. (`CountingApp` solved the same problem for command counts by
  removing the hosted services; here they stay, so the app under test is the app.)
- **Verified.** `HeldReadsTests.AReadByTheAppsBackgroundJobs_IsNeverHeld` arms the hold before the app starts, so the
  statistics job's first pass always reads `BriefItems` while it's armed: without the fix it fails every time (the job is
  held and never finishes); with it, it passes. Loop results below.

### `CorrectionRenderTests.TheForm_ConfirmsWhatGoes_HoldsTheButtonForTheTick_AndTheLogShowsTheCorrectionUnderItsSend`

- **Symptom.** "Expected row to be greater than -1 because a correction is listed under its send, but found -1."
- **Evidence.** Run 46355779666 attempt 1 (2026-11-30); attempt 2 passed. The test failed at 05:00:01 UTC, one second
  after midnight in New York, the org's time zone.
- **Cause.** The class sends the brief for the org's send day (a Sunday night: Friday's brief), then renders the send
  log for "today" read again. After midnight today was Monday, whose log has no send. The same class read today again in
  two other tests.
- **Fix.** Each test renders the log or brief page for the send's own `BriefDate`.
- **Verified.** Loop results below; the midnight case follows from the code (the day is now read once, by the send).

### `PresentActionsReviewTests.ThePresenter_MarksOneReviewed_ItsHistorySaysSo_AndOnlyThePresenterHasTheButtons`

- **Symptom.** After Reviewed is pressed a second time (taking the review back), the slide still shows the button
  pressed (`aria-pressed="true"`), though the database says the review is gone.
- **Evidence.** Not in CI's logs; found by this round's loop runs: it failed 4 of 18 runs of the held-read classes
  (three at a time, beside a layout slice), always at the last assertion.
- **Cause.** The test pressed Reviewed with `Rendered.Click`, which runs the handler but doesn't render after it, as a
  real button's click does. Whether the markup showed the new state then depended on some other render coming along:
  under load one came after the first press and none after the second. The page is right; the test read markup no
  render had brought up to date.
- **Fix.** Both presses go through `PresentHarness.Do`, which renders after the handler, as the other present tests'
  clicks already do.
- **Verified.** Loop results below.

## Not fixed here

### `SearchPageInAddressTests.TheArticlesPageReachedWithThePager_IsInTheAddress_SoBackReturnsToIt`

- **Symptom.** On main, run 46534656582 (2026-11-30): "More than one sibling of element 'div' has the same key value".
  Run 46803980215 attempt 1 (2026-12-02): the search found "1–50 of 75" for 55 articles with a word of their own;
  attempt 2 passed.
- **Cause, as far as the logs go.** Both say the same article came back twice from the search: the duplicate key is one
  article drawn twice, and 75 is 55 plus 20 repeats. The test inserts its 55 articles straight into the database while
  the search index job (`SearchIndexHostedService`) may be rebuilding, so this looks like a race between a search and the
  index job (a product bug: a person could see an article twice), not in the test.
- **Why not fixed.** It's in Search, which the CVE lookup work (`feat/cve-lookup-context`) is changing now. Left as a
  follow-up for after that lands.

### Layout `editor-autosaved` at 1920px (`tools/screenshots/layout.mjs`)

- **Symptom.** The save bar says "Not saved automatically: you saved this article in another tab" instead of "Saved
  at …", and wraps to a second line.
- **Evidence.** Main run 47337629744 (2026-12-04) and run 49456776504 attempt 1 (2026-12-15, attempt 2 passed). Both
  in slice 4 at .12em, and both straight after `editor-bullet-grows` and `editor-head-crowded-viewer` on the same
  article. (Slice 4 holds other pages now.)
- **What was ruled out.** That `editor-bullet-grows`, which types into a bullet and puts it back, leaves an autosave
  pending in its circuit (which outlives the closed tab) to land during the next page: watching the article's edit
  version during those three pages, nothing saves it but `editor-autosaved` itself. Not reproduced locally in six
  runs of those pages and two runs of slice 4 at .12em.
- **What's left.** The message means the autosave was refused as stale with the article last modified by the same
  user, so something saved the article between the page's load and its first autosave. Worth capturing the server log
  of a failing CI slice (the job prints only its last 200 lines, which were start-up).

### Already fixed before this round

For completeness, flaky failures in the period that earlier PRs had already fixed; none recurred after its fix.

| Test | Failed in | Cause | Fixed by |
|---|---|---|---|
| `TriageReadingFetchTests.AFetchThatFailsAfterTheAnalystMovedOn_…` | 46130372381 a1 (11-28) | The pane check looked for "404", which B's own link's random key could contain | 19727a7b |
| `KevRoundupServiceTests` (two tests) | 46355779666 a1, 46449283362 a1, 46910162317 (11-30 to 12-02) | Seeded CVE numbers were random and could repeat | e75ce3b9 |
| `GuideWalkTests.WalkingAGuide_ToTheEnd_WritesNothing_AndNothingGoesOut` | 47337627527 a1 (12-04) | The app's start-up prune, a background job, was counted as a write by the guide | #586 |
| Layout `present-hands-outside` | 47335872326 a1 (12-04) | Pressed outside or Escape before the hands list was watching for it | #585 |
| Layout `guide-walk-article(-dark)` at 780px | 48708153807 a1 and a2, 48505995635, 48509056654 (12-10, 12-11) | A product bug: a step's card placed above a control pushed below the window hung off it | 1800f59e |

### One-off layout timeouts

Run 46355781013 attempt 1 (2026-11-30): `today-typing-intro` and `today-typing-note` (`locator.click` timed out after
30 s), `rehearsal-title-dark` and `rehearsal-rail` (`waitFor` timed out); the rerun passed and none has recurred. Run
46355779666 attempt 1: `tour-present-step` found no tip target. Everything on those slices slowed at once, which points
at the runner rather than the pages; nothing changed for them.

## Loop runs

Run on the development server (4 cores), Release build, `dotnet test --no-build` per run. "Parallel" is that many
`dotnet test` processes at once, each its own app and database.

| What ran | Code | Result |
|---|---|---|
| `PresentDiscussedKeyTests` alone, one after another | before | 30 of 30 passed (alone it doesn't fail) |
| `PresentDiscussedKeyTests`, 6 in parallel, 10 each | before | 60 of 60 passed |
| `HeldReadsTests` (arms before the app starts) | before the `HeldReads` fix | failed: the statistics job was held |
| `HeldReadsTests` | after | passed |
| The ten `HeldMeetingReadApp` classes, `HeldReadsTests` and `CorrectionRenderTests` (120 tests), 3 in parallel, 6 each, beside a layout slice | `HeldReads` and `CorrectionRenderTests` fixed, `PresentActionsReviewTests` not yet | 14 of 18 passed; the 4 failures were all `PresentActionsReviewTests` |
| The same 120 tests, 3 in parallel, 6 each, beside a layout slice | all fixes | 18 of 18 passed |
| `HeldReadsTests`, `PresentDiscussedKeyTests`, `PresentActionsReviewTests`, `CorrectionRenderTests`, 6 in parallel, 8 each | all fixes | 48 of 48 passed |
| The whole integration suite | all fixes | 4,622 passed, 0 failed, 1 skipped (14 min) |
| Layout: `editor-bullet-grows`, `editor-head-crowded-viewer`, `editor-autosaved` at .12em | unchanged | 6 of 6 passed (the CI failure didn't reproduce) |
| Layout: slice 4/4 at .12em | unchanged | 2 of 2 passed |

## Patterns worth knowing

- The app's background jobs run in every `TideApp`, and three flakes so far were a job's work landing in a
  test's window: the statistics job's read taking a hold, the start-up prune counted as a guide's write (#586), the
  webhook sender's reads in a page's command count (`CountingApp`). A helper that catches or counts "the app's" reads
  or writes has to leave the jobs' out. `HeldReads` now skips them; `CountingApp` removes the jobs.
- Reading the org's today twice in a test crosses midnight in New York at 05:00 UTC, when CI is often running. Use the
  day the test acted on.
- `Rendered.Click` runs a handler without rendering after it. A test that clicks and then reads the markup either
  renders (`PresentHarness.Do`, a key that only renders) or waits for the markup (`HtmlOnce`, `Until`); otherwise it
  reads whatever the last unrelated render left.
- A test that passes alone and fails in a full run is usually racing something the full run adds: load, which delays
  a background job into the test's window, rather than another test's data.
