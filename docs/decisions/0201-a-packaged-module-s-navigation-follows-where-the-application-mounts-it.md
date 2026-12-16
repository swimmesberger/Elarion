---
type: Architecture Decision Record
title: "ADR-0201: A packaged module's navigation follows where the application mounts it"
description: "A contribution's path may be module-relative (`~/`, `~/entries`); an extension point declares which fields of its payload are paths; a route factory marks its top route with `staticData: { elarion: { module } }`; `moduleMounts(router)` reads each module's mount from the router, and the registry resolves every module-relative path against it, failing when a module has none; a manifest factory, a path-only check and resolving in the shell rejected. Amends ADR-0165."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T23:30:00Z }
status: stable
---
# ADR-0201: A packaged module's navigation follows where the application mounts it

- Status: Accepted
- Amended by: [ADR-0214](0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md)
  (proposed): decision 5, the shell contract's navigation resolves a link into a module against its mount
- Date: 2026-12-12
- Amends: [ADR-0165](0165-ui-module-discovery-and-route-factories.md) (its consequence "a module's navigation items
  name its default path" and its rejected alternative "navigation items that follow the mount path")
- Related: [ADR-0032](0032-frontend-contribution-model.md) (manifests are data, resolved against a snapshot),
  [ADR-0112](0112-elarion-ships-ui-components.md) (the shell contract's navigation),
  [packaged modules](../packaged-modules.md) section 8.3, [spec 0050](../../specs/0050-module-mounts.md)

## Context

A packaged UI module's route factory takes its parent and its path from the application (`timeTracking(rootRoute,
"hours")`, ADR-0165), but its manifest is static data written before any route exists, so its navigation item names the
module's default path (`to: "/time"`). An application that mounts the module elsewhere, at another path or under a
parent with a path of its own, gets a navigation item that leads to no page, and nothing tells it. ADR-0165 accepted
that and deferred a fix "until an application needs to move a module with its navigation"; the Billing template, which
composes two packaged modules, is that application.

The only place the application states where a module hangs is the line that calls the route factory. Any answer that
does not make the application say it a second time (and so let the two drift) must read it from the route tree the
application built. TanStack Router lets a route carry `staticData`, which the router keeps on the route, and knows every
route's `fullPath` once the router is created.

## Decision

1. **A path in a contribution may be module-relative**: `"~/"` is the module's top route, `"~/entries"` a path below
   it. A path that does not start with `~` stays what it is, absolute in the application. The `~` reads as "this
   module's home" and cannot be confused with the router's own relative paths (`.`, `..`), which resolve against the
   current page. A value that starts with `~` otherwise (`"~entries"`) is an error, not an absolute path.
2. **An extension point declares which fields of its payload are paths**: `defineExtensionPoint<NavigationItem>(id,
   { paths: ["to"] })`, typed to the payload's string fields. The shell contract declares `to` on `shellNavigation` and
   on `shellQuickActions`. Only declared fields are resolved, so a label or any other string that happens to start
   with `~` is never touched.
3. **A route factory marks its top route with its module's name**: `createRoute({ getParentRoute: () => parent, path,
   staticData: { elarion: { module: "TimeTracking" } } })`, the same `elarion.module` the UI module marker carries in
   `package.json`. `@swimmesberger/elarion-contributions/tanstack-router` types the field on TanStack's
   `StaticDataRouteOption`.
4. **`moduleMounts(router)`** in `/tanstack-router` reads the created router's routes and returns the **module
   mounts**, each marked module's name with the full path of its marked route (`{ TimeTracking: "/hours" }`). A module
   marked on two routes, mounted twice, is an error naming both paths: its navigation could lead to either.
5. **The registry resolves module-relative paths.** `createContributionRegistry(manifests, caps, { mounts })` and
   `createContributionRegistryStore(manifests, source, { mounts })` resolve every declared path field of every
   contribution against the mount of the module whose manifest contributes it, before the manifest's and the
   contributions' `when` clauses are evaluated, and fail with an error naming the contribution, the module and the fix when that module has no mount (no
   `mounts` passed, its routes not registered, or its route not marked). The check runs over every contribution, visible
   or not, so the error does not depend on who signs in. A module's contributions resolve only against its own mount;
   a link into another module stays absolute, through the shell contract.
6. The application passes the mounts once, where it builds its registry:
   `createContributionRegistry(manifests, caps, { mounts: moduleMounts(router) })`. The mounts are a plain record, so
   an application on another router (the Angular bindings) supplies them from its own route configuration.

## Consequences

- An application moves a packaged module, its pages and its navigation, by changing the one route line. Its own
  modules, whose paths are absolute, do not change.
- A module author writes `to: "~/"` and one `staticData` line. A module that keeps an absolute `to` behaves as before
  ADR-0201 and still names only its default path.
- Forgetting a piece fails at the first registry resolution with a sentence that says which piece, instead of a
  navigation item that leads nowhere. That moves an error from a click to start-up: an application that registers a
  module's manifest but deliberately not its pages must not use module-relative paths in that module, or must register
  them.
- `defineExtensionPoint` gains an optional second argument; an extension point without `paths` is unchanged. A
  point owner who adds a path field later must add it to `paths`, or its module-relative values reach the slot
  unresolved; the shell contract's points are covered by a test.
- The search providers' results (`SearchResult.to`) are computed at run time, not contributed as data, so they are not
  resolved: a provider that links into its module's pages builds absolute paths itself. The module learns no mount
  through the shell contract today.

## Rejected alternatives

- **A manifest factory** (`manifest(mount)`), called by the application with the mounted path. The manifest stops
  being data that can be read without running module code (ADR-0032), every packaged module changes shape whether it
  has navigation or not, each module joins paths by hand, and the application still has to learn the path from the
  route tree, so it needs the route marker anyway.
- **A build or dev-time check alone** that every navigation target exists in the route tree. It turns the silent dead
  link into an error, but the application still cannot move the module with its navigation: it would have to override
  or fork the module's item. Decision 5 gives the check for module-relative paths as a side effect.
- **Resolving in the virtual module** (`virtual:elarion-ui-modules`). The application calls the route factory it
  imports from the package, for its types, not the virtual module's copy, so the virtual module never sees the path.
- **Resolving in the shell** when it renders an item. The shell receives items from the registry without the module
  that contributed them; only the registry knows the owner.
- **Recognising `~` in every string field** instead of declared path fields: shorter, but it would rewrite any string
  that happens to start with `~`, and a point owner could not tell from the type which fields are paths.
- **A function the application applies to its manifests** (`mountManifests(manifests, mounts)`) with the registry
  unchanged. An application that forgets the call hands `~/` to its shell silently; in the registry an unresolved
  module-relative path always fails.
- **Finding the module's route without a marker**, by its default path or by the order of the route tree: the default
  path is exactly what the application may change, and the order is the application's.
- **Module-level state set by the route factory** (the factory records its mount in a variable its manifest reads):
  two applications, or two tests, in one process would share it, and the manifest would depend on when the factory
  ran (ADR-0165's reason).
