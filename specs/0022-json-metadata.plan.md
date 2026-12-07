---
type: Plan
title: "Plan 0022: JSON metadata"
description: "How spec 0022 is built: context discovery in the module defaults generator, the bootstrapper and manifest changes, ELRPC016 as an error and its code fix assembly, the stage-two spike and the generated JSON metadata, the samples."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T10:00:00Z }
status: draft
---
# Plan 0022: JSON metadata

How [spec 0022](0022-json-metadata.md) is built. The decisions are in
[ADR-0149](../docs/decisions/0149-json-metadata-is-found-and-checked-per-module.md).

## Stage one: what changes where

- `src/Elarion.Generators/JsonContextDiscovery.cs` (new): which classes are contexts with a `Default` and can be
  named from the module's registration, shared by the generator and the analyzer.
- `ModuleDefaultServicesGenerator`: a `ForAttributeWithMetadataName` pipeline on `JsonSerializableAttribute`
  collects the contexts, combined with the modules of the assembly (or its module part); each module's
  `AddJsonTypeInfoResolver` hook body contributes its contexts through `ConfigureElarionJson`. Tracking names
  `ModuleDefaultsJsonContexts` and `ModuleDefaultsJsonFillers` cover the cache tests.
- `AppModuleDiscovery`, `AppModuleDiscoveryGenerator`, `ElarionManifest`: the hook probe, the bootstrapper aggregate
  and the manifest flag go; the manifest key moves to `v3`; `AddElarion` calls `AddElarionJson` so the accessor is
  registered even with no module.
- `JsonContextCoverageAnalyzer`: `ELRPC016` becomes an error, coverage counts only the contexts the registration
  contributes, and the diagnostic carries what the fix needs (the type's metadata name and display, the nested
  `TypeInfoPropertyName`, the module's first context, its namespace and module class).
- `src/Elarion.Generators.CodeFixes` (new): `JsonContextCoverageCodeFixProvider`; referenced by the test project and
  packed into `analyzers/dotnet/cs` of the `Elarion` package beside the generators, so every consumer gets it.
- Samples: the hook removed from every module; the types the error found added; `TimeTracking.Csv` gets the context
  its export handler needs.

## Stage two: the spike

The question was whether Elarion's generator can write `JsonTypeInfo` metadata for contract shapes itself, and whether
the samples then need a hand-written context at all.

- **Method.** Two probe projects (outside the repository) compiled representative records with System.Text.Json's
  generator, and the generated source was read for the calls it makes: `JsonMetadataServices.CreateObjectInfo` with
  `JsonObjectInfoValues` (`ObjectWithParameterizedConstructorCreator`, `ConstructorParameterMetadataInitializer`
  including `IsMemberInitializer` for `required` and `init` members), `CreatePropertyInfo` with
  `JsonPropertyInfoValues` (getter, setter, `IsGetNullable`/`IsSetNullable`, ignore condition, number handling,
  converter), `CreateValueInfo` over the built-in converters, `GetEnumConverter`, `GetNullableConverter`, the
  collection factories, `PolymorphismOptions`, `[UnsafeAccessor]` setters for non-public `init` and `[JsonInclude]`
  setters, and `OriginatingResolver = this`. All of it is public API, the surface the generator is meant to target.
- **Shape inventory.** Every contract type of the four samples (Billing, EdgeTelemetry, LiveQuotes, TimeTracking) is a
  record or class with a usable constructor over primitives, framework value types, enums, nullables, lists, arrays
  and nested records. None uses a struct, a generic object type, a field or extension data. That set is what the planner describes; the rest is refused with a reason.
- **Result.** All four samples build and pass their tests with every module context deleted. Billing's metadata also
  covers `InvoiceOverdue`, an event no context listed, which failed on first publish before. Billing's exported
  `rpc-schema.json` is byte-for-byte unchanged, so the TypeScript client is too. EdgeTelemetry (the EF-free sample)
  publishes with NativeAOT (osx-arm64) with no trim or AOT warning, and the native binary, run against TimescaleDB,
  served ingest with a `[SqlJson]` payload, the latest reading, device registration, rename, a 409 conflict and a
  device read.
- **What does not work.** A `[JsonInclude]` property with a non-public setter on a type from another assembly: the
  compilation sees the type through metadata import, which hides non-public accessors, so the generator cannot name
  the setter. The planner refuses that type.
- **Cost.** A contract with eight nested lines, read and written through the canonical options on an Apple M4 Pro
  (.NET 11, BenchmarkDotNet default job), with a System.Text.Json context and with the generated metadata:

  | Method | System.Text.Json context | Generated |
  | --- | --- | --- |
  | Serialize | 711.6 ns, 952 B | 706.6 ns, 952 B |
  | Deserialize | 2,298.0 ns, 3,328 B | 2,365.1 ns, 3,328 B |

  The difference is within the error. The canonical chain is a combined, modifier-wrapped resolver, so System.Text.Json
  never runs a context's fast path through it, and the generated class does not write one. The benchmark ran from a
  scratch project, because adding `Elarion.Generators` to `tests/Elarion.Benchmarks` runs the handler registration
  generator over the private benchmark handlers there.

## Stage two: what changes where

- `src/Elarion.Generators/JsonMetadataPlanner.cs` (new): a module's roots (`RootsOf`), whether a root's closure is
  described (`Describe`, returning the reason when not), and the shape of each type (value, enum, nullable,
  converter, collection, object with its properties, constructor and polymorphism). Shared by the generator and the
  analyzer.
- `src/Elarion.Generators/JsonMetadataEmitter.cs` (new): walks the assembly's types, groups each module's described
  closures, and writes `{ModuleClass}ElarionJsonMetadata`, one `Create_{n}` method per type.
- `ModuleDefaultServicesGenerator`: a `ModuleDefaultsJsonMetadata` step over the modules and the compilation emits the
  classes; the JSON filler contributes the module's contexts, then its generated metadata.
- `JsonContextCoverageAnalyzer`: checks every checked root of the planner the generator does not describe (events,
  actor state and `[SqlJson]` properties join the handler contracts), and the message carries the planner's reason.
- Samples: every module context deleted; the tests that named a context use the generated class.

## Tests

- `ModuleDefaultServicesGeneratorTests`: a module's context, nested namespaces, two contexts in order, a part's
  context, a context under no module, a generic or abstract class ignored, cache stability; the generated metadata
  for a module's contract types, contributed after its contexts, and a filler for a module with generated metadata
  only.
- `GeneratedJsonMetadataParityTests`: a module compiled with the generator, compared with a System.Text.Json context
  over the same types: round trips, property descriptors, refused payloads, and composition through the module's
  registration with the canonical enum check.
- `AppModuleDiscoveryGeneratorTests`, `ElarionManifestGeneratorTests`, `ModuleBootstrapperTransportTests`: no hook,
  no aggregate, the `v3` manifest.
- `JsonContextCoverageAnalyzerTests`: the error and its absence for each case of FR-005, no error for a type the
  generator describes, and the error on an event and an actor state it cannot describe.
- `JsonContextCoverageCodeFixTests`: adding a line (with and without a `TypeInfoPropertyName`) and creating the
  context.
- `ModuleJsonCompositionTests`: a module's registration alone composes its context into the canonical options.
