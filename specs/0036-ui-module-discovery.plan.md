---
type: Plan
title: "Plan 0036: UI module discovery and the route factory"
description: "How spec 0036 is built: the /vite and /vite-client sub-exports and RouteFactory in @swimmesberger/elarion-contributions, their tests, the template's UI stub, and the Billing sample's packaged help module."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Plan 0036: UI module discovery and the route factory

How [spec 0036](0036-ui-module-discovery.md) is built. The decision and its rejected alternatives are in
[ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md). Built on 2026-12-07.

## What changes where

| Place | Change |
|---|---|
| `src/elarion-contributions/src/vite.ts` (new, `/vite`) | `findUiModules(root)` reads the application's `package.json` and each dependency's (FR-001 to FR-003); `uiModulesCode(modules)` writes the virtual module (FR-004); `addTailwindSources(css, file, modules)` appends the `@source` lines (FR-006); `elarionUiModules()` wires them as `configResolved`, `resolveId`, `load` and a `pre`-ordered `transform` (FR-010) |
| `src/elarion-contributions/vite-client.d.ts` (new, `/vite-client`) | the ambient `virtual:elarion-ui-modules` declaration (FR-005); a static file beside `dist`, since an ambient module declaration cannot import a relative path |
| `src/elarion-contributions/src/index.ts` | `PackagedUiModule<TRouteFactory>`: a manifest typed with the default `Vocabulary` (FR-005) |
| `src/elarion-contributions/src/tanstack-router.ts` | `RouteFactory` (FR-007) |
| `src/elarion-contributions/package.json` | the two sub-exports, `vite` as an optional peer, `vite` and `@types/node` for the tests |
| `src/Elarion.Templates/content/elarion-module/web` | the marker, `routes.tsx` with a generic factory and one page, the router and React as peers, `jsx` in `tsconfig.json` (FR-009) |
| `tests/Elarion.Tests/Templates/ModuleTemplateTests.cs` | the `--ui` test checks the marker and the exports |
| `.github/workflows/ci.yml` | the `module-template` job installs the router and React to type-check the stub |
| `samples/Billing/Billing.Web` | `module-packages/help` (`@billing-sample/help`, a `file:` dependency built with `tsc`), the plugin in `vite.config.ts`, the vite-client reference, `manifests` from the glob and `uiModules` in `app.tsx`, the factory's typed line |

## How the plugin works

`configResolved` scans once, with `node:fs`, so a malformed marker fails before the build reads a module. Packages are
resolved by walking up from the application's directory to the first `node_modules/<name>/package.json`, not by
`require.resolve`, because a module's `exports` blocks `./package.json` by design (packaged modules section 8.1).
The virtual module uses named imports, so a missing `manifest` or `routes` is the bundler's error. The `transform`
hook is ordered `pre` at the hook level, which Vite runs before every plugin-level `enforce: "pre"` hook such as
`@tailwindcss/vite`'s, wherever the application places the plugin. The paths in `@source` are relative to the
stylesheet, with forward slashes. Tailwind follows a symlinked package directory (a `file:` or workspace link).

## Tests

| Test | Covers |
|---|---|
| `tests/vite.test.ts`, `findUiModules` | FR-001 to FR-003: marked dependencies and development dependencies, a hoisted package, the nearest `package.json`, a field without `module`, a malformed marker, two packages of one module |
| `tests/vite.test.ts`, `uiModulesCode` | FR-004: the generated imports and entries, the empty list |
| `tests/vite.test.ts`, `addTailwindSources` | FR-006: the relative `@source` lines, the import with options and single quotes, a stylesheet without Tailwind, no modules |
| `tests/vite.test.ts`, `elarionUiModules` | FR-004, FR-006: the plugin's hooks over a fixture application; `?raw` and non-CSS ids are left alone |
| `tests/vite-typing.ts` | FR-010: the plugin is a Vite `Plugin` |
| `tests/route-factory.ts` (type-checked) | FR-005, FR-007, FR-008: ids, full paths and params under a chosen path, the default path, a parent with a path; a module's manifest in the application's registry; the virtual module's types |
| `ModuleTemplateTests.WithUi_TheTemplate_AddsTheModulesUiPackage` | FR-009 |
| Billing.Web `npm run build` | the scenarios end to end: the help module's navigation comes from the virtual module, its route line type-checks, its classes are in the stylesheet |

## Verified by hand

The Billing sample built with `source(".")` on its Tailwind import (so Tailwind scans only `src/`) still holds the help
module's `divide-y` and `leading-relaxed`, and loses them when the plugin's `transform` is removed: the classes come
from the injected `@source`, through the `file:` symlink.
