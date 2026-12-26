---
type: Specification
title: "Spec 0112: Copying, choosing, confirming, page headers and fields without a form"
description: "Two components join @swimmesberger/elarion-ui, a copy button and a segmented control, and three grow: the confirmation dialog runs its action and shows its error, the page header has places for the way back, a state and a line of facts, and a labelled field works without a command form."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T12:00:00Z }
status: stable
---
# Spec 0112: Copying, choosing, confirming, page headers and fields without a form

This spec changes the styled package of [spec 0021](0021-ui-packages.md). The baseline is the published
[UI packages](../docs/concepts/frontend-modules/ui-packages.mdx) page.

## Intent

A frontend developer who builds a second application on `@swimmesberger/elarion-ui` writes the same five things again: a
button that copies a text, a row of choices, a confirmation that waits for its action, a page's header with a way back
and a state, and a labelled field outside a command form. After this change the package has them. `CopyButton` and
`SegmentedControl` are new; `ConfirmDialog`, `useConfirmDialog` and `PageHeader` do what those copies did; `Field` is
`FormField` without the form. Each is used by a bound component as well, as ADR-0112 (section 7) asks: the error state
copies its support reference, the decision dialog asks per item with the segmented control, and the confirmation takes a
typed text in a field.

## User scenarios

### A person copies a text (P1)

A developer renders `<CopyButton text={digest} what="the digest"/>`.

- Given the button, when a screen reader reads it, then its name is "Copy the digest".
- Given a `label`, when the button renders, then it shows the label and the label is its name.
- Given a page on `https`, when the person activates the button with the mouse or the keyboard, then the text is in the
  clipboard, the button shows for a moment that it worked, and a screen reader hears it.
- Given a page on plain `http`, where the browser offers no clipboard to scripts, when the person activates the button,
  then the text is in the clipboard all the same, and the focus is back on the button.
- Given a button in an open dialog on such a page, when the person activates it, then the text is copied and the focus
  stays in the dialog.
- Given a browser that refuses, when the person activates the button, then it shows that it failed, and a screen reader
  hears it and what to do instead.
- Given an error state with a support reference, when it renders, then the reference can be copied.

### A person picks one of a few choices (P1)

A developer renders `<SegmentedControl aria-label="Format" options={…} value={format} onValueChange={setFormat}/>`.

- Given options whose values are a union of texts, when the developer compares the value with another text, then the
  type checker refuses it.
- Given the control, when a screen reader reads it, then it is a named group of radio buttons and the current one is
  checked.
- Given the control, when the person presses Tab, then the focus goes to the current choice, and the arrow keys pick the
  next and the previous one.
- Given no value, when the control renders, then no choice is checked and the first can be reached with Tab.
- Given a narrow screen, when the choices do not fit in one row, then they wrap and none is cut off.
- Given a decision per item, when the decision dialog asks it, then each item is a named group with one choice checked.

### A confirmation waits for its action (P1)

A developer renders `<ConfirmDialog … onConfirm={() => remove.submit({ id })}/>`, or calls `confirm(request, action)`
of `useConfirmDialog`.

- Given an action that takes time, when the person confirms, then the dialog stays open, neither button nor Escape does
  anything, and a screen reader hears that it works.
- Given the action succeeded, then the dialog closes and `confirm` resolves true.
- Given the action failed, by a rejection or a command's failed outcome, then the dialog stays open, shows the error by
  its kind, and the person can confirm again or cancel.
- Given an `onConfirm` that returns nothing, when the person confirms, then the dialog closes at once, as before.
- Given content between the description and the buttons, when the person presses Enter in one of its text fields, then it
  confirms, and a form around the dialog is not submitted.
- Given `confirmDisabled`, when the dialog is open, then it can be cancelled and not confirmed.
- Given `requiredText`, when the dialog opens, then the confirm button works only while the typed text equals it.
- Given a description of several paragraphs, when the dialog opens, then a screen reader reads it as its description.
- Given a dialog that closes, then the focus returns to what had it before.

### A page's header says where the page is (P1)

- Given `back`, `icon`, `status`, `description` and `meta`, when the header renders, then the way back is above the
  title, the icon before and the status beside it, and the facts below the description.
- Given several actions on a phone, when they do not fit in one row, then they wrap.
- Given a title without a place to break, when it is wider than the page, then it breaks and the page does not scroll
  sideways.

### A field works without a form (P1)

A developer renders `<Field label="Scope" description="…" error={problem}>{(control) => <Input {...control} …/>}</Field>`.

- Given the field, when a screen reader reads its control, then the control has the label's text as its name, and the
  description and the error as its description.
- Given an error, when it appears, then the control is marked invalid and a screen reader hears the error.
- Given `required`, when the field renders, then the label has the required mark and the control says so.
- Given a control that is a group, such as a `SegmentedControl`, when it takes the same props, then the label names it.
- Given a `FormField`, when it renders, then its layout and its wiring are the same.

## Requirements

- **FR-001**: `CopyButton` MUST take the `text`, a name for `what` is copied and an optional visible `label`, and MUST
  tell success and failure by its icon and to assistive technology, each for a moment.
- **FR-002**: Copying MUST work where the browser offers no clipboard interface to scripts, also inside a dialog that
  keeps the focus, and MUST return the focus to where it was. `copyText` MUST offer the same to a control of the
  application's own, such as a menu item.
- **FR-003**: `SegmentedControl` MUST be a group of radio buttons typed by its options' values, MUST allow no value,
  MUST take React nodes as labels, and MUST wrap when its row is too narrow.
- **FR-004**: `ConfirmDialog` and the `confirm` of `useConfirmDialog` MUST keep the dialog open while the promise of the
  action is pending, MUST block both buttons and Escape for that time, MUST close when it succeeds, and MUST show the
  error and stay open when it fails.
- **FR-005**: `ConfirmDialog` MUST take a description and content as React nodes, a disabled confirm button, and a text
  the person has to type. The shell contract's `confirm` MUST keep its request as it is.
- **FR-006**: Submitting a confirmation MUST NOT submit a form that the dialog is rendered in.
- **FR-007**: `PageHeader` MUST have places for the way back, an icon, a status and a line of facts, and MUST NOT be
  wider than its page whatever its title and its actions are.
- **FR-008**: `Field` MUST give a control the ids and ARIA attributes of its label, description, error and requiredness
  without a command form, and `FormField` MUST use the same layout and wiring.
- **FR-009**: Every new text MUST come from the shell's labels under keys that start with `elarion.`, with English
  defaults the application can override.
- **FR-010**: The new and changed components MUST read only the package's design tokens and MUST NOT add a runtime
  dependency.
- **FR-011**: The new and changed components MUST have no accessibility violations that axe-core finds, and every
  scenario above that a person performs MUST work from the keyboard alone.

## Success criteria

- **SC-001**: An application that wrote these five components itself can remove them and lose no behaviour.
- **SC-002**: A confirmation of a slow action needs no state of the developer's own for waiting and failing.
- **SC-003**: The UI package that `Elarion.Jobs` carries has no field layout of its own.

## Out of scope

- Naming the browser's tab. The application's name and the order of a page's and the shell's titles belong to the shell,
  so it needs a service of the shell contract and a decision of its own; a router already names the tab per route.
- A notification when a text was copied; `onCopied` lets an application show one.
- A segmented control that picks several, or that disables single choices.
- A secret field, a block of code, badges in more colours, cards.

## Decisions

- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md): what may enter the styled package.
- [ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md): a bound component takes a hook's handle.
