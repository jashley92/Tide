# 0033. A preview of a brief or a flash is the renderer's copy

- **Status:** Accepted
- **Recorded:** 2026-12-16

## Context

A brief or a flash was drawn twice. `BriefRenderer` made what leaves TIDE (the email, its plain text, and the web copy a
send freezes and the published page shows), and `EditionView` (with `EditionArticleView` and `EditionNumbers`) drew the
"as readers get it" previews in the send dialog, the flash dialog and the brief page's *Preview both editions*. The two
drifted: the preview called a flash a "daily brief" presented by someone, showed a day's metric note the email never
carried, and left out the "First sent as a flash" line the email had. The web copy, for its part, left out the team
edition's numbers and overdue actions that the team email opens with.

## Decision

- **Every send preview is `BriefRenderer.WebCopy`**, drawn by `ReadersCopy` in a `.tide-published` region, as the
  published page and the correction preview draw theirs. `DistributionService` hands the page an `EditionCopy`: the cut,
  the render context a send uses (numbers, overdue actions, flash lines) with images pointed at TIDE, and the screenshots
  a send would carry (`EditionToSendAsync`, `FlashEditionToSendAsync`, and `CopyAsync` for the brief the brief page
  has, cut by the service at the configured ceilings as a send cuts it).
  The flash dialog adds the reason as typed with `BriefEditions.WithFlashReason`, as the send does.
- **The three copies say the same things.** The web copy now lists the team edition's numbers and overdue actions
  under the email's headings. `RenderedCopiesAgreeTests` renders every kind of edition and holds the email, its text
  and the web copy to the same facts.
- **What readers don't get stays outside the copy.** An edition with nothing in it is never sent, so the preview shows
  the page's empty state instead of a copy. A day's metric note isn't in any copy (the slides and the metrics history
  show it), so the preview no longer shows it either.
- `EditionView` and `EditionNumbers` are gone. `EditionArticleView` stays for the article's own pages (the editor's
  reader preview and the review page), which show the writer what's left out and missing and aren't a send preview.

## Consequences

- The previews look like the published page (plain headings and lists), not like a styled card: badges become words
  ("Threat P1 · TLP:CLEAR"), and the numbers are a list rather than a table with sparklines drawn as bars.
- A change to what an edition says is made once, in `BriefRenderer`, and shows in the email, the archive and every
  preview together. `PreviewIsWhatIsSentTests` checks each preview against the renderer and against the copy a real
  send freezes.
- A team edition's frozen web copy sent before this change has no numbers or overdue list. Corrections read only its
  articles' sections, so they're unaffected.
