---
type: Specification
title: "Spec 0114: Tones, messages, relative times, facts and progress"
description: "The styled UI package shows that something went well or needs attention, says a message or a failed action in the page, says how long ago something was, lists labelled facts and shows progress; the pages of Elarion.Jobs use all of it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:00:00Z }
status: stable
---
# Spec 0114: Tones, messages, relative times, facts and progress

This spec changes the styled package of [spec 0021](0021-ui-packages.md). The baseline is the published
[UI packages](../docs/concepts/frontend-modules/ui-packages.mdx) page.

## Intent

A frontend developer who builds pages on `@swimmesberger/elarion-ui` has one tone, for what destroys something. A
message in the page, the failure of an action outside a form, "3 minutes ago", a list of labelled facts and a progress
bar are written again in every application, and `Elarion.Jobs` wrote them too. After this change the package has them, and
the Jobs pages have none of their own.

## User scenarios

### A state is told by its tone (P1)

- Given `<Badge variant="success">` or `variant="warning"`, when it renders in light or dark with the package's values,
  then its text can be read (a contrast of at least 4.5 to 1).
- Given an application with its own `--success` and `--warning`, when a component shows a tone, then it has those colours.
- Given the list of jobs, when a job succeeded, waits because it was postponed, or failed, then its badge has the tone
  of success, warning or destruction.

### A page says something (P1)

A developer renders `<Alert variant="warning" title="The certificate ends soon" action={…}>It ends on Friday.</Alert>`.

- Given an alert, when it renders, then an icon shows its tone beside the colour.
- Given an alert that was there when the page opened, when a screen reader reads the page, then it is read in its place
  and does not interrupt.
- Given an alert with `role="alert"`, when it appears, then a screen reader hears it at once.
- Given `onDismiss`, when the person activates the close button with the mouse or the keyboard, then the page hears it.
- Given a long word without a place to break, when it is wider than the alert, then it breaks.
- Given a command form with messages that belong to no field, when they appear, then they show in a destructive alert.

### An action outside a form failed (P1)

A developer renders `<ErrorState compact error={error}/>` above a table, with the error of the last action or none.

- Given no error, when it renders, then nothing shows.
- Given an error, when it appears, then a screen reader hears it, and it says by its kind what went wrong in the height of
  a line or two.
- Given an error a repeated call can clear and an `onRetry`, when the person activates "Try again", then the page tries.
- Given a `message`, when the error shows, in either form, then it says the message instead of the text of its kind.
- Given a refused change of the Jobs pages, when it fails, then the page says the module's own text for its code.

### A time says how long ago it was (P1)

A developer renders `<RelativeTime value={job.enqueuedAt}/>`, or the column `c.relativeTime("enqueuedAt", …)`.

- Given a time five minutes ago under `en`, when it renders, then it reads "5 minutes ago"; under `de`, "vor 5 Minuten".
- Given a time to come, when it renders, then it reads "in 5 minutes".
- Given a time less than a minute away on either side, when it renders, then it reads "now", also when the server's
  clock is a little ahead.
- Given a page that stays open, when a minute passes, then the text is right again without a call.
- Given any of them, when a person reads it, with a mouse, a finger, a keyboard or a screen reader, then the exact time in
  the shell's time zone stands beside it.
- Given a page that shows the exact time elsewhere, when the developer sets `exact={false}`, then only the relative one
  shows.

### A page lists facts and shows progress (P1)

- Given `<Facts>` with a `<Fact label="Queue">` for each, when it renders, then it is a description list, with the labels
  in one column and the values in the next; on a phone the value stands below its label.
- Given a fact with an `action`, when it renders, then the action stands at the end of its row and belongs to its value.
- Given `<Progress value={40} aria-label="Import"/>`, when a screen reader reads it, then it is a progress bar named
  "Import" at 40 percent.
- Given a value beyond its limits, when the bar renders, then it is full or empty and no wider than its track.
- Given no value (`null`), when the bar renders, then it shows that something runs, and no number is told.
- Given an action without a name for the bar, when the developer builds, then the type checker refuses it.

## Requirements

- **FR-001**: `theme.css` MUST define `--success` and `--warning` for light and dark and map them to Tailwind's colours,
  and each MUST have a contrast of at least 4.5 to 1 as text on the page, on a card and on its own tint.
- **FR-002**: `Badge` MUST have the variants `success` and `warning`.
- **FR-003**: `Alert` MUST take a `variant` (`default`, `success`, `warning`, `destructive`), a `title`, an `icon`, an
  `action` and `onDismiss`, MUST show an icon per variant unless told otherwise, and MUST NOT be a live region unless
  its `role` says so.
- **FR-004**: `ErrorState` MUST take `compact` and `message`, and MUST render nothing without an error; `classifyError` MUST
  answer a classified error with itself. The bound
  components MUST use the compact form where the error stands beside other content.
- **FR-005**: The labels service MUST format a time relative to another in its locale, and MUST NOT name a calendar day
  ("yesterday") it does not know.
- **FR-006**: `RelativeTime` MUST stay right while the page is open, MUST show the exact time beside the relative one
  unless told otherwise, and MUST carry the time in a machine-readable form. All of a page MUST share one timer, which
  MUST stop when none is shown.
- **FR-007**: The column builder MUST have `relativeTime`.
- **FR-008**: `Facts` and `Fact` MUST be a description list whose label is a label key or a text.
- **FR-009**: `Progress` MUST require an accessible name, MUST limit its value to its range, and MUST take `null` for an
  unknown share.
- **FR-010**: The pages of `Elarion.Jobs` MUST use these components and MUST keep no version of their own.
- **FR-011**: The components MUST read only the package's design tokens, MUST take their texts from the shell's labels,
  MUST NOT add a runtime dependency, and MUST have no accessibility violations that axe-core finds.

## Success criteria

- **SC-001**: No page of `Elarion.Jobs` writes `role="alert"`, `role="progressbar"` or a description list itself.
- **SC-002**: An application that wrote these parts can remove them and lose no behaviour.

## Out of scope

- Notifications, bulk actions, gated buttons, the states of a query and secrets.
- The mapping from an application's states to tones.
- Charts, gauges, and progress in steps.

## Decisions

- [ADR-0271](../docs/decisions/0271-what-two-consumers-build-enters-the-styled-ui-package.md): what may enter the styled
  package, and the names of the tones.
- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md), which it amends.
