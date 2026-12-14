---
type: Plan
title: "Plan 0060: a module names the database it is written for"
description: "How spec 0060 is built: the Database property read by the generators into the module's manifest entry and from a part's assembly attribute, emitted on the composition description, read by ElarionHostRequirements as a Database requirement and by the start check, which says three sentences; a module-internal port, required by the module's own registrations."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T12:00:00Z }
status: draft
---
# Plan 0060: a module names the database it is written for

How [spec 0060](0060-module-database.md) is built, on the decision of
[ADR-0209](../docs/decisions/0209-a-module-targets-one-database-or-one-per-part.md).

## Abstractions (FR-001)

- `AppModuleAttribute.Database` and `ModulePartAttribute.Database`, `ElarionDatabaseKind` with `init`. An attribute
  property cannot be nullable, so "not set" is the named argument's absence, which only the generators see; the
  property's doc says its value is meaningless where it is not set. Rejected: a `None` member of
  `ElarionDatabaseKind`, which every switch over the host's database would have to handle.

## Generators (FR-009)

- `AppModuleDiscovery.ReadDatabase` reads the named argument as the enum member's name (`PostgreSql`, `Sqlite`,
  `InMemory`; an unknown value keeps its number and is emitted as a cast).
- The module's manifest entry (`Elarion.Manifest.Module.v3`) gets a ninth field, the database, written only when the
  module names one, so a module without it publishes the bytes it published before. Decoding takes 7 to 9 fields.
- A part's database is read from its `[assembly: ModulePart]` with the module's name (`ModuleMembership.AssemblyModule`),
  carried on `ComposedAssemblies.ModuleAssembly`, as the part's assembly and version are.
- The bootstrapper's `ElarionCompositionDescription` gets `Database = …` on the module and on each part that names one.
  The description is registered whatever the switches say, which is what the database check needs: a switched-off
  module's stream migrates.
- A module-internal port (FR-008): `PortDiscovery` accepts an `internal` port (internal at every level, never private
  or protected) in an assembly that names no module (`[ModulePart]`, `[ModuleContracts]`) and declares the module whose
  namespace holds it, and keeps it apart from the public ports: it is not in the port manifest, so the host's
  composition never names it. `PortManifestGenerator` fills a new `AddPorts` hook of the module's
  `ConfigureDefaultServices` (appended to the hook list) that registers an `ElarionPort` per internal port. The hook runs
  inside the module's switch, like the host's `RequirePort`, and the start check reads `ElarionPort` registrations
  whichever registered them.
- `ElarionCompositionDocument` lists a module's ports from the description and from its `ElarionPort` registrations, so
  an internal port is listed while the module is switched on.

## Runtime (FR-002 to FR-007)

- `ElarionComposedModule.Database` and `ElarionComposedAssembly.Database` (a part's).
- `ElarionHostRequirementKind.Database`, appended after `Settings`; `ElarionHostRequirement` gets `Database` and `Part`.
  `ElarionHostRequirements.All` adds a requirement per module and per part that names a database, from the
  description, with `Service = typeof(ElarionDatabase)`; the host's kind is the one the composition entry records on
  the description. Provided when the host's database is not SQL or equals the named one.
- `ElarionStartCheck.CompositionGaps`, for a SQL host, after the no-database gap: the module's own mismatch, then per
  module either the one sentence for parts of two databases or a sentence per mismatching part.
- `ElarionCompositionDocument` writes `"database"` on modules and parts.

## Rejected

- A public seam beside the module class, exempted from `ELMOD011`: a store's methods pass the module's rows and records,
  which C# would then force public too, each an `ELMOD011` or a type moved into the contract assembly where every
  module could depend on it. Its protection is warnings (`ELMOD002`, `ELMOD018`), where `InternalsVisibleTo` is the
  compiler's. It would keep the set of parts open, but a part's scripts follow the module's schema version, so parts
  ship with their module.
- Listing an internal port in the build's description by name: the description holds types the host names; the
  registrations already carry the type, and a switched-off module's internal port is only the document's loss.
- A `RequireDatabase` call emitted inside each module's switch: the switch would hide a switched-off module, whose
  migrations still run.

## Tests

- `Hosting/ModuleDatabaseTests`: each scenario of the first two stories and the requirement's order (FR-002 to FR-006).
- `Hosting/CompositionDocumentTests`: `"database"` on modules and parts (FR-007).
- `Generators/ModuleModelGeneratorTests`: the description of a module and a part that name databases, a part
  implementing the module's internal port through `InternalsVisibleTo` compiles and the host never names the port; the manifest entry is unchanged without a database (FR-009).
- `Hosting/RequiredPortTests`: an internal port in the module's assembly is declared by the module's `AddPorts`, not
  the manifest; one in a part or nested in a private type is `ELMOD017` (FR-008).
- `Hosting/CompositionDocumentTests`: an internal port is listed from the registrations (FR-008).
- `Templates/ModuleTemplateTests`: the module class and the README block (FR-010).
