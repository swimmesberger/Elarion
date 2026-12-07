---
type: Plan
title: "Plan 0022: JSON metadata"
description: "How spec 0022 is built: context discovery in the module defaults generator, the bootstrapper and manifest changes, ELRPC016 as an error and its code fix assembly, the samples."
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

## Tests

- `ModuleDefaultServicesGeneratorTests`: a module's context, nested namespaces, two contexts in order, a part's
  context, a context under no module, a generic or abstract class ignored, cache stability.
- `AppModuleDiscoveryGeneratorTests`, `ElarionManifestGeneratorTests`, `ModuleBootstrapperTransportTests`: no hook,
  no aggregate, the `v3` manifest.
- `JsonContextCoverageAnalyzerTests`: the error and its absence for each case of FR-005.
- `JsonContextCoverageCodeFixTests`: adding a line (with and without a `TypeInfoPropertyName`) and creating the
  context.
- `ModuleJsonCompositionTests`: a module's registration alone composes its context into the canonical options.
