---
type: Specification
title: "Spec 0050: a packaged module's navigation follows where the application mounts it"
description: "A packaged UI module writes its navigation target relative to its own routes (`~/`); its route factory marks its top route with its module's name; the application passes moduleMounts(router) to the registry, which resolves the target against where the application mounted the module, and fails with a sentence naming the module when it was not mounted."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T23:30:00Z }
status: stable
---
# Spec 0050: a packaged module's navigation follows where the application mounts it

This spec changes packaged UI modules as the published
[Packaged UI modules](../docs/concepts/frontend-modules/packaged-ui-modules.mdx) page describes them: today the page
says a module's navigation names its default path whatever the application passes to its route factory. The decision
and its rejected alternatives are in
[ADR-0201](../docs/decisions/0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md), which
amends [ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md). How it is built is in the
[plan](0050-module-mounts.plan.md).

## Intent

An application mounts a packaged UI module's pages with one line, `...timeTracking(rootRoute, "hours")`, and may pass
another parent or path. Today the module's navigation item still leads to the module's default path, a page that does
not exist, and nothing tells the application. With this change a module writes its navigation target relative to its
own routes (`to: "~/"`), its route factory marks the route it hangs under the application's parent with the module's
name, and the application hands the module mounts read from its router to the contribution registry once. The registry
then resolves each module-relative target to the path the application chose, so moving a module's pages moves its
navigation, and a module whose pages the application did not mount fails at start-up with a sentence that names the
module and the fix, instead of a dead link.

## User scenarios

### Move a packaged module with its navigation (P1)

An application mounts a packaged module somewhere other than its default path.

- Given a packaged module whose navigation item has `to: "~/"` and whose route factory marks its top route with its
  module's name, when the application registers `...timeTracking(rootRoute, "hours")` and builds its registry with
  `{ mounts: moduleMounts(router) }`, then the item's `to` is `/hours`.
- Given the same module under a parent route with the path `admin`, when the application registers
  `...timeTracking(adminRoute)`, then the item's `to` is `/admin/time`.
- Given an item with `to: "~/entries"`, when the module is mounted at `/hours`, then its `to` is `/hours/entries`.
- Given the application's own module whose item has `to: "/clients"`, then its `to` stays `/clients`.

### Learn that a module is not mounted (P1)

An application composes a module's manifest but its navigation cannot be resolved.

- Given a module-relative item of a module whose routes the application did not register, when the registry resolves,
  then it fails with an error that names the contribution, the module and how to mount it.
- Given a module-relative item and a registry built without `mounts`, when the registry resolves, then it fails the
  same way.
- Given a module-relative item whose `when` clause, or its manifest's, hides it from the current caller, when the
  module is not mounted, then the registry fails all the same.
- Given an item with `to: "~entries"`, when the registry resolves, then it fails and names `~/entries`.
- Given a route factory called twice in one route tree, when the application reads `moduleMounts(router)`, then it
  fails with an error that names the module and both paths.

### Declare which fields of a payload are paths (P2)

An extension point's owner says which fields the registry resolves.

- Given an extension point defined with `{ paths: ["to"] }`, when a module contributes `to: "~/"` and `label: "~/x"`,
  then `to` is resolved and `label` is left as written.
- Given an extension point defined without `paths`, when a module contributes a field starting with `~`, then the
  field is left as written.
- Given `shellNavigation` and `shellQuickActions` of the shell contract, then each declares `to` as a path.

### The Billing template shows it (P2)

- Given the Billing web app, then both of its packaged modules (`@billing-sample/help`, `@acme/time-tracking`) write
  their navigation target as `~/` and mark their top route, and its registry is built with the router's module mounts.
- Given the module template (`dotnet new elarion-module --ui`), then its route factory marks its top route with the
  module's name and its manifest's comment names `~/` as the navigation target.

## Requirements

- **FR-001**: A contribution's path field whose value is `~` or starts with `~/` MUST be resolved by the registry
  against the mount of the module whose manifest contributes it: `~` and `~/` to the mount, `~/<rest>` to the mount
  joined with `/<rest>`, with a single `/` between them and none doubled when the mount is `/`.
- **FR-002**: A path field whose value does not start with `~` MUST be left unchanged.
- **FR-003**: `defineExtensionPoint` (and the contribution kit's) MUST accept an optional second argument
  `{ paths }`, a list of the names of the payload's string fields, checked at compile time against the payload type.
- **FR-004**: The registry MUST resolve only the fields its extension point declares as paths; every other field MUST
  reach the slot as written.
- **FR-005**: `createContributionRegistry` and `createContributionRegistryStore` MUST accept an optional options
  argument with `mounts`, a record of module names to full paths.
- **FR-006**: When a contribution has a module-relative path and its module has no mount, the registry MUST fail
  with an error naming the contribution's id, the extension point, the module, and what to do (register the module's
  routes, mark its top route, pass `mounts`), whether or not the contribution's or its manifest's `when` clause
  holds.
- **FR-007**: `@swimmesberger/elarion-contributions/tanstack-router` MUST export `moduleMounts(router)`, which
  returns, for every route of a created router whose `staticData` carries `elarion: { module: "<name>" }`, the module's
  name with that route's full path.
- **FR-008**: `moduleMounts` MUST fail with an error naming the module and both full paths when two routes carry the
  same module name.
- **FR-009**: The `/tanstack-router` entry MUST type `staticData.elarion.module` as an optional string on every
  TanStack route, so a route factory marks its top route without a cast.
- **FR-010**: The shell contract's `shellNavigation` and `shellQuickActions` MUST declare `to` as a path.
- **FR-011**: The Billing sample's packaged modules MUST write their navigation targets as module-relative paths and
  mark their top routes, and its web app MUST build its registry with the router's module mounts.
- **FR-012**: The module template's UI package MUST mark its route factory's top route with the module's name.
- **FR-013**: A registry built without `mounts` over manifests with no module-relative path MUST resolve exactly as
  before this change.
- **FR-014**: A path field whose value starts with `~` but is neither `~` nor starts with `~/` (`"~entries"`) MUST
  fail the registry with an error naming the contribution and the module-relative spelling.

## Success criteria

- **SC-001**: An application moves a packaged module's pages and its navigation item by editing only the line that
  mounts the module.
- **SC-002**: No composition of a packaged module whose navigation is module-relative produces a navigation item that
  leads to no page without an error at start-up.
- **SC-003**: An application whose modules do not use module-relative paths needs no change.

## Out of scope

- Search results (`SearchResult.to`): they are computed by a provider at run time, not contributed as data.
- Links from one module into another module's pages: they stay absolute, through the shell contract.
- Checking that an absolute navigation target exists in the route tree.
- Giving a module its mount through the shell contract at run time (for its own `navigate` calls).
- Supplying mounts from a router other than TanStack Router; the mounts are a plain record an application on another
  router builds itself.

## Decisions

- [ADR-0201](../docs/decisions/0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md): module
  mounts read from the route tree and module-relative paths resolved by the registry.
- [ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md): the route factory and the UI module
  marker this builds on.
