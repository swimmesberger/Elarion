---
type: Specification
title: "Spec 0036: UI module discovery and the route factory"
description: "What a developer gets for packaged UI modules: a package.json marker, a Vite plugin that finds the marked dependencies of an application, serves their manifests and route factories as a virtual module and adds them to Tailwind's sources, and the route factory convention that mounts a module's pages with one typed line."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Spec 0036: UI module discovery and the route factory

This spec builds step 7 of [Packaged modules](../docs/packaged-modules.md) (sections 8.1 to 8.3 and 13). The baselines
are the published [Frontend modules](../docs/concepts/frontend-modules/index.mdx) and
[Routing](../docs/concepts/frontend-modules/routing.mdx) pages. Why, and what was rejected, is in
[ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md).

## Intent

An application composes a packaged module's user interface the way its host composes the module's backend: by adding
a dependency. The UI package marks itself in its `package.json`; the application's build finds every marked
dependency, hands their manifests to the contribution registry beside the application's own frontend modules, and
compiles every class they use into the application's stylesheet. The module's pages hang where the application puts
them, with one line that keeps the router's types, and the module links inside itself without knowing where it hangs.

## User scenarios

### Find the packaged UI modules among the dependencies (P1)

An application adds a packaged module's UI package and wants its navigation and contributions without editing a list.

- Given an application whose `package.json` lists a dependency whose own `package.json` has `"elarion": { "module":
  "TimeTracking" }`, when the build runs with `elarionUiModules()`, then `uiModules` from `virtual:elarion-ui-modules`
  holds an entry with the package's name, the module `TimeTracking`, its `manifest` and its `routes`.
- Given such a package among the development dependencies, or hoisted to a workspace's root `node_modules`, then it is
  found as well.
- Given several marked packages, then `uiModules` lists them in the order of their package names, and a dependency
  without the marker, or not installed, is not listed.
- Given a marked package whose `elarion.module` is not a non-empty string, or two packages that name one module, when
  the build starts, then it fails with a message that names the packages.

### Keep a packaged module's classes in the stylesheet (P1)

A packaged module's components use Tailwind classes the application does not.

- Given a stylesheet the application imports that has `@import "tailwindcss"`, when it is built, then each discovered
  package's directory is one of Tailwind's sources, and a class only the module uses is in the built stylesheet.
- Given a stylesheet that does not import Tailwind, or an application without packaged modules, then the stylesheet
  is unchanged.

### Mount a module's pages with one typed line (P1)

The application decides where a module's pages hang and keeps typed links.

- Given a module that exports `routes` generic in the parent and the path, when the application registers
  `...routes(rootRoute, "support")`, then the route tree's ids include `/support`, `/support/` and `/support/$topic`,
  and `/support/$topic` has the param `topic`.
- Given no path, then the module's routes hang at its default path; given a parent with a path of its own, then the
  module's full paths begin with the parent's.
- Given a module's manifest typed against the module's own vocabulary, then it can be listed with the application's
  manifests in one registry.

### Start a UI package that is discovered (P2)

A suite author creates a module with its UI package.

- Given `dotnet new elarion-module --ui`, then the UI package's `package.json` carries the marker with the module's
  name, and its entry exports `manifest` and `routes`, a route factory at the module's kebab-case name.

## Requirements

- **FR-001**: A package MUST be recognised as a packaged UI module by `"elarion": { "module": "<name>" }` in its
  `package.json`, where `<name>` is the module's name.
- **FR-002**: `elarionUiModules()` from `@swimmesberger/elarion-contributions/vite` MUST find the marked packages among
  the `dependencies` and `devDependencies` of the nearest `package.json` at or above Vite's root, resolved from the
  nearest `node_modules` that holds each, and MUST skip a dependency that is not installed.
- **FR-003**: The plugin MUST fail the build when a marker's `module` is not a non-empty string, and when two packages
  name the same module, naming the packages.
- **FR-004**: The plugin MUST serve `virtual:elarion-ui-modules`, whose `uiModules` lists `{ package, module,
  manifest, routes }` per module, ordered by package name, from static imports of each package's `manifest` and
  `routes` exports.
- **FR-005**: `@swimmesberger/elarion-contributions/vite-client` MUST declare the virtual module's types, with the
  manifest assignable to the application's registry beside the application's own manifests.
- **FR-006**: The plugin MUST add every discovered package's directory to Tailwind's sources in each stylesheet that
  imports Tailwind CSS, before Tailwind compiles it, and MUST leave other stylesheets unchanged.
- **FR-007**: `@swimmesberger/elarion-contributions/tanstack-router` MUST export `RouteFactory`, the type of a
  module's `routes(parent, path?)`, which a factory generic in the parent and the path satisfies.
- **FR-008**: A route factory generic in the parent and the path MUST give the application's route tree the module's
  ids, full paths and params under the given parent and path, or under its default path when none is given.
- **FR-009**: The `elarion-module` template with `--ui` MUST create a UI package with the marker and an entry that
  exports `manifest` and `routes`.
- **FR-010**: The plugin SHOULD not import Vite at run time and SHOULD be assignable to Vite's `Plugin` type.

## Success criteria

- **SC-001**: Adding a packaged UI module to an application takes one dependency and, for a module with pages, one
  line in the application's route tree.
- **SC-002**: A class used only by a packaged module appears in the application's built stylesheet without an edit
  to the stylesheet.
- **SC-003**: Every link of the application, to its own pages and to a packaged module's, is checked by the compiler.

## Out of scope

- Navigation items that follow a path the application passes to a route factory (ADR-0165, consequences).
- Labels of packaged modules and their override by the application (packaged modules, section 8.6).
- A packaged module's own client bound to the shell's transport; the module suite's reference shell and lint rules.
- Typed links from one module into another module's pages.

## Decisions

- [ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md): the marker, the plugin, the virtual
  module, the Tailwind sources and the route factory convention.
- [ADR-0032](../docs/decisions/0032-frontend-contribution-model.md): manifests discovered, routes registered.
