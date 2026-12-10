---
type: Plan
title: "Plan 0035: module tooling"
description: "How spec 0035 is built: the command line and the composition command in Elarion core, the description the bootstrapper emits, the document writer, ELMOD018 in the module boundary analyzer, the Elarion.Templates package and its CI job, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T23:00:00Z }
status: stable
---
# Plan 0035: module tooling

How [spec 0035](0035-module-tooling.md) is built. The decision and its rejected alternatives are in
[ADR-0163](../docs/decisions/0163-module-tooling.md). Built on 2026-12-07.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Hosting/IElarionCommand.cs`: `IElarionCommand` (`Groups`, `RunAsync`) and `ElarionCommandContext` (FR-001) |
| `src/Elarion` | `Hosting/ElarionCommandLine.cs` runs the matching command; `ElarionCommandHostApplicationBuilderExtensions.RunElarionCommandAsync` in `Microsoft.Extensions.Hosting` (FR-001). `ElarionCompositionDescription`, `ElarionComposedModule`, `ElarionComposedAssembly`; `ElarionComposition.Describe`; `Compose` stamps the database kind on the description and registers `CompositionCommand` (FR-002). `ElarionCompositionDocument` writes the document (FR-003 to FR-006) |
| `src/Elarion.Migrations` | `Commands/MigrationCommands.cs`, the database commands as an `IElarionCommand`, registered once by `AddElarionMigrations` with `TryAddEnumerable`; the old `ElarionCommandExtensions` is removed; a reference to `Elarion.Abstractions` (FR-002) |
| `src/Elarion.Generators` | `ComposedAssemblies` reads the host's assembly and every referenced assembly with a module role (declares, part, contracts) and its informational version; `AppModuleDiscoveryGenerator` emits the `Describe` call, outside every switch, after the modules' registrations (FR-004, FR-005). `HostFeatures.HasMcpMetadata` gates the MCP tool table (FR-011). `ModuleBoundaryAnalyzer` reports `ELMOD018` from `ModuleMembership.ImplementationModulesOf`, skipped for the bootstrapper host (FR-010) |
| `src/Elarion.Templates` (new) | the template package: `content/elarion-module/` with `.template.config/template.json` and `dotnetcli.host.json`; a target that writes the package version into the packed `template.json` (FR-007, FR-008) |
| `samples/TimeTracking` | the host calls `RunElarionCommandAsync`; the README shows `composition` |
| `.github/workflows/ci.yml` | the `module-template` job (FR-009) |

## The description and the registrations

The generated `Compose` calls `ElarionComposition.Describe(elarion, description)` before the package defaults. The
description is a singleton instance in the service collection; `Compose` replaces it with one that carries
`elarion.Database?.Kind` after the composition ran. The writer reads instances of `ElarionCompositionDescription`,
`PermissionCatalogModule`, `FeatureFlagRegistration` and `ScheduledJobDescriptor` from the descriptors, and the
non-keyed descriptors of each port type; it never builds a provider. A module is on when it is not switchable or
`ModuleSwitches.IsEnabled(configuration, name)`.

Template symbols: `ModuleName` from the name's last segment (`replace ^.*[.]`), `ModuleCamelName`
(`firstLowerCase`), `ModuleSchema` and `ModuleKebabName` (a word-boundary `replace`, then `lowerCase`), `NpmScope` from
the first segment, `ElarionVersion` (replaces `0.0.0-elarion`), `Ui` (excludes `web/**`). The regular expressions use
`[.]`, not `\.`: MSBuild turns a backslash into a slash when it writes the packed `template.json` on Unix.

## Tests

| Test | Covers |
|---|---|
| `Hosting/CompositionDocumentTests` | the document from registrations (FR-004), a switched-off module (FR-005), determinism (FR-006), the command's default path, `--output`, an unknown argument, other arguments, the database commands beside it, a host not composed (FR-001 to FR-003) |
| `Generators/ModuleModelGeneratorTests.TheBootstrapper_DescribesTheComposition_WithEveryModulesAssembliesAndPorts` | the emitted description: assemblies, versions, parts, dependencies, switch, schema, ports, order, outside the switches |
| `Generators/ModuleBootstrapperTransportTests.AHostWithoutElarionJsonRpc_GetsNoMcpTable_AndCompiles` | FR-011 |
| `Analyzers/ModuleBoundaryAnalyzerTests` (six new cases) | FR-010 |
| `Templates/ModuleTemplateTests` | the created files, names, schema, references and versions, with and without `--ui` (FR-007, FR-008) |
| CI `module-template` | build, install test and missing-port test of a created module against the packed packages, and the UI package's type check (FR-009) |
