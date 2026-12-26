---
type: Plan
title: "Plan 0115: Explained gates, bulk actions, notifications, query states and secrets"
description: "How spec 0115 is built: one text for a refused call, a closed button that stays reachable, one rule for a table's actions, notifications on Radix, and where the sample and the Jobs pages use them."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T19:00:00Z }
status: draft
---
# Plan 0115: Explained gates, bulk actions, notifications, query states and secrets

Builds [spec 0115](0115-gates-bulk-actions-and-notifications.md).

## Where the code goes

| Where | What | FR |
|---|---|---|
| `elarion-ui-headless`, `gating.ts` | `refusalText(labels, decision)` | FR-001 |
| `elarion-ui`, `bound/gated-button.tsx` | `GatedButton` | FR-002 |
| `elarion-ui`, `bound/data-table.tsx`, `bound/bulk-actions.tsx` | `refusedActions`, `refusal`, `bulkActions` | FR-003, FR-004 |
| `elarion-ui`, `bound/toaster.tsx` | `useToaster` | FR-005 |
| `elarion-ui`, `bound/query-state.tsx` | `QueryState`; the job page uses it | FR-006 |
| `elarion-ui`, `primitives/secret-input.tsx`, `bound/command-form.tsx` | `SecretInput`, `SecretField` | FR-007 |
| `samples/Billing` | its shell uses `useToaster`; `sonner` goes | SC-001 |

## Choices

- **Hiding stays the default of a table, and explaining is one word away.** In a row, an action nobody of this role ever
  uses is noise on every line. A button that stands alone on a page is different: whoever expects it looks for it. What a
  row refuses is explained always, because the same action works one row further.
- **`aria-disabled`, not `disabled`.** A disabled button gets no pointer events and no focus, so it could explain itself to
  nobody. There is no `asChild`: a link that looks closed would still be followed.
- **The permission's own name when it has no label.** It is not pretty, but it is what an administrator needs. The label
  key `permission.{name}` follows the ones of presets and decisions.
- **In a menu the reason is part of the entry.** A tooltip on a menu entry cannot be reached with a finger.
- **The bar is there before the first selection.** A bar that appears pushes the table down while the person is about to
  tick the next row.
- **A failed command keeps quiet in the bar.** It has notified through the shell already. A rejected promise has not, so
  the bar shows it.
- **Notifications on Radix's toast**, which the package has already. `useToaster` has the shape of `useConfirmDialog`. The
  notifications live in a store beside React's state, so one does not render the shell's tree again.
- **`SecretInput` and `SecretField`** are two, as `Input` and `TextField` are: `Field` outside a form, a member's path in it.

## Tests

`src/elarion-ui/tests` by component with the keyboard, names, descriptions and axe-core; `src/elarion-ui-headless/tests` for
the texts. The Billing sample's build and tests cover the toaster in a shell. Layout, touch and stacking above a dialog are
looked at in a browser.
