---
type: Specification
title: "Spec 0021: UI packages"
description: "Two npm packages bind the generated client to a user interface: a headless one with list, command and form state and the shell contract, and a styled React one with theme tokens, primitives and the data table, command form, dialogs and error states; the Billing sample moves onto them."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T20:00:00Z }
status: stable
---
# Spec 0021: UI packages

This spec builds step 6 of [Packaged modules](../docs/packaged-modules.md) (section 13): the user interface
packages that [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md) decided on. The details the build
settled, and what was rejected, are in [ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md).
The published page is [UI packages](../docs/concepts/frontend-modules/ui-packages.mdx).

## Intent

A frontend developer writes a list page or a form once per method, not once per application. The generated client
already says how a list pages and sorts, which presets and limits it has, what a request must contain, which errors
it declares, which decisions it may ask and which lists a command makes stale. `@swimmesberger/elarion-ui-headless`
turns that into the state of a list, a command and a form, and gives a module the shell contract it can count on in
every application. `@swimmesberger/elarion-ui` renders that state with styled React components whose look the
application sets through shadcn/ui's token names. A packaged module renders the same table and the same form in
every application that composes it.

## User scenarios

### A list page pages, sorts and filters on the server (P1)

A developer binds the generated client with `defineElarionClient` and renders
`<DataTable list={useList(api, "invoices.list")} columns={…}>`; the method pages by offset, has the sort key
`number` (ascending, the default) and the preset `open`.

- Given the first page, when it arrives, then the table shows its rows, formatted, and the total.
- Given the table, when the developer looks at its headers, then only the column whose sort key is one of the
  method's offers a sort, and its header says it is sorted ascending.
- Given the sortable header, when the person activates it with the mouse or the keyboard, then the list asks again
  with `sort=-number`.
- Given the preset chips, when the person picks `open`, then the list asks with the preset's params and the first
  page, and the chip is pressed.
- Given a next page, when the person goes forward, then the list shows the next page.
- Given a method that does not page, when its result arrives, then the table shows the rows its row selector reads,
  and no pager.

### A list follows the caller and the server (P1)

- Given a row action bound to a method the caller may not call, when the table renders, then the action is not
  shown.
- Given a row action with a confirmation, when the person declines, then the action does not run.
- Given a list that names a client-event topic, when that event arrives, then the list asks again.
- Given a failed load, when the table renders, then it shows the error by its kind, with its support reference and
  a retry where trying again can help.
- Given an empty result, when the table renders, then it shows the empty state.
- Given selectable rows, when the person selects all and then pages, then the selection is dropped.

### A form validates on both sides (P1)

A developer renders `<CommandForm form={useCommandForm(useCommand(api, "invoices.create"), …)}>` with fields.

- Given the request schema, when the form renders, then a field whose member is not nullable is marked required.
- Given invalid values, when the person submits, then the fields show their messages and nothing is sent.
- Given valid values typed from the keyboard, when the person presses Enter, then the call is sent with them,
  the lists the method makes stale query again, a success is notified, and the form is reset.
- Given a server validation error, when it arrives, then each message is on the field its member path names, the
  messages for the whole request are above the buttons, and typing in a field clears its message.
- Given another failure, when it arrives, then it is notified through the shell by its kind.

### A module runs in any application's shell (P1)

- Given a module page outside a `ShellProvider`, when it renders, then it fails with a message that names the
  provider.
- Given an application that supplies capabilities and a transport, when it creates its shell, then navigation,
  notifications, confirmation, labels and the error boundary have defaults.
- Given a shell over a TanStack router, when a component navigates, then the router navigates.
- Given modules that contribute to `shellNavigation` with phone tab ranks, when the shell picks a phone's tabs,
  then it takes the visible ranked items, lowest rank first, up to the maximum.

### Decisions and previews are asked, not coded (P2)

- Given a command whose server answers that a decision is required, when the person picks an option in the
  decision dialog, then the call is sent again with the answer and the dialog closes.
- Given a previewable command, when the person checks it, then the preview dialog shows the outcome; when the
  person applies it, then the call is sent with the preview's fingerprint.
- Given an outcome that changed before the commit, when the commit is refused, then the dialog shows the new
  outcome and says that it changed.
- Given the shell's confirmation, when the person cancels it with Escape, then it resolves false.

### The application keeps its look (P2)

- Given an application stylesheet that imports `theme.css` and sets its own token values, when the application
  builds, then the components use the application's values and the components' classes are generated.
- Given the Billing sample, when it is built, then it uses no copied component and type-checks.

## Requirements

- **FR-001**: `@swimmesberger/elarion-ui-headless` MUST hold list, command and form state in an entry that imports
  no UI framework, and MUST NOT import generated code; a generated client MUST be bound with
  `defineElarionClient`, whose members other than `call` are optional.
- **FR-002**: A list MUST send only sort keys the method declares, at most its maximum sort levels, and a page size
  within its `size` limits; it MUST support offset paging, keyset paging and a result that is not paged.
- **FR-003**: A list's query key MUST be `[method, params]`, so that a command's invalidation keys make it stale.
- **FR-004**: A list MUST query again when a client-event topic it names arrives, and after the event connection
  reconnects.
- **FR-005**: A command MUST put a server validation error on the fields its member paths name and keep the
  messages for the whole request apart; it MUST ask a declared decision and send the call again with the answer;
  it MUST preview a previewable command and commit with the preview's fingerprint.
- **FR-006**: A form MUST validate against the method's request schema before it sends, and MUST mark a member
  required when the schema accepts neither a missing value nor null.
- **FR-007**: An action bound to a method MUST be hidden or refused when the method's requirements deny the
  caller; the server still decides.
- **FR-008**: The `/react` entry MUST provide the shell contract: `ShellProvider`, `useShell()`, navigation,
  capabilities, notifications, confirmation, labels and formatting, transport, an error boundary, and the shell's
  extension points `shellNavigation`, `shellNavigationSections`, `shellSettingsSections`, `shellDashboardWidgets`,
  `shellSearchProviders` and `shellQuickActions` with payload types Elarion owns.
- **FR-009**: `useShell()` outside a `ShellProvider` MUST throw.
- **FR-010**: `@swimmesberger/elarion-ui` MUST ship `theme.css` with shadcn/ui's token names and neutral light and
  dark values, and its components MUST read only those tokens.
- **FR-011**: `@swimmesberger/elarion-ui` MUST ship the primitives the bound components use, with shadcn/ui's
  component APIs, and the bound components: data table, command form and fields, confirmation, decision and
  preview dialogs, error, empty and page-header states.
- **FR-012**: Every text a component shows MUST come from the shell's labels, under keys that start with
  `elarion.`, with English defaults the application can override.
- **FR-013**: Both packages MUST declare React, TanStack Query, the router and the Elarion packages as peer
  dependencies, and their `exports` MUST NOT expose any path but their entries (and `theme.css`).
- **FR-014**: The bound components MUST have no accessibility violations that axe-core finds, and the data table's
  sorting and the form's submission MUST work from the keyboard.
- **FR-015**: The Billing sample's web app MUST use the packages and no copied component, and MUST type-check and
  build.

## Success criteria

- **SC-001**: A list page over a list method that has sort keys, presets and limits needs no code of its own for
  paging, sorting, presets, gating, loading, empty and error states.
- **SC-002**: A form over a command needs no code of its own to show client and server validation errors on their
  fields or to mark required fields.
- **SC-003**: The Billing sample's web app carries no copied component and no query or mutation hook of its own for
  its lists and its create commands.
- **SC-004**: Both packages build, test and pack in CI and publish with every Elarion release.

## Out of scope

- Angular bindings of the headless state (ADR-0112, section 8: when an application asks).
- A shell layout, a brand, or components for an application domain.
- Column visibility, column resizing, row grouping, virtualised rows, field arrays.
- Locales other than English.
- Visual regression tests.

## Decisions

- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md): Elarion ships UI components; the application
  keeps the look.
- [ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md): the UI state lives in the headless
  package; components take a hook's handle.
- [ADR-0032](../docs/decisions/0032-frontend-contribution-model.md): extension points, which the shell contract's
  points are.
