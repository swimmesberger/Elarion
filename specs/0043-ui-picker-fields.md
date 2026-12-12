---
type: Specification
title: "Spec 0043: Combobox, date, duration and sheet components"
description: "Four additions to @swimmesberger/elarion-ui that a packaged module's forms need: a combobox field that searches a list method, a date field with a calendar, a duration field that reads what people type, and the sheet primitive that both pickers open in on a phone."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T12:00:00Z }
status: stable
---
# Spec 0043: Combobox, date, duration and sheet components

This spec changes the UI packages of [spec 0021](0021-ui-packages.md). The baseline is the published
[UI packages](../docs/concepts/frontend-modules/ui-packages.mdx) page: the command form's fields today are a text, a
multi-line text, a number and a select field, and the primitives have no sheet. What becomes different: three bound
fields and one primitive join `@swimmesberger/elarion-ui`.

## Intent

A packaged module's form picks a record from a list that may be long, takes a calendar date, and takes a length of
time, and it does so the same way in every application that composes it. Today a frontend developer writes these
controls once per application, or falls back to a select field that loads every option and a browser date input
that ignores the shell's locale. `ComboboxField` searches a list method on the server as the person types.
`DateField` reads and shows a date in the shell's locale and offers a calendar. `DurationField` reads the ways people
write a length of time and sends it in the shape the request schema declares. On a phone, both pickers open in a
`Sheet` at the bottom of the screen. Each is a bound component (ADR-0112, section 7): it binds a member of a method's
request schema, the shell's labels and formatting, and, for the combobox, a list method.

## User scenarios

### A combobox finds a record among many (P1)

A developer renders `<ComboboxField name="clientId" label="Client" list={useList(api, "clients.list")}
search="search" option={(client) => ({value: client.id, label: client.name})}/>` inside a `CommandForm`. The list
method takes the search text in its `search` member.

- Given the closed field, when the person types "ac", then the list asks again with `search` set to "ac", once the
  person stops typing, and the field shows the matching options.
- Given the open options, when the person moves with the arrow keys and presses Enter, then the highlighted option's
  value is set on the form member and the field shows its label.
- Given more matches than the first page holds, when the options show, then the field says that more match and that
  typing narrows them.
- Given no match, when the result arrives, then the field shows the empty text.
- Given a failed search, when the error arrives, then the field shows the error by its kind with a retry.
- Given a form whose initial value is an id that is not among the loaded options, when the field renders, then it
  shows the label the developer gives in `selected`.
- Given an optional member with a value, when the person clears the field, then the member has no value.
- Given the open options, when the person presses Escape, then the options close and the value is unchanged.

### A combobox over fixed options (P2)

- Given `options` instead of `list`, when the person types, then the field filters the options by their labels,
  ignoring case and accents, without a request.

### A date field reads the shell's locale (P1)

A developer renders `<DateField name="dueDate" label="Due date"/>`; the member's schema is a string with format
`date`, and the shell's locale is `de`.

- Given the value `2026-12-31`, when the field renders, then it shows `31.12.2026`.
- Given the person types `31.12.2026` and leaves the field, then the member is `2026-12-31`.
- Given the person types a date that does not exist, when the person leaves the field, then the field shows the
  invalid-date message and the member keeps no value.
- Given the calendar button, when the person activates it, then a calendar opens on the month of the value, or of
  today when there is none, its weeks start on the locale's first day, and picking a day sets the member and closes
  the calendar.
- Given the open calendar, when the person uses the arrow keys, Page Up, Page Down, Home and End, then the focus moves
  by day, month and week, and Enter picks the focused day.
- Given `min` and `max`, when the calendar shows, then days outside them cannot be picked, and a typed date outside
  them shows the out-of-range message.

### A duration field reads what people write (P1)

A developer renders `<DurationField name="minutes" label="Duration"/>`; the member's schema is an integer.

- Given the person types `1:30`, `1.5`, `1,5` under a locale whose decimal separator is a comma, `1.5h`, `90m` or
  `1h 30m`, when the person leaves the field, then the member is `90` and the field shows `1:30`.
- Given a bare number, when the person leaves the field, then it is read as hours, unless the field's `bare` prop is
  `"minutes"`.
- Given a member whose schema is a .NET `TimeSpan` string, when the person enters `1:30`, then the member is
  `01:30:00`.
- Given text that is no duration, or a negative one where `min` is not below zero, when the person leaves the field,
  then the field shows the invalid-duration message.
- Given `max`, when a longer duration is entered, then the field shows the out-of-range message.

### Pickers fit a phone (P2)

- Given a viewport narrower than Tailwind's `sm` breakpoint, when the person opens a combobox's options or a date
  field's calendar, then they open in a sheet at the bottom of the screen instead of a popover.
- Given an open sheet, when the person presses Escape or taps outside it, then it closes and the focus returns to the
  field.

### A sheet for a module's own panels (P2)

- Given `<Sheet>` with `<SheetContent side="right">`, when it opens, then it slides in from the right, traps the
  focus, is labelled by its `SheetTitle`, and closes on Escape.

## Requirements

- **FR-001**: `@swimmesberger/elarion-ui` MUST export `ComboboxField`, `DateField` and `DurationField` as command form
  fields with `FormField`'s label, description, required mark and message, and MUST export the primitives `Combobox`
  (with its parts), `Calendar` and `Sheet` (with `SheetTrigger`, `SheetClose`, `SheetContent`, `SheetHeader`,
  `SheetFooter`, `SheetTitle` and `SheetDescription`, as in shadcn/ui).
- **FR-002**: `ComboboxField` MUST take either a list handle with the name of the params member that carries the
  search text, or fixed `options`; with a list, it MUST set that member as the person types, debounced, and MUST show
  only the rows of the list's current page.
- **FR-003**: `ComboboxField` MUST say so when the list reports more rows than it shows, and MUST show its empty,
  loading and error states with the bound components' texts and error kinds.
- **FR-004**: `ComboboxField` MUST show the label of the current value when that value is not among the loaded
  options, from the `selected` prop.
- **FR-005**: `ComboboxField` with fixed options MUST filter them by label, ignoring case and diacritics, without a
  request.
- **FR-006**: `Combobox` MUST follow the WAI-ARIA combobox pattern with a listbox popup: arrow keys move the active
  option, Enter picks it, Escape closes the popup without changing the value.
- **FR-007**: `DateField` MUST write a member whose schema is a string with format `date` as an ISO 8601 calendar date
  (`YYYY-MM-DD`), MUST show it with the shell's `formatDate`, and MUST read a date typed in the shell locale's
  numeric order or as an ISO 8601 date.
- **FR-008**: `DateField` MUST refuse a date that does not exist and a date outside `min` or `max`, with a message
  under its field and no value on the member.
- **FR-009**: `Calendar` MUST start its weeks on the locale's first day of the week, take its month and weekday names
  from the shell's locale, and support the keyboard: arrow keys by day and week, Page Up and Page Down by month, Home
  and End to the week's ends, Enter to pick.
- **FR-010**: `DurationField` MUST read `h:mm`, a decimal number of hours with the locale's or a dot's decimal
  separator, a number with the unit `h` or `m`, and hours and minutes together (`1h 30m`), and MUST show the value as
  `h:mm` once the person leaves the field.
- **FR-011**: `DurationField` MUST read a bare number as hours by default and as minutes when its `bare` prop is
  `"minutes"`, and MUST round to whole minutes.
- **FR-012**: `DurationField` MUST write whole minutes to an integer member and .NET `TimeSpan` text to a member whose
  schema is a `TimeSpan` string, decided from the request schema, and whole minutes when the form has no schema.
- **FR-013**: `DurationField` MUST refuse text that is no duration, a negative duration unless `min` is below zero,
  and a duration outside `min` or `max`, with a message under its field.
- **FR-014**: `ComboboxField` and `DateField` MUST open their pickers in a bottom `Sheet` below Tailwind's `sm`
  breakpoint and in a popover above it.
- **FR-015**: `Sheet` MUST open from the side its `SheetContent` names (`top`, `right`, `bottom`, `left`), trap the
  focus while open, close on Escape and on a press outside it, return the focus to its trigger, and keep its content
  clear of the device's safe-area insets.
- **FR-016**: Every new text MUST come from the shell's labels under keys that start with `elarion.`, with English
  defaults the application can override.
- **FR-017**: The new components MUST read only design tokens, and the package MUST NOT gain a runtime dependency
  beyond Radix, `class-variance-authority`, `clsx` and `tailwind-merge`.
- **FR-018**: The new components MUST have no accessibility violations that axe-core finds, and every scenario above
  that a person performs MUST work from the keyboard alone.
- **FR-019**: The Billing sample's invoice form MUST pick its client with `ComboboxField` over `clients.list`, which
  MUST take a search text, and MUST take its due date with `DateField`.

## Success criteria

- **SC-001**: A form that picks a record from thousands, takes a date and takes a length of time needs no control of
  the developer's own.
- **SC-002**: A person can complete such a form with the keyboard alone, and on a phone without zooming or scrolling a
  picker sideways.
- **SC-003**: The same typed date or duration gives the same value in every application whose shell has the same
  locale.
- **SC-004**: The styled package's install size grows by no third-party package.

## Out of scope

- A date range, a time-of-day field (a text field of type `time` covers it), and a date and time together.
- Picking several values in one combobox, and creating a new record from inside it.
- Paging through more matches inside the combobox; typing narrows them instead.
- A week or month planner view; that belongs to the module that needs it.
- Label texts in locales other than English (the application supplies them, as in spec 0021).
- Changing the existing confirmation, decision and preview dialogs to sheets on a phone.

## Decisions

- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md): Elarion ships UI components; section 7 admits a
  component that binds a framework contract or that a bound component uses, which is why `Sheet` enters with the
  pickers.
- [ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md): the styled package's dependencies stay
  at Radix, `class-variance-authority`, `clsx` and `tailwind-merge`.
- [ADR-0082](../docs/decisions/0082-requiredness-comes-from-nullability-in-both-directions.md): requiredness from
  nullability, which the new fields mark as the existing ones do.
