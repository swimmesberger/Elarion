---
type: Plan
title: "Plan 0062: An application module's UI package"
description: "How spec 0062 is built: the export tool's UI package option, mount-aware shell navigation, the route factory guard, the vocabulary merge, the Vite plugin's import checks, the UI package template and the Billing sample's migration."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T15:00:00Z }
status: stable
---
# Plan 0062: An application module's UI package

## Export per UI package (FR-001 to FR-003)

- `Elarion.AspNetCore.SchemaGeneration.Tool`: `CommandLineOptions` gains `UiPackages` (repeatable `--ui-package`).
  `Program` reads each folder's `package.json` marker before loading the host, then, inside the one
  `loader.RunAsync`, calls `OperationSchemaExporter.Generate` once per package with `Module` set, after the host's
  own schema. The file list names every file written.
- `build/Elarion.AspNetCore.SchemaGeneration.targets`: `@(ElarionUiPackage)` becomes `--ui-package` arguments; an item
  that names a `package.json` passes its directory. The packages' schemas join the target's outputs.
- Tests: `OperationSchemaGenerationToolTests` (a host with two modules, two marked folders, one run; a folder without
  a marker; a marker naming an unknown module) and a parse test of the option.

## Navigation (FR-004 to FR-006)

- `@swimmesberger/elarion-contributions`: `resolveModuleLink(mounts, module, to, params?)` beside
  `resolveModulePath`: resolves `~/…` against the module's mount and substitutes `$param` segments (URI-encoded),
  throwing for an unmounted module or a missing param.
- `@swimmesberger/elarion-ui-headless`: `ShellLinkProps` and `navigate` options gain `module` and `params`.
  `createRouterNavigation` reads `moduleMounts(router)` on first use (the router is complete by then). The default
  navigation resolves with no mounts, so a module link throws there and says the shell needs a router navigation.
- Tests: unit tests of `resolveModuleLink`; a test of `createRouterNavigation` over a router with a marked route.

## Factory guard and vocabularies (FR-007 to FR-009)

- `/tanstack-router`: `createRouteFactoryGuards<V>()`; its guard reads `context.caps` when present, otherwise
  evaluates against an empty snapshot (fails closed) and warns once when `import.meta.env?.DEV` or
  `process.env.NODE_ENV !== "production"`.
- `MergeVocabularies<Vs>`: a mapped type over the four axes, `Extract<Vs[number][K], string>`.
- Tests: vitest for the guard (redirects, fails closed); `tests/typing.tsx` and `tests/route-factory.ts` for the
  merge and for the guard in a generic factory.

## Vite import checks (FR-010 to FR-012)

- `vite.ts`: a pure `checkModuleImport(modules, importer, source)` that returns an error message or nothing, called
  from a `resolveId` hook (`order: "pre"`, returning `undefined` so resolution continues). Module directories are
  compared by real path, since workspace packages are symlinks. Declared dependencies are read once per module.
- Tests: `vite.test.ts` over a fixture of two module folders.

## Templates (FR-013, FR-014)

- `content/elarion-ui-package/`: a `dotnet new` item template (`--name` is the module) with `package.json`,
  `tsconfig.json`, `.gitignore`, `src/index.ts`, `src/routes.tsx`, `src/client.ts`, `src/kit.ts`, `src/labels.ts`. The
  packing target sets its Elarion version like the module template's.
- `content/elarion-module/web/src/index.ts`: export `Modules`, `Permissions`, `Flags` and the vocabulary types.
- Tests: `ModuleTemplateTests` instantiates the new template and checks its files.

## The Billing sample (FR-015)

- The spike's packages, with the factory guard in place of its cast, `ClientLink` over mount-aware navigation (the
  invoice table links a client), the web application's `build:modules` generating the packages' clients, the
  `ElarionUiPackage`-free regeneration command with `--ui-package` in the README, and the time-tracking package's
  schema moved into `web/` with its generated client no longer committed.

## Docs

- Published: `concepts/solution-structure.mdx` (stage table with the frontend), `concepts/frontend-modules/`
  (application modules as UI packages, mount-aware links, factory guard, import checks),
  `capabilities/transports/schema-generation.mdx` (`--ui-package`, `ElarionUiPackage`), the templates' reference.
- Knowledge: `packaged-modules.md` section 8.2 in ADR-0214's wording; ADR-0214 accepted; ADR-0165 and ADR-0201 note
  the amendment; the framework pattern rule; `CHANGELOG.md`.
