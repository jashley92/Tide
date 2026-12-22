# 0034. One person can be blocked, and a disabled AD account is

- **Status:** Accepted
- **Recorded:** 2026-12-22

## Context

Access comes from AD groups (ADR [0002](0002-permissions-as-code.md)), and the only way to take it from an open session
was to remove a mapping, which takes it from everyone in the group. Disabling someone's AD account wasn't a prompt way
out: Windows goes on accepting a sign-in it has already made, a circuit keeps the token it started with, and TIDE never
asked AD whether the account was still enabled.

## Decision

- **A block is a row about one person** (`AccessBlocks`): who, why, by whom, and optionally until when. It overrides
  every role. Lifted rows are kept, and both changes are audited and are security events (7310, 7311).
- **It matches the account's SID when both sides know it, and otherwise the id TIDE knows the person by**
  (`DOMAIN\sam`). A renamed account stays blocked, and a newcomer given its old name isn't.
- **It's enforced where permissions are made, and again where they're used**, from memory: as a sign-in is given its
  roles (`RoleClaimsTransformer`), as a session's are re-derived (`SessionPermissionRefresher`), and on every
  `ICurrentUser.Has`. Each asks before AD is asked anything, so a slow domain controller can't keep someone in. The
  blocks load with the role mappings (`RoleDirectory`); a new one is put in memory as it's saved, reload or no reload.
- **A 403 at the door, and the connection dropped.** `BlockedAccessMiddleware` refuses every request, `/_blazor` among
  them. `OpenConnections`, a filter on Blazor's hub, aborts the person's open connections two seconds after the block,
  by when the page has usually gone to the no-access page. Until then an open connection's own requests pass, as without
  WebSockets the page is told to go over them; the session already has no permission.
- **They see the ordinary no-access page.** Nothing tells them they were blocked.
- **TIDE asks AD** every two minutes (`Access:DirectoryCheckMinutes`) about the people using it, and as someone
  arrives. Disabled or expired blocks them; enabled again lifts that block, and only a block TIDE set itself. Not found
  needs two checks to agree. A locked account or an expired password does nothing: anyone can lock a colleague out. No
  answer does nothing, and Diagnostics says so. When three or more people, and more than a quarter of those checked
  within ten minutes, would be blocked, none is: that's more likely a fault.
- **API tokens aren't blocked.** They belong to a tool, not a session. The page lists the ones a blocked person made,
  to revoke.

## Consequences

- An administrator can't block themselves, and of two blocking each other the second is refused. A rogue administrator
  who acts first can still lock the rest out: the way back is a row changed in the database, which TIDE reads within
  30 seconds ([administration.md](../workflows/administration.md#when-no-administrator-can-get-in)).
- Blazor can't end a circuit from outside. A blocked person's circuit stays in memory, without a connection or a
  permission, until its retention ends.
- Leaving an AD group still reaches a session only with a new Windows sign-in. That's not covered here.
- A block covers TIDE. It doesn't disable the account, and an edition emailed to a mailbox still arrives.
- An older version of TIDE doesn't know the table: rolled back, blocked people get in again.
