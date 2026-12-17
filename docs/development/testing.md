# Testing

How TIDE is tested: the two test projects and what each covers, how to run part of them, the harness the
integration tests share, the tests that need SQL Server, the golden files, the TLP leak tests, what CI runs on every
change and before a release, and what no automated test covers. It's for a developer about to change code or review a
change.

**Contents**

- [The test projects](#the-test-projects)
- [Running tests](#running-tests)
- [The integration harness](#the-integration-harness)
- [SQL Server tests](#sql-server-tests)
- [Golden files](#golden-files)
- [Tests that keep docs in step](#tests-that-keep-docs-in-step)
- [The TLP leak tests](#the-tlp-leak-tests)
- [The scale harness](#the-scale-harness)
- [The query budget](#the-query-budget)
- [The AI evaluation set](#the-ai-evaluation-set)
- [Continuous integration](#continuous-integration)
- [Package versions and lock files](#package-versions-and-lock-files)
- [The upgrade test](#the-upgrade-test)
- [What isn't covered](#what-isnt-covered)

## The test projects

Both projects use xUnit 2 and AwesomeAssertions (the Apache-2.0 fork of FluentAssertions, which became a paid
licence for commercial use at v8; the `.Should()` API is the same), collect coverage with coverlet, and compile `tests/Shared` in
(`TestClock`, `ShiftedClock`, `ManualClock`, `StaticOptionsMonitor<T>`). The integration tests also use bUnit 2 (MIT)
for [component tests](#component-tests-bunit). Test doubles are hand-written; there is no mocking library.

| Project | References | Size | Covers |
|---|---|---|---|
| `tests/Tide.UnitTests` | Domain, Application, Infrastructure | About 1,450 tests (about 20 s) | Pure logic, no database and no host. |
| `tests/Tide.IntegrationTests` | Every `src` project, `Microsoft.AspNetCore.Mvc.Testing`, bUnit | About 2,350 tests (about 3 minutes on a developer machine) | Services against SQLite with the real migrations; the whole app over HTTP; components rendered in the app's services; a few on real SQL Server. |

### What the unit tests cover

| Area | Files (in `tests/Tide.UnitTests`) |
|---|---|
| Edition cutting by TLP, and its golden file | `BriefEditionTests.cs` |
| The email and SharePoint renderings (the leak tests), corrections, the team's opening note | `BriefRendererTests.cs`, `CorrectionRendererTests.cs`, `TeamNoteRenderTests.cs` |
| Hunt query dialects (golden files), recommended actions, outreach filling | `ActionTests.cs` (`HuntQueryTests`), `RecommendedActionTests.cs`, `OutreachFillTests.cs` |
| SLA and working days, the org clock, rotation rules, periods | `ActionTests.cs`, `WorkingDaysTests.cs`, `RotationTests.cs`, `PeriodTests.cs` |
| Metric rules, charts, CSV import, entry progress | `MetricMathTests.cs`, `MetricChartsTests.cs`, `MetricCsvTests.cs`, `MetricEntryProgressTests.cs` |
| Feed and CVE parsing (including a refused XXE), URL canonicalization, title matching, sponsored filter, triage grouping, starter sources | `IntakeTests.cs`, `SponsoredFilterTests.cs`, `TriageGroupsTests.cs`, `StarterSourcesTests.cs` |
| Indicator extraction and normalization | `IndicatorTests.cs` |
| Exports (STIX and CSV golden files) | `ExportTests.cs` |
| Search text, history formatting, audit log kinds, email templates | `SearchTextTests.cs`, `HistoryFormatterTests.cs`, `AuditLogTests.cs`, `EmailTemplateTests.cs` |
| AI assist, TLP markings in source text, and article cleanup | `AssistTests.cs`, `TlpMarkingsTests.cs`, `ArticleCleanupTests.cs` |
| The AI evaluation set and its scoring, with a fake provider; the opt-in run against a real one | `AiEvaluationTests.cs`, `AiEvaluationRun.cs` ([below](#the-ai-evaluation-set)) |
| Markdown safety and the toolbar's output; root-relative links under a sub-path and in email | `MarkdownToolbarOutputTests.cs`, `Audit/AdversarialTests.cs` (`MarkdownInjectionTests`), `RootRelativeLinkTests.cs` (the page side in `Tide.IntegrationTests/RootRelativeLinkPageTests.cs`) |
| Hostile input: CSV injection, extraction timing on hostile text, hostile XML | `Audit/AdversarialTests.cs`, `Audit/SecurityAuditTests.cs`, `Audit/BackendAuditTests.cs` |
| The deploy scripts, run in PowerShell; the install answers file; release versions; release signing, the SBOM and the bundle checks; Authenticode signing of the scripts | `DeployScriptTests.cs`, `ReleaseSigningTests.cs`, `DeployScriptSigningTests.cs`, `DeployWebSocketTests.cs`, `InstallAnswersTemplateTests.cs`, `UpgradeCommandTests.cs`, `Audit/InfraAuditTests.cs` |
| Package versions and lock files; the security policy and the security docs against the code | `PackageVersionTests.cs`, `SecurityPolicyTests.cs`, `SecurityDocTests.cs` |
| Source hygiene: every `--tide-*` token used is defined; no HTML entity in a Razor attribute | `StyleTokenTests.cs`, `RazorAttributeTests.cs` |

### What the integration tests cover

Files are named after the feature they test (`DistributionTests.cs`, `RotationTests.cs`, `ApiTests.cs`,
`OutreachTests.cs` and so on). Files named `*BugRound*`, `BugPass*` or `*Round*` pin defects found in a review round,
one test per defect; each of their tests carries the area it pins (see [Which tests cover what](#which-tests-cover-what)).
The `Audit/` folder holds the regression tests from the security, backend, frontend and
infrastructure audits:

| File | Holds |
|---|---|
| `Audit/AdversarialTests.cs` | Role-by-role attacks over HTTP and through services (`AnalystApp`, `ActionOwnerApp` and others), path traversal on the file endpoints, cross-origin circuit requests, TLP leaks. |
| `Audit/SecurityAuditTests.cs` | The auth-mode guard, how a Windows sign-in's groups become roles, and re-checking an open session. |
| `Audit/BackendAuditTests.cs` | Defects found in the services and the data layer. |
| `Audit/FrontendAuditTests.cs` | Pages kept open from one record to the next, confirmations that act on what they counted, steps that can't run twice. |
| `Audit/InfraAuditTests.cs` | Outbound HTTP (redirects, private addresses), directory lookups that hang. |
| `Audit/ScaleAuditTests.cs` | The opt-in scale harness (below). |
| `Audit/QueryBudgetTests.cs` | The query budget: the hot paths' reads, saves, rows written, parameters and rows read against `Golden/query-budget.json` (below). |

`CapabilitiesTests.cs` holds each row of the "What each role can do" table to the service check or page policy it
names, for every role.

### Which tests cover what

A test class, or a single test, carries the product area it covers as `[Trait(Areas.Trait, Areas.Distribution)]`
(`tests/Shared/Areas.cs`; a test can carry more than one). `dotnet test --filter Area=<area>` runs them all: the
feature files, picked by name, and every review-round test that pins a defect in the area. `AreaTraitTests` (in both
test projects) fails a round-named test with no area, and an area that isn't one of the list's.

| Area | Holds | Feature files, for example |
|---|---|---|
| `Actions` | Actions, the board, hunts, outreach, handoffs and external teams, escalation, card rules, playbooks | `Action*`, `Board*`, `Outreach*`, `Handoff*`, `Playbook*` |
| `Administration` | Settings, the configuration bundle, role mappings, teams, jobs and Diagnostics, the audit log | `OperationalSettings*`, `ConfigBundle*`, `SystemAdmin*`, `AuditLog*`, `Capabilities*` |
| `Adversaries` | Threat actor profiles, MITRE groups, ATT&CK tagging | `Adversary*`, `AttackMatrix*` |
| `Api` | `/api/v1`, tokens, webhooks, the OpenAPI document | `ApiTests` |
| `Articles` | The editor, reviews, indicators, related articles, an article's history and pickers | `Article*`, `Review*`, `Indicator*`, `Markdown*` |
| `Briefs` | Today, a day's brief, the team note, taking an article off | `Brief*`, `Today*`, `TeamNote*` |
| `Distribution` | Sending, editions, email, corrections, the published archive, SharePoint | `DistributionTests`, `Send*`, `Email*`, `Correction*`, `Published*` |
| `Intake` | Sources, polling, triage, stories | `Intake*`, `Triage*`, `Source*`, `Story*` |
| `Library` | Saved queries, the team library, query templates | `Library*`, `SavedQuery*`, `PlaybookLibrary*` |
| `Metrics` | Metric entry, trends, the scorecard | `Metric*`, `Trend*`, `TeamScorecard*` |
| `Platform` | What every page shares: text limits, the user mirror, the database provider, static assets | `StaticAssetTests`, `StaleScriptTests` |
| `Present` | Present mode and the meeting, presence | `Present*`, `Meeting*` |
| `Rotation` | The rota, covers and swaps, holidays | `Rotation*`, `Holiday*` |
| `Search` | Search and exports | `Search*`, `Export*` |
| `Stack` | Our stack: products and their tags | `Stack*`, `ProductPicker*` |

Round tests move into the feature file for their area when they're next touched, one file at a time, not in one big
rename. A new test goes in the feature file, which carries the area already; a new area goes in `Areas` and this
table.

## Running tests

```bash
dotnet test                                    # everything, on SQLite
dotnet test tests/Tide.UnitTests               # one project
dotnet test --filter "FullyQualifiedName~Tide.UnitTests.HuntQueryTests"   # one class
dotnet test --filter "FullyQualifiedName~DistributionTests.Send_Public"   # tests whose name starts so
dotnet test --filter "DisplayName~SqlServer"   # only the SQL Server rows (needs TIDE_TEST_SQL)
dotnet test --filter Area=Distribution         # one area: its feature files and every round test for it
dotnet test -c Release --collect "XPlat Code Coverage;Format=opencover"   # as CI runs it, with coverage
```

The filter syntax is the standard `dotnet test --filter` one: `FullyQualifiedName`, `DisplayName` and `ClassName`
with `=`, `!=` or `~` (contains), joined with `|` or `&`. `Area` is a trait ([above](#which-tests-cover-what)),
filtered the same way.

Environment variables the tests read:

| Variable | Effect |
|---|---|
| `TIDE_TEST_SQL` | A SQL Server connection string with no database. Turns on the `[SqlServerFact]` tests and the SQL Server rows of provider theories. |
| `TIDE_UPDATE_GOLDEN=1` | Golden-file tests write what the code produces into `tests/Tide.UnitTests/Golden` instead of comparing. |
| `TIDE_UPDATE_DOCS=1` | `CapabilitiesTests.TheInstallGuidesTable_IsTheCodesTable` writes the code's role table into `docs/INSTALL.md`. |
| `TIDE_SCALE` (and `TIDE_SCALE_OUT`, `TIDE_SCALE_F`) | Runs the scale harness and writes its timings and SQL there; `TIDE_SCALE_F` scales its data (1 by default). |
| `TIDE_UPDATE_BUDGET=1` | `QueryBudgetTests` writes what it measured into `tests/Tide.IntegrationTests/Golden/query-budget.json` instead of comparing. |
| `TIDE_AI_EVAL=1` (and `TIDE_AI_EVAL_OUT`) | Runs the AI evaluation against the provider in the `Ai__*` variables, on a developer's machine only ([below](#the-ai-evaluation-set)). |

## The integration harness

```mermaid
flowchart TD
    subgraph Services["Service tests"]
        T["A test class"] --> DB["TestDb<br/>in-memory SQLite,<br/>real migrations"]
        DB --> S["db.Articles(), db.Briefs(),<br/>db.Actions(), ...<br/>real services"]
        DB --> F["Fakes: FakeUser, FakeEmailSender,<br/>FakeHttp, MemoryFileStore,<br/>FakeAssistant, FakeWebhookPoster"]
        DB --> I["Interceptors: audit, change feed,<br/>ColumnLengthCheck, CommandLog"]
    end
    subgraph Host["Whole-app tests"]
        A["TideApp<br/>WebApplicationFactory of Program"] --> H["HTTP client<br/>dev sign-in"]
        A --> C["ComponentHarness<br/>render a component<br/>in the app's services"]
        A --> P["PresentHarness<br/>present mode steps"]
    end
    subgraph Bunit["Component tests (bUnit)"]
        CT["ComponentTest"] --> DB2["TestDb<br/>real services"]
        CT --> K["type, click, press keys;<br/>read the markup"]
    end
```

### `TestDb`: services on SQLite

`tests/Tide.IntegrationTests/TestDb.cs` builds an in-memory SQLite database with the real SQLite migrations applied,
so a test runs against the schema production's development twin has. The migrations run once per test run, into a
template database (`Database.Migrate()`), and each `TestDb` copies the template with SQLite's backup API: the same
tables, migrations history and seeded rows, without replaying 40-odd migrations for every test. It implements
`IAppDbContextFactory`, so services get a short-lived context per operation exactly as in the app. Every context
carries:

- `AuditInterceptor` and `ChangeInterceptor`, as the app wires them (`TestDb.Feed` is the change feed a test can
  listen to);
- `ColumnLengthCheck`, which fails a save that writes a string longer than its column. SQLite keeps any length, and
  SQL Server refuses it, so this catches in SQLite what would fail in production;
- `CommandLog` (`TestDb.Commands`), which counts SQL commands (queries in `Count`, a save's batches among them; the
  queries alone in `Reads`; `SaveChanges` calls in `Saves`; commands that write in `Writes`), the parameters they send
  (`Parameters`, `MaxParameters`) and the rows read back (`Rows`), records their text, and can run a hook just before a
  matching command (`Before`) to stage a race;
- a retrying execution strategy (`RetryingStrategy`), as production's SQL Server has, so a transaction a service opens
  must run inside the strategy.

`TestDb` also has factory methods for the services wired as the app wires them: `db.Articles()`, `db.Briefs()`,
`db.Actions()`, `db.Distribution()`, `db.Api()`, `db.Reminders()` and the rest. A new service gets one here. Its
`User` is a `FakeUser` whose roles a test sets; `PlainContext()` gives a context with no interceptors, for seeding
many rows quickly. `connectionPerContext: true` gives each context its own connection to a named in-memory database,
for a test that runs services at the same moment.

The fakes, all in `TestDb.cs` unless noted:

| Fake | Stands in for |
|---|---|
| `FakeUser` | `ICurrentUser`, with the given roles' permissions. |
| `FakeEmailSender`, `HeldEmailSender`, `ThrowingEmailSender` | `IEmailSender`: records each email; holds it until released; faults mid-send (unknown outcome). |
| `FakeSmtpServer` (`SmtpTests.cs`) | A minimal SMTP server on loopback, for the real `EmailSender` (no TLS or sign-in). |
| `MisbehavingSmtpServer` (`EmailOutcomeTests.cs`) | An SMTP server on loopback that fails one chosen way (never answers after the data, drops the connection after it, refuses the sender, refuses the session), for which sends are Unknown and which Failed. |
| `FakeHttp` | `IOutboundHttp`: answers GETs from canned responses by address prefix, records what was asked. |
| `FakeSecrets`, `FakeWebhookPoster` | Webhook secret protection and posting. |
| `FakeAssistant` | `IThreatIntelAssistant` (an AI provider): answers what a test gives it; its name, locality and ceiling are settable. |
| `FakeChatServer` | An OpenAI-compatible server on loopback (`/v1/chat/completions`, `/v1/models`), for the real `LocalModelAssistant` with no model. |
| `MemoryFileStore` | `IFileStore`. |
| `TestHostEnvironment` | A host whose content root is the temp folder. |

An email template's root-relative links ("/rotation") need the app's address, so `EmailTemplateRenderer.Render` and
`EmailTemplateStore` take it explicitly: a test passes one, or says it has none (`appUrl: null`,
`new EmailTemplateStore(null)`). `TestDb.EmailTemplates` uses `https://tide.example.org`.

### `TideApp`: the whole app over HTTP

`TideApp` (`WebAppTests.cs`) is a `WebApplicationFactory<Program>` in the Development environment: the dev sign-in,
a SQLite file in its own temp folder (`Pooling=False`), and `Files:RootPath` and `Email:PickupDirectory` in that folder
too. So it runs `DatabaseInitializer`, migrations and the sample data exactly as `dotnet run` does. Subclasses change
who is signed in by overriding `Role`: `ReaderApp` (Reader) and `ActionOwnerApp` (ActionOwner) beside it, and in
`Audit/AdversarialTests.cs` `AnalystApp` and others. Reuse one of these rather than declaring another with the same
role. `CountingApp` (`BriefChipTests.cs`) counts the app's SQL commands with `TestDb.CommandLog` and runs none of the
background jobs, for a test that something drawn on every page reads nothing the second time. `PathBase` runs it under
a sub-path. Use it as a class fixture
(`IClassFixture<TideApp>`); `WebAppTests.Pages_Render_ForTheDevUser` reads every main page.

`ComponentHarness` renders one component in the real app's services, signed in as someone (`SignIn`), and hands the
component over so a test can do what a button would and read the markup after. It uses ASP.NET Core's own
`HtmlRenderer` over the whole app; for a component's own logic, typed and clicked into as a user would, prefer a
[component test](#component-tests-bunit). `PresentHarness` wraps it for present mode. Its
`baseUri` argument (`http://localhost/tide/`) renders the component as if TIDE ran under a sub-path.

A page that listens for changes elsewhere (`LiveChanges`) reloads 600 ms after it hears one, on a real timer. A test
that needs a page *not* to have heard something yet mustn't race that timer. `MeetingClockApp`, the fixture of the
present-mode tests, gives the app a `ManualClock`, so present mode's reloads never fire on their own: the test hands
the page a change with `OnChangedElsewhere` when it wants it heard.

### Component tests (bUnit)

A component test renders one `.razor` component with bUnit, types, clicks and presses keys in it as a user would, and
checks what it draws and what it calls back. Use one for logic that lives in the component: a search that waits for
typing to pause, a guard that drops a slower, older answer, a choice made before the search for what's typed has run, a
key that acts at once. Skip components that are only layout, and pages that need the whole app (use `ComponentHarness`).

They live in `tests/Tide.IntegrationTests/Components/`, in the integration project because it references Web and has
`TestDb`. Derive from `ComponentTest` (`Components/ComponentTest.cs`). Its services are a `TestDb` (`Db`), opened when
first asked for: its `FakeUser` (`User`, an analyst) as `ICurrentUser`, its `OrgClock`, and the real `StoryService` and
`SearchService` over it; besides those, `ToastService` (`Toasts`, on a `ManualClock` so a confirmation stays until
read), `PrerenderHandoff`, `PaletteCommands`, logging, bUnit's fake `NavigationManager` and `IJSRuntime` in loose mode
(every call answers the default). `Render<T>` draws as an interactive circuit does. A component that injects something
else fails on its first render naming the missing service: add it to the base, from `TestDb`'s factory methods, if
other components will want it, or register it in the test's constructor.

```csharp
public sealed class MyPickerTests : ComponentTest
{
    [Fact]
    public async Task Typing_FindsAStory()
    {
        await Db.Stories().CreateAsync("Ransomware cartel", null);
        var cut = Render<MyPicker>(p => p.Add(x => x.Limit, 5));
        cut.Find("input").Input("ransom");
        cut.WaitForAssertion(() => cut.FindAll("li").Should().ContainSingle());   // once the typing pause has passed
    }
}
```

- **Fake a service** by registering your own in the test's constructor, `Services.AddSingleton(...)`: the last
  registration wins. Do it before the first `Render` or `Services.GetRequiredService`, since bUnit locks the services
  once one is resolved. Change the user with `User.Roles`.
- **Wait for the typing pause** with `await Type(cut, "#box", "...")`: it finishes once the component's pause and the
  search after it have. To test what happens mid-pause (Enter, a click, the markup before the search),
  `await await TypeAndThen(cut, "#box", "...", () => ...)`: the step starts in the same call on the renderer's thread as
  the keystroke, so the real pause can't run out between them on a slow machine. Otherwise
  `cut.WaitForAssertion(...)` (15 seconds here, not bUnit's default one).
- **Make one query slow** to test a guard against an older answer landing last: `Db.Held.Arm("text in the SQL")`
  (`HeldReads`), start the first search without awaiting it, await `Db.Held.Reached`, type and await the newer search,
  then `Db.Held.Release()` and check the newer results stayed (`StoryPickerTests`). It awaits rather than blocking its
  thread, so the renderer stays free. **Make one query fail** with `Db.Commands.Before(sql => ..., () => throw ...)`,
  which fires once (`CommandPaletteTests`).
- **Use the async event forms** (`ClickAsync(new MouseEventArgs())`, `KeyDownAsync`, `InputAsync`) once the component
  awaits anything: they finish when the handler and its render have. Find elements again rather than holding one across a
  render.
- **A key a script sends** (palette.js's arrows and Enter) is the component's `[JSInvokable]` method:
  `cut.InvokeAsync(() => cut.Instance.OnKey("enter"))`. Where a click went is the fake `NavigationManager`'s `Uri`.
- `RecordingRenderer` is a hand-written renderer for the typing tests that check what the server sends the browser's box
  keystroke by keystroke (`AttackMatrixPickerTypingTests`); bUnit doesn't show that. Use bUnit for other new tests.

### Conventions for tests

- Name tests `Method_State_Expectation`.
- Order what you assert on: SQL Server returns rows in no particular order, and ties fall either way. Don't rely on
  case.
- A test of a rule that counts days takes a clock (`TestClock`, `ManualClock`), never `DateTime.Now`.
- Don't wait real time to put two things in order (`Task.Delay` between two saves so that one is "later"): the clock
  ticks in about 15 ms steps on Windows, and a tie falls either way. Move the service's `TestClock` on, or set the
  stamps explicitly.
- A test of something only Windows has (robocopy, Task Scheduler, Windows paths) is a `[WindowsFact]`
  (`tests/Tide.UnitTests`), which is reported as skipped elsewhere. Don't `return` early: on CI's Linux runner that
  counts as a pass.
- A rendered page hears a colleague's save by itself, through its live feed, once `LiveChanges.Pause` has passed. A
  test that says the page hasn't heard a save yet makes it from the page's own origin (its scope's
  `IAppDbContextFactory`), which the feed skips, and hands the change over with `OnChangedElsewhere` when it means to;
  otherwise a slow run delivers it between the test's steps (`PresentMidMeetingTests.Unheard`).
- A test of a time limit (a probe's timeout, the typing pause) runs the limit on a `ManualClock` and moves it on, rather than timing it with a stopwatch: a loaded CI machine's slow timers then can't fail it. A test that something is done in one pass counts its SQL commands (`TestDb.Commands`) rather than timing it.
- To wait for a rendered page to hear something, use `Rendered.Until(p => ...)`: it reads the page on the renderer's thread, so it never catches a reload halfway (one field re-read, the next not yet). To wait for another thread (a directory call's own thread, a late answer), use `Poll.Until` (`tests/Shared`) and then assert; never a fixed `Task.Delay`. `HtmlOnce` waits up to 15 seconds.
- Tests in a class share its `TideApp`, but a filter, or a different order within the class, can leave out or put
  later the test that set something up, so a test sets up what it needs itself (a reminder turned on, say) rather than relying on a sibling having done it. Nor does
  it rely on a background job having run since start-up: the screenshot folder, for one, is made when the file store
  is first used, which the intake job's first pass usually does but a fast test can beat.
- The app's background jobs run in every `TideApp`, and they read the same tables a page does (the statistics job
  reads every table as the app starts). A test helper that catches "the next read of X" on the whole app must not catch
  theirs: `HeldReads` skips any read made by work that started with the host (`HeldMeetingReadApp.CreateHost` marks it
  with `HeldReads.StartingBackgroundJobs`); a new app that holds reads does the same.
- `Rendered.Click` runs a handler on the renderer's thread but doesn't render after it, as a browser's click does. A
  test that clicks and then reads the markup renders first (`PresentHarness.Do` on the present page) or waits for what
  it expects (`HtmlOnce`, `Until`); otherwise it reads whatever the last unrelated render left
  (`PresentActionsReviewTests`, 2026-12).
- A test that acts on a day and then looks again uses the day it acted on (a send's `BriefDate`, the day it rendered),
  not the org's today read a second time. CI's runs reach 05:00 UTC, midnight in New York, and a test that reads today
  twice looks for its send on the next day (`CorrectionRenderTests`, 2026-11-30).
- In `TideApp`, a confirmation toast stays until something dismisses it (its `ToastService` runs on a `ManualClock`), so a test can read it after a step that took more than its four seconds on a loaded machine. `ToastServiceTests` holds the four and ten seconds themselves.

## SQL Server tests

A test of code whose queries SQL Server could run differently from SQLite (ordering and ties, `DateTimeOffset`
comparisons, case, `ExecuteUpdate`, subqueries, `Contains`) runs on both. Make it a theory over the providers and take
the provider's database first:

```csharp
[Theory]
[MemberData(nameof(TestDb.Providers), MemberType = typeof(TestDb))]
public async Task Something_Holds(string provider)
{
    _db = _db.On(provider);
    ...
}
```

On SQLite that's the class's own database. On SQL Server it's a throwaway `tide_test_<guid>` database with the schema
made from the model (`EnsureCreated`: the migrations are proven by CI applying them), dropped afterwards
(`SqlServerFactAttribute.NewDatabase`).

A test that only makes sense on SQL Server is a `[SqlServerFact]` (`SqlServerFactAttribute.cs`). One that needs the
whole app on SQL Server uses `SqlServerTideApp`, which migrates its own database at startup, as production does.
`WebAppTests.EveryPage_RendersOnSqlServer` reads every page that way: SQL Server answers a query asynchronously where
SQLite returns before the first await, so a page that reads state set after its first await renders on SQLite and
fails on SQL Server.

The SQL Server rows run only when `TIDE_TEST_SQL` holds a server's connection string with no database in it, so the
default run needs nothing installed and never passes one vacuously. CI's `sql-server` job runs them on every change.
To run them locally against a Docker container, see
[getting-started.md](getting-started.md#a-throwaway-sql-server-in-docker).

## Golden files

Some outputs are compared, character for character, with a file in `tests/Tide.UnitTests/Golden` (copied to the
test output by `Tide.UnitTests.csproj`):

| File | Test | What it pins |
|---|---|---|
| `kql.txt`, `xql.txt`, `fql.txt` | `HuntQueryTests.Build_MatchesTheGoldenFile` (`ActionTests.cs`), a theory over `QueryDialects.All` | The hunt query each dialect writes for one indicator of each kind. |
| `editions.txt` | `BriefEditionTests.Build_MatchesTheGoldenEditions` | What each edition carries at each ceiling. |
| `export.csv`, `export.stix.json` | `ExportTests` | The indicator CSV and the STIX 2.1 bundle. |

To accept a deliberate change, run the tests with `TIDE_UPDATE_GOLDEN=1` (the files are written to the source folder,
not the output folder), then review the diff before committing it:

```bash
TIDE_UPDATE_GOLDEN=1 dotnet test tests/Tide.UnitTests --filter "FullyQualifiedName~HuntQueryTests"
git diff tests/Tide.UnitTests/Golden
```

A new dialect in `QueryDialects.All` needs its own golden file: the theory has a row for it, which fails until the
file exists (see [recipes.md](recipes.md#add-a-hunt-query-dialect)).

## Tests that keep docs in step

| Test | Keeps in step |
|---|---|
| `CapabilitiesTests.TheInstallGuidesTable_IsTheCodesTable` | The "What each role can do" table in `docs/INSTALL.md`, between its `capabilities:start` and `capabilities:end` comments, with `Capabilities.Markdown()`. `TIDE_UPDATE_DOCS=1` rewrites it. |
| `DeployScriptTests` | Every setting the upgrade adds (`Get-TideServerSettingPaths` in `deploy/lib/TideSettings.ps1`) is in `appsettings.json` and set on the server only; every anonymous endpoint in `Program.cs` is opened by the installer (`Get-TideAnonymousPaths`). |
| `DeployWebSocketTests` | `docs/INSTALL.md` and `docs/UPGRADE.md` mention the WebSocket feature the scripts install. |
| `OperationalSettingsTests.TheCatalog_ListsEachOperationalSettingInTheApp_AndNotOnTheServer` | `SettingsCatalog` lists every operational setting, once, as edited in the app. |
| `SecurityDocTests` | `docs/architecture/security.md`: its anonymous-endpoints table is the routes `Program.cs` maps with `AllowAnonymous()`, its stored-secrets table is `StoredSecretDefinition.All` (key and purpose), and every **Needs verification** note names an owner and a date. Edit the table by hand; the test names what differs. |
| `SecurityPolicyTests` | `SECURITY.md` names the supported versions, the private reporting route and the response; `README.md` and `docs/INSTALL.md` link to it. |

## The TLP leak tests

TIDE's central promise is that nothing leaves the app above the ceiling of the audience it's for
([architecture/editions-and-tlp.md](../architecture/editions-and-tlp.md)). These tests hold every exit to it:

| Exit | Tests |
|---|---|
| The edition cut itself | `BriefEditionTests` (`Build_Public_LeavesOutArticlesAboveTheCeiling`, `…RestrictedBulletsAndScreenshots_IncludingCaptions`, `Build_APartCountsAtItsArticlesTlp_WhenThatsHigher`, `Build_WhyItMatters_HasItsOwnTlp_AndIsWithheldAboveTheCeiling`, the opening note, the golden file) |
| The confidence's "based on" line | `ConfidenceTests` (unit: the cut, the email, its text and the SharePoint copy; integration: the API and the SharePoint copy and email preview through `DistributionService`); `CorrectionTests.CompanyWideCorrection_NeverRepeatsAConfidenceBasisRaisedToAmberSinceTheSend_OnEitherSide` (a line that went at GREEN and was raised to AMBER is in neither side of a company-wide correction); `PresentConfidenceTests` (the company-wide slide shows the confidence, not an AMBER line) |
| The email and SharePoint copy | `BriefRendererTests` (`Email_Public_CarriesNothingAboveTheCeiling`, `SharePoint_Public_IsPlainSemanticHtml_WithNothingRestricted`, `ARestrictedWhyItMatters_IsLeftOutOfThePublicEdition`, `Email_AnOpeningNoteAboveTheCeiling_IsNotInTheEmailTextOrSharePointCopy`), `DistributionTests.Send_Public_EmailsOnlyWhatTheCeilingAllows_AsCidImages`, `Audit/AdversarialTests.TheCompanyWideEdition_NeverCarriesAnArticleAboveTheCeiling` |
| Previews and the published archive | `BriefPreviewTests`, `ReaderPreviewTests`, `PublishedTests` (a Reader never sees an AMBER or unpublished article, not even through the filter). A brief's or a flash's preview is the renderer's output: `PreviewIsWhatIsSentTests` checks the send dialog's, the flash dialog's and the brief page's against `BriefRenderer.WebCopy` and against the copy a real send freezes; `Components/ReadersCopyTests` (bUnit) the component that draws it |
| The three copies agree | `RenderedCopiesAgreeTests` (unit): over team and company-wide editions, briefs and flashes, with and without numbers, confidence and a flash's reason, and with parts the ceiling leaves out, every fact in the email, its plain text or the web copy is in all three or none |
| Corrections after a send | `CorrectionTests` (a company-wide correction never repeats a part raised above the ceiling, on either side, even after the ceiling is lowered) |
| Flashes (ADR 0032) | `FlashTests.AFlash_EmailsOnlyThatArticle_CutToEachEditionsCeiling_InHtmlTextAndImages_AndIsFrozen` (per edition: nothing above its ceiling in the HTML, text, images or web copy, and no other article), `AnArticleAboveTheCompanyCeiling_HasNothingInTheCompanyWideEdition_AndCantBeFlashedThere`, `ACorrectionOfAFlash_DiffsAgainstTheFlashAsSent_AndGoesToTheFlashsRecipients`, `ACompanyWideFlash_IsListedOnItsDay_AsAFlash_BesideTheEdition_AndATeamFlashIsNot`, `ATlpSlipOfAFlash_WithdrawsIt_AsABriefWouldBe_AndItsImagesStopReachingReaders`; `FlashRenderTests.APublishedFlash_IsListedAsAFlash_AndShownOnItsDay_ForAReader` |
| Exports | `ExportTests` (integration and unit) |
| The API and webhooks | `ApiTests.ABrief_IsCutAsTheTeamEditionIs_AtTheLowerCeiling`, `ActionsFromAnArticleAboveTheTokensCeiling_AreWithheld`, `Webhooks_LeaveOutActionsAboveTheTeamCeiling_AndMarkEachWithItsArticlesTlp` |
| A webhook's own ceiling | `WebhookCeilingTests.AnAmberItem_IsInAPost_OnlyWhereTheHooksCeilingAllowsIt` (every event, `action.raised`, `action.overdue` and `brief.sent`, at every ceiling a webhook can have, CLEAR to AMBER+STRICT, in every format, JSON, Teams and Slack, redacted or not posted: the title or subject is in the post exactly when AMBER is within the ceiling), `AHookAtGreen_PostsAnAmberAction_WithoutItsTitle_OrNotAtAll_AsItsSet`, `ABriefSentAboveTheHooksCeiling_NamesTheDayAndEdition_WithoutItsSubject` |
| Outreach emails and AI drafting | `OutreachTests.WritingTheEmail_HoldsTheArticleToTheTemplatesCeiling_…`, `AssistTests.AboveTheLimit_NothingIsSent_NorCopied`, `PastedTextMarkedAboveTheLimit_IsNeverSent_NorCopied_NorChecked`, `AFetchedPageWithAMarking_IsCheckedTheSameWay`, `ARedArticle_IsNeverSent_WhateverTheLimit`, `AMarkingInTheFeedSummary_OrTheTitle_CountsToo`, `ProseAssistTests.ARedAiLimit_NeverSendsARedArticle_EvenUnderARedTeamCeiling`, `AMarkingWrittenInABottomLine_CountsAsItDoesInTheEditor`, `SuggestionPipelineTests` (every route through the one pipeline), `ProviderCeilingTests` (each provider's own ceiling, AMBER+STRICT only on our network), `ProviderContractTests` (every provider gives the same checked draft from a fake endpoint, and has a case), `ArchitectureTests.Only_the_suggestion_pipeline_calls_the_AI_provider` |
| Our stack | `CommentsAndStackDecisionTests.AProductsPage_NamesOnlyArticlesAtOrBelowTheTeamCeiling_AndCountsTheRest`, `StackTests.RightNow_NeverNamesACve_ThatComesOnlyFromAnArticleAboveTheTeamEditionsCeiling` (the list) |
| Screenshots for a Reader | `ReaderTests` in `WebAppTests.cs` (a Reader never gets the sample brief's unsent screenshots) |

A change to anything that renders or sends a brief or a flash, an export, the API or a webhook should add a case here.

Every exit asks its question the same way: `Tlp.Within(marking, ceiling)`, or `Above`, `Below`, `AtLeast`, `Higher`
and `Lower`, in [TlpLevel.cs](../../src/Tide.Domain/Enums/TlpLevel.cs). An unmarked part (null) is within every
ceiling. The helpers work inside EF queries: the context rewrites each call into the plain comparison before
translation, so the SQL is unchanged (`TlpQueryTests`). `TlpComparisonTests` scans `src` and fails, naming the file and
line, on any raw `<`, `<=`, `>` or `>=` next to a TLP-named value (a name ending in Tlp, Marking or Ceiling,
`teamMax` and its kin, `Effective(...)`, or `TlpLevel.X`) outside `TlpLevel.cs`. It matches names, not types, so a
marking held in a variable with another name isn't caught. LINQ's `.Max()` over markings is fine: it orders by the same
rule.

The other rules around every exit are tested too ([codebase map](../architecture/codebase-map.md#rules-the-tests-hold)).
Two notes on how:

- `ServiceCheckTests` probes each service that reads or writes articles or actions (the `Built` map) as a signed-in
  user with no role. Its arguments name real rows, seeded first (an action and its comment, checklist item, indicator,
  hunt, file and email; an article; a team), and pass validation, so each method gets as far as its check and must
  refuse with `ForbiddenException`. A method that checks nothing because it holds nothing of the kind, or a download
  that refuses by answering nothing, is in `Reviewed` by its full signature, with that outcome pinned and why it's
  safe. Static methods aren't probed: they hold no database or file store. Probe a new service by adding it to `Built`.
- The API tests (`ApiHttpTests.EveryEndpoint_NamesTheScopeATokenNeeds`, `…ATokenWithoutTheEndpointsScope_IsRefusedEverywhere`,
  `VisitorAppTests.TheApi_RefusesAVisitor_OnEveryRoute_AsThePagesDo`) find every `/api/v1` route from the app's
  endpoints, so a new route is covered as soon as it's mapped.

## The scale harness

`Audit/ScaleAuditTests.HotCalls_AtScale` seeds about two years of a busy team into `TestDb` (10,000 articles, half
briefed; 2,000 briefs of five articles; 5,000 actions with comments, events and checklists; 50,000 feed items; 2,000
metric values; a three-person rotation), then times the hot service calls and counts the SQL each runs. It's off
unless `TIDE_SCALE` is set (it takes a minute or two), and writes a timings table and every command's text to
`TIDE_SCALE_OUT` (or the temp folder). `TIDE_SCALE_F` scales the data (`0.5` for half, `2` for double). The data comes
from `Audit/ScaleSeed.cs`, which the query budget (below) seeds too. It runs on in-memory SQLite, so its timings compare calls with each other
rather than predict SQL Server: see [reference/performance.md](../reference/performance.md).

```bash
TIDE_SCALE=1 TIDE_SCALE_OUT=./scale dotnet test tests/Tide.IntegrationTests --filter "FullyQualifiedName~ScaleAuditTests"
```

## The query budget

Timings are too noisy to fail a PR on (the same call varies by half from run to run), but the regressions that matter
have signatures that don't vary: a query or a save per row, an IN list that grows with the data, a whole table read to
show a page of it. `Audit/QueryBudgetTests.HotPaths_StayWithinTheirQueryBudget` runs on every change and measures those.

It seeds the scale harness's data at a fifth of its size (`QueryBudgetTests.Factor`: 2,000 articles, 1,000 actions,
10,000 feed items) on a fixed clock (`QueryBudgetTests.At`, a Wednesday at 11:00 New York time) from a fixed random
seed, then runs each hot operation as its page or pass does and counts, through `TestDb.Commands`:

| Number | What grows it |
|---|---|
| `reads` | Round trips that read (`Reads`: queries and scalars, not a save's batches): a query per row. |
| `saves` | `SaveChanges` calls (`Saves`): a save per row. |
| `rowsWritten` | Commands that write (`Writes`: a save's batches, `ExecuteUpdate`, `ExecuteDelete`). SQLite sends a save a row at a time, so this is about the rows written there; SQL Server batches, so it's fewer. |
| `parameters` | Parameters sent across all commands: IN lists built from collections. |
| `maxParameters` | The most in any one command: an IN list heading for SQL Server's limit of 2,100. |
| `rowsRead` | Rows the client read back (EF's read count as each reader closes): an unbounded read, paging in memory. |

The operations are Today (what the start page reads, but for the candidates), `Brief.Candidates`, each Triage tab
(`Triage.Inbox(<status>)`: the page of items, the missed reports on New, the tab counts, the sources), the Actions
board and list (Open, Mine, Closed), Search (text, CVE, indicator), Trends over 6 and 24 months, the monthly report,
AI quality over 90 days (`AiQuality(90 days)`: the seed has two AI drafts a day going back, so a read of every draft
rather than the window's shows), each reminder scan (`Reminders(<kind>)`) and the webhook pass. Each is compared with `Golden/query-budget.json`, which
holds the numbers as last accepted for each provider: `Sqlite`, checked in the `build-test` job, and `SqlServer`,
checked by the `sql-server` job (the theory's SQL Server row). A number may go over by a tenth, and at least by a read
or a save or a few parameters or rows (`QueryBudgetTests.Allowance`), before the test fails; the failure names each
operation and number that grew. `rowsWritten` is held more loosely (half again, and at least 20): it's the one number
that means different things on the two providers, and a save per row already fails on `saves`. `reads` and `saves` are
the numbers to watch for round trips; they come out the same on both providers. A number that fell well below its budget is noted in the test's output, so the budget
can be tightened. The run takes about 10 s on SQLite and 20 s on SQL Server.

The numbers are the same on every run: none comes from a timing, and the services the operations call read the time
from the clock `TestDb` is given rather than the system's. Keep it that way: a hot read that takes
`DateTimeOffset.UtcNow` rather than `OrgClock` or the injected `TimeProvider` makes the budget drift with the calendar.

To accept a deliberate change (a query that earns its place, data a page now needs), run the test with
`TIDE_UPDATE_BUDGET=1` on each provider, review the diff and commit it with the change, saying why in the PR:

```bash
TIDE_UPDATE_BUDGET=1 dotnet test tests/Tide.IntegrationTests -c Release --filter "FullyQualifiedName~QueryBudgetTests"
TIDE_TEST_SQL="Server=localhost,1433;User Id=sa;Password=...;TrustServerCertificate=True" TIDE_UPDATE_BUDGET=1 \
  dotnet test tests/Tide.IntegrationTests -c Release --filter "FullyQualifiedName~QueryBudgetTests&DisplayName~SqlServer"
git diff tests/Tide.IntegrationTests/Golden/query-budget.json
```

Without a SQL Server to hand ([a throwaway one in Docker](getting-started.md#a-throwaway-sql-server-in-docker) takes a
minute), set the `SqlServer` entries to the numbers the `sql-server` job's failure names. A new hot operation is added
to `QueryBudgetTests.MeasureAsync` and gets its budget the same way: until it has one, the test fails naming it.

## The AI evaluation set

A prompt or model change is judged on numbers before it ships (epic 18.3). `tests/Tide.UnitTests/AiEvaluation/evaluation-set.json`
holds 30 TLP:CLEAR articles, each with approved bullets (the bullets a good draft of it would have), and the scorecard
tags the prompts offer. The evaluation lives in the test project (`tests/Tide.UnitTests/AiEvaluation/AiEvaluation.cs`),
so it never ships in TIDE's assemblies. `AiEvaluation.RunAsync` drafts each one with the editor's own prompt (`DraftPrompt`) and checks the answer with
`DraftChecks`, as the editor would, then reports, over the set and for each article:

| Measure | What it is |
|---|---|
| Answered | Articles the provider answered with the JSON asked for. |
| Quote check passed | The share of drafted bullets that cite a source and quote it correctly. |
| Items dropped | Techniques, tags and indicators the checks left out. |
| Approved bullets matched | The share of approved bullets that a drafted bullet has at least half the words of (`AiEvaluation.MatchAt`; words of three letters or more, common ones aside). |
| Mean overlap | For each approved bullet, the most of its words any drafted bullet has, averaged. |

The set holds TLP:CLEAR only: `EvaluationSet.Parse` refuses a case marked higher, or whose title, source, text or the
set's tags carry a higher marking (`TlpMarkings`), and `RunAsync` checks again before anything is sent.

Today's cases are synthetic, and so are their approved bullets: the companies, products, groups and CVE numbers are
fictional, the addresses and domains are reserved for documentation, and the bullets were written with the set, not
reviewed by an analyst. That's a gap: the scores say how a model does against those bullets, not yet against an
analyst's judgment. Replace the set from public TLP:CLEAR articles, with an analyst approving the bullets, refresh it
each quarter, and raise nothing above CLEAR into it.

`RunAsync` takes an `IThreatIntelAssistant` directly and records nothing; it doesn't go through `SuggestionPipeline`,
which is the one route to a provider in the app (`ArchitectureTests` scans `src` for it, and the evaluation isn't there).

The run calls a real model, so it's never part of a normal test run. `AiEvaluationRun` is skipped unless
`TIDE_AI_EVAL=1`, and refused (it fails, sending nothing) in CI (`CI`, `GITHUB_ACTIONS` or `TF_BUILD` set) and wherever
the environment isn't Development (`ASPNETCORE_ENVIRONMENT`, else `DOTNET_ENVIRONMENT`, else Production, as ASP.NET
Core reads it: a server's is Production). It reads the provider from the `Ai__*` environment variables
([configuration.md](../operations/configuration.md#ai-drafting)) and writes its results as Markdown to
`TIDE_AI_EVAL_OUT` (or the temp folder), and to the test's output:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'; $env:TIDE_AI_EVAL = '1'
$env:Ai__Provider = 'AzureOpenAI'; $env:Ai__Endpoint = 'https://<resource>.openai.azure.com'
$env:Ai__Deployment = '<deployment>'; $env:Ai__ApiKey = '<key>'
dotnet test tests/Tide.UnitTests --filter "FullyQualifiedName~AiEvaluationRun" --logger "console;verbosity=detailed"
```

Run it on the current prompt and model, then on the change, and compare the two files. `AiEvaluationTests` holds the
scoring, the set's rules and the refusals with a fake provider; no test calls a model.

## Continuous integration

Two workflows live in `.github/workflows`. Scripts they call live in `tools/ci` and `tools/upgrade-test`.

```mermaid
flowchart TD
    PR["Pull request, or push to main<br/>(not docs-only)"] --> CI["ci.yml"]
    Tag["Push a v* tag"] --> REL["release.yml"]
    REL --> G["gates: runs ci.yml<br/>on the tagged commit"]
    G --> CI
    CI --> BT["build-test job"]
    CI --> SQL["sql-server job"]
    CI --> LAY["layout-build, 8 layout-shard jobs,<br/>layout gate"]
    BT --> B1["Sonar begin, build (any warning<br/>fails it), test with coverage, Sonar end"]
    BT --> B2["Released migrations immutable"]
    BT --> B5["No class the markup uses<br/>loses its style"]
    BT --> B3["No un-migrated model changes<br/>for both providers"]
    BT --> B4["Vulnerable package scan"]
    SQL --> S1["Apply SQL Server migrations twice"]
    SQL --> S2["SQL Server tests"]
    SQL --> S3["Upgrade from recent releases<br/>and the first release"]
    LAY --> L1["Layout rules in Chromium<br/>on a seeded demo, at several widths,<br/>4 slices × 2 letter spacings"]
    G --> R["release job: version tag on main,<br/>Sonar gate passed on main,<br/>immutable migrations, release notes,<br/>build, publish, bundle, GitHub Release"]
```

### `ci.yml`

Runs on pull requests and on pushes to `main`, and is called by the release workflow. Changes that touch only `**/*.md`,
`docs/**`, `LICENSE` or `.gitignore` don't trigger it. A newer run for the same ref cancels an older one.

#### Lean CI

A pull request into any branch other than `main` (an integration branch such as `ux/<name>`, `overnight/<date>` or
`bughunt/<date>`) runs a lean CI. It skips the SonarQube analysis and coverage, and it runs layout at the default letter
spacing only: four `layout-shard` jobs instead of eight. Everything else runs as usual, including the build, every test,
the SQL Server job, the axe gate and the `tools/ci` checks. The integration branch's own pull request into `main` runs
the full CI, so the skipped checks still cover every change before it reaches `main`. The reason is the runner queue.
When many fix pull requests open at once, the full set of jobs waits on GitHub's limit on concurrent jobs: layout slices
waited 7 to 19 minutes before starting. `LEAN_CI` at the top of `ci.yml` decides, and `layout-shard`'s matrix repeats the
same test.

Expect a lean pull request to show fewer checks. The `layout` check passes when every slice that ran held.

**`build-test`** (Ubuntu, .NET `10.0.x`):

| Step | Fails when |
|---|---|
| SonarQube Cloud analysis begin and end (project `jashley92_Tide2`), around the build and test | The quality gate fails (`sonar.qualitygate.wait=true`). Skipped when `SONAR_TOKEN` is absent (forks) and on tags. A push is analysed as its branch (`sonar.branch.name`); a pull request as a pull request. |
| Restore (`dotnet restore --locked-mode`) | A project's `packages.lock.json` doesn't match its packages and `Directory.Packages.props` (see [Package versions and lock files](#package-versions-and-lock-files)). |
| Build (`-c Release -warnaserror`) | The build fails, or anything in it warns: a compiler or analyzer warning, a NuGet warning (see [Warnings and the analysis level](#warnings-and-the-analysis-level)). |
| Test, with OpenCover coverage | Any test fails. |
| Released migrations are immutable (`tools/ci/check-migrations-immutable.sh`) | A migration in any `v*` tag reachable from HEAD was edited, renamed or deleted, in either set (the model snapshots may change). |
| No class the markup uses loses its style (`tools/ci/check-removed-css.sh`) | A change drops the last rule in the stylesheet (`css/*.css`, `palette.css`) for a `tide-*` class a Razor component or C# file still uses (compared with the PR's base, or the commit before on `main`). Its element would fall back to the browser's defaults, which no HTML test sees. |
| No un-migrated model changes | `dotnet ef migrations has-pending-model-changes` finds a model change with no migration, for SQL Server or SQLite. |
| Vulnerable package scan | `dotnet list package --vulnerable --include-transitive` reports one. |
| Deprecated package report | Never; informational. |

**`layout-build`, `layout-shard` and `layout`** (Ubuntu, .NET `10.0.x`, Chromium through Playwright): `layout-build`
publishes TIDE once; eight `layout-shard` jobs (four slices of the pages, each at the default letter spacing and at
`.12em`, the slices balanced by what each page took in CI: `tools/screenshots/layout-weights.json`) each start that build, seed the demo database as the screenshot capture does, and run
`tools/screenshots/layout.mjs`, which checks each page's layout rules at the widths it's used at: rows of
controls that must stay one line (the meeting's quick add, a recommended line, an action on a slide), columns that must
line up, pages that mustn't scroll sideways, and boxes nothing spills out of (the step strip's steps). A shard fails naming
the page, the width and the rule, and prints TIDE's log; `layout`, the check the branch rules name, passes when all
eight do. The pages that change the demo run in chains, each whole and in order after its slice's other pages, spread
over the slices like any page. Every sharded run first checks that the four slices hold every page exactly once, each
chain whole and in order after the pages that read the demo, and fails if not. Run it locally with
`node tools/screenshots/layout.mjs`; `PLAN=1` prints the slices, what each should take and the chains each runs, without
starting anything (`tools/screenshots/README.md`, which says how to refresh the weights).

The four slices at the default letter spacing also run axe-core's accessibility scan on each page once, at its widest
width. It's a gate for WCAG 2.2 A and AA: an element that breaks one of those rules fails the slice, named like a layout
rule (`today at 1920px: axe: color-contrast (serious: ...) on .tide-sub`), unless `tools/screenshots/axe-baseline.json`
allows it. The baseline holds only two findings that come from where a check leaves the page scrolled, and `tools/ci/check-axe-baseline.sh` fails a change that adds an entry without a
`reason`. Best-practice rules (landmarks, heading order) are reported only. Each slice adds a summary (the rules broken,
by how many elements on how many pages) to its job's summary page and uploads the full report, every element's selector,
as the `axe-<n>-of-4` artifact. To check one page locally: `ONLY=triage node tools/screenshots/layout.mjs`. `AXE=0`
turns the scan, and its gate, off (`tools/screenshots/README.md`, "Accessibility scan").

Sonar's settings: PowerShell files (`**/*.ps1`, `**/*.psd1`) are left out of analysis; migrations are left out of
coverage and duplication; Razor components, JavaScript and PowerShell are left out of coverage (no coverage tooling);
`xml:S5734` is ignored for `web.config`, because `SecurityHeadersMiddleware` sends `X-Content-Type-Options` on every
response.

### Warnings and the analysis level

The build has no warnings, and CI keeps it that way: its build step passes `-warnaserror`, so any warning fails it.
A local `dotnet build` still shows them as warnings, so work in progress isn't blocked; before pushing, check with
`dotnet build -c Release --no-incremental -warnaserror`. `-warnaserror` is MSBuild's own switch rather than the
`TreatWarningsAsErrors` property, because the SonarQube scanner sets that property to false in the builds it wraps.
Under the scanner, SonarQube's own analyzers run in the build too, and their warnings count the same.

Fix a warning rather than silencing it. Where it's a deliberate trade-off, suppress the one line with
`#pragma warning disable <id> // why` and `#pragma warning restore <id>`, and say why. A rule that is noise across the
codebase goes in `NoWarn` in `Directory.Build.props`, or in `.editorconfig` for the tests only, with the reason
beside it.

The .NET analyzers run at a pinned level, `<AnalysisLevel>10.0-recommended</AnalysisLevel>` in
`Directory.Build.props`. `latest-recommended` would follow the SDK, and a new SDK would add rules, failing CI without a
change to the code. To raise it, for example to `11.0-recommended` once the SDK is .NET 11:

1. Change `AnalysisLevel` in `Directory.Build.props`.
2. Run `dotnet build -c Release --no-incremental -warnaserror` and fix what it finds (or add a rule to `NoWarn`, with
   the reason).
3. Make it a change of its own, so the fixes are reviewed together.

A newer SDK in the same band can still bring rules at the same level (CI installs the newest `10.0.x`), and CI then
names them as errors; fix them the same way. `SYSLIB1045` (a fixed pattern in `Regex.Match` and the like, rather than
a `[GeneratedRegex]` method) is a suggestion by default; `.editorconfig` makes it a warning, so it's held too.

**`sql-server`** (Ubuntu, a SQL Server 2022 service container with a throwaway `sa` password):

1. Applies the SQL Server migrations to a fresh database, twice (the second is a no-op).
2. Generates the DBA schema script as the release does and applies it with `sqlcmd` to an empty database, twice
   (`tools/ci/check-sqlserver-schema-script.sh`). Every migration must be in its history and EF must see none
   pending. It must then match the database step 1 migrated, compared from the catalog views:
   - every column: its type, length, precision, scale, nullability and identity;
   - every index: its kind (clustered or not), primary key, unique constraint or unique, key columns in order with
     their direction, included columns, and filter;
   - every foreign key: its columns in order, the table and columns it references, and its delete action;
   - every default constraint: its definition, per table and column (not by name, which SQL Server makes up).

   Each side must read back columns, indexes, foreign keys and defaults, so a query that failed on both can't pass.
3. Runs `dotnet test tests/Tide.IntegrationTests --filter "DisplayName~SqlServer"` with `TIDE_TEST_SQL` set.
4. Runs the upgrade test from each of the three newest release tags reachable from HEAD, and the first release.

### `release.yml`

Runs on a pushed `v*` tag. Its `gates` job runs `ci.yml` on the tagged commit (a tag can sit on a commit CI never ran,
such as a docs-only one). Its `sign-scripts` job, on Windows, Authenticode-signs the deploy scripts when the
`CODE_SIGNING_CERTIFICATE` secret is set, and does nothing else otherwise
([releasing.md](releasing.md#authenticode-signed-deploy-scripts)). The `release` job then requires the tag to be on `main`, asks SonarQube Cloud whether the
quality gate passed for that commit on `main` (`tools/ci/check-sonar-quality-gate.sh`, because CI skips Sonar on
tags), checks the migrations again, extracts the release notes from `docs/UPGRADE.md`
(`tools/ci/extract-release-notes.sh`), builds and publishes with the tag's version, generates the DBA schema script
(`tools/ci/sqlserver-schema-script.sh`), assembles the bundle (the app, the `deploy` folder with that script in
`deploy/sql`, `migrations-sqlserver.txt`, `VERSION.txt`), zips it with a SHA-256, writes a CycloneDX SBOM
(`dotnet CycloneDX`), signs the zip and the SBOM with the `RELEASE_SIGNING_KEY` secret (and fails without it, or when
the repository doesn't pin its key), checks both signatures with `deploy/Test-TideBundle.ps1`, records a
build-provenance attestation for both (`actions/attest`), and creates the GitHub Release with the zip, its `.sha256`
and `.sig`, and the SBOM and its `.sig` (a pre-release for `-alpha`, `-beta` or `-rc` tags). The key and the signing are in [releasing.md](releasing.md). How releases are cut is in [UPGRADE.md](../UPGRADE.md).

### Other checks

- **CodeQL** runs through GitHub's default setup (repository settings), not a workflow here.
- **Dependabot** (`.github/dependabot.yml`) proposes updates to the SHA-pinned GitHub Actions and to NuGet packages
  weekly, after a seven-day cooldown. A NuGet update changes the version in `Directory.Packages.props` and the lock
  files together. EF Core packages and the `dotnet-ef` tool arrive in one grouped PR so the tool always matches the
  packages.
- **Snyk** isn't configured in this repository: no workflow or policy file names it. **Needs verification:** whether
  a Snyk check is attached to pull requests through a GitHub integration outside the repository; the checks listed on
  a recent pull request would confirm it.

## Package versions and lock files

A tag must rebuild the binaries CI tested, so nothing a build resolves depends on the day it runs:

- **Versions are exact and central.** `Directory.Packages.props` (central package management) holds every NuGet
  package's version, exact: no `10.*`, no ranges. A project's `<PackageReference>` names the package with no version.
- **Each project has a lock file.** `RestorePackagesWithLockFile` (`Directory.Build.props`) makes `dotnet restore`
  write `packages.lock.json` beside each project, transitive packages included, with their content hashes. The lock
  files are committed.
- **CI restores in locked mode.** `ci.yml` and `release.yml` run `dotnet restore --locked-mode`, and on a runner
  (`CI=true`) `Directory.Build.props` sets `RestoreLockedMode`, so the restores inside `build`, `publish` and
  `dotnet ef` are locked too. A lock file that doesn't match its project fails the restore (NU1004) rather than being
  rewritten, and the NuGet cache key is the lock files' hash.
- **The SDK's own package is pinned too.** The SDK adds `Microsoft.AspNetCore.App.Internal.Assets` (the framework's
  static assets, `blazor.web.js` among them) to `Tide.Web` at the ASP.NET Core version it bundles, which changes with
  each SDK patch, so the lock file would follow whichever SDK ran the restore. `Directory.Build.targets` pins it to
  `TideAspNetCoreAssetsVersion` in `Directory.Packages.props`; move it with the other ASP.NET Core packages.
- **Dependabot** changes a version in `Directory.Packages.props` and the lock files it moves, in one pull request.

To add or change a package: set its version in `Directory.Packages.props`, add a `<PackageReference Include="..." />`
without a version to the project, run `dotnet restore`, and commit the changed `packages.lock.json` files with it.
A restore that fails with NU1004 on CI means a lock file wasn't committed: run `dotnet restore` and commit what it
changes. `PackageVersionTests` (`tests/Tide.UnitTests`) fails on a version in a project file, a version that isn't
exact, a project without a lock file, a lock file whose direct packages differ from `Directory.Packages.props`, or a
workflow restore that isn't locked.

## The upgrade test

`tools/upgrade-test/upgrade-path.sh <from-ref> [<to-ref>]` proves a database made by an older release upgrades in
place on real SQL Server:

1. It checks out `<from-ref>` into a temporary worktree, builds it, and starts it in Development against a fresh
   database, so it migrates and seeds the sample articles, briefs and actions (writing audit rows as it goes).
2. It stops that, then starts `<to-ref>` (default: your working tree, uncommitted changes included) against the same
   database and the same data root (files and key ring), as an IIS upgrade does.
3. It requires the new build to report Healthy, every one of its migrations to be recorded, and the old release's
   articles, briefs, actions and audit rows to be intact.

To run it locally from a release to your working tree, against the Docker container in
[getting-started.md](getting-started.md#a-throwaway-sql-server-in-docker):

```bash
TIDE_TEST_SQL="Server=127.0.0.1,21433;User Id=sa;Password=<the password>;TrustServerCertificate=True;Encrypt=False" \
SQLCMD="docker exec tide-test-sql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P <the password>" \
  bash tools/upgrade-test/upgrade-path.sh v0.1.0-alpha.1
```

| Variable | Meaning |
|---|---|
| `TIDE_TEST_SQL` | The server, with no `Database=`. |
| `SQLCMD` | How to run `sqlcmd` against it (default `sqlcmd`). |
| `UPGRADE_TEST_PORT` | The local port for the app under test (default 5198). |
| `UPGRADE_TEST_KEEP_DB=1` | Keeps the upgraded database afterwards and prints its name. |

On Windows, if the app can't listen ("access permissions" on bind), its port is in a range Windows has reserved
(`netsh interface ipv4 show excludedportrange protocol=tcp`): set `UPGRADE_TEST_PORT` to one outside them.

## What isn't covered

| Not covered automatically | Why, and what does cover it |
|---|---|
| Windows (Negotiate) sign-in against a real domain | Tests build Windows-style principals and stub the role directory (`Audit/SecurityAuditTests.cs`). After install, `deploy/Verify-Install.ps1` checks the site refuses an anonymous request (401); a real sign-in is checked by hand ([INSTALL.md](../INSTALL.md#5-check-it)). |
| IIS hosting, the installer and the upgrader end to end | `DeployScriptTests` parses every script and runs the pure functions in PowerShell; the IIS and SQL steps aren't run. `ReleaseSigningTests` runs the bundle checks and `Test-TideBundle.ps1` with throwaway keys, on Windows PowerShell 5.1 and PowerShell 7 where each is installed, and signs with openssl when it's on PATH; `Upgrade-Tide.ps1` itself is checked only for the order it does things in. |
| A real SMTP relay with TLS or sign-in | `FakeSmtpServer` speaks plain SMTP on loopback; the relay is checked from Diagnostics after install. |
| Real feeds, CVE services, GitHub releases, Azure OpenAI, a local model server | `FakeHttp` and `FakeAssistant` answer from canned responses; `FakeChatServer` is an OpenAI-compatible server on loopback, so the local provider is tested through its real handler with no model or GPU. A model's quality is scored by hand, with the [AI evaluation set](#the-ai-evaluation-set) on a developer's machine. |
| Browser behaviour: the JavaScript in `wwwroot/js`, layout, focus, keyboard, drag and drop | Only the layout check runs a browser in CI, and it checks layout rules, not script behaviour. Component tests check markup, semantics and the C# side of typing and keys (`AccessibilityTests`, `MarkdownToolbarTests`, `Components/`), not script behaviour. Three scripts' logic runs in Node over a small stand-in for the page (`FilterMenuKeysTests` for `filters.js`, `AutogrowTests` for `autogrow.js`, `DialogTabTests` for `dialog.js`'s Tab cycle; Node must be on the PATH); the rest of the JavaScript has no tests, and none has coverage. |
| How the email looks in mail clients | Render tests check its structure; open the `.eml` from development in Outlook. |
| Long polling, reconnection after sleep, several server processes | Not simulated. TIDE runs as one process ([reference/known-issues.md](../reference/known-issues.md)). |
| Performance on SQL Server at volume | The scale harness runs on SQLite and is opt-in. The query budget runs on both providers on every change, but counts reads, saves, parameters and rows, not time. See [reference/performance.md](../reference/performance.md). |
| A DBA-applied schema (`Database:ApplyMigrations=false`) | No test starts the app with it off. CI applies the DBA schema script to SQL Server and compares the result with the migrations, but doesn't start the app on it. |
