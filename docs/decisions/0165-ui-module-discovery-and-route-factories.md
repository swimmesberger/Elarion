---
type: Architecture Decision Record
title: "ADR-0165: Packaged UI modules are found by a package.json marker and mounted by a route factory"
description: "A packaged UI module marks its package.json with \"elarion\": { \"module\": … }; a Vite plugin in @swimmesberger/elarion-contributions/vite finds the marked dependencies of the application, serves their manifests and route factories as virtual:elarion-ui-modules and adds each package to Tailwind's sources; a module exports routes(parent, path?), generic in both, and the application registers it with one typed line."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# ADR-0165: Packaged UI modules are found by a package.json marker and mounted by a route factory

- Status: Accepted
- Amended by: [ADR-0214](0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md)
  (proposed): decision 3, the application's own modules are found by their marker too; decision 6, a page gets its
  params as typed props from its route
- Date: 2026-12-07
- Related: [ADR-0032](0032-frontend-contribution-model.md) (manifests discovered, routes registered; its addendum
  on routes), [ADR-0112](0112-elarion-ships-ui-components.md) (the shell contract and its navigation),
  [ADR-0148](0148-ui-state-lives-in-the-headless-package.md), [ADR-0163](0163-module-tooling.md) (the module template),
  [packaged modules](../packaged-modules.md) section 8.3, [spec 0036](../../specs/0036-ui-module-discovery.md)

## Context

An application's own frontend modules are found by a Vite glob over `./modules/*` and their routes import the
application's root route (ADR-0032). A packaged UI module, an npm package from a module suite, can do neither: it is
not in the application's folder, and it cannot import a root route it does not know. The backend already finds packaged
modules from the references of the host; the frontend needs the same, at build time, with no central list to edit.

Three more things follow from the package being outside the application:

- Tailwind CSS v4 detects classes in the project's files and skips `node_modules`, so a packaged module's classes
  would be missing from the stylesheet unless the package is registered with `@source`.
- TanStack Router infers link targets, params and loader data from the route tree's types. A module whose routes are
  typed `AnyRoute`, or whose path is a plain `string`, makes the application's typed links accept any string.
- Packaged modules are composed at build time; runtime plugin loading stays a non-goal (ADR-0032).

## Decision

1. **The marker is `"elarion": { "module": "<name>" }` in the UI package's `package.json`.** The value is the module's
   name: its backend `[AppModule]` name, or the UI-only module's own name, as its manifest's `name` says. A package
   without the field, or whose `elarion` object has no `module`, is not a UI module; a `module` that is not a non-empty
   string is an error, and so are two packages with the same module name (one module, one UI package). The `elarion`
   object leaves room for other Elarion facts about a package later.
2. **The plugin is `elarionUiModules()` in `@swimmesberger/elarion-contributions/vite`.** It reads the application's
   `package.json` (the nearest one at or above Vite's root), takes its `dependencies` and `devDependencies`, finds
   each one where Node would (the nearest `node_modules` that holds it, so a hoisting workspace works), and keeps the
   marked ones, sorted by package name. Only direct dependencies count: an upstream module is a peer of the modules
   that build on it, so the application lists it itself. The plugin is typed structurally and does not import Vite,
   like `@swimmesberger/elarion-pwa/vite`.
3. **The virtual module is `virtual:elarion-ui-modules`, exporting `uiModules`**: one entry per module, `{ package,
   module, manifest, routes }`, from static named imports of each package's `manifest` and `routes`. A package that
   does not export both fails the build. Its types are `@swimmesberger/elarion-contributions/vite-client`
   (`PackagedUiModule<RouteFactory>`); the manifest is typed with the default `Vocabulary`, which every module's own
   vocabulary is assignable to, so the application's registry takes the packaged manifests beside its own. The
   application's own modules stay its glob; the two lists are concatenated by the application.
4. **Tailwind's sources are added by injection.** The plugin's `transform` (ordered `pre`, so it runs before
   `@tailwindcss/vite` compiles) appends `@source "<package directory>";` for every module to each stylesheet that
   imports Tailwind (`@import "tailwindcss"`), with the path relative to the stylesheet. Nothing to add to the
   application's CSS, and nothing written to disk.
5. **A packaged module exports `routes(parent, path?)`**, generic in the parent route and the path, with the path
   defaulting to the module's own: `routes<TParent extends AnyRoute, const TPath extends string = "help">(parent:
   TParent, path: TPath = "help" as TPath)`. It returns its routes for the parent's `addChildren`, and the application
   registers it with one line, `rootRoute.addChildren([..., ...help(rootRoute)])`, which keeps every id, full path and
   param typed. `RouteFactory` in `/tanstack-router` names the shape (`routes satisfies RouteFactory`) and types the
   virtual module's `routes`, for an application that composes every discovered module's routes without types.
6. **Links.** Inside a module, links are relative to its own routes (`to="./$topic"`, `to=".."`), resolved by the
   router against the current route, since the module does not know where it hangs. A link out of the module goes
   through the shell contract's navigation (`ShellLink`, `navigate`), untyped (packaged modules section 14). A page
   of a route factory reads its own params loosely (`useParams({ strict: false })`): its route is made inside the
   factory, so a lazy page cannot import it.

## Consequences

- Adding a packaged UI module is adding a dependency: its navigation, contributions and styles arrive with no edit;
  its pages cost the one typed line, the grain of a host's package reference.
- The virtual module's imports are found by Vite's dependency scan only when the application also imports the
  package itself (the route line does); a module that contributes without pages is optimized on first load in
  development. Adding or removing a module needs a restart of the dev server.
- *Amended by [ADR-0201](0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md):* a
  module's navigation is written relative to its routes (`~/`) and follows where the application mounts them; the
  consequence below holds only for a module that keeps an absolute path.
- **A module's navigation items name its default path.** The manifest is static data, read before any route is
  registered, so it cannot follow a `path` the application passes or a parent with a path of its own. The `path`
  argument therefore moves the pages and not the module's own navigation item: use it to resolve a collision, and
  keep the module's default where its navigation must hold.
- The route types a module's declaration file carries reference `@tanstack/router-core`, which the router depends on.
  A package manager that does not hoist it (pnpm's default layout) must make it resolvable from the module.
- A stylesheet that reaches Tailwind only through another stylesheet's `@import` is not transformed by Vite and gets
  no sources; the stylesheet the application imports from code must import Tailwind, as Tailwind's own setup has it.

## Rejected alternatives

- **The marker as a `keywords` entry or a naming convention** (`elarion-module-*`): neither names the module, so the
  plugin could not report two packages of one module, and a name convention dictates the suite's package names.
- **A `true` marker** (`"elarion": { "uiModule": true }`): equally cheap, but drops the module's name, which the
  collision check and a later composition document use.
- **Listing the modules in the plugin's options**: a central list, the edit discovery exists to remove.
- **Scanning every installed package, or transitive dependencies**: slower, and it would compose a module the
  application never chose, for instance a peer brought in by another module.
- **A new npm package for the plugin**, or `@swimmesberger/elarion-pwa/vite`: the plugin is the contribution model's
  composition (manifests and route factories), so it belongs beside `defineModule`; a package of its own would add a
  release unit for a hundred lines, and the PWA package is about installation and updates.
- **A generated CSS file the application imports** for the sources: it must be written to disk before Tailwind reads
  it (Tailwind resolves `@import` itself, so a virtual CSS module is not reachable), it needs a place in the
  application's tree and an ignore entry, and forgetting the import silently drops the classes the plugin exists to
  keep. A JavaScript Tailwind config's `content` is the v3 mechanism that v4 keeps only for compatibility.
- **A route factory typed `(parent: AnyRoute, path?: string)`**: simpler to write, but its routes' full paths are no
  longer literal, which makes the application's `Link to` accept any string and loses the module's params.
- **The module importing a parent route the application exports** (a fixed module path such as `@app/router`):
  every application would have to provide it under the same name, and the module would depend on the application.
- **Mounting by a helper that re-types a module's subtree under another parent**: it would re-derive TanStack's route
  types from their generic parameters, which are internal and change between versions.
- **Navigation items that follow the mount path** (a getter on the item, or a manifest that takes the path): either
  module-level state set by the factory or a manifest that is no longer plain data; revisit when an application needs
  to move a module with its navigation.
