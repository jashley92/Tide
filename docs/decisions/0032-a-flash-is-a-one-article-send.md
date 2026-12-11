# 0032. A flash is a one-article send

- **Status:** Proposed
- **Recorded:** 2026-12-10

## Context

A brief is one business day's, at most one per `BriefDate`. Once today's has gone, a promoted draft isn't added to it,
and only a correction or a resend can follow. An exploited edge-device CVE at 3 pm had no path through TIDE: it went as
a hand-written email, outside the TLP cut, the frozen-send records, the Reader archive, Trends and the actions it
should raise.

## Decision

- **A flash is a send of one ready article**, made between briefs. It's a `BriefSend` row with `FlashArticleId` set and
  no `BriefId`, so it's frozen (email and web copies, image copies), logged, settled, corrected and withdrawn as a
  brief's send is, with no second send path. Every query that reads a brief's sends by `BriefId` leaves flashes out
  on its own: the brief's send log, its plan and in-flight check, the API, Metrics and timeliness.
- **One cut.** The flash is `BriefEditions.Flash`: a brief of the one article handed to `BriefEditions.Build`
  (ADR [0005](0005-editions-from-one-model.md)), cut per edition at its ceiling. An article above the company-wide
  ceiling has nothing in that edition, and that edition can't be ticked.
- **Who and when.** Anyone with `PresentBriefs` may flash, while email is on. The article must be Ready (not a draft),
  pass the readiness checks that block a send, and have the review an administrator requires. The dialog asks for a
  reason (why it can't wait), kept in the log and audit. Each edition is
  confirmed with a tick and refused if its fingerprint, marking, images or recipients changed since
  (ADR [0007](0007-frozen-sends-and-cid-email.md)). One flash of an article's edition at a time: refused while another
  is with the relay.
- **No Manager approval.** A flash goes on the sender's word, as a brief does: there is no approval step by a Manager
  or anyone else. The checks are the brief's own: readiness, the review an administrator requires before any send, and
  the sender's tick per edition. A flash is for something that can't wait, and an approval step would make it wait.
- **The reason is in the flash, within the edition's marking** (amended 2026-12-10). Readers see the reason under
  "Why it's a flash", before the article, in the email (HTML and text) and its web copy. It's free text with no marking
  of its own, so it counts as text given to the assistant does (`TlpMarkings`, ADR
  [0004](0004-opt-in-ai-with-tlp-ceiling.md)): at the article's TLP or the highest marking written in it, whichever is
  higher. `BriefEditions.WithFlashReason` puts it in an edition only when that is within the edition's marking, which
  is within its ceiling: it's never above the ceiling, and it never raises the marking the sender confirmed, since the
  confirmation (and its fingerprint) is of the article as cut, before the reason is final. Otherwise that edition leaves
  it out and the dialog says so. It's trimmed and cut at 500 characters, and HTML-encoded. Both editions can carry it;
  restricting it to the team edition wasn't needed, as the same cut applies to both.
- **Urgent lists.** Each edition may have an urgent list (`Distribution:TeamUrgentRecipients`,
  `Distribution:PublicUrgentRecipients`), edited by an administrator on Access. A flash goes to the edition's list and
  the urgent list, each address once; a daily brief never goes to the urgent list. The urgent list holds to its
  edition's ceiling and has none of its own; an address outside the organization is confirmed as the edition list's are.
- **Carried onto the next brief, once.** When the relay takes a flash, the article is put on the earliest brief dated
  today or later that hasn't gone, or on the next working day's (started if need be), unless it's already on one. It's
  done at the send, not when a brief is built, so a presenter who takes it off doesn't see it come back. The running
  order says "Flashed Tue 15:04"; the brief's editions add "First sent as a flash on Tue Dec 9 at 15:04." under its
  bottom line, per edition: only where that edition was flashed.
- **Published.** A company-wide flash is listed on its day, labelled Flash, beside the edition and never in its place;
  a day with flashes and no edition shows them alone. Readers get a published flash's images as they get the edition's.
- **Trends counts a flash as a first send** (amends ADR [0013](0013-trends-count-articles-by-first-brief.md)): an
  article counts once, on the earlier of its first brief and its first flash the relay took. A "Sent as a flash" line
  counts flashed articles, with a matching filter in the article list.
- **Corrections** (ADR [0015](0015-corrections-after-send.md)) of a flash diff against the flash as sent and go to
  its recipients; they're listed under the flash in the article's flash log. A TLP slip of a flash withdraws that
  article's flashes of the day before it; a slip of the day's edition withdraws every company-wide send of the day
  before it, flashes included, since it doesn't say which article slipped.

## Consequences

- One migration on each provider: `BriefSends.BriefId` and `BriefCorrections.BriefId` become nullable, and
  `BriefSends` gains `FlashArticleId` (indexed, no foreign key, so deleting an article leaves its frozen sends) and
  `FlashReason`.
- Webhooks post `brief.sent` for a flash as for any send, with `flash` true and the article's id.
- **Timeliness is unchanged** (a decision, not an oversight): it measures briefs, sent by the day's deadline. A flash
  is neither a brief nor late or on time, and it doesn't stand in for the day's brief, so it neither helps nor hurts
  the day's analyst.
- A flash has no brief whose edit version would serialize two confirmations of it, so flashes and their corrections
  are checked and frozen one at a time in the process (ADR 0001): of two analysts confirming the same flash in the same
  instant, only the first sends it.
