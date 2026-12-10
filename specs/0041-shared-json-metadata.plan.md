---
type: Plan
title: "Plan 0041: shared JSON metadata"
description: "How spec 0041 is built: the two attributes in Elarion.Abstractions, the shared coverage in JsonMetadataPlanner, the shared class and the modules' left-out types in JsonMetadataEmitter and ModuleDefaultServicesGenerator, ELRPC016 on the same planner, ELRPC030, and the tests of each."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-09T12:00:00Z }
status: stable
---
# Plan 0041: shared JSON metadata

How [spec 0041](0041-shared-json-metadata.md) is built, in one commit. The decision and its rejected alternatives are
in ADR-0180.

## State

- FR-001 to FR-010: built and tested.
- FR-011: built and verified by the Notebook sample (`samples/Notebook`): two modules over a kernel marked
  `[assembly: SharedJsonMetadata]`, published with NativeAOT without a trimming or AOT warning. CI's NativeAOT job runs
  the binary with `samples/Notebook/aot-smoke.sh`, which writes and reads the shared types through both modules (a
  constructor parameter, a list of a polymorphic base, a nullable enum, a dictionary key). Building the sample found that
  an enum naming `JsonStringEnumConverter<T>` was refused as a dictionary key (`ELRPC016`), shared or not; the planner
  now accepts System.Text.Json's enum converters there.

- FR-012 and FR-013 (ADR-0187): built and tested by
  `SharedJsonMetadataGeneratorTests.ASingleAssemblyWithModules_SharesTheTypesItsModulesReach_AndDescribesEachOnce` and
  `ALibraryWithoutModules_LeavesOutTypesThatCannotBeContracts`; the Notebook sample's generated metadata is unchanged.

## Changes

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Serialization/SharedJsonMetadataAttribute` (assembly, no parameters) and `Serialization/SharedJsonContextAttribute(Type context, params Type[] types)` (assembly, multiple) |
| `src/Elarion.Generators` | `JsonMetadataPlanner`: `Describe(root, closure, shared)` stops at a type a shared context covers and collects the context; `SharedRoots`, `CoverOwnShared`, `AnnouncedTypes`, `SharedContextOf` (reads `[assembly: SharedJsonContext]` of the assemblies a type mentions, once per assembly per planner) and `IsUsableSharedContext` |
| `src/Elarion.Generators` (ADR-0187) | `JsonMetadataPlanner.ReachedSharedRoots` walks the module roots of an assembly with modules; `SharedRoots` keeps the library rule through `CanBeAContract`; `JsonMetadataEmitter.CoverShared` picks one by whether the assembly declares a module, for the generator and `ELRPC016` alike |
| `src/Elarion.Generators` | `JsonMetadataEmitter.Build` returns a `Plan`: the module outputs (class source or none, and the shared contexts used) and the shared output; `CoverShared` computes the assembly's shared closure first, for the generator and the analyzer alike; the shared class carries the announcement |
| `src/Elarion.Generators` | `ModuleDefaultServicesGenerator`: the metadata node combines the root namespace; the filler contributes each shared context guarded by `Contains` |
| `src/Elarion.Generators` | `JsonContextCoverageAnalyzer` (`ELRPC016`) covers the own shared closure and describes roots with the shared coverage; `SharedJsonContextAnalyzer` (`ELRPC030`, compilation end) |
| `tests/Elarion.Tests` | `Serialization/SharedJsonMetadataPremiseTests` (the premise, every shape), `Generators/SharedJsonMetadataGeneratorTests` (the shared class, its roots, the module's left-out types, a module of only shared types, modules in the shared assembly, a hand-written context, the cache, the measurement), `Serialization/SharedJsonMetadataTests` (two compilations loaded together: a module alone, the origin of the metadata, two modules), `Analyzers/SharedJsonContextAnalyzerTests` (`ELRPC016` with and without the shared metadata, a type it does not describe, `ELRPC030`) |

## Data

The announcement is an assembly attribute with `typeof` arguments, read through the referenced assembly's symbol, as
`ModuleMembership` reads `[assembly: ModulePart]`. The generator's pipeline still carries only strings: the module
outputs name the shared contexts by their fully qualified names, sorted.

## Seams the tests sit at

- The planner's decisions, through the generated text (`if (type == typeof(...))` lines of each class).
- The run time, through images emitted by the in-memory compilations and loaded into one load context, composed through
  the modules' `ConfigureDefaultServices` into `IElarionJsonSerialization`.
- The analyzers, through `CompilationWithAnalyzers` over a referenced shared image.

## ADRs

- Creates [ADR-0180](../docs/decisions/0180-shared-json-metadata-is-described-once.md), which amends
  [ADR-0149](../docs/decisions/0149-json-metadata-is-found-and-checked-per-module.md).
