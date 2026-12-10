# 21. Supply chain and disclosure

- **Theme:** D. Trusted by other teams
- **Horizon:** team **Next** (WSJF 3.0) · adoption **Now** (11.3)
- **Size:** S (job size 3)
- **Findings:** [S-14](../evaluation.md#security-operations-and-integrations), [S-13](../evaluation.md#security-operations-and-integrations)
  and [C-15](../evaluation.md#architecture-and-code-health) (duplicates, merged), [S-15](../evaluation.md#security-operations-and-integrations),
  building on [S-03](../evaluation.md#security-operations-and-integrations); the stale known-issues line from rejected
  C-09
- **ADRs touched:** [0022](../../decisions/0022-releases-are-signed-with-a-pinned-key.md) (extend to an SBOM),
  [0002](../../decisions/0002-permissions-as-code.md) (amend: seven roles)

## Problem

An adopting security team's procurement review asks, in order: how do we report a vulnerability, what's in the
bundle, can you rebuild it, and do your docs match the code. Today:

- There is no `SECURITY.md`, and GitHub private vulnerability reporting is off.
- Ten package references float (`10.*`, `11.*`), including `System.Security.Cryptography.Pkcs`, which signs
  releases. There's no lock file and no central package management ([Directory.Build.props](../../../Directory.Build.props)).
  A release resolves whatever is newest on the day the tag is pushed, bypassing the 7-day Dependabot cooldown
  ([dependabot.yml](../../../.github/dependabot.yml)).
- The signed bundle proves who built it, not what's in it: no SBOM, no provenance attestation
  ([release.yml](../../../.github/workflows/release.yml)), and the deploy scripts aren't Authenticode-signed
  ([UPGRADE.md](../../UPGRADE.md) uses `Unblock-File`).
- [security.md](../../architecture/security.md) says no in-app setting is a secret, while
  [StoredSecrets.cs](../../../src/Tide.Application/Settings/StoredSecrets.cs) keeps three; it lists two anonymous
  health endpoints where there are three; ADR 0002 says four roles where [Security.cs](../../../src/Tide.Application/Security/Security.cs)
  has seven. [known-issues.md](../../reference/known-issues.md) says there are no browser tests and that every hosted
  service runs in each process; both are stale.

## Who it's for

Security reviewers at adopting organizations, outside researchers, operators running `AllSigned`, and the maintainer.

## Outcome and how we'll measure it

- A reviewer finds a disclosure route, supported versions, an SBOM and a reproducible build. Measure: the checklist in
  21.5 is all yes.
- Docs match code. Measure: doc-sync tests pass; zero drift items in the next review.

## Add-ons

None. CycloneDX tooling and `actions/attest-build-provenance` run in GitHub Actions.

## Dependencies

None.

## Risks

- Lock files add noise to Dependabot PRs. Accepted: that's where version changes should be visible.
- Authenticode needs a code-signing certificate. Mitigation: 21.6 is optional and comes last.

## Features

| Id | Feature | Size |
|---|---|---|
| 21.1 | SECURITY.md and private reporting | S |
| 21.2 | Central package management and lock files | S |
| 21.3 | Signed SBOM and build provenance | S |
| 21.4 | Security doc refresh and doc-sync tests | S |
| 21.5 | The operator's promise | S |
| 21.6 | Authenticode-signed deploy scripts | S |

## Stories

### 21.1 SECURITY.md and private reporting

**As an** outside researcher, **I want** a private way to report a vulnerability, **so that** I don't have to open a
public issue.

- **Given** the repository, **when** I look for a security policy, **then** `SECURITY.md` names the supported versions
  (the latest minor release only), says to use GitHub private vulnerability reporting, and says the response is best
  effort, with no guaranteed time to an answer or a fix.
- **Given** a fix ships, **then** it's a signed release with a GitHub security advisory, and What's new marks it
  "security fix".
- **Given** README and INSTALL, **then** both link to `SECURITY.md`.

Notes: turning on private vulnerability reporting is a repository setting for the owner to change. Decided
2026-12-10: only the latest minor gets security fixes, and the response is best effort; one maintainer can't promise
a second supported line or a response time (see Open questions).

### 21.2 Central package management and lock files

**As a** maintainer, **I want** exact package versions and lock files, **so that** a tag rebuilds the same binaries CI
tested.

- **Given** `Directory.Packages.props` with exact versions and `RestorePackagesWithLockFile`, **when** CI and the
  release workflow restore, **then** they use `--locked-mode` and fail if the lock file is out of date.
- **Given** a Dependabot NuGet PR, **then** it updates the version and the lock files together.
- **Given** no project file, **then** none carries a version of its own.

### 21.3 Signed SBOM and build provenance

**As a** security reviewer, **I want** an SBOM signed like the bundle, and a provenance attestation, **so that** I
know what's in a release and where it was built.

- **Given** a release, **when** it's published, **then** a CycloneDX SBOM sits beside the zip, signed with the pinned
  release key, and `Test-TideBundle.ps1` checks its signature.
- **Given** the release, **then** GitHub shows a build-provenance attestation for the zip.

Notes: amend ADR 0022 to cover the SBOM.

### 21.4 Security doc refresh and doc-sync tests

**As a** security reviewer, **I want** the security docs to match the code, **so that** I can trust what I read.

- **Given** security.md, **then** it describes the three stored secrets and the three anonymous health endpoints, and
  each "Needs verification" note is resolved or carries a dated owner.
- **Given** ADR 0002, **then** an amendment lists the seven roles.
- **Given** known-issues.md, **then** the browser-tests and hosted-services lines describe today's state.
- **Given** a test suite run, **then** a test fails if the anonymous-endpoint list or `StoredSecretDefinition.All`
  differs from security.md, as `TheInstallGuidesTable_IsTheCodesTable` does for the role table.

### 21.5 The operator's promise

**As an** operator evaluating TIDE, **I want** one page saying what an upgrade guarantees, **so that** I can judge the
risk before installing.

- **Given** INSTALL.md, **then** a short section states: signed bundles checked before anything is expanded; a
  verified backup before every upgrade; automatic rollback on a failed health probe, and when it deliberately doesn't
  roll back; and the restore drill, with the RPO and RTO the scripts give.

Notes: every statement links to the script or ADR that makes it true ([backup-and-recovery.md](../../operations/backup-and-recovery.md),
[ADR 0022](../../decisions/0022-releases-are-signed-with-a-pinned-key.md)).

### 21.6 Authenticode-signed deploy scripts

**As an** operator in an `AllSigned` shop, **I want** the deploy scripts signed, **so that** I can run them without
changing policy.

- **Given** a release, **then** every `deploy/*.ps1` and module carries an Authenticode signature, and UPGRADE.md no
  longer tells operators to `Unblock-File`.

Status: partially delivered. The signing is wired (`tools/signing/Set-DeployScriptSignatures.ps1`, run by the Release
workflow), but no code-signing certificate is configured yet, so releases ship the scripts unsigned and UPGRADE.md
keeps the `Unblock-File` step, conditional on the scripts not being signed. The story is done when a certificate is
configured and a release ships signed scripts.

## Open questions

- ~~Which versions get security fixes, and what response time can one maintainer promise?~~ Decided 2026-12-10: the
  latest minor release only, with a best-effort response and no guaranteed time ([SECURITY.md](../../../SECURITY.md)).
- Is a code-signing certificate available for 21.6? Not yet: until one is, the scripts ship unsigned (21.6 is partial).
