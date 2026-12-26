---
type: Specification
title: "Spec 0115: Explained gates, bulk actions, notifications, query states and secrets"
description: "The styled UI package shows an action somebody may not use together with the reason, gives a table's selection its actions, shows the shell's notifications, shows a query's states in one element, and takes and shows secrets."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T19:00:00Z }
status: stable
---
# Spec 0115: Explained gates, bulk actions, notifications, query states and secrets

This spec changes the styled package of [spec 0021](0021-ui-packages.md). The baseline is the published
[UI packages](../docs/concepts/frontend-modules/ui-packages.mdx) page and
[spec 0114](0114-tones-messages-times-and-facts.md).

## Intent

The framework tells a page why a call is refused, and the components throw the reason away: an action disappears, and the
person asks a colleague why. A table counts its selected rows and has nothing to do with them. The shell contract has
notifications, and every application brings a library or writes a list of messages for them. After this change the
package answers each of these once, and also shows the states of a query and a secret.

## User scenarios

### An action says why it is closed (P1)

A developer renders `<GatedButton gate={command.allowed} onClick={…}>Void</GatedButton>`.

- Given a caller who may call the method, when the button renders, then it is an ordinary button.
- Given a caller who lacks a permission, when the button renders, then it is in its place, looks disabled, says so to a
  screen reader, and does nothing with the mouse, the keyboard or as the submit button of a form.
- Given such a button, when the person points at it, reaches it with Tab or taps it, then it says which permission is
  missing; Escape closes the text.
- Given a label `permission.invoices.void`, when the text names that permission, then it uses the label; otherwise its name.
- Given an action the caller may use and the page cannot offer now, when the developer passes `refusal`, then the button
  is closed with that text; a missing permission is said first.

### A row says why it refuses an action (P1)

- Given a data table, when the caller may not call an action's method, then the action is hidden, as before.
- Given `refusedActions="explain"`, then the action is there, closed, with the reason.
- Given an action with `refusal`, when a row has a reason, then the action is closed on that row with that reason, whatever
  `refusedActions` says.
- Given actions in a menu, when the person opens it, then a closed action is reached with the arrow keys, shows its reason
  below its name, and choosing it does nothing.

### A person changes several rows (P1)

A developer renders `<DataTable … bulkActions={[{ id: "send", label: "Send", method: "invoices.send", onSelect: sendAll }]}/>`.

- Given bulk actions, when the table renders, then its rows can be selected, and a bar above it says that selecting rows
  offers something. Selecting the first row moves nothing while the actions fit in one line.
- Given selected rows, then the bar says how many, a screen reader hears it, and the actions and a way to clear the
  selection are there.
- Given an action, when the person chooses it, then it gets the selected rows; with `confirm`, only after a yes.
- Given an action that returns a promise, then the bar is blocked until it settles. When it succeeded the selection is
  cleared; when it failed the selection stays, and a rejection is shown.
- Given a caller who may use none of the actions, then there is no bar and nothing to select, unless `refusedActions` says
  to explain them.
- Given a selected row that is gone after a reload, then it is not counted and not handed to an action.

### The shell shows notifications (P1)

An application passes `notify` of `useToaster()` to its shell and renders `toaster`.

- Given a notification, when it is sent, then it shows with its kind's icon and colour, and a screen reader hears it:
  an error at once, another at the next pause.
- Given a notification, when some seconds pass, then it goes; an error stays longer, and the time stands still while the
  person points at it or has the focus in it.
- Given a notification, when the person activates its close button or swipes it, then it goes.
- Given more than three, then the newest three show; given the same one again, then it shows once.
- Given an open dialog, when a notification appears, then it can be closed without closing the dialog.

### A page shows what a query loaded (P2)

A developer renders `<QueryState query={query}>{(job) => <JobDetails job={job}/>}</QueryState>`.

- Given a query without data, then a placeholder shows, or the page's own, and a screen reader hears that it loads.
- Given it failed, then the error state shows, with a retry where one can help.
- Given data, then the page shows it; when a later query fails, then the data stays and the error shows above it.

### A person enters or copies a secret (P2)

- Given `<SecretInput>`, when it renders, then its value is hidden, and a button shows and hides it from the keyboard too.
- Given `copy="the token"`, then the value can be copied without being shown.
- Given `readOnly`, then the value can be shown and copied and not changed.
- Given a `SecretField` in a command form, then it has the label, required mark and messages of every other field.

## Requirements

- **FR-001**: The headless package MUST turn a refused `CallDecision` into a text that names what is missing, through the
  labels.
- **FR-002**: `GatedButton` MUST keep a closed button in the tab order, MUST suppress every activation of it, and MUST give
  its reason to a pointer, a finger, a keyboard and a screen reader.
- **FR-003**: `DataTable` MUST hide actions the caller may not call unless `refusedActions` is `"explain"`, and MUST explain
  the `refusal` of a row.
- **FR-004**: `DataTable` MUST take `bulkActions`, MUST hand them the selected rows that are on the page, and MUST clear the
  selection only after a success.
- **FR-005**: `useToaster` MUST return a `notify` that fits the shell contract and keeps its identity, and the element that
  shows the notifications.
- **FR-006**: `QueryState` MUST take what TanStack Query returns, and MUST NOT remove loaded data because a later query
  failed.
- **FR-007**: `SecretInput` MUST hide its value until asked, and MUST switch off autocompletion and spell checking unless
  told otherwise. `SecretField` MUST be the same in a command form.
- **FR-008**: The components MUST NOT add a runtime dependency, MUST take their texts from the shell's labels, and MUST have
  no accessibility violations that axe-core finds.

## Success criteria

- **SC-001**: The Billing sample shows notifications without a library of its own.
- **SC-002**: The pages of `Elarion.Jobs` have no code of their own for loading and failing.

## Out of scope

- An action inside a notification: the shell contract would have to promise it for every application's shell.
- Selecting rows on other pages, or all rows of a filter; a method with a filter does that.
- Closing a whole form because its command may not be called.

## Decisions

- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md) and
  [ADR-0271](../docs/decisions/0271-what-two-consumers-build-enters-the-styled-ui-package.md): what may enter the package.
