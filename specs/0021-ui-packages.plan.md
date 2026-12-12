---
type: Plan
title: "Plan 0021: UI packages"
description: "How spec 0021 is built: the two npm packages and their entries, the state modules and hooks, the shell contract, the styled primitives and bound components, the tests, the Billing sample's move, and the CI and publish wiring."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T20:00:00Z }
status: draft
---
# Plan 0021: UI packages

How [spec 0021](0021-ui-packages.md) is built. The decisions are in
[ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md) and
[ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md). Built on 2026-12-06.

## What changes where

| Place | Change |
|---|---|
| `src/elarion-ui-headless` | New package. `.`: `client.ts` (`defineElarionClient`, the method map types), `list.ts` (list config, state, params, sort, paging, `readPage`), `command.ts` (`createCommand`: the store of one call with decisions and previews), `form.ts` (`createForm`), `schema.ts` (Standard Schema validation, issue paths, `requiredMembers`), `errors.ts` (`classifyError`), `labels.ts` (`createLabels`, the `elarion.*` defaults), `gating.ts` (`decideCall` over `canCall`). `/react`: `useList`, `useCommand`, `useCommandForm`, `useCanCall`, `shell.tsx` (the shell contract and its points). `/tanstack-router`: `createRouterNavigation`. |
| `src/elarion-ui` | New package. `theme.css`; `primitives/` (button, form controls, overlays, display) on the unified `radix-ui` package with `class-variance-authority` and `tailwind-merge`; `bound/` (`columns.tsx`, `data-table.tsx`, `command-form.tsx`, `dialogs.tsx`, `states.tsx`). |
| `samples/Billing/Billing.Web` | The copied shadcn/ui components, `components.json` and the per-module query hooks go. `lib/rpc.ts` binds the client, `platform/ShellRoot.tsx` implements the shell, `platform/labels.ts` holds the app's texts, the sidebar renders `shellNavigation`, the tables are `DataTable`s over unpaged lists, the create dialogs are `CommandForm`s (`InvoiceForm` is shared by the page and the cross-module row action). |
| `Elarion.slnx` | The two `NoTargets` wrappers. |
| `.github/workflows/ci.yml`, `publish.yml` | The two packages in the npm matrices, with the local packages they link built first; publishing pins their Elarion peers to the release version. |
| Docs | `docs/concepts/frontend-modules/ui-packages.mdx` (new), the frontend-modules index and React page, `docs/reference/packages.mdx`, the tutorial's next steps, `docs/packaged-modules.md` (sections 12 and 13), `GLOSSARY.md`, `CHANGELOG.md`, `AGENTS.md` and the framework pattern rule (the UI exception), ADR-0032 (non-goal amended), ADR-0112 (accepted), ADR-0148 (new). |

## Shapes

- The state modules are plain functions over immutable state (`toggleSort(config, state, key, additive)`), so they
  are tested without a DOM. The command and the form are small stores with `getSnapshot` and `subscribe`, read by
  the hooks with `useSyncExternalStore`.
- A list's params are layered: the list's base params, the preset, the filters, then paging; the sort is sent only
  when the person chose one, so the method's default applies otherwise.
- `readPage` reads an `OffsetPage`, a keyset `Page`, an array, or rows a selector picks; no result yet is an empty
  page.
- An undeclared decision-required answer is treated as a confirmation (one option, the confirm label).
- `requiredMembers` probes each member of an object schema with `undefined` and `null`, following nested objects;
  it needs a schema with a `shape` (Zod), and marks nothing otherwise.
- `useShell()` throws outside a provider; `useLabels()` falls back to the default labels, so a primitive renders
  outside a shell.
- `createRouterNavigation` takes any object with a `navigate`, so a router typed by another copy of the router
  package fits.

## Tests

- `src/elarion-ui-headless/tests`: list, command, form, schema, error and label units; the hooks and the shell with
  Testing Library on jsdom (a fake client, a `QueryClient` without retries).
- `src/elarion-ui/tests`: the data table, the command form, the dialogs and the error state with Testing Library,
  `user-event` for the keyboard paths, and axe-core (colour contrast off: jsdom has no layout).
- Spec scenarios map to tests by name: the list scenarios in `data-table.test.tsx` and `react.test.tsx`
  (`useList`), the form scenarios in `command-form.test.tsx` and `react.test.tsx` (`useCommandForm`), the shell
  scenarios in `react.test.tsx` ("the shell contract"), decisions and previews in `command.test.ts` and
  `command-form.test.tsx`, the look by building the Billing sample.

## CI

The packages are members of the repository's npm workspace
([ADR-0199](../docs/decisions/0199-the-repository-s-npm-packages-and-samples-share-one-npm-workspace.md)): CI installs
once at the root and builds the members in the order of `workspaces`, `elarion-contributions` before
`elarion-ui-headless` before `elarion-ui`; the publish matrix builds a package's linked packages before it. Published, the packages link nothing: the `file:` links are development dependencies, and
the peers are pinned to `^<version>` of the release.
