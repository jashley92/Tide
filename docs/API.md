# TIDE REST API, version 1

This is the reference for TIDE's REST API under `/api/v1` and for its outbound webhooks. It's for anyone wiring another
system to TIDE: a SOAR playbook that closes actions, Power BI reading the opening metrics, a SIEM proposing triage
items, or a detection pipeline pushing its rules. Everything here is checked against the code; the design is in
[ADR 0016](decisions/0016-api-tokens-scopes-and-signed-webhooks.md) and, for detection rules,
[ADR 0017](decisions/0017-detection-rules-are-referenced-and-tagged.md).

**Contents**

- [Overview](#overview)
- [Authentication](#authentication)
- [Scopes](#scopes)
- [Conventions](#conventions)
- [Errors, rate limits and pagination](#errors-rate-limits-and-pagination)
- [Endpoints](#endpoints)
- [Webhooks](#webhooks)
- [Worked examples](#worked-examples)
- [Where it lives in code](#where-it-lives-in-code)

## Overview

- **One versioned API.** Every endpoint is under `/api/v1` on TIDE's own address, for example
  `https://tide.example.org/api/v1`. Installed as an IIS application under another site (`/tide`), it's
  `https://intranet.example.org/tide/api/v1`.
- **Small on purpose.** Reads: a brief as the team edition shows it, actions (with their files), Our stack, and the
  opening metrics. Writes, each narrow: an action's status and a note, a day's metric value, a proposed triage item
  (an analyst still decides it), and a push of detection rules.
- **The pages' own services.** Each endpoint calls the same Application service the pages call, so the same
  permission checks, TLP cuts, validation and audit apply. There is no second set of rules for the API.
- **v1 is a promise.** A field or an endpoint can be added within v1. None is changed or removed without a v2
  (ADR 0016). Write clients that ignore fields they don't know.
- **OpenAPI.** `GET /api/v1/openapi.json` returns a hand-kept OpenAPI 3.1 document (`src/Tide.Web/Api/OpenApi.cs`).
  Its `servers` entry is rewritten to the API's real address under the app's path base, so a client generated from
  it calls the right place. Fetching it needs a signed-in caller (any token, any scope, or Windows sign-in), like
  every other path under `/api/v1`.

## Authentication

A call signs in one of two ways. The API's authentication scheme (`ApiOrUser`, in `src/Tide.Web/Program.cs`) picks
by the `Authorization` header: a `Bearer` header goes to the API-token handler; anything else goes to the app's own
sign-in (Windows/Negotiate in production).

```mermaid
sequenceDiagram
    participant C as Caller
    participant IIS as IIS
    participant H as ApiTokenAuthenticationHandler
    participant T as ApiTokenService
    participant DB as Database
    participant E as Endpoint and service
    C->>IIS: GET /api/v1/actions<br/>Authorization: Bearer tide_pat_...
    Note over IIS: /api/v1 allows anonymous and Windows,<br/>so the bearer header reaches the app
    IIS->>H: request
    H->>T: AuthenticateAsync(token)
    T->>DB: find ApiToken by SHA-256 of the token
    alt unknown, revoked or expired
        T-->>H: null
        H-->>C: 401, WWW-Authenticate: Bearer
    else live token
        T->>DB: Calls + 1, LastUsedAtUtc = now
        T-->>H: caller name, scopes, TLP ceiling
        H->>E: principal with scope claims,<br/>granted permissions and TLP ceiling
        alt token lacks the endpoint's scope
            E-->>C: 403 problem details naming the scope
        else rate limit of 120 a minute spent
            E-->>C: 429
        else
            E->>E: service checks permission,<br/>cuts at the TLP ceiling
            E-->>C: 200 JSON
        end
    end
```

### API tokens

![Administration › API access](screenshots/doc-api-tokens.png)

1. The callers, in the list with the webhooks: each token's name, how many scopes it has, whether it's gone unused and
   when it expires; revoked and expired ones are under their own chip. Choosing one shows its scopes, addresses,
   teams, expiry and last use.
2. Each token's own TLP ceiling (*Reads up to*).
3. *Renew* issues a new token like it (the old one keeps working until it expires); *Revoke* stops a token at once.
4. *+ Token* (`?item=new-token`): name the caller, choose the ceiling, the days it lasts, and only the scopes it needs,
   then *Issue the token*.
5. The token is shown once, when issued, above the list, until its *Done* (each token and secret has its own). Issued
   as the page is left for another page (*Save and leave*), the page stays so it can be copied. Only its hash is kept.

An administrator issues tokens in **Administration › API access** (`/admin/api`, page
`src/Tide.Web/Components/Pages/Admin/ApiAdmin.razor`, service `ApiTokenService` in
`src/Tide.Application/Api/ApiTokens.cs`).

| Property | What it is |
|---|---|
| Header | `Authorization: Bearer tide_pat_<43 characters>` |
| Format | `tide_pat_` followed by 32 random bytes in URL-safe Base64 without padding (43 characters), 52 characters in all. A presented value that doesn't start with `tide_pat_` or isn't 20 to 100 characters long is refused without a database lookup. |
| Shown | Once, when it's issued. The page shows a Copy button; TIDE can't show it again. |
| Stored | Only its SHA-256 (lower-case hex) in `ApiToken.Hash`, and its last four characters as a hint (`····AbCd` on the page). |
| Caller | A name of 1 to 100 characters, such as "XSOAR playbooks". It's the name the audit log, triage sources and detection sets show. |
| Scopes | At least one, from [the scopes table](#scopes). Unknown names are dropped. |
| TLP ceiling | "Reads up to": the highest TLP the token reads. **GREEN by default.** |
| Expiry | 1 to 366 days from issue; the page proposes 90. A token used in the last 30 days is warned about 14 days before it expires and again at 3: an email to every administrator with an address (the hourly job "API token expiry warnings", sent once each) and an "API tokens" warning on Diagnostics. A token unused for 30 days isn't warned about; the page labels it **unused**, and Diagnostics notes it. A token issued or renewed in the last 30 days and not yet called isn't unused: it hasn't had the time. |
| Renewal | **Renew** on the page issues a new token with the same name, scopes and ceiling, for as many days as the old one was issued for, shown once. The old one keeps working until its own expiry: put the new one in the integration, then revoke the old. |
| Revocation | **Revoke** on the page. It takes effect on the token's next call. |
| Addresses | Optional, *Only from*: IPs or CIDR ranges (`10.20.0.0/16 192.0.2.7`). A call from anywhere else is refused with 401 and is a security event (7301). Renewal keeps them. |
| Teams | Optional, for `actions:write`: the teams whose actions it may change. A token held to teams works their actions as a member of them would, with `WorkActions` and without `WriteArticles`. `PATCH /actions/{number}` on another team's action is refused with 403 (and is a security event). None ticked: every team's, as an analyst would (`WriteArticles` too). Renewal keeps them. |
| Use counts | Each successful sign-in adds one to `Calls` and sets `LastUsedAtUtc`, without touching the audit columns. The page shows both. |

A token never has a role. The AD-group claims transformer never runs for it. The handler gives the principal:

- `NameIdentifier` = `api:<token id>` (32 hex digits, no dashes) and `Name` = the caller name. Every write is audited
  under these, so the audit log shows "XSOAR playbooks" and the id `api:…`.
- One `tide:scope` claim per scope, checked by each endpoint.
- The permissions its scopes grant (see [Scopes](#scopes)), checked by the services as they would be for a person.
- A `tide:tlp` claim with the ceiling.

A token reaches nothing outside `/api/v1`. The pages, file downloads and CSV exports use the app's own sign-in
scheme, which ignores bearer headers.

### TLP ceiling

A token reads at the **lower of its own ceiling and the team edition's ceiling** (the team edition's is set in
Administration › Distribution, `DistributionSettings`). The cut is the same one the team edition uses
(`BriefEditions.Build`), so nothing above the ceiling leaves through the API:

| Endpoint | What the ceiling does |
|---|---|
| `GET /briefs/{day}` | Articles above it are left out whole (counted in `withheldArticles`). Bullets and "why it matters" above it are left out of the articles shown (counted in `withheldParts`). The intro is null when it's above it. |
| `GET /actions`, `GET /actions/{number}`, file downloads, `PATCH /actions/{number}` | An action raised from an article above it doesn't exist for the token: left out of lists, 404 on its own. Actions with no article are always visible. |
| `GET /stack` | Products' `notes` (internal, AMBER) are null unless the token's own ceiling is AMBER or higher. |
| `GET /metrics`, `POST` endpoints | No effect: metrics carry no TLP, and writes don't read marked content. |

### Windows and gMSA callers

A server can call as itself with Windows sign-in: run the job as a group managed service account (gMSA), map an AD
group holding that account to a TIDE role in Administration › Role mappings, and call with Negotiate. In PowerShell
that's `Invoke-RestMethod -UseDefaultCredentials`; with curl, `curl --negotiate -u :`.

Such a caller is a person to TIDE:

- **No scopes apply.** The scope check is for tokens only. The services' permission checks apply, from the roles
  the account's AD groups hold. A Viewer can read briefs and actions but gets 403 on `PATCH /actions/{number}`.
- **No token ceiling.** Briefs are cut at the team edition's ceiling. Actions are those the Actions page shows the
  account, at every marking. Stack notes are included.
- **Audited under the account's name**, as any person's change is.

IIS must let both through. The installer sets `/api/v1` to allow anonymous requests while leaving Windows
authentication on, so IIS passes a bearer token to the app and still negotiates for a Windows caller (see
[INSTALL.md](INSTALL.md) and `deploy/lib/TideIis.ps1`, `Get-TideCarveOutSettings`). The app still requires one or the
other on every call.

## Scopes

Each scope opens its endpoints and grants the permissions their services check. `actions:write`, for example, works
an action as an analyst would (it grants `WriteArticles` as well as `WorkActions`), but only through
`PATCH /actions/{number}`, which changes nothing but the status, outcome and note. A token held to
[teams](#tokens) is granted `WorkActions` without `WriteArticles` by `actions:write`, and works only those teams'
actions, as their members do. The catalog is `ApiScopes.All` in `src/Tide.Application/Api/ApiTokens.cs`.

| Scope | Endpoints | What the admin page says it allows | Permissions granted |
|---|---|---|---|
| `briefs:read` | `GET /briefs/{day}` | Read briefs as the team edition shows them, cut to the token's TLP | ReadTeamEdition |
| `actions:read` | `GET /actions`, `GET /actions/{number}`, `GET /actions/{number}/files/{fileId}` | Read actions | ReadTeamEdition |
| `actions:write` | `PATCH /actions/{number}` | Change an action's status and add a note (never delete or reassign) | ReadTeamEdition, WorkActions, WriteArticles (held to teams: ReadTeamEdition, WorkActions) |
| `metrics:read` | `GET /metrics` | Read the opening metrics | ReadTeamEdition |
| `metrics:write` | `POST /metrics` | Enter a day's metric value | ReadTeamEdition, EnterMetrics |
| `stack:read` | `GET /stack` | Read Our stack | ReadTeamEdition |
| `triage:propose` | `POST /triage` | Propose an item for triage (an analyst still decides it) | WriteArticles |
| `detections:write` | `POST /detections` | Push the SOC's detection rules (names and ATT&CK tags) for Coverage | WriteArticles |
| `audit:read` | `GET /audit` | Read the audit log since a point in time: who, when, what kind of change to which record, never the values | ReadAuditLog |

`GET /openapi.json` needs no scope. Give each token only what its job needs: a Power BI refresh needs `metrics:read`
alone.

## Conventions

| Topic | Rule |
|---|---|
| Format | JSON, UTF-8, `Content-Type: application/json` on requests with a body. |
| Field names | camelCase (ASP.NET Core's web defaults; nothing in TIDE overrides them). Request field names are matched ignoring case. |
| Enumerations | Strings with the C# enum name: `"InProgress"`, `"NotApplicable"`, `"IpAddress"`, `"P2"`. Values in requests (`status`, `outcome`, `view`) are matched ignoring case. |
| TLP | The standard label: `"TLP:CLEAR"`, `"TLP:GREEN"`, `"TLP:AMBER"`, `"TLP:AMBER+STRICT"`, `"TLP:RED"` (`Tlp.Label`). |
| Dates | `yyyy-MM-dd` for a day (`"2026-11-05"`). In a path or query, `today` also works where a day is asked for; it means the current brief date: today, or the next business day on a weekend or holiday (`OrgClock.CurrentBriefDate`). |
| Times | ISO 8601 with an offset, in UTC: `"2026-11-05T08:14:09.123+00:00"`. |
| Nulls | Written out, not omitted: `"assignee": null`. |
| Action numbers | The number without its prefix: A-21 is `21`. |
| Ids | GUIDs as strings: `"5b0c5c86-3a0a-4f3e-9a54-0c1d2e3f4a5b"`. |
| Caching | Every endpoint's response, errors included, carries `Cache-Control: private, no-store`. |

## Errors, rate limits and pagination

### Errors

Refusals are RFC 9457 problem details (`application/problem+json`). The endpoint filter `ApiEndpoints.Errors` turns
the services' exceptions into them:

| Status | When | Comes from |
|---|---|---|
| 400 Bad Request | A bad day, view, status, outcome, key, value or note; a day whose numbers are fixed; a retired metric | `ArgumentException`, `InvalidOperationException`, the endpoints' own checks |
| 401 Unauthorized | No credentials, or a token that's unknown, revoked or expired. No body. `WWW-Authenticate: Bearer` for a bad token, `Negotiate` when no token was sent | The authentication handlers |
| 403 Forbidden | The token lacks the endpoint's scope, or the caller lacks a permission the service checks | The scope filter, `ForbiddenException` |
| 404 Not Found | No such brief, action, file or metric key, or an action above the token's ceiling | The endpoints, `KeyNotFoundException` |
| 409 Conflict | Someone changed the action at the same moment; read it again and retry | `StaleEditException` |
| 415, 400 | A body that isn't JSON, or can't be read as the endpoint's type. These come from ASP.NET Core's binding, without a problem body | The framework |
| 429 Too Many Requests | The caller's rate limit is spent. No body and no `Retry-After` | The rate limiter |

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.4",
  "title": "Forbidden",
  "status": 403,
  "detail": "This token doesn't have the actions:write scope."
}
```

Read `status` and `detail`. `detail` is written for a person and can be shown or logged as it is. Treat any other
member as optional.

### Rate limits

Calls are limited **per caller to 120 a minute**: a token bucket of 120 that refills each minute, with no queue
(`Program.cs`, the `api` rate-limit policy). The caller is the token (by its id) or the Windows account. A call over
the limit gets 429 at once; wait for the next minute. The limit is meant for a playbook's steady use, not a scrape.

### Pagination

There is none. Each list is bounded instead:

| Endpoint | Bound |
|---|---|
| `GET /actions?view=open` and `overdue` | The actions open now (Open, InProgress, Blocked, Tracking) |
| `GET /actions?view=closed` | Closed in the last 90 days |
| `GET /metrics` | At most three years (`MetricsService.MaxRangeDays`, 1,098 days) between `from` and `to` |
| `GET /stack` | The products that aren't retired |

## Endpoints

Paths below are relative to `/api/v1`. All are in `src/Tide.Web/Api/ApiEndpoints.cs` (`MapTideApi`) and call
`ApiService` (`src/Tide.Application/Api/ApiService.cs`) unless noted.

| Method | Path | Scope | Summary |
|---|---|---|---|
| GET | `/briefs/{day}` | `briefs:read` | A brief as the team edition shows it |
| GET | `/actions` | `actions:read` | Open, overdue or recently closed actions |
| GET | `/actions/{number}` | `actions:read` | One action with its live files |
| GET | `/actions/{number}/files/{fileId}` | `actions:read` | Download a file on the action |
| PATCH | `/actions/{number}` | `actions:write` | Change an action's status, with an outcome and a note |
| GET | `/stack` | `stack:read` | Our stack's products |
| GET | `/metrics` | `metrics:read` | The opening metrics and their values over a range |
| POST | `/metrics` | `metrics:write` | Enter a day's value for one metric |
| POST | `/triage` | `triage:propose` | Propose an item for the triage inbox |
| POST | `/detections` | `detections:write` | Replace the caller's detection rules |
| GET | `/audit` | `audit:read` | The audit log after a point in time, oldest first, paged (`AuditFeedService`) |
| GET | `/openapi.json` | none | The OpenAPI 3.1 description |

### GET /briefs/{day}

A brief as the team edition shows it, cut at the lower of the team edition's ceiling and the token's
(`ApiService.BriefAsync`, through `BriefEditions.Build`).

**Path parameter:** `day`, as `yyyy-MM-dd` or `today`.

**Response 200:**

```json
{
  "day": "2026-11-05",
  "status": "Sent",
  "ceiling": "TLP:GREEN",
  "marking": "TLP:GREEN",
  "intro": "Two items this morning; one needs a sweep.",
  "articles": [
    {
      "id": "5b0c5c86-3a0a-4f3e-9a54-0c1d2e3f4a5b",
      "title": "Loader campaign abuses a fake browser update",
      "tlp": "TLP:GREEN",
      "marking": "TLP:GREEN",
      "classification": "Threat",
      "priority": "P2",
      "bottomLine": "A loader spreads through a fake update page; sweep for its domains.",
      "bullets": [
        { "text": "Delivered through compromised news sites.", "tlp": "TLP:GREEN" }
      ],
      "whyItMatters": null,
      "recommendedActions": "Block the domains at the proxy and sweep 30 days of DNS logs.",
      "cves": [],
      "indicators": [
        { "type": "Domain", "value": "update-check.example.net" },
        { "type": "FileHash", "value": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" }
      ],
      "actions": [
        { "number": 21, "title": "Sweep DNS logs for the loader's domains", "team": "Cyber Defense", "dueDate": "2026-11-07", "status": "Open" }
      ],
      "sourceUrl": "https://news.example.org/loader-campaign",
      "withheldParts": 1,
      "confidence": "Moderate",
      "confidenceBasis": null
    }
  ],
  "withheldArticles": 1,
  "finishedAs": "emailed"
}
```

| Field | Meaning |
|---|---|
| `status` | `Draft`, `Ready`, `Presented` or `Sent`. |
| `ceiling` | The ceiling this response was cut at. |
| `marking` | The highest marking of what the cut carries (the team edition's marking). |
| `intro` | The brief's intro, or null when it's blank or above the ceiling. The team's opening note is never included. |
| `articles` | In the brief's running order. Screenshots aren't included. |
| `articles[].tlp`, `marking` | The article's own TLP, and the highest marking of what's shown of it. |
| `articles[].classification`, `priority` | `Informational` or `Threat`; `P1` to `P4`, or null. |
| `articles[].bullets[].tlp` | The bullet's effective TLP: its own or the article's, whichever is higher. |
| `articles[].whyItMatters` | Null when it's blank or above the ceiling. |
| `articles[].indicators[].type` | `Account`, `Host`, `IpAddress`, `Domain`, `Url`, `FileHash`, `FileName`, `EmailAddress`, `Process`, `RegistryKey`, `Other`, `CommandLine` or `CryptoWallet`. |
| `articles[].actions` | The actions raised from the article, cancelled ones left out. |
| `articles[].withheldParts` | Bullets, screenshots, "why it matters" and the confidence's "based on" line left out for the ceiling. |
| `articles[].confidence` | `Low`, `Moderate` or `High`: how sure the team is of the assessment. Null when none is set. |
| `articles[].confidenceBasis` | What the confidence is based on. Null when it's blank or above the ceiling (it has its own TLP). |
| `withheldArticles` | Articles left out whole. |
| `finishedAs` | For a Sent brief: `emailed`, `distributed` (marked distributed with email off) or `notSent` (finished as not sent). One emailed after either reads `emailed`. Null until it's Sent. |

**Status codes:** 200; 400 for a day that isn't `yyyy-MM-dd` or `today`; 403 without the scope or `ReadTeamEdition`;
404 when there's no brief that day.

### GET /actions

The actions in one view, through `ActionService.ListAsync`.

**Query parameter:** `view` (optional): `open` (default), `overdue` or `closed`. `open` is every open action;
`overdue` is open and past due; `closed` is closed in the last 90 days. Other views (`mine`, `myTeams`) are refused
with 400.

**Order:** open and overdue by due date (none last), then priority, then number; closed newest closed first.

**Response 200:** an array of actions. `files` is always null in a list.

```json
[
  {
    "number": 21,
    "title": "Sweep DNS logs for the loader's domains",
    "kind": "IocSweep",
    "priority": "P2",
    "status": "Open",
    "outcome": null,
    "team": "Cyber Defense",
    "assignee": "Dana Whitfield",
    "dueDate": "2026-11-07",
    "closedDate": null,
    "articleId": "5b0c5c86-3a0a-4f3e-9a54-0c1d2e3f4a5b",
    "files": null
  }
]
```

| Field | Values |
|---|---|
| `kind` | `IocSweep`, `ThreatHunt`, `Block`, `PatchRemediate`, `ConfigChange`, `Awareness`, `Outreach`, `Other` |
| `priority` | `P1` to `P4` |
| `status` | `Open`, `InProgress`, `Blocked`, `Tracking` (handed to others and followed: still open), `Done`, `Cancelled`, `NotApplicable` |
| `outcome` | Null while open or closed without one; otherwise `NoHits`, `HitsEscalated`, `Remediated`, `Blocked`, `RiskAccepted`, `NotAffected`, `Answered`, `Other` |
| `assignee` | The assignee's display name, or null |
| `articleId` | The article it was raised from, or null |

**TLP:** for a token, an action raised from an article above the ceiling is left out.

**Status codes:** 200; 400 for an unknown view; 403.

### GET /actions/{number}

One action by its number, with its live files: those added to the action and those attached to its comments
(`ApiService.ActionAsync`).

**Response 200:** an action as above, with `files` filled:

```json
{
  "number": 21,
  "title": "Sweep DNS logs for the loader's domains",
  "kind": "IocSweep",
  "priority": "P2",
  "status": "InProgress",
  "outcome": null,
  "team": "Cyber Defense",
  "assignee": "Dana Whitfield",
  "dueDate": "2026-11-07",
  "closedDate": null,
  "articleId": "5b0c5c86-3a0a-4f3e-9a54-0c1d2e3f4a5b",
  "files": [
    {
      "id": "0e7a9a52-61f1-4c3b-8f0e-2b9c1d4e5f60",
      "name": "sentinel-results.csv",
      "size": 18342,
      "sha256": "3a7bd3e2360a3d29eea436fcfb7e44c735d117c42d1c1835420b6b9942dd4f1b",
      "contentType": "application/octet-stream",
      "declaredType": "text/csv",
      "addedBy": "Dana Whitfield",
      "addedAt": "2026-11-05T13:02:44.512+00:00",
      "description": "Query output, 30 days",
      "source": "action",
      "commentId": null,
      "risky": false,
      "riskReason": null,
      "downloadUrl": "/api/v1/actions/21/files/0e7a9a52-61f1-4c3b-8f0e-2b9c1d4e5f60"
    }
  ]
}
```

| File field | Meaning |
|---|---|
| `size` | Bytes. |
| `sha256` | Lower-case hex SHA-256 of the bytes as they arrived, or null when none was recorded. |
| `contentType` | What the bytes are: an image's type (`image/png`, `image/jpeg`, `image/gif`, `image/webp`) when they're a real raster image, else `application/octet-stream`. |
| `declaredType` | What the uploader's browser said, when recorded. Never trusted. |
| `source`, `commentId` | `action` (added to the action) or `comment` (attached to the comment `commentId`). |
| `risky`, `riskReason` | Whether the file can run or carry something that runs, judged by its name, declared type and first bytes, and why. |
| `downloadUrl` | Under the API, with the app's path base. Held to the same scope and ceiling. |

**Status codes:** 200; 403; 404 when there's no such action, or (for a token) it was raised from an article above the
ceiling.

### GET /actions/{number}/files/{fileId}

Downloads one live file on the action or one of its comments (`ApiService.OpenFileAsync`, then
`ActionFileService.OpenAsync`).

**Query parameter:** `zip` (optional, boolean). `true` returns the file inside a zip with the password `infected`, in
classic ZipCrypto so any zip tool opens it. Use it for a `risky` file: the zip stops it running on arrival and keeps
antivirus from deleting it. When the server's `Files:ZipDownloads` is `Always`, every file comes zipped, whatever `zip`
says. A person signed in with Windows (not a token) gets the zip whenever the app's own download would send it: a
`risky` file under `RiskyOnly`, whatever `zip` says. A token gets the file as it is unless it asks for the zip.

**Response 200:** the bytes as an attachment, `application/octet-stream` (or `application/zip` with `zip=true`, or
under `Files:ZipDownloads=Always`, or for a person when the zip comes first),
under the name it was added with (`<name>.zip` zipped). Headers: `Cache-Control: private, no-store`,
`X-Content-Type-Options: nosniff`, `Content-Security-Policy: sandbox; default-src 'none'`.

**Status codes:** 200; 403; 404 when the action isn't there for the caller or the file isn't a live file on it.

### PATCH /actions/{number}

Changes an action's status, with an outcome when closing it and a note. Nothing else about the action changes: not
its title, team, assignee or due date (`ApiService.UpdateActionAsync`, then `ActionService.SetStatusAsync`).
The status the action already has, with no note (and, when it's closed, the outcome it has), changes nothing: no
history line, and an edit a colleague has open still saves.

**Request body:**

```json
{
  "status": "Done",
  "outcome": "NoHits",
  "note": "Swept 30 days of DNS logs in Sentinel: no hits. XSOAR incident 4411."
}
```

| Field | Required | Rules |
|---|---|---|
| `status` | Yes | `Open`, `InProgress`, `Blocked`, `Tracking`, `Done`, `Cancelled` or `NotApplicable`. Moving to `Open`, `InProgress` or `Blocked` when that takes the team over an active limit set to refuse is answered 400; a team that warns takes the `note` as the reason. |
| `outcome` | To close it `Done` | One of the outcomes for the action's kind (below). Optional for `Cancelled` and `NotApplicable`; ignored for an open status. |
| `note` | No | At most 2,000 characters. Kept with the closure, and in the action's history. |

| Kind | Outcomes it may close `Done` with |
|---|---|
| `IocSweep`, `ThreatHunt` | `NoHits`, `HitsEscalated`, `Other` |
| `PatchRemediate`, `ConfigChange` | `Remediated`, `NotAffected`, `RiskAccepted`, `Other` |
| `Block` | `Blocked`, `NotAffected`, `RiskAccepted`, `Other` |
| `Awareness` | `Remediated`, `NotAffected`, `Other` |
| `Outreach` | `Answered`, `NotAffected`, `Other` |
| `Other` | Any |

(`ActionService.KindOutcomes`. An action already closed with an outcome outside its kind's list may keep it.)

**No hits from a token.** A token closing a sweep or hunt `Done` with `NoHits` reports a search its caller ran outside
TIDE (the SOAR example below), so it needs no hunt query on record. The history line says the result was reported by
the token, by name. A query that is on record still counts: if any query wasn't run or found hits, the request is
refused (400). A person signed in with Windows closes no hits as in the app, from the action's Hunt queries card,
after a query there has been run and found nothing.

Closing an open action sets its closed date to today. Moving a closed action to an open status reopens it and clears
the outcome. The change is a line in the action's history and an audit entry under the caller's name; colleagues'
open pages update at once.

**Response 200:** the action after the change, with its files, as in `GET /actions/{number}`.

**Status codes:** 200; 400 for a missing or unknown status, an outcome the kind doesn't take, `Done` without an
outcome, a note over 2,000 characters, or `NoHits` on a sweep or hunt with a query on record that wasn't run or
found hits (for a person, also with no query on record); 403 without the scope (or, for a person, without the right to work the
action); 404; 409 when someone changed it at the same moment.

### GET /stack

Our stack: the products the organization runs, through `StackService.ListAsync`.

**Response 200:**

```json
[
  {
    "id": "a4f0e1d2-7c3b-4b5a-9e8f-1a2b3c4d5e6f",
    "name": "Ivanti Connect Secure",
    "otherNames": "Pulse Secure",
    "versions": "22.7R2",
    "notes": null,
    "team": "Network",
    "articles": 4,
    "openActions": 1
  }
]
```

`notes` is internal (AMBER): null unless the token's own ceiling is AMBER or higher (a person gets it). `articles` and
`openActions` count everything about the product, at every marking; they name nothing.

**Status codes:** 200; 403.

### GET /metrics

The opening metrics and their values between two days (`MetricsService.HistoryAsync`).

**Query parameters:** `from` and `to`, each `yyyy-MM-dd` or `today` (the current brief day). The defaults are 30 days before today and today. Given
the wrong way round they're swapped. At most three years apart.

**Response 200:**

```json
{
  "from": "2026-10-06",
  "to": "2026-11-05",
  "metrics": [
    { "id": "c1d2e3f4-a5b6-4c7d-8e9f-0a1b2c3d4e5f", "key": "phish-reported", "name": "Phishing emails reported", "format": "Count" },
    { "id": "d2e3f4a5-b6c7-4d8e-9f0a-1b2c3d4e5f60", "key": "edr-coverage", "name": "EDR coverage", "format": "Percent" }
  ],
  "values": [
    { "key": "phish-reported", "day": "2026-11-05", "value": 42, "note": null },
    { "key": "edr-coverage", "day": "2026-11-05", "value": 97.5, "note": "Two servers rebuilding" }
  ]
}
```

`metrics` lists every metric, retired ones too, in the Metrics page's order. `format` is `Count`, `Percent`, `Hours`
or `Number`; a `Percent` value is the number shown before the % sign (97.5 means 97.5%). `values` has one entry per
metric per business day that has a value, oldest first.

**Status codes:** 200; 400 for a day that won't parse or a range over three years; 403.

### POST /metrics

Enters one metric's value for one day, as typing it on the Metrics page would (`ApiService.SetMetricAsync`, then
`MetricsService.SaveValueAsync`, or `SaveNumberAsync` when no note is sent).

**Request body:**

```json
{ "key": "phish-reported", "day": "2026-11-05", "value": 42, "note": "From the SIEM's daily count" }
```

| Field | Required | Rules |
|---|---|---|
| `key` | Yes | The metric's key, matched ignoring case. The keys are on the Metrics administration page and in `GET /metrics`. |
| `day` | Yes | `yyyy-MM-dd`. A business day: a weekend is refused. (`today` isn't accepted in a body.) |
| `value` | Yes | A number, rounded to four decimal places. |
| `note` | No | At most 300 characters, on one line. Left out or blank, the day's saved note stays as it is. |

The value is marked as entered by hand, so a later CSV import leaves it alone. Once that day's brief has been sent its
numbers are fixed: a token gets 400, and only an administrator can correct them.

**Response:** 204 No Content.

**Status codes:** 204; 400 when a field is missing, the day is a weekend, the number is too large, the note is too
long, the metric is retired, or the day's brief has been sent; 403; 404 when no metric has that key.

### POST /triage

Proposes an item for the triage inbox (`IntakeService.ProposeAsync`). An analyst still decides it, as with any feed
item.

**Request body:**

```json
{
  "title": "Sentinel: rare outbound connections to a newly registered domain",
  "url": "https://siem.example.org/alerts/77",
  "summary": "12 hosts contacted update-check.example.net in the last hour."
}
```

| Field | Required | Rules |
|---|---|---|
| `title` | Yes | 1 to 500 characters. |
| `url` | Yes | An http or https address. Items are kept once per canonical address. |
| `summary` | No | Cut to 2,000 characters. CVE ids in the title or summary are picked up as for a feed item. |

The item comes in under a source named after the caller ("Sentinel automation (API)"; the name is cut to 90
characters before " (API)"). The source is made on the first proposal, of kind `Api`, and is never polled. An
administrator can rename it: the caller's proposals keep coming in under it, at its TLP. A token with another name is
another caller, with its own source.

**Response 201 Created:** the item is new. `Location` is the item's place in the triage inbox
(`<path base>/triage?at=<id>`), a page for a person, not an API address.

```json
{ "id": "6f1e2d3c-4b5a-4968-8776-5a4b3c2d1e0f" }
```

**Response 200 OK:** an item with that address is already in the inbox (a retry is safe):

```json
{ "id": null, "already": true }
```

**Status codes:** 201; 200; 400 for a missing or long title or a missing or non-http address; 403.

### POST /detections

Pushes the **full set** of detection rules the caller manages, for Reports › Coverage
(`DetectionService.PushAsync`, ADR 0017). Only names, ATT&CK technique tags, platform and whether a rule is enabled
are kept. Rules are internal and never reach an edition.

**Request body:**

```json
{
  "rules": [
    { "id": "8c1f3a2e-sentinel-001", "name": "Suspicious PowerShell download cradle", "techniques": ["T1059.001", "T1105"], "platform": "Sentinel", "enabled": true },
    { "id": "8c1f3a2e-sentinel-002", "name": "LSASS memory read by an unsigned process", "techniques": ["T1003.001"], "platform": "Sentinel", "enabled": false }
  ]
}
```

| Field | Required | Rules |
|---|---|---|
| `rules` | Yes | At least one rule with a name. |
| `rules[].id` | No | The rule's id in your system. Without one, its name is its id. Ids are matched ignoring case; a repeated id keeps the last. |
| `rules[].name` | Yes | A rule without a name is skipped. |
| `rules[].techniques` | No | ATT&CK technique ids such as `T1059` or `T1059.001`. One that isn't a technique id is dropped and reported in `problems`. |
| `rules[].platform` | No | Free text. |
| `rules[].enabled` | No | Defaults to `true`. |

**Replace semantics.** A push replaces the caller's last push and no one else's. Rules in it are added or refreshed;
the caller's rules missing from it are kept but no longer count. A token's set is keyed by the token's **name**, so a
token issued again under the same name (as each expiry needs) carries on the same set. A push stands until the next
one, however long that is. The set stops counting only when its token is revoked or expires and no active token has
the same name. A push is one audit entry with its counts.

**Response 200:**

```json
{ "added": 1, "changed": 0, "unchanged": 1, "notInImport": 3, "problems": ["LSASS memory read by an unsigned process: “T1003-1” isn't a technique id."] }
```

**Status codes:** 200; 400 when no rule has a name; 403.

### GET /audit

The audit log after a point in time, oldest first, for a SIEM to keep (`AuditFeedService`, roadmap 22.4). Each row
says who, when, the action, the kind and record changed and the **names** of the fields it changed. Never their
values: the log holds every field at every TLP, so the values stay on the audit log page (decided for 22.4: no
content in the feed). `recordKey` is the record's own key, with no content in it either: a CVE or ATT&CK technique
added to or taken off an article (`ArticleCve`, `ArticleTechnique`) gives the article's id alone, and the download of a
looked-up indicator gives `lookup`.

| Parameter | Rules |
|---|---|
| `since` | ISO 8601, such as `2026-12-01T00:00:00Z` (no offset means UTC). Rows written after it. Required on the first page. |
| `limit` | Rows a page: 500 by default, 1 to 1000. |
| `cursor` | The `next` of the page before. It carries on exactly where that page stopped, rows written in the same instant included; `since` is then ignored. |

**Response 200:**

```json
{
  "rows": [
    { "id": "6f1c…", "atUtc": "2026-12-01T08:14:03.512+00:00", "userId": "S-1-5-21-…-1107", "userName": "Ann Analyst",
      "action": "Modified", "kind": "Article", "recordType": "Article", "recordKey": "3b0e…", "fields": ["Tlp", "Title"] }
  ],
  "next": "639003812435120000.1"
}
```

`next` is null when the page reached the end: keep the last page's `next`, or the last row's `atUtc`, and ask again
later. **Status codes:** 200; 400 without `since`, or with a cursor this API didn't give; 403 without `audit:read`
(a security event, 7301).

Rows are read in the order they were stamped, not committed. A change saved in a transaction that commits after a page
was read, but stamped at or before that page's last row, isn't on a later page; in the rarer case of two rows stamped
in the very same instant, one of them can come twice. Key on `id` to drop a repeat.

### GET /openapi.json

The OpenAPI 3.1 description, as `application/json`. Any signed-in caller may fetch it.

## Webhooks

TIDE posts signed JSON to an administrator's https address when an action is raised, when one becomes overdue, and
when a brief is sent. Webhooks are **polled from the database**, not raised by the services: once a minute a
background job (`WebhookHostedService`) asks `WebhookService.DeliverDueAsync` to post what happened since each
webhook's last successful run. Nothing in the services changed for them, and a failed post loses nothing.

### Configure a webhook

In **Administration › API access** (administrators only), where the webhooks are listed with the tokens (and alone
under the Webhooks chip):

1. **+ Webhook** (`?item=new-webhook`). Give an `https` address (at most 2,000 characters) and choose one or more events, then:
   - **Carries up to**: the highest TLP whose content it carries. GREEN by default; never above the team edition's
     ceiling, and never RED. See [TLP](#tlp) below.
   - **Above that**: post the event without its title or subject (the default), or post nothing.
   - **Format**: TIDE's JSON (for a SOAR or a ticket queue), Microsoft Teams, or Slack. See
     [Teams and Slack](#teams-and-slack).
   - **Actions for**: the owning teams whose actions it's sent (at most 30). With none chosen it gets every team's.
     A `brief.sent` isn't any one team's, so it isn't filtered. A team a webhook is filtered to is retired, not deleted,
     when an administrator removes it, and the page lists it as "(retired)" so it can be unticked; a filter that names
     a team gone some other way shows it as "a removed team" to untick. Neither is dropped unseen, which would widen
     the filter to every team.

   TIDE shows the **signing secret once**: 64 hex characters. Copy it into the receiver; TIDE keeps it encrypted with
   the server's data protection keys (`DataProtection:KeyPath`) and can't show it again.
2. **Choose it** in the list: its inspector's form holds its ceiling, format and teams; **Save the webhook** saves them.
   The address and events can't be changed: add another webhook instead. Only what was changed on the form is saved,
   so another administrator's change since the page listed the webhook stands. A setting changed on the form that they
   changed too is refused with a message, the list is read again, and the form starts from theirs.
3. **Send a test.** Posts a `ping` event now, in the webhook's format, and shows the status the address answered.
4. **Turn off / Turn on.** A webhook turned back on starts from that moment: what happened while it was off isn't sent
   in a burst. Turning on one that's already on (another administrator turned it on after the page listed it) changes
   nothing, so what it hasn't sent yet is still sent.
5. **Remove** deletes it.

If another administrator removed a webhook after the page listed it, any of these says so in a message and the list
is read again; a token or secret still on show stays.

Each webhook's row and its inspector show its last post: its HTTP status and time, or the error. If the server's data protection
keys are lost or replaced, the secret can't be read: every post fails with "The signing secret can't be read", and
the webhook must be added again.

A new webhook starts from the moment it's added. Its first run also posts the actions that fell due yesterday and are
still open, if it takes `action.overdue`.

### Events

| Event | When | `id` (also `X-Tide-Event-Id`) | `data` |
|---|---|---|---|
| `action.raised` | An action is created | `action.raised:<action id>` | An action |
| `action.overdue` | An open action's due date has passed: once per due date, at the first run of the next day. One already past its due date when it's reopened, has its due date moved back, or is raised with a past one is posted at the first run of the day after that change, and so is one that fell due while it was deleted, once it's restored; other changes while it's overdue (assigned, moved between open statuses, escalated) don't post it again | `action.overdue:<action id>:<due date>` | An action |
| `brief.sent` | One edition of a brief, or a flash of one article, has gone to the relay (one event per edition sent; test sends never) | `brief.sent:<send id>` | A send |
| `ping` | Send a test, only | `ping:<random guid>` | `{ "message": "A test from TIDE." }` |

### TLP

No receiver gets more than the team edition's readers: an action raised from an article above the team edition's
ceiling is never posted, raised or overdue. Each webhook then has **its own ceiling**, as its receiver (a Teams
channel, a partner's ticket queue, a cloud SOAR) may be wider than that edition's list. It's GREEN for a new webhook,
can be set no higher than the team edition's ceiling, and can never be RED. Should the team edition's ceiling be
lowered below a webhook's, the webhook is held to the team edition's (the page shows the lower one).

An event above the webhook's ceiling is posted **without its content**, or not at all, as the webhook is set:

| Event | Above the ceiling, the post carries | Left out |
|---|---|---|
| `action.raised`, `action.overdue` | `number`, `label`, `status`, `team`, `dueDate`, `url`, `marking`, `redacted: true` | `title`, `priority` |
| `brief.sent` | `briefDate`, `edition`, `marking`, `sentAtUtc`, `url`, `flash`, `articleId`, `redacted: true` | `subject` |

Its `summary` says which team, which number and where to look: `A-123 raised for Network, marked AMBER: open TIDE`.
A webhook set to post nothing above its ceiling passes such an event as if it were sent; it isn't posted later.

Each action posted carries `marking`, its article's TLP, or null when it has no article (an unmarked action is never
above a ceiling). A brief's `marking` is the send's own marking.

**On upgrade** (the `WebhookCeiling` migration), a webhook made before webhooks had their own ceiling is given the
team edition's ceiling at that moment (the saved one, or AMBER+STRICT), and posts as before. The one exception: where
the team edition's ceiling is RED, the webhook gets AMBER+STRICT (a webhook never carries RED), so an action raised from
a RED article, posted whole before, is now posted redacted. The page marks it
"Ceiling carried over from the team edition: review" until an administrator saves it with **Change**.

### Payloads

A webhook in TIDE's JSON format posts the same envelope for every event. `sentAtUtc` is when this post was made; a
repeat has a later one. `summary` is the event in one line, as a Teams or Slack post shows it.

```json
{
  "id": "action.raised:0b1c2d3e-4f50-4617-8293-a4b5c6d7e8f9",
  "event": "action.raised",
  "sentAtUtc": "2026-11-05T09:41:30.2219876+00:00",
  "summary": "A-21 raised for Cyber Defense: Sweep DNS logs for the loader's domains",
  "data": {
    "number": 21,
    "label": "A-21",
    "title": "Sweep DNS logs for the loader's domains",
    "priority": "P2",
    "status": "Open",
    "team": "Cyber Defense",
    "dueDate": "2026-11-07",
    "url": "https://tide.example.org/actions/21",
    "marking": "TLP:GREEN",
    "redacted": false
  }
}
```

`action.overdue` has the same `data`. `url` is built from `App:BaseUrl`; with that setting blank it's a bare path
(`/actions/21`). `team` and `dueDate` can be null. Above the webhook's ceiling, `data` is the redacted one in
[TLP](#tlp):

```json
{
  "id": "action.raised:0b1c2d3e-4f50-4617-8293-a4b5c6d7e8f9",
  "event": "action.raised",
  "sentAtUtc": "2026-11-05T09:41:30.2219876+00:00",
  "summary": "A-21 raised for Cyber Defense, marked AMBER: open TIDE",
  "data": {
    "number": 21,
    "label": "A-21",
    "status": "Open",
    "team": "Cyber Defense",
    "dueDate": "2026-11-07",
    "url": "https://tide.example.org/actions/21",
    "marking": "TLP:AMBER",
    "redacted": true
  }
}
```

```json
{
  "id": "brief.sent:9a8b7c6d-5e4f-4a3b-2c1d-0e9f8a7b6c5d",
  "event": "brief.sent",
  "sentAtUtc": "2026-11-05T11:05:12.0084512+00:00",
  "summary": "The security team edition of the 2026-11-05 brief was sent: TIDE brief, Thursday 5 November 2026",
  "data": {
    "briefDate": "2026-11-05",
    "edition": "Team",
    "subject": "TIDE brief, Thursday 5 November 2026",
    "marking": "TLP:AMBER",
    "sentAtUtc": "2026-11-05T11:04:31.5531004+00:00",
    "url": "https://tide.example.org/briefs/2026-11-05",
    "flash": false,
    "articleId": null,
    "redacted": false
  }
}
```

`edition` is `Team` or `Public` (the company-wide edition). `data.sentAtUtc` is when the send began. A flash (one
article sent out of cycle, ADR 0032) is a `brief.sent` too, with `flash` true and `articleId` the article's id (a GUID);
its `briefDate` is the day it was flashed, its `subject` names the article, its `url` is the article's
(`/articles/<id>`), and its `summary` reads `A flash in the security team edition was sent on 2026-11-05: ...`. For a
brief, `flash` is false and `articleId` null. A `ping` carries `summary` and `data: { "message": "A test from TIDE." }`.

### Teams and Slack

A webhook can post in a channel's own format instead, so a Teams or Slack channel shows "brief sent" and "action raised
for your team" without a flow to transform TIDE's JSON. Each post is the `summary` line, the marking under it (when
there is one) and an **Open in TIDE** button. The same ceiling and redaction apply, and the button's link names only
the record (`/actions/21`, `/briefs/2026-11-05`, a flash's `/articles/<id>`), never its content.

| Format | Receiver | Body |
|---|---|---|
| Microsoft Teams | A Teams Workflows flow started by "When a Teams webhook request is received", posting a card to a channel | `{ "type": "message", "attachments": [ { "contentType": "application/vnd.microsoft.card.adaptive", "content": <an Adaptive Card 1.4> } ] }` |
| Slack | A Slack app's incoming webhook | `{ "text": <the summary>, "blocks": [ section, context (the marking), actions (the button) ] }`, with `&`, `<` and `>` escaped as Slack asks |

Teams and Slack don't check TIDE's signature (it's still sent, with the other headers). Treat the address as a secret,
since anyone holding it can post to the channel, and use the channel's own controls on who can read it. Those posts are
notifications about TIDE's own records, in a channel the organization runs.

### Headers and signing

| Header | Value |
|---|---|
| `Content-Type` | `application/json; charset=utf-8` |
| `X-Tide-Event` | The event name |
| `X-Tide-Event-Id` | The event's id, the same as the body's `id` |
| `X-Tide-Timestamp` | Unix time in seconds when this post was made |
| `X-Tide-Signature` | `sha256=` and the lower-case hex HMAC-SHA256 of `<X-Tide-Timestamp>.<body>` |

The HMAC key is the **UTF-8 bytes of the secret as shown** (the 64-character hex string itself, not the 32 bytes it
spells). The message is the timestamp header's value, a full stop, and the raw body bytes exactly as received
(`WebhookService.Sign`). To verify:

1. Read the raw body before any JSON parsing; re-serialised JSON won't match.
2. Refuse a timestamp more than a few minutes from your clock (five is a sensible window). Each post, retries
   included, is signed afresh with its own time, so a window doesn't reject retries.
3. Compute the signature and compare it with `X-Tide-Signature` in constant time.
4. Drop an `id` you've already handled: delivery is at least once.
5. Answer 2xx within 15 seconds, and do slow work afterwards.

**PowerShell** (Windows PowerShell 5.1 and PowerShell 7):

```powershell
function Test-TideSignature {
    param(
        [Parameter(Mandatory)] [string] $Secret,      # the 64-character secret as TIDE showed it
        [Parameter(Mandatory)] [string] $Timestamp,   # X-Tide-Timestamp
        [Parameter(Mandatory)] [byte[]] $Body,        # the raw request body
        [Parameter(Mandatory)] [string] $Signature,   # X-Tide-Signature
        [int] $ToleranceSeconds = 300
    )
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    if ([math]::Abs($now - [long]$Timestamp) -gt $ToleranceSeconds) { return $false }

    [byte[]] $message = [Text.Encoding]::UTF8.GetBytes("$Timestamp.") + $Body
    $hmac = [System.Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($Secret))
    try { $hash = $hmac.ComputeHash($message) } finally { $hmac.Dispose() }
    $expected = [Text.Encoding]::ASCII.GetBytes('sha256=' + (-join ($hash | ForEach-Object { $_.ToString('x2') })))
    $actual = [Text.Encoding]::ASCII.GetBytes($Signature)

    # Constant-time comparison.
    if ($expected.Length -ne $actual.Length) { return $false }
    $diff = 0
    for ($i = 0; $i -lt $expected.Length; $i++) { $diff = $diff -bor ($expected[$i] -bxor $actual[$i]) }
    return $diff -eq 0
}
```

**Python** (3.8 or later):

```python
import hashlib
import hmac
import time


def verify_tide_signature(secret: str, timestamp: str, body: bytes, signature: str, tolerance: int = 300) -> bool:
    """secret: the 64-character secret as TIDE showed it. body: the raw request body bytes."""
    try:
        if abs(time.time() - int(timestamp)) > tolerance:
            return False
    except ValueError:
        return False
    digest = hmac.new(secret.encode("utf-8"), timestamp.encode("ascii") + b"." + body, hashlib.sha256).hexdigest()
    return hmac.compare_digest("sha256=" + digest, signature)


# Flask, for example:
# @app.post("/hooks/tide")
# def tide_hook():
#     if not verify_tide_signature(SECRET, request.headers["X-Tide-Timestamp"], request.get_data(),
#                                  request.headers["X-Tide-Signature"]):
#         abort(401)
#     event = request.get_json()
#     ...
#     return "", 204
```

**C#** (.NET 6 or later):

```csharp
using System.Security.Cryptography;
using System.Text;

public static class TideWebhook
{
    /// <summary>secret: the 64-character secret as TIDE showed it. body: the raw request body bytes.</summary>
    public static bool Verify(string secret, string timestamp, byte[] body, string signature, TimeSpan? tolerance = null)
    {
        if (!long.TryParse(timestamp, out var seconds)) return false;
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (age.Duration() > (tolerance ?? TimeSpan.FromMinutes(5))) return false;

        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message, prefix.Length);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message);
        var expected = Encoding.ASCII.GetBytes("sha256=" + Convert.ToHexString(hash).ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signature));
    }
}

// ASP.NET Core minimal API, for example:
// app.MapPost("/hooks/tide", async (HttpRequest request) =>
// {
//     using var buffer = new MemoryStream();
//     await request.Body.CopyToAsync(buffer);
//     if (!TideWebhook.Verify(secret, request.Headers["X-Tide-Timestamp"]!, buffer.ToArray(), request.Headers["X-Tide-Signature"]!))
//         return Results.Unauthorized();
//     // parse buffer as JSON, drop a repeated "id", queue the work
//     return Results.NoContent();
// });
```

### Delivery, timing and retries

```mermaid
sequenceDiagram
    participant J as WebhookHostedService
    participant W as WebhookService
    participant DB as Database
    participant R as Receiver
    loop every minute
        J->>W: DeliverDueAsync
        W->>DB: enabled webhooks
        loop each webhook
            W->>DB: actions raised and briefs sent after its watermark<br/>and at least 30 seconds ago, at or under the team ceiling
            loop oldest first, at most 100
                W->>R: POST signed JSON, 15 second limit
                alt 2xx
                    R-->>W: 2xx
                    W->>W: move the watermark past this event
                else error, timeout or redirect
                    R-->>W: failure
                    W->>W: stop this webhook's run
                end
            end
            opt first run of a new day, if still succeeding
                W->>DB: open actions that fell due since the last overdue run
                W->>R: POST each action.overdue
            end
            W->>DB: save watermarks and the last result
        end
    end
```

- **Cadence.** The job runs at start-up, then every minute (`WebhookHostedService.PollInterval`). It's listed in
  Administration › System › Diagnostics as "Webhooks".
- **Settle delay.** An action raised or a brief sent is posted only once it's at least **30 seconds** old
  (`WebhookService.SettleDelay`), so a save stamped just before a run but not yet committed is never passed by the
  watermark. A brief send still going to the relay holds the watermark until it's marked sent (up to 15 minutes,
  `SendOutcome.InFlight`, after which a stuck send no longer holds it). Expect an event 30 to 90 seconds after it
  happens; `action.overdue` comes at the first run after midnight in the organization's time zone.
- **Order.** Oldest first, per webhook. Each webhook has its own watermark, so one failing receiver doesn't hold up
  the others.
- **Batching.** Per webhook a run posts at most 100 `action.raised` and `brief.sent` events (more only to finish
  events stamped at the same moment, such as actions raised in one save) and at most 100 `action.overdue` posts, so a
  backlog drains over several runs.
- **Time budget.** Every post a run makes, of every kind, starts within **5 minutes** of the run's start
  (`WebhookService.RunBudget`, timed on the monotonic clock, so a wall-clock correction can't stretch it). A run
  therefore ends within the budget plus one post (15 seconds at most) plus the remaining webhooks' bookkeeping: each
  still reads what's due and saves its watermarks and last result, posting nothing once the budget is spent. That's
  well under the job's 15-minute hang limit; a slow receiver could otherwise hold a run for most of half an hour. Each webhook in turn gets
  an even share of what's left, so one slow receiver doesn't hold up the others. A webhook whose share is spent stops
  before its next post, even among events stamped at one moment or due the same day, and the next run goes on from the
  post after the last that went (the webhook's `MomentCursor` and `OverdueCursor`): nothing is skipped or sent twice.
  The log says so at Information.
- **Failure.** A post fails on any status outside 200 to 299, a timeout (15 seconds), a connection error, or a
  redirect (redirects aren't followed; a 3xx is reported). The webhook's run stops at its first failure; the next run,
  a minute later, tries again from the same event with the **same `id`**, and posts nothing that already went before it. There's no back-off and no limit: it retries
  every minute until it succeeds, the webhook is turned off, or it's removed. The last error is on the page. A run in
  which any webhook's post failed is recorded as a **failed run** of the job, naming each failing address and its
  error, so Diagnostics and `/health/jobs` show it; a run's "N sent" counts only posts that got a 2xx.
- **At least once.** A run that stopped between posting and saving its watermark posts the event again. Deduplicate
  on `id`.
- **What isn't posted.** Test sends of a brief; corrections; a send a TLP slip covered before it was posted;
  actions above the team edition's ceiling; anything that happened while the webhook was off.
- **Network.** Posts use their own HTTP client (`HttpWebhookPoster`, the `webhooks` named client) with redirects off,
  not `Intake:Proxy`; the address must be https.
- **Addresses.** Posts go through the same address rule as outbound fetches (`AddressPolicy`), checked on the address
  each connection actually reaches, so a name that changes after it's checked can't redirect one. Loopback
  (`localhost`, 127.0.0.0/8, `::1`), link-local (169.254.0.0/16, the cloud metadata address 169.254.169.254 among
  them, and `fe80::/10`), unspecified and multicast addresses are always refused. Private addresses (10/8, 172.16/12,
  192.168/16, 100.64/10, IPv6 unique-local) are allowed while `Webhooks:AllowPrivateNetworks` is `true`, the default,
  since a receiver such as a SOAR platform is often internal; set it to `false` to allow only public addresses. A
  refused post fails like any other: **Test** and the webhook's last result show
  `Refused: <host> is a loopback address, which webhooks aren't sent to.` (or link-local, private, reserved), and
  nothing is sent.

Deliveries aren't in the audit log (a row a minute would bury the real ones); adding, changing and removing a webhook
is.

## Worked examples

The examples use `https://tide.example.org` and a token in an environment variable `TIDE_TOKEN`. Under an IIS
sub-path, add it (`https://intranet.example.org/tide/api/v1/...`).

### A SOAR closes an action

The playbook finished a sweep for A-21 and found nothing. Token scopes: `actions:read actions:write`. It ran the
sweep in its own SIEM, so A-21 needs no hunt query in TIDE. Its history says the no hits was reported by the token. A
query kept on A-21 that wasn't run, or that found hits, gets a 400.

```bash
# See where it stands
curl -sS https://tide.example.org/api/v1/actions/21 \
  -H "Authorization: Bearer $TIDE_TOKEN"

# Close it Done with what the sweep found
curl -sS -X PATCH https://tide.example.org/api/v1/actions/21 \
  -H "Authorization: Bearer $TIDE_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"status":"Done","outcome":"NoHits","note":"Swept 30 days of DNS logs in Sentinel: no hits. XSOAR incident 4411."}'
```

```powershell
$headers = @{ Authorization = "Bearer $env:TIDE_TOKEN" }
$body = @{ status = 'Done'; outcome = 'NoHits'; note = 'Swept 30 days of DNS logs in Sentinel: no hits. XSOAR incident 4411.' } |
    ConvertTo-Json
try {
    $action = Invoke-RestMethod -Method Patch -Uri 'https://tide.example.org/api/v1/actions/21' `
        -Headers $headers -ContentType 'application/json' -Body $body
    "A-$($action.number) is $($action.status) ($($action.outcome))"
}
catch {
    # A 400 or 409 carries problem details: show TIDE's own explanation.
    $_.ErrorDetails.Message
}
```

A 409 means someone changed the action at the same moment: read it again and decide whether to retry. To drive the
playbook from TIDE, add a webhook for `action.raised` and start the playbook from each post.

### Power BI reads the metrics

Token scope: `metrics:read`. In Power BI Desktop, **Get data › Blank query**, then the Advanced Editor:

```text
let
    Token = "tide_pat_...",
    Response = Json.Document(Web.Contents("https://tide.example.org/api/v1/metrics",
        [Query = [from = "2026-01-01", to = "2026-11-05"], Headers = [Authorization = "Bearer " & Token]])),
    Metrics = Table.FromRecords(Response[metrics]),
    Values = Table.FromRecords(Response[values]),
    Joined = Table.NestedJoin(Values, {"key"}, Metrics, {"key"}, "metric", JoinKind.LeftOuter),
    Expanded = Table.ExpandTableColumn(Joined, "metric", {"name", "format"}),
    Typed = Table.TransformColumnTypes(Expanded, {{"day", type date}, {"value", type number}})
in
    Typed
```

Keep the token in a Power BI parameter, not in the query text. For a scheduled refresh in the Power BI service, the
on-premises data gateway must reach TIDE's address. The same call from a script:

```bash
curl -sS "https://tide.example.org/api/v1/metrics?from=2026-10-01&to=2026-10-31" \
  -H "Authorization: Bearer $TIDE_TOKEN"
```

```powershell
$m = Invoke-RestMethod -Uri 'https://tide.example.org/api/v1/metrics?from=2026-10-01&to=2026-10-31' `
    -Headers @{ Authorization = "Bearer $env:TIDE_TOKEN" }
$m.values | Export-Csv -NoTypeInformation -Path .\tide-metrics-october.csv
```

A metric can also be written. Token scope `metrics:write`:

```powershell
$body = @{ key = 'phish-reported'; day = '2026-11-05'; value = 42 } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri 'https://tide.example.org/api/v1/metrics' `
    -Headers @{ Authorization = "Bearer $env:TIDE_TOKEN" } -ContentType 'application/json' -Body $body
```

### A SIEM proposes a triage item

Token scope: `triage:propose`. The token's name ("Sentinel automation") names the triage source.

```bash
curl -sS -i -X POST https://tide.example.org/api/v1/triage \
  -H "Authorization: Bearer $TIDE_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"title":"Sentinel: rare outbound connections to a newly registered domain","url":"https://siem.example.org/alerts/77","summary":"12 hosts contacted update-check.example.net in the last hour."}'
```

```powershell
$proposal = @{
    title   = 'Sentinel: rare outbound connections to a newly registered domain'
    url     = 'https://siem.example.org/alerts/77'
    summary = '12 hosts contacted update-check.example.net in the last hour.'
} | ConvertTo-Json
$result = Invoke-RestMethod -Method Post -Uri 'https://tide.example.org/api/v1/triage' `
    -Headers @{ Authorization = "Bearer $env:TIDE_TOKEN" } -ContentType 'application/json' -Body $proposal
if ($result.already) { 'Already in triage' } else { "Proposed as $($result.id)" }
```

A retry of the same `url` answers 200 with `already: true`, so a playbook can retry after a timeout.

### A detection pipeline pushes its rules

Token scope: `detections:write`. Push the whole set each time it changes: rules left out stop counting.

```bash
curl -sS -X POST https://tide.example.org/api/v1/detections \
  -H "Authorization: Bearer $TIDE_TOKEN" \
  -H "Content-Type: application/json" \
  --data-binary @rules.json
```

```powershell
# From Sigma files in a repository: id, title, and the attack.tXXXX tags
$rules = Get-ChildItem .\rules -Recurse -Include *.yml | ForEach-Object {
    $text = Get-Content $_.FullName -Raw
    [pscustomobject]@{
        id         = ([regex]::Match($text, '(?m)^id:\s*(\S+)')).Groups[1].Value
        name       = ([regex]::Match($text, '(?m)^title:\s*(.+)$')).Groups[1].Value.Trim()
        techniques = @([regex]::Matches($text, 'attack\.(t\d{4}(?:\.\d{3})?)') | ForEach-Object { $_.Groups[1].Value.ToUpper() })
        platform   = 'Sigma'
        enabled    = $true
    }
}
$body = @{ rules = @($rules) } | ConvertTo-Json -Depth 4
$result = Invoke-RestMethod -Method Post -Uri 'https://tide.example.org/api/v1/detections' `
    -Headers @{ Authorization = "Bearer $env:TIDE_TOKEN" } -ContentType 'application/json' -Body $body
"Added $($result.added), changed $($result.changed), unchanged $($result.unchanged), no longer pushed $($result.notInImport)"
$result.problems
```

### A Windows service account instead of a token

```powershell
# Run as the gMSA whose AD group is mapped to the Analyst role
Invoke-RestMethod -Uri 'https://tide.example.org/api/v1/actions?view=overdue' -UseDefaultCredentials
```

```bash
curl -sS --negotiate -u : "https://tide.example.org/api/v1/actions?view=overdue"
```

## Where it lives in code

| Concern | Where |
|---|---|
| Endpoints, scope filter, error mapping, rate-limit name | `src/Tide.Web/Api/ApiEndpoints.cs` (`MapTideApi`, `Scope`, `Errors`) |
| The OpenAPI document | `src/Tide.Web/Api/OpenApi.cs` (`OpenApi.Document`, `OpenApi.For`) |
| Token sign-in, claims, ceiling | `src/Tide.Web/Security/ApiTokenAuthentication.cs` (`ApiTokenAuthenticationHandler`) |
| Scheme selection, rate limits, the webhook HTTP client | `src/Tide.Web/Program.cs` |
| Reads and writes, TLP cuts, DTOs | `src/Tide.Application/Api/ApiService.cs` (`ApiService`, `ApiBrief`, `ApiAction`, `ApiFile`, …) |
| Scopes and tokens | `src/Tide.Application/Api/ApiTokens.cs` (`ApiScopes`, `ApiTokenService`) |
| Webhooks: events, signing, delivery | `src/Tide.Application/Api/Webhooks.cs` (`WebhookService`) |
| Webhook poster, secret protection, the job | `src/Tide.Web/Api/WebhookServices.cs` (`HttpWebhookPoster`, `DataProtectionSecrets`, `WebhookHostedService`) |
| Administration page | `src/Tide.Web/Components/Pages/Admin/ApiAdmin.razor` |
| Entities | `src/Tide.Domain/Entities/Api.cs` (`ApiToken`, `Webhook`); see [data-model.md](architecture/data-model.md) |
| IIS carve-out for `/api/v1` | `deploy/lib/TideIis.ps1` (`Get-TideAnonymousPaths`, `Get-TideCarveOutSettings`) |
| Tests | `tests/Tide.IntegrationTests/ApiTests.cs`, `DetectionTests.cs` |

Related: [security.md](architecture/security.md) for authentication and TLP enforcement as a whole,
[editions-and-tlp.md](architecture/editions-and-tlp.md) for the edition cut,
[integrations.md](operations/integrations.md) for setting up callers, and [backend.md](architecture/backend.md) for the
other HTTP endpoints and the background jobs.
