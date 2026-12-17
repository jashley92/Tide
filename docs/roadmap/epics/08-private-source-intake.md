# 08. Private-source intake

- **Theme:** B. Intel in, indicators out
- **Horizon:** team **Next** (WSJF 1.8) · adoption **Later** (1.2). 08.2 is a quick win on its own.
- **Size:** L
- **Findings:** [P-04](../evaluation.md#product-and-analyst-workflow), [S-08](../evaluation.md#security-operations-and-integrations)
- **ADRs touched:** [0009](../../decisions/0009-intake-reaches-out-only-when-asked.md) (kept: new sources are off
  until an admin adds them), [0003](../../decisions/0003-files-on-disk.md) (source files stored like other files)

## Problem

`SourceKind` is only `Feed`, `CisaKev` and `Api` ([AppEnums.cs](../../../src/Tide.Domain/Enums/AppEnums.cs)). ISAC
emails, vendor PDFs, MISP events and TAXII collections come in by hand, or through `POST /api/v1/triage` if the site
writes its own forwarder. An article can't hold a source document, only screenshots and links
([Article.cs](../../../src/Tide.Domain/Entities/Article.cs)), so the original file and its provenance are lost. A
source's credentials can only go in its URL, stored in plaintext in the database and its backups
([security.md](../../architecture/security.md)).

## Who it's for

The rota analyst who receives private-source reports; ISAC members; adopters running MISP.

## Outcome and how we'll measure it

- Private-source reports go through triage. Measure: items per week from Manual, TAXII and MISP sources.
- No credential in a source URL. Measure: a Diagnostics check that finds none.

## Add-ons

**Optional mailbox poller** (08.5): a small Windows service that reads a shared mailbox through Microsoft Graph or
IMAP and posts each message to `POST /api/v1/triage` with a `triage:propose` token. Ops cost: one service, one mailbox
permission and one token. Without it, "Add a report" (08.1) covers the same need by hand.

## Dependencies

[16.1 marking detection](16-guarded-suggestion-pipeline.md) is reused to read a report's TLP. [09.1 warning list](09-indicator-lifecycle.md)
applies to indicators extracted from reports.

## Risks

- Uploaded files are hostile. Mitigation: the existing sniffing and risky-file handling, text extraction in-process
  with size limits, no macros run.
- An imported object's TLP could be lowered. Mitigation: the object's marking is the item's floor, never lowered.

## Features

| Id | Feature | Size |
|---|---|---|
| 08.1 | "Add a report": upload into triage | M |
| 08.2 | Per-source credential, encrypted | S |
| 08.3 | TAXII 2.1 and STIX bundle sources | M |
| 08.4 | MISP feed source | M |
| 08.5 | Mailbox poller sidecar | M |

## Example stories

### 08.1 "Add a report": upload into triage

**As a** rota analyst, **I want** to upload an ISAC PDF or a forwarded .eml into triage, **so that** it gets grouping,
"We run it" and promote like any feed item, and the file is kept.

- **Given** a PDF marked TLP:AMBER, **when** I upload it with a source name and an Admiralty grade, **then** a triage
  item appears with the extracted title, text and indicators, marked at least AMBER.
- **Given** I promote it, **then** the file is attached to the article as a source document, which is never put in an
  edition or an export.
- **Given** a file above the size limit or of a refused type, **then** it's refused with the reason.

### 08.2 Per-source credential, encrypted

**As an** administrator, **I want** a source's key stored as an encrypted header, not in its URL, **so that** a backup
or a screenshot doesn't expose it.

- **Given** a source, **when** I set a header name and secret, **then** the secret is stored through Data Protection
  like other stored secrets and sent only as that header.
- **Given** an existing source with a key in its URL, **then** Diagnostics flags it with "move this key to a
  credential".

## Open questions

- Which ISACs and vendors send what format? Is mailbox access approved?
- Does any partner offer a TAXII collection or MISP feed we'd pull today?
