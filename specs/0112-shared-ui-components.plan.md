---
type: Plan
title: "Plan 0112: Copying, choosing, confirming, page headers and fields without a form"
description: "How spec 0112 is built: native radio buttons, a copy fallback next to the button, a confirmation that follows the promise of its action, one field layout for both fields, and where the tests sit."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T12:00:00Z }
status: draft
---
# Plan 0112: Copying, choosing, confirming, page headers and fields without a form

Builds [spec 0112](0112-shared-ui-components.md). It creates no ADR: every choice below follows from
[ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md) or can change without a migration.

## Where the code goes

| Where | What | FR |
|---|---|---|
| `elarion-ui`, `lib/clipboard.ts` | `copyText(text, near)` | FR-002 |
| `elarion-ui`, `primitives/copy-button.tsx` | `CopyButton`; `ErrorState` uses it for the support reference | FR-001 |
| `elarion-ui`, `primitives/segmented-control.tsx` | `SegmentedControl`; the per-item decision uses it | FR-003 |
| `elarion-ui`, `bound/field.tsx` | `Field`, and the layout `FormField` shares | FR-008 |
| `elarion-ui`, `bound/dialogs.tsx`, `bound/states.tsx` | `ConfirmDialog`, `useConfirmDialog`, `PageHeader` | FR-004 to FR-007 |
| `elarion-ui-headless`, `labels.ts` | the new English texts | FR-009 |
| `Elarion.Jobs/web` | its own field layout and its back link go | SC-003 |

## Choices

- **The copy fallback stands next to the button.** Without the clipboard interface, a text field that is not visible is
  selected and the browser's copy command runs. A dialog takes the focus back from anything outside it, so the field
  goes beside the button and not into the page's body.
- **The status is beside the button, not in it.** The content of a button is presentational to assistive technology, so
  a live region in it may stay silent. The button keeps its name while it shows the outcome, or a screen reader would
  say it twice.
- **Native radio buttons.** They bring the group, the arrow keys and the single tab stop. Pressed buttons, the other
  existing form, have a tab stop each and do not say that one excludes the others.
- **The confirmation follows a promise** instead of taking `pending` and `error`. The caller then keeps no state, and
  the declarative dialog and `confirm(request, action)` work the same way. A command's `submit` resolves with an outcome
  and does not reject, so the dialog reads a failed or cancelled outcome too.
- **The shell's `ConfirmRequest` stays.** A module can count only on what every application's shell asks. The richer
  request is `useConfirmDialog`'s own, and its `confirm` still fits the shell contract.
- **`Field` announces its error, `FormField` does not.** A form shows the messages of many fields at once, and while the
  person moves through it. This is the only difference between the two.
- **The control gets `aria-labelledby` beside its id**, because a label's `for` names no group.

## Tests

In `src/elarion-ui/tests`, by component, with Testing Library, user-event and axe-core: names, roles, live regions, the
keyboard, focus. jsdom has no layout, so wrapping and breaking are looked at in a browser.
