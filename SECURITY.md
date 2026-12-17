# Security policy

TIDE holds a threat-intelligence team's unpublished work and runs on a company's own servers, so a vulnerability in it
is worth reporting privately. This page says which versions get fixes, how to report one, and what happens next.

## Supported versions

Security fixes go into the **latest minor release** only: when v1.18 is current, a fix ships as v1.18.x, and v1.17 and
earlier don't get one. Pre-releases (`-alpha`, `-beta`, `-rc`) aren't supported. Upgrading is one command with a
backup and an automatic rollback ([docs/UPGRADE.md](docs/UPGRADE.md)), so the answer to a fix on an older version is
to upgrade to the latest release.

| Version | Security fixes |
|---|---|
| The latest minor release ([Releases](https://github.com/jashley92/Tide/releases/latest)) | Yes |
| Anything older, and pre-releases | No: upgrade |

## Reporting a vulnerability

Use GitHub's private vulnerability reporting:
**[Report a vulnerability](https://github.com/jashley92/Tide/security/advisories/new)** (the repository's
**Security** tab, then **Report a vulnerability**). The report is seen only by the maintainer, and not a public issue,
pull request or discussion: those are public as soon as they're posted.

Please include what you can of:

- the version (Administration › System › Updates shows it, as does `VERSION.txt` in the site folder);
- what an attacker needs first (no sign-in, a Reader, an Analyst, an API token with a given scope, access to the
  server);
- the steps, or a proof of concept, and what it gets them;
- anything that would make a fix urgent, such as signs it's being used.

Please don't test against an installation you don't own, and don't read, change or keep more of anyone's data than
you need to show the problem.

## What to expect

TIDE has one maintainer, so the response is **best effort**: there's no guaranteed time to an answer or to a fix. A
report is acknowledged in the advisory itself, kept private while a fix is made, and credited in the advisory unless
you'd rather it weren't.

When a fix ships:

- it's a normal signed release ([ADR 0022](docs/decisions/0022-releases-are-signed-with-a-pinned-key.md)), checked
  by `Upgrade-Tide.ps1` before it's installed;
- a GitHub security advisory is published for it, naming the versions affected and the one that fixes it;
- its notes in [docs/UPGRADE.md](docs/UPGRADE.md#notes), which What's new shows in the app, begin with a
  **Security fix** line, so an administrator sees it before upgrading.

How a release is made and signed: [docs/development/releasing.md](docs/development/releasing.md). How TIDE is secured:
[docs/architecture/security.md](docs/architecture/security.md).
