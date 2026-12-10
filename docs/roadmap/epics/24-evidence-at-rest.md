# 24. Evidence at rest

- **Theme:** D. Trusted by other teams
- **Horizon:** team **Next** (WSJF 2.6) · adoption **Next** (3.0). 24.1 is a quick win.
- **Size:** M
- **Findings:** [S-12](../evaluation.md#security-operations-and-integrations)
- **ADRs touched:** [0003](../../decisions/0003-files-on-disk.md) (files stay on disk; risky ones wrapped)

## Problem

[DiskFileStore.cs](../../../src/Tide.Infrastructure/Storage/DiskFileStore.cs) writes every upload as a plain `.bin`,
including executables an action holds as evidence and RED screenshots. There's no antivirus guidance: real-time AV on
the data root will quarantine a sample, and the hash check then reports it missing, a silent loss.
[Backup-Tide.ps1](../../../deploy/Backup-Tide.ps1) backs up the database without `ENCRYPTION` and copies files and the
key ring in clear, so a copied backup set holds RED content, live malware and the keys
([backup-and-recovery.md](../../operations/backup-and-recovery.md)).

## Who it's for

Operators, the server's AV owners, and adopters' auditors.

## Outcome and how we'll measure it

- No file silently lost to AV. Measure: the nightly re-hash reports zero unexplained missing files.
- Backups encrypted where the operator chooses. Measure: Verify-Install reports the backup mode.

## Add-ons

None. AMSI (`IAntimalwareProvider`) is part of Windows Server.

## Dependencies

None.

## Risks

- Wrapping risky files changes downloads. Mitigation: they are already zipped by default for download; wrapping is
  storage-only.

## Features

| Id | Feature | Size |
|---|---|---|
| 24.1 | Antivirus guidance and nightly re-hash | S |
| 24.2 | Risky files wrapped at rest | M |
| 24.3 | Encrypted backups | S |

## Example stories

### 24.1 Antivirus guidance and nightly re-hash

**As an** operator, **I want** clear AV guidance and a nightly check that stored files are intact, **so that** a
quarantined sample is noticed the next morning.

- **Given** [INSTALL.md](../../INSTALL.md), **then** it describes the two choices: exclude the data root and scan on
  download, or scan on upload through AMSI.
- **Given** the nightly job, **when** it re-hashes a sample of files, **then** missing or changed files appear in
  Diagnostics with their owning article or action.

### 24.3 Encrypted backups

**As an** operator, **I want** `Backup-Tide.ps1 -EncryptWithCertificate`, **so that** a copied backup set can't be
read.

- **Given** the switch and a certificate, **then** the database backup uses `WITH ENCRYPTION`, and the files and key
  ring are copied into an encrypted archive; the certificate is never in the same set.

## Open questions

- What AV runs on the production server, and who owns its exclusions?
