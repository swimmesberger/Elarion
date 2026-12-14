---
type: Plan
title: "Plan 0060: a module names the database it is written for"
description: "How spec 0060 is built: the Database property and the module's [ModuleDatabasePart] declarations read by the generators into the module's manifest entry, a generated InternalsVisibleTo per declared part, the composition description, one Database requirement per module whose sentence the start check says; a module-internal port, required by the module's own registrations."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T12:00:00Z }
status: draft
---
# Plan 0060: a module names the database it is written for

How [spec 0060](0060-module-database.md) is built, on the decision of
[ADR-0209](../docs/decisions/0209-a-module-targets-one-database-or-one-per-part.md).

## Abstractions (FR-001)

- `AppModuleAttribute.Database`, `ElarionDatabaseKind` with `init`. An attribute
  property cannot be nullable, so "not set" is the named argument's absence, which only the generators see; the
  property's doc says its value is meaningless where it is not set. Rejected: a `None` member of
  `ElarionDatabaseKind`, which every switch over the host's database would have to handle.
- `ModuleDatabasePartAttribute(ElarionDatabaseKind database, string assembly)` on the module class, `AllowMultiple`,
  with an optional `PublicKey` for a strong-named module. The part's own `[ModulePart]` names only its module.

## Generators (FR-009)

- `AppModuleDiscovery.ReadDatabase` reads the named argument as the enum member's name (`PostgreSql`, `Sqlite`,
  `InMemory`; an unknown value keeps its number and is emitted as a cast).
- `AppModuleDiscovery` reads the module's `[ModuleDatabasePart]` attributes into `ElarionManifest.Module.DatabaseParts`
  (database, assembly, public key).
- The module's manifest entry (`Elarion.Manifest.Module.v3`) gets a ninth field, the database, and a tenth, the database
  parts as nested `database|assembly` lists (the public key stays in the module's build), each written only when set,
  so a module without them publishes the bytes it published before. Decoding takes 7 to 10 fields.
- `ElarionManifestGenerator` emits `[assembly: InternalsVisibleTo("Part")]` (`"Part, PublicKey=…"`) for each declared
  part, in the module's assembly: a generated assembly attribute is the compiler's like a written one. It reports
  `ELMOD031` for a module that names a `Database` as well, two parts for one database, one assembly for two, a part for
  `InMemory` or one with no assembly name, without a location, as `ELMOD015` is.
- The bootstrapper's `ElarionCompositionDescription` gets `Database = …` and `DatabaseParts = …` on the module, and on
  each composed part the database its module declares it for, matched by assembly name (case-insensitive, as .NET
  compares assembly names).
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

- `ElarionComposedModule.Database`, `ElarionComposedModule.DatabaseParts` (`ElarionModuleDatabasePart`: `Database`,
  `Assembly`) and `ElarionComposedAssembly.Database` (a part's, from its module's declaration).
- `ElarionHostRequirementKind.Database`, appended after `Settings`; `ElarionHostRequirement` gets `Database`,
  `DatabaseParts` and an internal `Gap`, the start check's sentence. `ElarionHostRequirements.All` adds one requirement
  per module that names a database or declares database parts, from the description, with
  `Service = typeof(ElarionDatabase)`; the host's kind is the one the composition entry records on the description.
  For database parts the gap is the first of FR-003's sentences that applies, since each later one follows from it;
  versions compare without what follows `+`. A host without a SQL database gets none.
- `ElarionStartCheck.CompositionGaps`, for a SQL host, after the no-database gap, says each requirement's gap; it then
  skips the unprovided non-public required ports of a module refused for its database parts (FR-004), since the host
  can neither see nor implement them.
- `ElarionCompositionDocument` writes `"database"` on modules and parts, and `"databaseParts"` on modules.

## Rejected

- The part naming its database (`[assembly: ModulePart("TimeTracking", Database = …)]`), as the ADR first proposed:
  a second source of truth beside the friend list the module keeps anyway, and a host without the part could only be
  told about an internal port it cannot see.
- A version check for every part: a part of the application that implements no internal seam has its own versioning;
  only declared database parts implement the module's internals.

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

- `Hosting/ModuleDatabaseTests`: each runtime scenario of the first two stories, the requirement of a module with
  database parts, build metadata in versions, and the requirement's order (FR-002 to FR-006).
- `Hosting/CompositionDocumentTests`: `"database"` on modules and parts, `"databaseParts"` (FR-007).
- `Generators/ModuleModelGeneratorTests`: the description of a module with database parts; a declared part implementing
  the module's internal port compiles with no `InternalsVisibleTo` in the module's source, and the host never names the
  port; the public key; `ELMOD031` for each invalid declaration; the manifest entry is unchanged without a database
  (FR-001, FR-009).
- `Hosting/RequiredPortTests`: an internal port in the module's assembly is declared by the module's `AddPorts`, not
  the manifest; one in a part or nested in a private type is `ELMOD017` (FR-008).
- `Hosting/CompositionDocumentTests`: an internal port is listed from the registrations (FR-008).
- `Templates/ModuleTemplateTests`: the module class and the README block (FR-010).
