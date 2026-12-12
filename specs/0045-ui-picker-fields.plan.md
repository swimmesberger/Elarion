---
type: Plan
title: "Plan 0045: Combobox, date, duration and sheet components"
description: "How spec 0045 is built: parsing and search state in the headless package, the primitives and fields in the styled package on Radix alone, the Billing sample's invoice form, and where the tests sit."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T12:00:00Z }
status: stable
---
# Plan 0045: Combobox, date, duration and sheet components

Builds [spec 0045](0045-ui-picker-fields.md). It relies on [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md)
and [ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md) and creates no ADR: every choice
below follows from those two, or is revisable without breaking a caller.

## Where the code goes

ADR-0148 puts state in the headless package, so a design system of an application's own reuses it. What turns text
into a value is state, not markup, so the parsing goes there too.

| Package | Adds | FR |
|---|---|---|
| `elarion-ui-headless`, framework-free entry | `parseDuration(text, {locale, bare})` and `formatDuration(minutes)`; `parseLocalDate(text, locale)` and `localDateOrder(locale)`; `weekStart(locale)`; `durationKind(schema, path)`, which tells an integer member from a `TimeSpan` member | FR-007, FR-009 to FR-013 |
| `elarion-ui-headless`, `/react` | `useListSearch(list, member, {delayMs})`: sets one filter of a list handle from typed text, debounced (250 ms by default), and reports whether the list has more rows than its page | FR-002, FR-003 |
| `elarion-ui`, primitives | `sheet.tsx` (on Radix Dialog, as shadcn/ui's sheet), `combobox.tsx` (Radix Popover with a listbox driven by `aria-activedescendant`), `calendar.tsx` (a month grid of our own) | FR-001, FR-006, FR-009, FR-015 |
| `elarion-ui`, bound | `ComboboxField`, `DateField` and `DurationField` in `command-form.tsx`'s module family, over `FormField`; a small `usePickerSurface()` that chooses popover or bottom sheet with `matchMedia("(min-width: 40rem)")` | FR-001 to FR-005, FR-007, FR-008, FR-014 |

## Choices that stay inside the plan

- **No calendar or combobox library.** `react-day-picker` and `cmdk` are what shadcn/ui uses, but ADR-0148 keeps
  the styled package at four runtime dependencies (FR-017). The month grid is about 150 lines over `Intl`; the
  listbox reuses Radix Popover for positioning and focus. Revisit only if accessibility testing shows a gap that
  either library closes.
- **Locale data from `Intl`.** The numeric order of a typed date comes from `Intl.DateTimeFormat#formatToParts` on a
  fixed date. Month and weekday names come from `Intl.DateTimeFormat`. The first day of the week comes from
  `Intl.Locale#getWeekInfo()`, or `weekInfo` where only that exists, with Monday as the fallback. The decimal
  separator comes from `Intl.NumberFormat#formatToParts`.
- **Two-digit years** are read as 20yy. A typed date without a year takes the current year.
- **Duration grammar.** In order: `h:mm`, then `<n>h <n>m` in any combination, then a decimal number (the locale's
  separator or a dot) optionally followed by `h` or `m`. A bare number takes the `bare` unit. Seconds are not read.
  Rounding is half away from zero, to whole minutes.
- **`TimeSpan` detection.** `OperationSchemaExporter` builds on System.Text.Json's `JsonSchemaExporter`, which
  exports `TimeSpan` as a string with the pattern `^-?(\d+\.)?\d{2}:\d{2}:\d{2}(\.\d{1,7})?$` (confirmed against
  the exporter on .NET 11; `DateOnly` is `format: date`, `TimeOnly` `format: time`). The client generator turns the
  pattern into a `regex` check, so `durationKind` does not read the pattern: it probes the member's schema, which is
  a `TimeSpan` member when it accepts `"01:30:00"` and refuses `90`, and an integer member otherwise. That holds for
  any request schema that validates, generated or written by hand, and needs no Elarion keyword.
- **Combobox and the current page.** The field renders the rows of the page the list holds, at the list's default
  size, and reads `hasMore` from the list's total or its next cursor. It never pages inside the popup (spec,
  out of scope).
- **Selected label.** `selected` is `{value, label}`. When the value changes to one picked from the options, the
  field keeps the picked option's label, so `selected` matters only for the initial value.

## Labels

New keys under `elarion.`, with English defaults in the headless package's labels:
`elarion.combobox.search`, `elarion.combobox.empty`, `elarion.combobox.more`, `elarion.combobox.clear`,
`elarion.combobox.placeholder`, `elarion.date.pick`, `elarion.date.invalid` (with `{example}`),
`elarion.date.before-min`, `elarion.date.after-max`, `elarion.calendar.previous-month`,
`elarion.calendar.next-month`, `elarion.duration.invalid`, `elarion.duration.below-min`,
`elarion.duration.above-max`. Keys are kebab-case like the existing ones; one message per limit reads better than one
for both. The limit messages take `{min}` and `{max}` formatted by the shell. The sheet's close button reuses
`elarion.action.close`.

## The Billing sample

- `ListClients` takes an optional `Search` (a name or number prefix, matched case-insensitively, its own `%` and `_`
  matched as text) and keeps its existing order; the regenerated schema shows it as `search`. (`Query` is the
  request record's own name, so a member cannot take it.) The handler's declared query takes the prefix as an
  optional filter, `(@prefix IS NULL OR …)`, so the generator writes one text without the search and one with it
  ([spec 0044](0044-sql-query-variants.md)); both are described in the schema snapshot (`db snapshot`).
- `InvoiceForm` replaces its `SelectField` over all clients with `ComboboxField` over `clients.list`, and the
  `TextField type="date"` with `DateField`.
- The sample has no length of time to enter, so `DurationField` is covered by the package tests only. The
  TimeTracking sample has no web app.

## Tests

Names follow the spec's scenarios, as in spec 0021.

- `elarion-ui-headless/tests/duration.test.ts`: the grammar table of FR-010 and FR-011 under `en` and `de`, rounding,
  refusals, `TimeSpan` text both ways, `durationKind` on an integer and on the exported `TimeSpan` schema.
- `elarion-ui-headless/tests/dates.test.ts`: `parseLocalDate` under `de`, `en-US`, `en-GB` and ISO input, impossible
  dates, two-digit years; `weekStart` for `de` and `en-US`.
- `elarion-ui-headless/tests/react.test.tsx`: `useListSearch` debounces, sets only its member, resets to the first
  page, reports `hasMore`.
- `elarion-ui/tests/combobox-field.test.tsx`, `date-field.test.tsx`, `duration-field.test.tsx`, `sheet.test.tsx`:
  each scenario of the spec in jsdom with the existing harness, the keyboard paths with `user-event`, and the axe
  check the harness already offers (FR-018). The phone scenarios stub `matchMedia`.
- `Billing.Tests`: `ListClients` filters by the search text, on an in-memory SQLite database.

The sample's web build and type-check in CI cover FR-019's wiring.

## Documentation

- `docs/concepts/frontend-modules/ui-packages.mdx`: the three fields and the sheet, with the duration grammar.
- `CHANGELOG.md`: an entry under the unreleased version for both npm packages and the sample.
- `GLOSSARY.md`: no new term; the fields are bound components.

## Order

1. Confirm the `TimeSpan` schema shape; headless parsing and `useListSearch` with their tests.
2. `Sheet` and `Calendar` primitives.
3. `DurationField` and `DateField`.
4. `Combobox` and `ComboboxField`.
5. The Billing sample, the published page, the changelog.

Steps 2 to 4 can be separate pull requests on top of step 1.
