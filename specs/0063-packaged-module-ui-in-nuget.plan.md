---
type: Plan
title: "Plan 0063: A packaged module's UI package in its NuGet package, and the application's placements"
description: "How spec 0063 is built: Elarion's build file packs a module's UI package as static web assets, Elarion.AspNetCore's build file copies and removes them in the host, the schema export checks the copies, and the contribution registry applies the application's placements."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T18:00:00Z }
status: stable
---
# Plan 0063: A packaged module's UI package in its NuGet package, and the application's placements

## Packing (FR-001, FR-002)

- `src/Elarion/buildTransitive/Elarion.targets`, which every module project imports through the `Elarion` package:
  `_ElarionAddUiPackageAssets` runs before the SDK's `ResolveProjectStaticWebAssets` (and not under `NoBuild`, where
  that target is skipped and the pack reads the build's manifest). It adds `Content` items linked under
  `wwwroot/elarion-ui/`, with `Pack="false"` so NuGet does not also pack them as content files. The SDK turns them into
  static web assets and packs them in its standard layout; nothing of the layout is Elarion's.
- The published `package.json` is written by an inline task, `_ElarionWriteUiPackageManifest`. Inline tasks compile
  against .NET Standard, which has no JSON library, so the task scans the top-level members itself, keeps each one's
  text, sets `version` and drops `scripts` and `devDependencies`. npm installs the `devDependencies` of a package it
  links by `file:`, and the source tree's ones point at paths that only resolve there.
- The build writes how many `dist/` files it took to `obj/elarion-ui-package.files`; `_ElarionCheckUiPackageBuilt`
  runs before `GenerateNuspec` and fails on zero, also for `dotnet pack --no-build`.
- `_ElarionRequireStaticWebAssetsSdk` runs before `CoreCompile` in a library without the SDK, where the SDK's target
  does not exist to hook.
- `ElarionUiPackage` already names an application module's UI package in a host (spec 0062); the packing is
  conditioned on a library, so a host never packs those.

## The host (FR-003 to FR-005, FR-007)

- `src/Elarion.AspNetCore/buildTransitive/Elarion.AspNetCore.targets`, packed with `Elarion.AspNetCore`.
- `_ElarionTakeUiPackageAssets` runs after `ResolveCoreStaticWebAssets`, where package and project assets exist and
  before compression and the endpoints manifest. It collects the assets whose relative path starts with
  `elarion-ui/` and that are not the host's own (`SourceType` not `Discovered` or `Computed`) and removes them and
  every endpoint whose route matches `^_content/[^/]+/elarion-ui/`.
- `ElarionUiPackages` (when `ElarionUiPackagesDirectory` is set) copies the `Package` primaries to
  `<folder>/<SourceId>/<path below elarion-ui/>`, computed from the asset's content root. It owns the folder through a
  marker file, `.elarion-ui-packages`: it deletes what it did not copy, and refuses a non-empty folder without the
  marker. It adds an `ElarionCopiedUiPackage` item per package and touches `obj/elarion-ui-packages.copied` when a file
  changed.
- Folder name: the NuGet package id, which the static web asset carries as `SourceId`; reading the npm name would need
  a JSON reader in MSBuild, and a package id is unique among a host's references.

## The check (FR-006)

- Tool: `--check-ui-package` (`CommandLineOptions.CheckedUiPackages`); the marker is read with the written packages,
  so one module with both fails. In the host run, each check exports the module and compares
  (`UiPackageSchemaCheck.Difference`): operations by name, then the other top-level members, `prefix` ignored. All
  schemas are computed and checked before any file is written.
- `build/Elarion.AspNetCore.SchemaGeneration.targets`: `_ElarionResolveUiPackages` depends on
  `$(_ElarionResolveUiPackagesDependsOn)`, which the host file sets to `ElarionUiPackages`, so the copies are known
  when the export runs on its own; they become `--check-ui-package` arguments, and their schemas and the copy stamp
  join the target's inputs.

## Placements (FR-008 to FR-011)

- `src/elarion-contributions/src/index.ts`: `Placement<TItem>`, `PointPlacements`, `place()`, and
  `ContributionRegistryOptions.placements`. `applyPlacements` runs before module paths are resolved, so a placed `to`
  that is module-relative resolves against the contributing module. It validates every placement against every
  contribution of its point, visible or not.

## Templates and the sample (FR-012, FR-013)

- `elarion-module`: under `Ui`, the SDK line and `<ElarionUiPackage Include="../../web/package.json" />`; a "Packing"
  section in its README.
- Billing: `Acme.TimeTracking.csproj` declares both; `samples/Directory.Build.targets` imports the host file (the samples
  reference Elarion as projects, so package build files are imported by hand); `Billing.Web/src/main.tsx` places
  `time-tracking.time` at 15.

## Tests

- `OperationSchemaGenerationToolTests`: the check passes ignoring the prefix; fails for a missing and a changed
  operation and an extra top-level member, writing nothing; fails without a schema; fails for a module with both
  kinds. End to end: a module fixture (library in `src/`, UI package in `web/` beside it) packed, its package's
  entries and `package.json`; a fixture host that references it copies, serves none, checks, cleans a stale file and
  refuses a foreign folder; a package with a skewed schema fails the host's build; a pack without `dist/` fails; a
  library without the SDK fails.
- `contributions.test.ts`: placements (order, fields, hidden, `when` kept, unknown id, invisible contributions count,
  duplicates, typing).
- `ModuleTemplateTests`: the `--ui` project declares the SDK and the item; without `--ui` it does neither.
- CI, `Module template` job: the module created from the template is packed with its built UI package, a web host
  created with `dotnet new web` references it from that feed, its build copies the UI package, and a web application
  installs the copy with the packed Elarion npm packages and type-checks an import of it.

## Docs

`concepts/frontend-modules/packaged-ui-modules.mdx` (distribution), `concepts/frontend-modules/index.mdx` and
`react.mdx` (placements), `reference/packages.mdx`, `packaged-modules.md` §8.1, CHANGELOG, glossary (placement).
