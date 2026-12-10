---
type: Architecture Decision Record
title: "ADR-0148: The UI state lives in the headless package; components take a hook's handle"
description: "The headless UI package owns list, selection and form state itself instead of TanStack Table and TanStack Form; a generated client is bound once with defineElarionClient; bound components take the handle a hook returns, not a method name; the shell's points have elarion.shell ids and icons are plain components."
status: stable
---
# ADR-0148: The UI state lives in the headless package; components take a hook's handle

- Status: Accepted
- Date: 2026-12-06
- Amends: [ADR-0112](0112-elarion-ships-ui-components.md) (its "on TanStack Table", "on TanStack Form", and the
  `<DataTable method=…>` sketch)
- Related: [spec 0021](../../specs/0021-ui-packages.md),
  [ADR-0032](0032-frontend-contribution-model.md) (extension points matched by id),
  [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md),
  [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md)

## Context

ADR-0112 decided that Elarion ships a headless and a styled UI package, and sketched the styled components on
TanStack Table (the data table) and TanStack Form (the command form). It named its hooks as placeholders and
showed a data table that takes a method name. Building the packages settled these points, and some of them are
public API that is hard to change once applications use it:

- what holds a list's state, its selection and a form's state;
- how a component reaches the generated client, which the packages may not import (each application generates
  its own);
- what a bound component takes;
- the ids of the shell's extension points and the type of an icon in their payloads.

## Decision

### 1. The headless package owns list, selection and form state

The framework-free entry of `@swimmesberger/elarion-ui-headless` holds the list state (page, size, cursor, sort
terms, preset, filters), the command state (pending, decision, preview, errors) and the form state (values,
touched fields, client errors, required members). Its React hooks keep the selection of a list. Neither TanStack
Table nor TanStack Form is a dependency.

The state is small and specific: a list's sort comes from the method's sort keys and its page size from its
limits, a form validates against a Standard Schema and takes requiredness from nullability (ADR-0082), and a
server's validation errors arrive by member path. Both libraries would need adapters for each of these, and the
framework-free entry would then depend on React libraries or stop being the state's single source.

### 2. A generated client is bound once

`defineElarionClient<RpcMethods>({ call, methodInfo, paramsSchemas, invalidatedBy, sortKeys, maxSortLevels,
presets, limits, decisionQuestion })` takes the generated values as they are. Every member but `call` is
optional, because the generator emits a block only when the schema has an entry for it. A packaged module binds
its own client the same way. The packages never import generated code.

### 3. A bound component takes a hook's handle

`useList(client, method, options)` returns a list handle; `<DataTable list={…}>`, `<PresetChips>` and `<Pager>`
render it. `useCommand(client, method, options)` returns a command handle; `useCommandForm(command, options)` a
form handle, which `<CommandForm form={…}>` renders; `<DecisionDialog>` and `<PreviewDialog>` take the command.
A page keeps the handle and can read its state, render its own controls beside the component, or render the
state with components of its own. Columns are typed by the row (`defineColumns<Row>`), and a column is sortable
when its sort key is one of the method's.

### 4. The shell's points and their payloads

The shell's extension points have ids under `elarion.shell.` (`elarion.shell.navigation`,
`elarion.shell.navigation-sections`, `elarion.shell.settings-sections`, `elarion.shell.dashboard-widgets`,
`elarion.shell.search-providers`, `elarion.shell.quick-actions`). An icon in a payload is a component that takes
`className` and `aria-hidden` (`ShellIcon`), so any icon set fits; the styled package draws its own icons with
lucide-react, a peer dependency. Labels in payloads are label keys; a key with no text shows as it is, so an
application without translations writes the text itself.

### 5. Label keys of what an application declares

Texts of Elarion's components are under `elarion.`. A preset chip reads `<method>.preset.<name>` and falls back
to the preset's name. A decision dialog's title is `<method>.decision.<code>.title`, else the default title, with
the server's message below it; an option's button is `<method>.decision.<code>.<option>`, else the option.

## Consequences

**Positive**

- The headless entry is the whole state and is tested without a DOM; a design system of an application's own
  reuses it unchanged.
- The styled package's dependencies stay at Radix, `class-variance-authority`, `clsx` and `tailwind-merge`.
- A page that needs a control the components do not have still uses the same list or command.

**Negative, accepted**

- Elarion maintains the state code that the two libraries would have provided: column visibility, column
  resizing, row grouping and field arrays are not there. A page that needs them composes TanStack Table or
  TanStack Form over the headless handle, and the packages add them when a framework contract needs them
  (ADR-0112, section 7).
- A page writes two lines (`useList` and `<DataTable>`) instead of one.

## Rejected alternatives

- **TanStack Table and TanStack Form, as ADR-0112 sketched.** See section 1; revisable when the packages need
  what those libraries do well and the state above does not.
- **A component that takes a method name** (`<DataTable method="invoices.list">`). It needs the client from a
  context, so a page that lists from two clients (its own and a packaged module's) cannot say which, and the
  page cannot reach the list's state.
- **Lucide's icon type in payloads.** It ties every module that contributes a navigation item to the icon set the
  styled package happens to use, and two copies of the type do not match when packages are linked.
