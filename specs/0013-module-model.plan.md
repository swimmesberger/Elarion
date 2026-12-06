---
type: Plan
title: "Plan 0013: the module model"
description: "How spec 0013 is built: membership in ModuleScanner, ModuleMembership and ModuleProviders, the part as a synthetic module, derived dependencies in the manifest, the bootstrapper's order, switch table and start check, the analyzer's cross-assembly rules, and the tests and sample."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: stable
---
# Plan 0013: the module model

How [spec 0013](0013-module-model.md) is built. The decision and its rejected alternatives are in
[ADR-0140](../docs/decisions/0140-the-module-model.md). Built on 2026-12-06.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions/Modules` | `AppModuleAttribute` keeps only `Name`; `AppModuleKind` is deleted; `ModulePartAttribute`, `ModuleContractsAttribute`, `SwitchableModulesAttribute` are added (FR-001, FR-008, FR-009) |
| `src/Elarion/Modules` | `ModuleSwitches.IsEnabled`, `ModuleSwitches.EnsureStartable` and the `ModuleSwitch` record the bootstrapper emits (FR-010) |
| `src/Elarion.Generators` | membership, derived dependencies, manifest v2, bootstrapper order and start check, analyzer; below |
| `tests/Elarion.Tests` | `ModuleModelGeneratorTests`, `ModuleSwitchesTests`, the analyzer tests; the existing bootstrapper tests move from `Kind`/`DependsOn` to switchable hosts and derived dependencies |
| `samples/TimeTracking` | one module in three assemblies and a dependent module, with a host and tests (SC-001) |
| `samples/Billing`, `samples/LiveQuotes` | the hosts name their switchable modules; `CoreModule` loses its kind |

## Membership (FR-001, FR-003)

- `ModuleScanner.Module` gains `IsPart`. A part is a synthetic module: name from the attribute, namespace the root
  namespace, type name `{Name}ModulePart`, no metadata name. `ModuleScanner.Contains(module, ns)` is the one scope
  test (a part contains everything); every category generator calls it instead of `IsInScope`, and
  `ModuleScanner.ResolveType` replaces the `GetTypeByMetadataName(module.MetadataName)` calls, returning `null` for
  a part.
- `ModuleProviders.CollectModules` returns the part alone when the assembly is one, so every category generator
  fills the part's skeleton without knowing about parts. `ModuleDefaultServicesGenerator` emits the part's
  skeleton.
- `ModuleMembership` reads the assembly attributes (`ReadAssemblyModule`) and resolves the module of a type of a
  referenced assembly: the attribute, else the modules of that assembly's manifest, cached per assembly symbol.
  Contract assemblies have no manifest, so this is the only reader of their attribute.
- Manifest entries are resolved per referenced assembly (`ElarionManifest.Data.OwnerOf`), before the manifests are
  combined: the bootstrapper's transport maps, the permission catalog, the variant catalog and the feature-flag
  registry.

## Dependencies (FR-004 to FR-007)

- `ModuleDependencyDiscovery.Collect` is a syntax provider over type declarations with constructor parameters; it
  records, per declaration, the namespaces of local injected types and the modules of foreign ones, and resolves
  them against the compilation's modules (tracked as `ModuleDependencies`).
- The manifest's module entry is `Elarion.Manifest.Module.v2` (dependencies as a nested field list, no kind); a
  part publishes `Elarion.Manifest.ModulePart.v1` (module, registrar, dependencies). `ElarionManifestGenerator`
  reports `ELMOD015` from the assembly's roles.
- `AppModuleDiscoveryGenerator` stamps the current compilation's modules with their dependencies, collects the
  parts (`ELMOD013`), the switchable names (`ELMOD014`) and the dependencies (`ELMOD012`), and sorts with Kahn's
  algorithm over the strongly connected components, ties by ordinal name (`ELMOD009` for a component of more than
  one module).

## The bootstrapper (FR-002, FR-009 to FR-011)

- `AddElarion` first calls `ModuleSwitches.EnsureStartable(configuration, __elarionModuleSwitches)`; the table lists
  every module with `IsSwitchable` and `DependsOn`.
- Per module: its generated defaults, its parts' registrars, its `ConfigureServices`; all inside
  `if (IsModuleEnabled(...))` only when the module is switchable.
- `IsModuleEnabled`: a switchable module reads `ModuleSwitches.IsEnabled`, every other composed module is `true`,
  the default arm is `false`. The private `ReadModuleEnabled` is gone; the parsing lives in Elarion core, where it
  is unit-tested.

## The analyzer (FR-013, FR-014)

`ModuleBoundaryAnalyzer` resolves a referenced type's module through `ModuleMembership` and allows it when its
assembly is a contract assembly or it carries `[ModuleContract]`. `ELMOD011` applies in a part, or in an assembly
that declares a module whose contract assembly it references; it skips nested and generated types, the module class
and `[ModuleEndpoints]` classes.

## Tests

| Spec | Test |
|---|---|
| A module spans assemblies | `ModuleModelGeneratorTests.AModulePart_RegistersInsideItsModulesGate_AfterTheModulesDefaults`, `AModulePart_RegistersItsServicesThroughItsOwnRegistrar`, `AModulePartOfAModuleTheApplicationDoesNotCompose_IsABuildError`, `AnAssemblyWithMoreThanOneModuleRole_IsABuildError`; sample `SwitchingTheModuleOff_SwitchesItsPartOffToo` |
| Dependencies are derived | `ADependencyThroughAContractAssembly_OrdersTheModulesAndReachesTheStartCheck`, `ADependencyInsideOneAssembly_IsDerivedFromTheInjectedType`, `ADependencyOnAModuleTheApplicationDoesNotCompose_IsABuildError`; sample `TheModulesStartInDependencyOrder` |
| The host decides | `OnlyTheModulesTheHostNames_AreSwitchable`, `ModuleSwitchesTests`, `AppModuleDiscoveryGeneratorTests`; sample `SwitchingTimeTrackingOff_WhilePayrollIsOn_RefusesToStart` |
| One export rule | `ModuleBoundaryAnalyzerTests` (`InjectingATypeOfAnotherModulesContractAssembly_IsAllowed`, `InjectingATypeOfAnotherModulesImplementationAssembly_IsReported`, the three `ELMOD011` tests) |
| Caching | `TheModuleModelPipelines_AreCachedAcrossAnIrrelevantEdit` |

FR-015 needs no code: the migration plan never consulted module switches, and the published page says so.
