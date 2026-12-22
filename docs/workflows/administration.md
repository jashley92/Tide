# Administration

Every page under Administration and what it changes, for the administrator who runs TIDE and the developer who adds a
setting. It covers the getting-started checklist, the email templates, holidays, the configuration bundle, the audit
log page, source health and the update check. What each configuration key means, and which settings stay on the
server, is in [configuration.md](../operations/configuration.md); this page is the workflow side.

**Contents**
- [The frame and who may use it](#the-frame-and-who-may-use-it)
- [Every page, and what it changes](#every-page-and-what-it-changes)
- [The getting-started checklist](#the-getting-started-checklist)
- [How an in-app setting is saved](#how-an-in-app-setting-is-saved)
- [Email templates](#email-templates)
- [Holidays](#holidays)
- [The configuration bundle](#the-configuration-bundle)
- [The audit log page](#the-audit-log-page)
- [Source health](#source-health)
- [AI quality](#ai-quality)
- [Update checks](#update-checks)
- [Edge cases](#edge-cases)
- [Where it lives in code](#where-it-lives-in-code)

## The frame and who may use it

![Administration: organization settings](../screenshots/doc-admin-settings.png)

1. The rail's settings search; under it, every admin page by its group.
2. A setting's row: what it is and its help, then its control.
3. A section of operational settings. Until one is saved here, the server's value is used, and each save is audited.

Its Holidays section adds them one at a time or imports them from an .ics calendar or a .csv list; they count as weekends do.

One "Administration" entry in the sidebar opens every setting page. The pages share one frame (`AdminLayout`): a rail
of every page by group, beside the page. Where the two don't fit side by side (a window under 1100px, or 900px with the
sidebar folded to icons) the rail folds into a menu button that names the current page. `/admin` is the Overview, the
administrator's home: how TIDE stands, what needs an administrator, the getting-started checklist, what changed lately,
and an index of every page with a line on what it's for (see [The Overview](#the-overview)). The rail and the index
both read `AdminLayout.Groups`, so a new page is added in one place.

The search at the top of the rail, and Ctrl+K for an administrator, finds any admin page, any setting changed in the
app (going to its row on its page, marked and with its box focused, `hash.js`), any server setting, and the lists and
sections a page holds (`AdminSearch`). A settings page shows each setting as a `SettingField` row, marked while it's
changed and not saved, and saves them all at once from the bar at the bottom of the window (`PageSaveBar`, which asks
before leaving with changes unsaved). No
section has a Save of its own: Organization settings, Teams & SLA (the SLA targets, reminders, escalation and action
files), Brief rotation's managers, Sources (polling to CVE enrichment), Opening metrics' drop folder, Access &
distribution and Updates each have the one bar. The sections saved as operational settings are saved together, all or
none (all of Sources; Teams & SLA's reminders, escalation and action files); the rest in turn, each changed one, and
the bar stays if any is refused.
Ctrl+Enter in a setting's box presses its Save. Lists (teams, sources, role mappings, holidays) still save as they're
changed.

Teams & SLA is a list beside an inspector (`ListInspector`): the teams on the left, filtered by their name and by a chip
(Internal, External, Retired), and the one chosen on the right, edited one at a time. The list's first row, **Defaults
for every team**, is chosen when no team is: the SLA targets, reminders and digests, escalation ladder and action files,
saved from the page's bar. A team's inspector holds its name, mailbox, description, escalation contact and active
limit, and under **SLA and reminders** the defaults it may override (saved by the inspector's own Save, and counted in
its unsaved-changes question), its members (added or taken off at once), Move up and down, and Retire or
Bring back; **Add team** opens a new team's. The choice is in the address (`?item=<team id>`, `?item=new`), so it can be
bookmarked and Back returns to the last one, and leaving a team or the defaults with changes not saved asks Save, Discard
or Stay. An external team's inspector shows how it's reached and links to External teams to change it. Where the pane
beside the rail is narrower than both, the list comes first with the defaults under it, and a chosen team shows alone
with **Back to the list**. Choosing a row moves focus to the inspector's heading, scrolled into view; going
back to the list there moves it to the list's title. Chips with nothing under them are left out (but the first and the
current one), and the chips scroll sideways on one line in a narrow list.

**SLA and reminders** on an internal team's inspector: the SLA target for each priority, when its due-soon and overdue
reminders go, the team digest's day and time, and whether the escalation ladder climbs its actions. Each shows the
default and says "default" until changed; a changed one says "overrides default 3 days · reset" (", the same for now"
when it matches today's default: it's kept all the same, so it stays when the default changes), and only reset makes it
follow the default again, so a later change under Defaults reaches it. A blank or 0 SLA target follows the default. The team's
row says "uses defaults" or "overrides 2 defaults". How each is read: a kind's SLA target still wins over the team's for
the priority; the reminder and digest scans run as soon as any team's time has come and send to only the teams whose
own time it is, each once (the same marks as ever stop repeats); a personal digest keeps the organization's day and
time; the ladder's switch on a team wins over the organization's either way (on with it off, or off with it on), and its
steps and scope stay the organization's, as does its time (it climbs at the organization's reminder time, whatever a
team's own). My notifications lets a team's people choose about the ladder's reminders when their team turned it on.
"Run now" under Defaults sends to every team whatever its time, and climbs every team but one turned off. An external
team has none of these: its own reminder schedule is on External teams. A retired team keeps its values, for if it comes
back, but its open actions follow the defaults.

Sources is laid out the same way. Its chips are All (every source in service), Failing (polling on and the last poll
failed), Worth pausing, Catalogs (the KEV catalog; API sources are under All) and Retired, each with its count, and the filter
matches a source's name, its address as the list shows it (a key in it hidden) and its kind. Each row has a dot and a
line for how it stands (healthy, failing with the error, paused, worth pausing, retired; the dot in the badge's tone), its items a day (a week, for a
quiet one) and the share of its decided items promoted, from Source health, and a sparkline of the last 14 days (fewer
when items are kept for less). **Defaults for every source** holds polling, the user
agent, sponsored items, adverts, older items, triage grouping, the suggested confidence and CVE enrichment (saved from
the page's bar) and Source health's table (`#source-health`). A source's inspector has Poll now and Retire or Bring back
at the top, its fields (feed, filter, article fetching and the article Test) saved by the inspector's own Save, its last
poll (when, the backoff, the error or what it brought in, the sponsored items left out, its filter) and its health (the
figures, Pause polling when it's worth pausing, the last 14 days' items in and used, and a link to its items in
triage). **Add source** (`?item=new`) opens a new source's form above the starter list, where one click adds a starter
source paused, or *Add all* the recommended ones.

Card rules, API access, Detection rules and Opening metrics are laid out the same way, one item edited at a time:

- **Card rules** lists the rules in the order they're tried (All, On, Off, Filters; the filter matches a rule's label,
  colour and what it matches). Nothing applies to every rule, so there's no pinned row: with none chosen the inspector
  says how the rules work and shows the labels that are on, in order. A rule's inspector has Move up and down and Delete
  at the top, and its label, colour, conditions, Offer as a filter and On, saved by its own Save; **New rule**
  (`?item=new`) opens a new one's.
- **API access** lists the tokens and the webhooks together (All, Tokens, Webhooks, Revoked or expired). With nothing
  chosen the inspector says how callers sign in and how TIDE signs and retries its posts. A token's inspector shows its
  scopes, ceiling, addresses, teams, expiry and use, with Renew and Revoke (a token can't be changed once issued); a
  webhook's shows its last post with Send a test, Turn off and Remove, and its ceiling, what's posted above it, format
  and teams, saved by its own Save. A save changes only what was changed in the form since it was filled, so another
  administrator's change to the rest stands (one to the same setting is refused), also after a test or turning the
  webhook off or on with the form not saved. **+ Token** (`?item=new-token`) and **+ Webhook** (`?item=new-webhook`)
  open a new one's form; a new token's value, or a webhook's signing secret, is shown once above the list.
- **Detection rules** lists the rules a page of 100 at a time (All, Enabled, Disabled, No longer counted; the filter
  matches a rule's name, techniques, platform and source). Its pinned row, **Imports**, holds the import (Sentinel,
  Sigma or CSV, with the sample CSV), each source's latest import and the API callers' pushed sets with Remove. A
  rule's inspector shows its techniques, platform, source, its own id, state and when it was last seen; TIDE never
  edits a rule.
- **Opening metrics** lists the metric groups in the brief's order (In use, Retired). Its pinned row, **Imports and
  examples**, holds the example set and Metric imports (`#metric-imports`). A group's inspector has Move up and down and
  Retire or Bring back at the top, its name and slide chart saved by its own Save, and its metrics (moved, edited in a
  dialog, retired, added), its retired metrics folded under them; **New group** (`?item=new`) adds one.

Every page needs `Administer` (the page's policy), and every service it calls checks `Administer` again. Only the Admin
role holds it; an administrator also holds every other permission
([ADR 0002](../decisions/0002-permissions-as-code.md), [security.md](../architecture/security.md)).

## Every page, and what it changes

| Group › page | Route | What it changes | Service | Kept in |
|---|---|---|---|---|
| Overview | `/admin` | nothing: the health strip, Needs you, the checklist, Recently changed and the index | `SystemDiagnostics`, `AuditLogService` and others (reads only) | |
| Organization › Organization settings | `/admin/organization` | team name, time zone, meeting time; the confidence levels' labels and descriptions; holidays | `OperationalSettingsService`, `HolidayService` | `Settings`, `Holidays` |
| Organization › Teams & SLA | `/admin/teams` | a list of the teams (internal, external, retired) beside an inspector; the internal teams' members, team mailbox, escalation contact, each team's active limit and what happens at it (show, warn, refuse), the defaults each overrides (SLA per priority, reminder time, digest day and time, escalation on or off), retire; a link to External teams; SLA targets by priority and kind; reminder and digest switches and times (external team reminders among them, whether new external teams start with their reminders on, and the schedule they start with), brief-not-ready recipients, outreach follow-up days, run a scan now, last run, opt-out counts; the escalation ladder (on or off, which actions, its steps, run it now); which action files download zipped | `TeamService`, `SlaSettings`, `OperationalSettingsService`, `ReminderService`, `NotificationPreferenceService` | `Teams`, `TeamMembers`, `Settings` |
| Organization › Brief rotation | `/admin/rotation` | roster, weekly rota, managers to notify | `RotationService` | rotation tables, `Settings` |
| Actions › Card rules | `/admin/card-rules` | a list of the rules in order beside an inspector (`?item=`): a rule's label, colour, conditions, whether it's offered as a filter and on, its place, Delete; New rule (everyone who reads actions reads them on Team › Board rules) | `CardRuleService` | `ActionCardRules` |
| Intelligence › Sources | `/admin/sources` | a list of the feeds and catalogs (all, failing, worth pausing, catalogs, retired) beside an inspector (`?item=`): a source's fields, Poll now, retire, its last poll and health; Add source with the starter list; under Defaults: polling on or off, sponsored-item markers, advert selectors, retention, triage grouping, CVE enrichment, Poll now; its Source health section (`#source-health`): *Pause polling* on a source worth pausing | `IntakeService` (`SourceHealthAsync` too), `CveService`, `OperationalSettingsService` | `Sources`, `Settings` |
| Intelligence › Scorecard tags | `/admin/scorecard` | the board scorecard's categories and tags | `ScorecardService` | scorecard tables |
| Intelligence › Detection rules | `/admin/detections` | a paged list of the rules (all, enabled, disabled, no longer counted) beside an inspector (`?item=`) that reads one; under Imports: rule imports, API callers' sets | `DetectionService` | detection tables |
| Intelligence › Query templates | `/admin/queries` | each dialect's template per kind of value | `HuntQueryBuilder.SaveTemplateAsync`, `ResetTemplateAsync` | `QueryTemplates` |
| Brief › Opening metrics | `/admin/metrics` | a list of the groups (in use, retired) beside an inspector (`?item=`): a group's name, chart, place, retiring, and its metrics and thresholds; New group; under Imports and examples: the example set and its Metric imports section (`#metric-imports`): upload a CSV, drop folder on or off and its interval, recent imports | `MetricsService`, `MetricImportService`, `OperationalSettingsService` | metric tables, `MetricImports`, `Settings` |
| People & distribution › Access & distribution | `/admin/access` | AD group to role mappings; people blocked from TIDE, and the API tokens they made (`?item=blocked`); edition TLP ceilings; review before send; SharePoint required; the organization's email domains (`Email:OrganizationDomains`); each edition's recipients; the capabilities table (read-only) | `RoleMappingService`, `AccessBlockService`, `DistributionSettings`, `ReviewService`, `OperationalSettingsService` | `RoleMappings`, `AccessBlocks`, `Settings` |
| People & distribution › Email templates | `/admin/email-templates` | the wording of the notification emails; each template's standing copies (CC, BCC) and the archive copy | `EmailTemplateService` | `Settings` (`EmailTemplate:*`, `EmailCopy:*`) |
| People & distribution › API access | `/admin/api` | a list of the API tokens and webhooks beside an inspector (`?item=`): issue, renew and revoke a token; add a webhook, change its ceiling, format and teams, test, turn off, remove | `ApiTokenService`, `WebhookService` | see [API.md](../API.md) |
| System › Diagnostics | `/admin/system` | nothing: health checks, this server, database, email delivery, storage, connections, background jobs; its AI quality section (`#ai-quality`): the AI drafts summed, and their CSV | `SystemDiagnostics`, `AiQualityService` | |
| System › Server & secrets | `/admin/system/server` | its Server configuration section (`#server-configuration`): nothing, what's set on the server, secrets shown only as set or not; its Secrets section (`#secrets`): the mail relay password, the NVD key, the Azure OpenAI key and the local model's key, saved encrypted, replace or remove each; its Setting sources section (`#setting-sources`): nothing, where each setting's value comes from now | `SystemSettings`, `StoredSecretService` | `StoredSecrets` |
| System › Configuration bundle | `/admin/system/bundle` | imports another TIDE's setup; downloads this one's and the install answers file | `ConfigBundleService` | many |
| System › Audit log | `/admin/system/audit` | nothing: every change saved, with a CSV export | `AuditLogService` | `AuditLog` |
| System › Updates | `/admin/system/updates` | the update check's switch and interval | `UpdateCheckService`, `UpdateSettings` | `Settings` |

Source health, Metric imports, AI quality, Setting sources and Secrets were pages of their own; each is a section of the
page above now (an `AdminSection` in `AdminLayout.Groups`, which the settings search goes straight to). Their old
addresses go to the section, keeping any query (`AdminRedirects`): `/admin/ai-quality?days=30` is
`/admin/system?days=30#ai-quality`.

**External teams** (`/teams/external`) isn't under Administration: anyone with `WorkActions` keeps the teams that work
outside TIDE there (contact, how to engage them, their reminders' cadence, their escalation contact), and an
administrator also sets their active limits there. Internal teams stay on Teams & SLA, the administrators'; it lists the
external ones too, each linking here. See
[actions-and-hunting.md](actions-and-hunting.md#external-teams).

A team's edit form, on either page, carries the team's edit version. When another person changed that team since it
opened (saved it, set its limit or escalation contact, retired it or brought it back), its save is refused ("Someone
else changed Network since you opened it…"), and the form stays open with the *changed elsewhere* banner and Reload,
which shows theirs. Adding or taking off members and moving a team up or down don't count as a change to it.

**Escalation** (on Teams & SLA) is the escalation ladder: a switch (off until turned on), which actions it climbs (all,
only parts of a split, or only external teams'), and its steps in order, each a number of business days before, on or
after the due date and what it does (remind the team, copy its escalation contact, raise priority, flag). Steps are
added, removed and moved up or down here; *Use the defaults* puts back the four it starts with. Saving (the
page's save bar) checks them all (at most 8 steps, 0 to 60 business days, each doing something, no two the same) and saves the three
settings together, or none, saying why. A last run whose steps didn't read (a hand-edited server value) says so, and
the section warns that they can't be read, saying why: saving the switch or the scope then leaves them as they are, until
steps are added, the defaults put back, or they're cleared on purpose. Each internal team's escalation contact (a name and email) is set in its
editor here; an external team's on External teams. See
[actions-and-hunting.md](actions-and-hunting.md#the-escalation-ladder).

The workflows behind several pages are on their own pages: teams, SLA and reminders in
[actions-and-hunting.md](actions-and-hunting.md); the rotation in [rotation.md](rotation.md); metrics and imports in
[metrics-and-trends.md](metrics-and-trends.md); sources and triage settings in
[intake-and-triage.md](intake-and-triage.md); ceilings, recipients and review in [distribution.md](distribution.md);
detection rules in [search-exports-and-adversaries.md](search-exports-and-adversaries.md#detection-coverage).

**Role mappings.** A mapping names an AD group (`DOMAIN\Group`, a name or a SID) and a role. Each change reloads the role
directory so it takes effect at once, and open sessions re-derive their roles within two minutes. The last mapping
granting Admin can't be removed, checked in a serializable transaction (`RoleMappingService`), so TIDE can't lock
itself out.

**Blocked people.** To put one person out now, whatever their groups grant: **Access & distribution › Blocked people**,
choose them (or type `DOMAIN\name`), say why, and choose how long (until lifted, or up to 90 days). Their next request is
refused, their open pages lose access at once and are disconnected seconds later, and they see the ordinary no-access
page. An account TIDE has never seen and can't find in AD is asked about first, as a mistyped name blocks nobody. You
can't block yourself.

A block covers TIDE only, so also:

- **Disable the account in Active Directory.** TIDE then blocks the person by itself within about two minutes, if they're
  using it, and lets them back in once the account is enabled again. An administrator's own block stays until it's
  lifted or expires.
- **Revoke the API tokens they made.** The page lists them under the person; they work until revoked.
- **Take their address off the editions' lists**, if it's there by itself: a block stops their reminders, not a mailing list.

How it's enforced, and what the AD check does with each answer, is in
[security.md](../architecture/security.md#blocked-people).

### When no administrator can get in

If a rogue administrator has blocked the others, change the rows on the database server. TIDE reads them within 30
seconds; it needn't restart. A row changed this way writes no audit entry and no security event, so record it yourself.

```sql
-- Block the rogue administrator, by the name they sign in with. Do this first, so they can't undo the rest.
INSERT INTO AccessBlocks (Id, UserId, WindowsSid, DisplayName, Reason, Origin, BlockedAtUtc, BlockedBy)
VALUES (NEWID(), N'CONTOSO\rogue', NULL, N'CONTOSO\rogue', N'Break-glass', 0, SYSUTCDATETIME(), N'break-glass');

-- Then lift the blocks they made.
UPDATE AccessBlocks SET LiftedAtUtc = SYSUTCDATETIME(), LiftedBy = N'break-glass'
WHERE LiftedAtUtc IS NULL AND BlockedBy = N'CONTOSO\rogue';
```

## The Overview

The Overview reads; it changes nothing. Each part links to the page, and where it can the item, where it's fixed.

- **Health**: the database, background jobs, email, storage and backups, each with its state (OK, Note, See to it or
  Problem, as Diagnostics' checks badge them) and a short figure, each linking to its section on Diagnostics
  (`admin/system?item=server#diag-db` and so on). The states are the worst of Diagnostics' own checks on each part, by the part
  each check says it's about (`HealthItem.Part`, from `SystemDiagnostics.RunAsync`), so the two pages never disagree, and
  Diagnostics' own list of parts shows each part the same way (a job whose last run failed is *1 job to look at* on both); storage adds the data root's disk below its floor
  (`SystemStats.DiskProblem`), and backups say *See to it* when `Backup:StaleAfterHours` is set and the newest full
  backup is older or missing (`SystemStats.BackupProblem`), else a note when none is recorded. A storage check that
  needs seeing to (the screenshot folder, the Data Protection keys) is said in the Storage cell, linking to its fix.
  A part that couldn't be read says so in its own section; Needs you doesn't say *Nothing needs you* until everything
  it lists from has been read. The checks take a moment,
  so they're read once the page is drawn, with placeholders meanwhile.
- **Needs you**: what an administrator should act on, worst first, each with a button to where it's fixed. Nothing
  there says *Nothing needs you.*

  | Item | Shown when | Goes to |
  |---|---|---|
  | A source is failing | a source turned on, not retired, whose last poll failed and none has answered since (`SourceStandings.StandingOf`, as Sources' *Failing* chip and Diagnostics' Sources check say it) | that source (`admin/sources?item=`) |
  | A source is worth pausing | Source health suggests it: nothing promoted or shortlisted in 60 days (Sources' *Worth pausing* chip; read after the page is drawn) | that source |
  | An API token expires soon | a live token used in the last 30 days is within 14 days of expiring (`TokenExpiry.Stage`, as the expiry emails and Diagnostics warn) | that token (`admin/api?item=`) |
  | TIDE has a newer release | the update check found one (`UpdateCheckService`) | Updates |
  | Next year's holidays aren't in | in December, once any holidays are kept, while next year has none after January (`HolidayService.NextYearMissingAsync`) | Organization settings' holidays |
  | Diagnostics' other warnings | any check Diagnostics marks *See to it* or *Problem* about a part the strip and the items above don't cover (an AI limit, NTLM sign-ins, a role mapping reload that failed...) | where Diagnostics says it's fixed, else its checks |

  Several failing sources, sources worth pausing or expiring tokens make one item each, naming them and going to the
  first.
- **Getting started**: the checklist below, while any step is undone.
- **Recently changed**: the last five changes people made to what Administration sets (the kinds `AuditKinds` marks as
  Administration's: settings, teams and members, sources, role mappings, card rules, query templates, the scorecard,
  metrics, the rotation roster, holidays, webhooks, API tokens and saved secrets) in the last 92 days, each with who and
  when, linking to its history in the audit log. A setting counts when an administrator changes it in the app
  (`SettingsCatalog.InApp`, an email template's wording or its standing copies); an external team doesn't, since anyone
  who works actions edits those, and the background jobs' own saves are left out
  (`AuditLogService.RecentSettingsAsync`). A secret is named by the setting it stands in for, never by its value. It's read with the health checks, once the page is drawn. *Full audit log*
  goes to the whole log.
- **All pages**: every page by group with its line, in as many columns as fit.

## The getting-started checklist

The Overview shows a checklist while any step is undone, read from the live configuration each time
(`AdminOverview.razor`). Each undone step has a *Go* link.

| Step | Done when | Go to |
|---|---|---|
| Give the CTI team the Analyst role | a mapping grants Analyst | Access & distribution |
| Say who gets each edition | both editions have recipients | Access & distribution |
| Add the teams that own actions | at least one team | Teams & SLA |
| Fill the brief rotation | at least one rotation member | Brief rotation |
| Add intelligence sources | at least one source (the step says polling is off when `Intake:Enabled` is) | Sources |
| Define the opening metrics | at least one metric group (optional) | Opening metrics |

In December, once any holidays are kept, the Overview's Needs you also says when next year's aren't in: it has
none, or only January's, as a calendar of this year often ends on January 1 (`HolidayService.NextYearMissingAsync`).
They would count as working days.

## How an in-app setting is saved

Operational settings are changed in the app and audited; security-sensitive and infrastructure settings (sign-in,
hosting, the database, files, email, network limits) stay on the server. An in-app setting is a row in the `Settings`
table keyed by the configuration key it overrides, so the server's value is the default until an administrator saves
one. The audit interceptor records each save like any change (a secret only as set).

```mermaid
sequenceDiagram
    actor A as Administrator
    participant P as Admin page
    participant S as OperationalSettingsService
    participant DB as AppDbContext
    participant SS as SavedSettings
    participant O as Options overlay
    participant C as Readers of the setting
    A->>P: change the meeting time to 09:30
    P->>S: SaveAsync(values)
    S->>S: OperationalSettings checks each value
    S->>DB: Settings row, audited in the same save
    S->>SS: reload saved values
    SS->>O: change token fires
    O-->>C: IOptionsMonitor has the new value
    Note over C: OrgClock, background services on their next pass, open pages
```

`OperationalSettings` checks every value on save and on bundle import: HH:mm times, numbers within the bounds the
services apply, an IANA time zone, email addresses, domain names. Nothing needs a restart. The mechanism (`SavedSettings`,
`OptionsOverlay<TSource, T>`) and the list of keys are in [configuration.md](../operations/configuration.md).

**Addresses outside the organization.** Access & distribution sets the organization's email domains
(`Email:OrganizationDomains`, each including its subdomains; empty uses the domain of `Email:From`, and the page says
which is in force). Every list that sends mail checks against them (`OrganizationBoundary`): the editions' recipients
(Access & distribution), the managers told about swaps (Brief rotation), who's told there's no brief and an internal
team's mailbox and escalation contact (Teams & SLA), a template's standing copies (Email templates), and an external team's contact
and escalation addresses (External teams, and the split dialog's quick add). An address outside them that the list
didn't already have is refused with an `OutsideAddressesException` naming it and what goes there; the page asks
(*Save anyway*, *Copy anyway*, *Add anyway* in the split dialog) and saves again confirmed. Domains saved with
who's told there's no brief are the ones it's checked against. An external team's contact is outside by nature: it's
confirmed only when first set or changed, the form says it's outside, and its emails are held to the team edition's
ceiling ([actions-and-hunting.md](actions-and-hunting.md#external-teams)). A configuration bundle that carries an
outside address in one of these lists flags it in the preview.

## Email templates

People & distribution › Email templates sets the wording of TIDE's notification emails. The brief's own email isn't a
template: it's written from the brief ([distribution.md](distribution.md)).

| Template id | Title | Sent by |
|---|---|---|
| `due-soon` | Actions due soon | `ReminderService` |
| `overdue` | Overdue actions | `ReminderService` |
| `digest` | Weekly team digest | `ReminderService` |
| `personal-digest` | Personal digest | `ReminderService` |
| `outreach-follow-up` | Outreach follow-up | `ReminderService` |
| `handoff` | Action handed to a team | `HandoffService` |
| `external-reminder` | External team reminder (to people without TIDE: no links) | `ReminderService` |
| `escalation` | Escalation contact (a ladder step's copy to the team's escalation contact: no TIDE links for an external team, a link to each request for an internal one) | `ReminderService` |
| `brief-not-ready` | Brief not ready | `ReminderService` |
| `presenting` | Presenting next | `ReminderService` |
| `rotation-request` | Swap or cover request | `RotationService` |
| `rotation-approved` | Swap or cover approved | `RotationService` |
| `rotation-recorded` | Past cover recorded | `RotationService` |
| `rotation-declined` | Swap or cover declined | `RotationService` |
| `article-handoff` | Article handed to you (marked with the article's TLP; an article above the team edition's ceiling isn't named, nor is its note) | `ArticleHandoffService` |

**Editing.** Pick a template; the editor shows its subject, heading and Markdown body, the `{{Name}}` values it fills in
(`EmailTemplateCatalog`), and a live preview with sample values in a sandboxed frame (`EmailTemplateService.Preview`).
Its boxes take a value as an outreach template's do (`js/placeholder-editor.js`): a value's button puts it where the
cursor was in the box last used, flashing so the eye finds it, and typing `{{` lists the values that fit. Under them, the
save's check (`EmailTemplateCatalog.Problem`) runs as it's typed: "TIDE can fill this", or the first trouble, with
*Show where* selecting it in its box.
*Send a test* sends the draft with sample values to the administrator's own address only (`SendTestAsync`). Neither
saves anything.

**Saving** (`EmailTemplateService.SaveAsync`) writes the whole template. Each part is a `Settings` row
`EmailTemplate:{id}:{Subject|Heading|Body}`; a part equal to its default has no row, so *Back to the default*
(`ResetAsync`) removes the rows. Both carry a stamp of what was saved when the editor opened, so one from a page opened
before a colleague's save is refused rather than undoing it (a reset of a template already at its default does nothing).
`EmailTemplateCatalog.Problem` refuses a part that names a value the email doesn't have, puts an HTML value outside the
body, leaves out the value the email is for (the reminders' `{{ActionList}}`), or is too long.

**Rendering** (`EmailTemplateRenderer`): the body's raw HTML is escaped, then the values are filled in. Text values are
encoded, so an action's title can't add markup; TIDE's own markup (the actions table, links) goes in as it is. TIDE
keeps the rest: the shell, the line under the heading, the TLP marking in a reminder's subject and at its top, the
managers' copy heading, and the plain-text part. `EmailTemplateStore` (a singleton) holds the saved parts, loaded at
start-up and after every save, reset or bundle import; the senders render from it.

**Copies** (`EmailCopyRules`, `EmailCopyStore`, `CopyingEmailSender`). A copy is a standing way for mail to leave TIDE,
so each is checked as it's saved:

- **A template's copies** (`SaveCopiesAsync`): *Always copy (CC)*, seen by every recipient, and *Always blind-copy
  (BCC)*, seen by none, up to 5 addresses each, each a real address and each once. Every email made from the template
  carries them, one copy per email (a reminder run sends one per person or team, so a copy gets one each). An address
  already on the email isn't added again. Saving saves only the list changed on the page, so a colleague's change to
  the other stands; a list changed here that someone else has changed since the page loaded is refused
  (`StaleEditException`) rather than written over theirs. Addresses typed and not saved are kept, as a template's
  wording is, while another template is shown; the list marks the template *Unsaved* and leaving the page asks first.
- **Blind only to people outside TIDE.** The *External team reminder* and *Escalation contact* templates go to
  addresses outside TIDE's users: a CC is refused there, and anything saved as one is sent blind, so an outside
  contact never sees an internal address.
- **Outside the organization, confirmed.** The organization's domain is the sending address's (`Email:From`) and its
  subdomains. A copy outside it is refused with the addresses named (`OutsideCopiesException`), and saved only when an
  administrator confirms *Copy anyway*.
- **The archive copy** (`SaveArchiveAsync`, `EmailCopy:Archive`): one address blind-copied on every email TIDE sends, a
  brief's editions, corrections and test copies included: a record of what was sent and when. It gets TLP:AMBER
  editions, so it must be inside the organization's domain, with no override. As with a template's copies, an address
  left as the page loaded it saves nothing, and one changed here that someone else has changed since is refused.
- **Kept and reported.** Each is a `Settings` row (`EmailCopy:{id}:{Cc|Bcc}`, `EmailCopy:Archive`), audited like any
  change, and never carried in a configuration bundle, so an import can't add a copy nobody confirmed. The preview
  says *Also sent to*, and the list marks a template with copies.
- **A refused copy never costs the email.** When the relay refuses a copy address, the email still went to its
  recipients (`EmailSendResult.RefusedCopies`): it's logged, and a reminder run's note says to check the copy
  addresses. Only when every recipient is refused is the email Failed. Its copies got it all the same
  (`EmailSendResult.CopiesReached`), so when the same email is tried again it goes without them: a dead address
  doesn't fill the archive at every poll. An email that says something new (another action, another day) is copied
  again. This is kept in memory, so a restart may copy it once more.

```mermaid
sequenceDiagram
    actor A as Administrator
    participant E as Email templates page
    participant T as EmailTemplateService
    participant DB as AppDbContext
    participant ST as EmailTemplateStore
    participant R as ReminderService
    A->>E: edit the overdue body
    E->>T: Preview(id, subject, heading, body)
    T-->>E: rendered with sample values, shown sandboxed
    A->>E: Save
    E->>T: SaveAsync(id, parts, stamp)
    T->>T: refuse a stale stamp or a Problem
    T->>DB: Settings rows, a default part's row removed
    T->>ST: reload
    R->>ST: next overdue scan renders the new wording
```

## Confidence levels

Organization settings › Confidence levels renames Low, Moderate and High and says what each means (epic 02,
`ConfidenceLabels`). Until an administrator saves them, ICD 203's words hold, so nothing changes on an upgrade.

- **Stored** as operational settings, not in `appsettings.json`: `Confidence:Labels` holds the three labels
  ("Low=Unlikely; Moderate=Roughly even; High=Almost certain"), and `Confidence:LowDescription`,
  `Confidence:ModerateDescription` and `Confidence:HighDescription` what each means. Saved, imported and read back,
  each is checked (`OperationalSettings`): every level labelled, 1 to 30 characters on one line, the three labels
  distinct ignoring case (so readers can tell them apart), no `;` or `=` in a label; a description 1 to 300 characters
  on one line. A save that fails a check saves nothing. A saved value that no longer passes is ignored, and the default
  holds.
- **Where the words show.** The editor's *Confidence* list (and the description of the level chosen, under the row),
  the reader preview and the article's edition view, the slide, both editions' emails and web copies, the readiness
  check's picker (editor and running order), the suggested-confidence table on Sources, and the monthly report and
  its CSV. A rename applies to every rendering from then on (emails and web copies at once) and to each page as it
  next loads: a page already open, such as Reports or the editor, keeps the words it opened with until it's reloaded.
  A send already frozen keeps the words it went with.
- **Known gaps.** An article's history shows the level's name (Low, Moderate, High), not its label. A correction diffs
  the edition as it is now against the frozen copy as sent, so after a rename the confidence line of an article sent
  before it is listed as changed even when the level wasn't: check the level itself before sending such a correction.
- **"Not set"** can't be a label: it's what the monthly report calls an article with no confidence.
- **What doesn't change.** The level is stored by number and exported by level: STIX keeps `confidence` 15, 50 and 85,
  and the API's `confidence` stays `Low`, `Moderate` or `High`, so a consumer's mapping doesn't break.
- **The configuration bundle** carries the four settings like any other operational setting, and an import checks
  them the same way (a value that fails is listed as skipped).

## Holidays

Organization settings › Holidays keeps the days off besides weekends
([ADR 0018](../decisions/0018-holidays-are-days-off-like-weekends.md)). A `Holiday` is a date and a name (100
characters).

| Action | Service | Rules |
|---|---|---|
| Add | `HolidayService.AddAsync` | a weekend is refused (it's a day off already), as is a date already kept |
| Remove | `RemoveAsync` | |
| Import a calendar (.ics) | `ImportAsync` | each all-day event is added, a multi-day event as each of its days; one with a time of day (a meeting), cancelled, already kept, on a weekend, or repeating (an RRULE) is skipped and said so; at most 1 MB and 100 days |
| Import a list (.csv) | `ImportCsvAsync` | a date and a name a row, either column first under a heading (Date, Name or Holiday), date first without one; a date is written 2027-01-01, 1 Jan 2027 or January 1, 2027, never 01/02/2027; a row it can't read, already kept or on a weekend is skipped and said so; a row with no name is Holiday; at most 1 MB and 100 days |
| Copy a year | `CopyYearAsync` | offered for this year and later ones kept, and for last year while this year's aren't in; copies that year's holidays to the same dates next year, skipping a date already kept, for the administrator to check (a holiday that moves needs its date changed) |

After every change, and at start-up and after a bundle import, `HolidayService` loads the holidays into the
organization clock (`OrgClock.UseHolidays`), so every rule that counts days follows at once: SLA due dates and "due
soon", reminders, brief days and carry-over, the rota's days and runs, and the metrics' sparklines and missed days. A
value entered on a holiday is kept; only a weekend's is refused. Changes are audited.

## The configuration bundle

System › Configuration bundle has two parts:

- **Install answers file** (`/admin/system/tide.config.psd1`): the answers `Install-Database.ps1` and `Install-Tide.ps1`
  read, filled from what this server knows (the SQL instance and database without credentials, the app pool and its
  account, the folders, the AD groups per role, the organization). Blanks are marked. See
  [INSTALL.md](../INSTALL.md) and [UPGRADE.md](../UPGRADE.md).
- **The app's setup** (`/admin/system/config-bundle.json`, `ConfigBundleService.ExportAsync`), to import into another
  TIDE.

| The bundle carries | It doesn't carry |
|---|---|
| in-app settings (`SettingsCatalog.InApp`: edition ceilings and recipients, the review rule, SLA targets, the rotation's manager addresses, the update check, and the operational settings) and saved email template parts | secrets of any kind (a source address with a key is masked) |
| AD group to role mappings | teams and members, the rotation's roster and rota |
| sources (with their filters and fetch settings) | playbooks, card rules, saved queries, outreach templates |
| scorecard categories and tags | metric definitions and values |
| query templates | articles, briefs, actions or any working content |
| holidays | API tokens and webhooks |

**Import** is additive: an item is matched by name or key, updated when it differs and added when it's new; nothing is
removed. Every item is checked as the app's own editor checks it, and one that isn't valid is skipped with the reason.
The page shows a preview of everything first (`PreviewAsync`, nothing written); *Import* then saves the changes together,
all or nothing, audited like any change (`ImportAsync`), and reloads the saved settings, email templates and holidays.
A source is updated as saving it on the Sources page would: its filters stored the same way (feeds only), a new address
or filter forgetting the feed's ETag and Last-Modified so the next poll reads it whole, and a new address or a source
turned back on dropping its backoff.

An API source is matched by its address, which names its caller, so one renamed here is updated under its name here
rather than added again beside it. A retired one stays retired: a bundle doesn't let its caller propose again. A bundle
source that has an API source's name but another address or kind is skipped, and so is a second one for the same caller.

**Warnings.** Some changes are marked in the preview for a careful look, with the reason beside them, because they
change who uses TIDE or widen what leaves the organization:

| Change | Warning, for example |
|---|---|
| An AD group mapping that gives Admin, or maps a group everyone is in (Everyone, Authenticated Users, Domain Users and their SIDs) | "Check this: members of CONTOSO\Ops would administer this TIDE." |
| `Distribution:TeamMaxTlp` or `Distribution:PublicMaxTlp` raised | "Raises the team edition's ceiling from TLP:AMBER to TLP:RED." A company-wide ceiling saved above the team's is held down to it, so raising the team's can lift it too: the team's row then says both. |
| New addresses in `Distribution:TeamRecipients`, `Distribution:PublicRecipients`, `Notifications:BriefNotReady:Recipients` or `Rotation:ManagerEmails` | "Adds 2 recipients to the company-wide edition: a@x.org, b@x.org." (five named, then how many more) |
| An existing source's default TLP lowered | "Lowers its default TLP from TLP:AMBER to TLP:CLEAR: its items can go in a wider edition, and to the AI provider." |
| `Notifications:ExternalReminders:Enabled` or `Notifications:Escalation:Enabled` turned on | "Turns on reminders to external teams, emailed to their contacts outside TIDE." |
| Any part of the `external-reminder` or `escalation` email template reworded (the templates `EmailCopyRules.GoesOutside` names) | "Changes the body of the External team reminder email, which goes to people outside TIDE: …" |
| `Notifications:Escalation:Steps` with a `contact` step (copies the escalation contact) or a `remind` step (emails an external team's contacts) that wasn't there at that day before | "Adds escalation steps that email people outside TIDE (escalation contacts, external teams): after 1: contact." |

Each is compared with the value in force here: the saved one, or the server's when none is saved
(`ConfigBundleService.Widens`). Lowering a ceiling, removing recipients, raising a source's TLP, turning email off, a new
source, or a template set back to its default wording isn't warned. `Ai:MaxTlp` stays on the server and is never in a
bundle. When the preview has a warning, *Import* stays off until the administrator ticks "I've read the warnings and want
these changes". A warning doesn't stop the change: once ticked, it imports like the rest.

The service enforces both, not only the page. `ImportAsync` takes the preview's `Fingerprint` (a SHA-256 of the bundle
and every planned change, warnings included) and whether the warnings were acknowledged. It works the plan out again and,
before saving anything, refuses with "The configuration changed since you previewed it: preview again." when the plan
differs (the page then shows the new preview, its tick cleared), and refuses a plan with a warning that wasn't
acknowledged.

## The audit log page

System › Audit log (`/admin/system/audit`, `AuditLogService`) reads every change saved across TIDE: who, when, the
kind of record, the record, the action (created, changed, deleted) and each field before and after
(`HistoryFormatter.AuditChanges`, which leaves out stamps and noise).

- **Filters**, all kept in the address: person, kind of record, one record ("Only this record"), dates (organization
  time zone), action, and words over the changed values. In the filter bar (`FilterBar`), *Deleted* is a pill
  (`action=deleted`); person (`who`: whoever has signed in, each API token by its name and last four characters, or the
  background jobs), kind (`kind`), action (`action`) and dates (`from`, `to`) are under *+ Filter*;
  each filter in force is a chip that links to the log without it. Newest first, 50 a page (`?page=`). The words
  ignore case for every letter, accented and non-Latin ones too, though the values hold those as JSON escapes
  (`AuditLogService.Folds`: "SOCIÉTÉ" finds "Société"); accents still count.
- **Records named.** `AuditRecords` names each row's record (its title, or what it's part of) in one query per kind on
  the page, and links articles, briefs, actions, stories, sources, teams and other admin records.
- **Indexes and bounds.** `AuditLog` is indexed on `AtUtc`, `(EntityType, EntityKey)` and `(UserId, AtUtc)`. Filtering by
  action or words with no person is held to at most 92 days, and the page says so.
- **Secrets.** A secret setting's value is written only as set, and the page masks again whatever a row holds: "(set)"
  or "(changed)", URLs through `SecretMask.Url`, a source's error through `SecretMask.Scrub`. A webhook's address is
  itself the secret (whoever has a Slack or Teams one can post), so it's written and shown as its host only
  (`SecretMask.HostOnly`). The words filter matches a secret setting's row, and a webhook's, by its key only, so a search
  can't confirm a value.
- **Export.** `/admin/system/audit.csv` with the same query names, one line per field, at most the newest
  10,000 changes. When more match, the page says so under its title: export them a range of dates at a time.

Administrators only, by the page's policy and in the service, since the log holds text at every TLP marking. The
per-record History on an article or brief is a different, narrower view for analysts
([data-model.md](../architecture/data-model.md)).

## Source health

The Source health section of Intelligence › Sources' defaults (`IntakeService.SourceHealthAsync`, `SourceHealthPanel`) shows, for each live source over the learning window,
its items a week, how many were decided and promoted, the share promoted, the last item promoted, and the median time
from fetch to decision. Nothing is trained or stored: the counts are worked out from the items still kept.

A source that has been on for 60 days and sent at least 10 items in that time, none promoted or shortlisted, is
suggested for pausing. *Pause polling* turns the source off; its items stay. The triage side of this learning is in
[intake-and-triage.md](intake-and-triage.md). The page reads the records once for its list and the table: each row's
line and sparkline and each source's Health section come from them (`SourceRecord.Received` and `Used`, the last 14 days
from the items already read). Pausing a source, from the table or its inspector, reads the list again, so it shows the
source paused.

## AI quality

The AI quality section of System › Diagnostics (`AiQualityService`, epic 18.1) says whether AI drafting helps, from what each AI draft
records (`AiDrafts`) and nothing else: no draft's text is read. Over the last 30, 90 (the default), 180 or 365 days, in
the address as `?days=` (`/admin/system?days=30#ai-quality`), the drafts are summed per kind (article, report assessment, title slide line), provider (or
*Pasted from an approved tool*), model and prompt version:

- drafts made, and the suggestions offered, accepted and rejected;
- the acceptance rate: accepted, of the suggestions decided on (one left undecided counts neither way);
- beside it, what the checks caught, so an easy acceptance of bland suggestions isn't read alone: the article bullets
  flagged by the quote check (as "2 of 10 (20%)"), the items the checks dropped, and the numbers in a report assessment
  or title slide line that the material didn't give. These count only the drafts that kept their check results (epic
  18.2): drafts made before show a dash, a group with some of each says under its drafts how many have checks (the
  CSV's `checked_drafts`), and *0 bullets* means the checked drafts had none.

*By month* gives the same figures for each month of the window, in the organization's time zone, and *CSV*
(`/admin/ai-quality/export.csv?days=`) a row per month for each group. Administrators only, by the page's policy, the
CSV's and the service. A prompt or model change is judged before it ships with the offline evaluation set
([testing.md](../development/testing.md#the-ai-evaluation-set)).

## Update checks

System › Updates (`UpdateCheckService`) says whether a newer TIDE release is published, and how to upgrade.

- **Off by default** (`Updates:CheckEnabled`): many SOC servers have no outbound internet. An administrator turns it on
  and sets the interval (6 to 168 hours, 24 by default) on the page; both are in-app settings. The repository
  (`Updates:Repository`) stays on the server.
- **What it sends.** One anonymous GET to GitHub's public Releases API through the app's outbound client (its proxy and
  size limit), with a 10-second limit. Nothing about the installation is sent.
- **What it says.** Disabled, a development build (nothing to compare), not checked yet (the first check runs a few
  minutes after start), up to date, available (every newer release, newest first), or failed with why. A server on a
  pre-release follows pre-releases. A manual check within a minute of the last returns that answer.
- **Where it shows.** The page, and a "new" mark on the System tab and the Updates sub-tab. The answer is kept in memory.

`UpdateCheckHostedService` runs the check on its interval. It never blocks start-up or a page, and never throws.

## Edge cases

| Case | What happens |
|---|---|
| Removing the only Admin mapping | Refused: add another first. |
| Two administrators edit one email template, or one resets it after the other's save | The second save or reset is refused (stale stamp). |
| Two administrators edit one query template, or one turns its kind off while the other edits it | The second save is refused, and what was typed stays to copy from. |
| A template body without `{{ActionList}}` for a reminder | Refused on save and skipped on import. |
| A holiday on a Saturday | Refused. |
| A bundle from a newer TIDE with an unknown setting | That item is skipped with the reason; the rest import. |
| A bundle import that fails partway | Nothing is saved (all or nothing). |
| The update check with no internet | "Couldn't check" and why; nothing else is affected. |
| A setting saved in the app and also set on the server | The app's value wins; Setting sources shows which. |
| A secret saved in the app and also set on the server | The server's wins (the reverse of a setting); Secrets says *Set on the server*. |
| A saved secret after a restore without the key ring | It won't decrypt: Secrets marks it *Won't decrypt*, the log says so once, and TIDE goes without it until it's saved again. |
| Escalation steps with two the same, or more than 8 | Refused on save, naming the steps; skipped on import. |
| An escalation steps value on the server that doesn't read | The ladder climbs nothing until one that reads is saved. |

## Where it lives in code

| Concern | Code |
|---|---|
| Frame and index | `src/Tide.Web/Components/Layout/AdminLayout.razor` (`Groups`), `src/Tide.Web/Components/Pages/Admin/AdminOverview.razor` |
| Pages | `src/Tide.Web/Components/Pages/Admin/*.razor` |
| Role mappings | `src/Tide.Application/Admin/RoleMappingService.cs` |
| Blocked people | `src/Tide.Application/Admin/AccessBlockService.cs`, `AccessBlockUpkeep.cs`; `src/Tide.Web/Components/Pages/Admin/BlockedPeoplePanel.razor` |
| In-app settings | `src/Tide.Application/Settings/OperationalSettings.cs`, `SavedSettings.cs`, `DistributionSettings.cs` |
| Email templates | `src/Tide.Application/Distribution/EmailTemplates.cs` (`EmailTemplateCatalog`, `EmailTemplateRenderer`, `EmailTemplateStore`), `EmailTemplateService.cs` |
| Holidays | `src/Tide.Application/Org/HolidayService.cs`, `OrgClock.cs`, `WorkingDays.cs` |
| Configuration bundle | `src/Tide.Application/Operations/ConfigBundle.cs`, `ConfigBundleService.cs`; endpoints in `src/Tide.Web/Program.cs` |
| Audit log | `src/Tide.Application/History/AuditLogService.cs`, `HistoryService.cs` (`HistoryFormatter`) |
| Source health | `src/Tide.Application/Intake/IntakeService.cs` (`SourceHealthAsync`), `TriageLearning.cs` (`SourceRecord`); `src/Tide.Web/Components/Pages/Admin/SourceHealthPanel.razor` |
| AI quality | `src/Tide.Application/Assist/AiQualityService.cs`, `DraftCheckCounts.cs`; `src/Tide.Web/Components/Pages/Admin/AiQualityPanel.razor`; the CSV in `src/Tide.Web/Program.cs` |
| Update check | `src/Tide.Application/Operations/UpdateCheckService.cs`, `UpdateSettings.cs`; `src/Tide.Web/Services/UpdateCheckHostedService.cs` |
| Diagnostics | `src/Tide.Web/Services/SystemDiagnostics.cs` |
