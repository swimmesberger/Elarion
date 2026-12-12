---
type: Plan
title: "Plan for spec 0050: module mounts"
description: "How module-relative paths, the extension point's path fields, moduleMounts(router) and the registry's mounts option are built, and where they are tested."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T23:30:00Z }
status: stable
---
# Plan for spec 0050: module mounts

Spec: [0050-module-mounts.md](0050-module-mounts.md). Decision:
[ADR-0201](../docs/decisions/0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md).

The branch stacks on `feat/billing-template-sample` (pull request #272), which brings the time-tracking packaged
module; it targets that branch until #272 is merged.

## `@swimmesberger/elarion-contributions` (core, `src/index.ts`)

- `ExtensionPoint<TItem, TContext>` gains `readonly paths?: ReadonlyArray<string>`. `defineExtensionPoint(id,
  options?)` takes `ExtensionPointOptions<TItem> = { readonly paths?: ReadonlyArray<PathField<TItem>> }`, where
  `PathField<T>` is the keys of `T` whose type is assignable to `string | undefined`. The kit's `defineExtensionPoint`
  forwards it. The point object stays plain data (`{ id, paths }`).
- `ModuleMounts = Readonly<Record<string, string>>` and `ContributionRegistryOptions = { readonly mounts?:
  ModuleMounts }`.
- `resolveModulePath(value, mount)`: the join of FR-001 (`~`/`~/` → mount; `~/rest` → mount without trailing `/` +
  `/rest`; mount `/` → `/rest`). Exported, since a search provider may want the same join; any other path is returned
  as it is, so the test for a module-relative path stays internal.
- `createContributionRegistry(manifests, capabilities, options = {})`: a first pass over every manifest, batch and item
  rewrites the declared path fields of each item whose value is module-relative into a shallow copy, throws (FR-006)
  when the manifest's module has no mount, and throws (FR-014) for a value that starts with `~` without being
  module-relative. Items without module-relative values are kept by identity, so an application without `mounts` sees
  the same item objects as before (FR-013). The existing visibility pass then runs over
  the resolved items.
- `createContributionRegistryStore(manifests, source, options = {})` forwards the options on every rebuild.

## `/tanstack-router` (`src/tanstack-router.ts`)

- `declare module "@tanstack/react-router" { interface StaticDataRouteOption { readonly elarion?: { readonly module:
  string } } }` (FR-009); the augmentation resolves through the router's re-export, as checked when this was planned.
- `moduleMounts(router)`, typed structurally on `RouterRoutes` (`{ routesById: Record<string, { fullPath; options:
  { staticData? } }> }`) so the function does not need the application's router type. It walks `routesById`, collects
  marked routes, and throws on a second route of one module (FR-008). Two routes at one path under one parent share an
  id, which TanStack's own router rejects ("Duplicate routes found"), so `routesById` cannot hide a duplicate.
- The `RouteFactory` docs and example show the marker.

## `@swimmesberger/elarion-ui-headless`

- `shellNavigation` and `shellQuickActions` are defined with `{ paths: ["to"] }`; `NavigationItem.to` and
  `QuickAction.to` say they may be module-relative. The package builds against the contributions package by `file:`.

## Samples and template

- `samples/Billing/Billing.Web/module-packages/help` and `samples/Billing/suite/time-tracking/web`: `to: "~/"`, the
  marker on the top route, the comments that said the manifest cannot follow the path removed.
- `samples/Billing/Billing.Web/src/main.tsx`: `createContributionRegistry(manifests, caps, { mounts:
  moduleMounts(router) })`.
- `src/Elarion.Templates/content/elarion-module/web/src`: the marker on the top route; the manifest's comment names
  `~/`.

## Tests (`src/elarion-contributions/tests`)

- `contributions.test.ts`: resolution of `~`, `~/`, `~/rest`, a mount of `/`, absolute paths untouched, undeclared
  fields untouched, a point without `paths`, the failure with and without `mounts`, the failure for a hidden item,
  identity kept without module-relative paths, the store forwarding the options.
- `tanstack-router.test.ts`: `moduleMounts` over a created router (root, under a parent with a path, at a custom
  path), and the failure for a module mounted twice; an end-to-end case from route factory to resolved `to`.
- `typing.tsx` / `route-factory.ts`: `paths` accepts only string fields of the payload (a `@ts-expect-error` for a
  number field and an unknown key); the factory with `staticData` still satisfies `RouteFactory` and keeps its route
  types.
- `elarion-ui-headless`: a test that `shellNavigation.paths` and `shellQuickActions.paths` contain `to`.
- The Billing web app has no test runner: FR-011 is held by its build (`tsc -b`, `vite build`, which type-check
  `moduleMounts(router)` in `main.tsx` and the markers) and was checked once by resolving both packages' real manifests
  against routers built from their real route factories, at the default and at moved paths.
- `ModuleTemplateTests`: the marker in `routes.tsx` and `~/` in the manifest's comment (FR-012).

## Documentation

- `docs/concepts/frontend-modules/packaged-ui-modules.mdx`: the route factory example with the marker, a section on
  navigation that follows the mount, replacing "the module's navigation names its default path".
- `docs/packaged-modules.md` sections 8.2 and 8.3; `GLOSSARY.md` (module mount, module-relative path);
  `CHANGELOG.md`; `docs/decisions/index.md` and `docs/log.md`.
