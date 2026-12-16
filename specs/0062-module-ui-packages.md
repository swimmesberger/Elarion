---
type: Specification
title: "Spec 0062: An application module's UI package"
description: "An application module keeps its user interface in a UI package inside its folder, calling only its own operations through its own client; Elarion exports each such module's schema in the host's run, links between modules through the owner's mount, guards a route factory's routes, merges vocabularies and refuses imports across modules in the Vite plugin."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T15:00:00Z }
status: stable
---
# Spec 0062: An application module's UI package

## Intent

Today an application module's user interface lives in the web application, apart from its backend, and calls every
module's operations through one client of the whole host
([frontend modules](../docs/concepts/frontend-modules/index.mdx)). A packaged module already keeps a UI package of its
own that calls only its own operations ([packaged UI modules](../docs/concepts/frontend-modules/packaged-ui-modules.mdx)).
After this change an application module has the same shape: its folder holds its UI package, the UI package calls only
the operations of its own module through a client generated from that module's schema, and it links to another
module's page only through that module's link component. Elarion supplies what this needs: the export of each
module's schema in the host's one run, navigation that resolves a path against where the application mounted a
module, a route guard that works in a route factory, a type that merges the vocabularies of the modules a UI package
depends on, and a Vite plugin that refuses an import from one module's UI package into another's. The design, its
spike and its rejected alternatives are in
[ADR-0214](../docs/decisions/0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md).

## User scenarios

### The host's schema export writes each UI package's module schema (P1)

- Given a host with two application modules, each with a UI package whose `package.json` carries the marker
  `"elarion": { "module": "<name>" }`, when the export tool runs with `--ui-package <folder>` for each, then each
  folder receives `rpc-schema.json` with that module's operations and vocabulary alone, and the host is loaded once.
- Given a project that lists the packages as `ElarionUiPackage` items, when it generates its schema on build, then the
  same files are written.
- Given a `--ui-package` folder whose `package.json` has no marker, or names a module the host does not compose or
  that has no operation on the wire, when the tool runs, then it fails and names the folder and the reason.

### A UI package links to another module's page (P1)

- Given the application mounted the Clients module's routes at `/clients`, when a UI package renders a shell link with
  module `Clients`, path `~/$clientId` and params `{ clientId: "42" }`, then the link leads to `/clients/42`.
- Given the same, when a UI package calls the shell's `navigate` with module, path and params, then the router goes to
  the same path.
- Given a module the application did not mount, or a path whose param has no value, when the link is resolved, then it
  throws and names the module or the param.

### A route factory guards its routes (P1)

- Given a route factory whose top route uses the factory guard with a `when` clause, when the snapshot in the router
  context does not satisfy it, then the route redirects to the given target.
- Given an application whose router context carries no capability snapshot, when the guarded route loads, then it
  redirects (the guard fails closed).
- Given a route factory written generic in its parent, when it uses the factory guard, then it type-checks.

### A UI package gates on a module it depends on (P2)

- Given the Clients UI package depends on the TimeTracking UI package, when it binds its contribution kit to its own
  vocabulary merged with TimeTracking's, then a `when` clause naming TimeTracking's module or permission compiles,
  and one naming a third module's permission does not.

### The Vite plugin refuses an import across modules (P2)

- Given two UI modules found by the plugin, when a file of one imports a file inside the other's folder by a relative
  path, then the build fails and names both modules.
- Given a UI module whose `package.json` does not declare another UI module, when one of its files imports that
  module by its package name, then the build fails and names the undeclared dependency.
- Given the same import declared in `dependencies`, `peerDependencies` or `devDependencies`, then the build passes.

### The Billing sample shows the shape (P2)

- Given the Billing sample, when it is built from a clean clone, then its Clients and Invoicing UI packages generate
  their clients and the web application builds and type-checks them as referenced projects.
- Given the running sample, when a person creates an invoice, then the client picker is the Clients package's field,
  and the Invoicing package calls only Invoicing's operations.

## Requirements

- **FR-001**: The schema export tool MUST accept `--ui-package <folder>` any number of times and write, in the same
  run as the host's schema, the schema of the module the folder's marker names to `<folder>/rpc-schema.json`.
- **FR-002**: The export MUST fail, naming the folder, when a `--ui-package` folder has no `package.json`, no marker,
  or a marker that names a module with no operation on the wire.
- **FR-003**: `Elarion.AspNetCore.SchemaGeneration` MUST pass every `ElarionUiPackage` item (a UI package's
  `package.json` or its folder) to the tool as `--ui-package`.
- **FR-004**: `ShellLinkProps` and `ShellNavigation.navigate` MUST accept a `module` and `params`; with a module, `to`
  MUST be resolved as a module-relative path against that module's mount and the params substituted.
- **FR-005**: `createRouterNavigation` MUST take the module mounts from the router it is given.
- **FR-006**: Resolving a link MUST throw when the module is not mounted or a param of the path has no value.
- **FR-007**: `@swimmesberger/elarion-contributions/tanstack-router` MUST export `createRouteFactoryGuards<V>()`,
  whose `redirectUnless` accepts any `beforeLoad` context and redirects unless the `when` clause holds.
- **FR-008**: The factory guard MUST redirect when the router context carries no capability snapshot, and SHOULD log
  that once in development.
- **FR-009**: `@swimmesberger/elarion-contributions` MUST export `MergeVocabularies<[...]>`, the vocabulary whose every
  axis is the union of that axis in the vocabularies given.
- **FR-010**: `elarionUiModules()` MUST fail a build on an import from inside one UI module's folder that resolves into
  another UI module's folder by a relative path.
- **FR-011**: `elarionUiModules()` MUST fail a build on an import of a UI module by package name from inside a UI module
  whose `package.json` does not declare it.
- **FR-012**: `elarionUiModules({ checkImports: false })` MAY turn both checks off.
- **FR-013**: `Elarion.Templates` MUST offer `elarion-ui-package`, which creates an application module's UI package in
  the shape of ADR-0214: the marker, an entry that exports its sources, a `composite` configuration with `bundler`
  resolution, its own client over the shell's transport, a route factory using the factory guard, and its labels.
- **FR-014**: The module template's UI package entry MUST export its vocabulary constants and types.
- **FR-015**: The Billing sample's Clients and Invoicing modules MUST keep their user interface in UI packages inside
  their module folders, each calling only its own module's operations.

## Success criteria

- **SC-001**: A module's user interface moves from an application into a module suite without a change to any of its
  components.
- **SC-002**: In the Billing sample no UI package calls an operation of another module, and an attempt to do so fails
  the build.
- **SC-003**: The Billing sample builds from a clean clone with one install and one build command at the repository
  root.

## Out of scope

- The command that moves a module's backend into assemblies of its own (stage 3 of ADR-0214); a spec of its own.
- A check that a UI package's public entry exports no client, data hook or page path; it stays a review rule.
- Typed links between modules through the application's route tree (ADR-0214, rejected).

## Decisions

- [ADR-0214](../docs/decisions/0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md)
- [ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md),
  [ADR-0201](../docs/decisions/0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md),
  [ADR-0202](../docs/decisions/0202-a-module-s-reference-host-exports-its-schema-in-a-test.md),
  [ADR-0200](../docs/decisions/0200-a-module-schema-s-client-writes-its-vocabulary.md)
