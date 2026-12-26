---
type: Plan
title: "Plan 0114: Tones, messages, relative times, facts and progress"
description: "How spec 0114 is built: two tokens, one alert that the form errors and the compact error state share, a clock that reads time in steps, and where the Jobs pages change."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:00:00Z }
status: draft
---
# Plan 0114: Tones, messages, relative times, facts and progress

Builds [spec 0114](0114-tones-messages-times-and-facts.md).

## Where the code goes

| Where | What | FR |
|---|---|---|
| `elarion-ui`, `theme.css` | the tokens and their mapping | FR-001 |
| `elarion-ui`, `primitives/display.tsx` | the badge's variants | FR-002 |
| `elarion-ui`, `primitives/alert.tsx` | `Alert`; `FormErrors` and the compact `ErrorState` use it | FR-003 |
| `elarion-ui`, `bound/states.tsx` | `compact` and `message` of `ErrorState` | FR-004 |
| `elarion-ui-headless`, `labels.ts` | `formatRelativeTime` | FR-005 |
| `elarion-ui-headless`, `react/now.ts` | `useNow`, the one timer | FR-006 |
| `elarion-ui`, `bound/relative-time.tsx`, `bound/columns.tsx` | `RelativeTime` and its column | FR-006, FR-007 |
| `elarion-ui`, `primitives/facts.tsx`, `primitives/progress.tsx` | `Facts`, `Fact`, `Progress` | FR-008, FR-009 |
| `Elarion.Jobs/web` | the pages; their own versions go | FR-010 |

## Choices

- **`Alert` has props, not parts.** shadcn/ui composes its alert from parts and makes each one `role="alert"`. The tone
  then depends on every caller adding an icon, and a note that was always there interrupts a screen reader. So the icon
  comes with the variant, and the live region is the caller's word.
- **No new component for a failed action.** It is the error state in fewer lines: the same words per kind, support
  reference and retry. A second component would word errors a second time.
- **`message` replaces title and description.** A module knows a better text for its own code; the text of the kind
  below it would say something else.
- **The exact time is shown, not hidden behind the pointer.** A `title` cannot be reached with a finger or a keyboard,
  and a button per time puts a tab stop in every row of a table.
- **Time in steps.** `useNow` reads the clock in steps of 30 seconds, so every component of a render sees the same time,
  and no stored time can be old when the first component appears. The timer only says that a step passed.
- **Whole units.** What is over has lasted so many whole units. What is to come is rounded up to the minute first, so
  that "in 90 days" does not read "in 89 days" a second later.
- **`formatRelativeTime` is part of `Labels`** because it needs the locale, as every other format. An application that
  implements the interface itself, without `createLabels`, has to add it.

## Tests

`src/elarion-ui-headless/tests` for the wording and the clock, `src/elarion-ui/tests` by component, and the tests of the
Jobs pages. A test computes the contrast of the default tones from `theme.css`, since jsdom has no colours. Layout is
looked at in a browser.
