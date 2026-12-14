---
type: Specification
title: "Spec 0060: a module names the database it is written for"
description: "[AppModule] gets a Database property, and a module written for several databases declares a part per database with [ModuleDatabasePart]; a host on another SQL database, without the module's part for its database, with the wrong part or one of another version, refuses to start before it migrates, in one sentence per module; the database is a host requirement, in ElarionHostRequirements, the composition document and the module template's README."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T12:00:00Z }
status: draft
---
# Spec 0060: a module names the database it is written for

This spec builds [ADR-0209](../docs/decisions/0209-a-module-targets-one-database-or-one-per-part.md). It changes the
[module model](../docs/concepts/modules.mdx#a-module-in-several-assemblies), the
[start check](../docs/capabilities/hosting.mdx#what-the-host-refuses-to-start-without), the host requirements of
[spec 0055](0055-module-web-host.md) and the `elarion-module` template. How it is built is in the
[plan](0060-module-database.plan.md).

Today a packaged module's migration stream is written in one database's SQL, and a host on another database starts
migrating it and fails on the first statement that database does not understand, with that database's syntax error,
after the streams before it have committed.

## Intent

A packaged module says which database its stores and migration stream are written for, and a host on another SQL
database refuses to start before anything migrates, with one sentence that names the module and the database to
compose it into. A module written for several databases declares a module part per database, which implements an
internal required port the module declares and carries that database's scripts; the module's build grants the
declared parts its internals. A host without the part for its database, with the part for another or parts for two, or
with a part of another version than the module's, is refused the same way, in a sentence that names the part to
reference. Whoever composes a module reads the database among its host
requirements before trying.

## User scenarios

### A host on the wrong database is refused before it migrates (P1)

- Given a module declared with `[AppModule("AiGateway", Schema = "ai_gateway", Database = ElarionDatabaseKind.PostgreSql)]`
  and a host on SQLite, when the host's provider is built, then it refuses with
  `Module AiGateway is written for PostgreSQL, and the host's database is SQLite: compose it into a host on PostgreSQL.`
  and nothing migrates.
- Given the same module and a host on PostgreSQL, then the host builds.
- Given the same module and a host on `UseInMemory()`, then the host builds.
- Given a module that names no database, then a host on either database builds as before.
- Given a module that configuration switches off, when the host is on another database, then it is refused all the
  same.

### A module for two databases ships a part per database (P1)

- Given a module that declares an `internal` `[RequiredPort]` beside its module class and
  `[ModuleDatabasePart(ElarionDatabaseKind.Sqlite, "Suite.TimeTracking.Sqlite")]`, and a part
  `[assembly: ModulePart("TimeTracking")]` of that name that implements the port, when the part builds, then it
  compiles without an `InternalsVisibleTo` in the module's project, and nothing reports `ELMOD017`; when a host on
  SQLite references the module and the part, then the host builds.
- Given the same module and a host on SQLite that references no part, then the host refuses to start with
  `Module TimeTracking's part for SQLite is not referenced: reference Suite.TimeTracking.Sqlite.` and does not name
  `ITimeEntryStore`.
- Given a host on SQLite that references the module's part for PostgreSQL, then it refuses with
  `Module TimeTracking's part Suite.TimeTracking.PostgreSql is written for PostgreSQL, and the host's database is SQLite: reference Suite.TimeTracking.Sqlite instead.`
- Given a host that references the module's parts for PostgreSQL and SQLite, then it refuses with
  `Module TimeTracking has parts for PostgreSQL (Suite.TimeTracking.PostgreSql) and SQLite (Suite.TimeTracking.Sqlite): reference only the part for the host's database.`
  and says nothing else about those parts.
- Given a module that declares a part for PostgreSQL only and a host on SQLite, then it refuses with
  `Module TimeTracking has no part for SQLite, only for PostgreSQL: compose it into a host on PostgreSQL.`
- Given a host that references the part at version 1.2.0 and the module at 1.3.0, then it refuses with
  `Module TimeTracking's part Suite.TimeTracking.Sqlite is version 1.2.0, and the module is version 1.3.0: reference Suite.TimeTracking.Sqlite of the module's version.`;
  versions that differ only in their build metadata (`+commit`) are the same version.
- Given a module that names a `Database` and declares database parts, two parts for one database, one assembly for
  two, or a part for `InMemory`, then its build reports `ELMOD031`.

### The database is a host requirement (P2)

- Given a module that names PostgreSQL, when `ElarionHostRequirements.Of(services, module)` lists its requirements,
  then the list ends with a `Database` requirement: `written for PostgreSQL`, remedy
  `compose it into a host on PostgreSQL`, provided when the host is on PostgreSQL or names no SQL database.
- Given a module created with `dotnet new elarion-module`, then its module class names PostgreSQL and its README's
  host requirements list `**ElarionDatabase** (written for PostgreSQL): compose it into a host on PostgreSQL.`
- Given a host that composes a module with database parts, when `dotnet run -- composition` writes the document,
  then the module's entry carries `"databaseParts"`, each with `database` and `assembly`, and the composed part's entry
  carries the `"database"` its module declares it for.

## Requirements

- **FR-001**: `AppModuleAttribute` MUST have a `Database` property of type `ElarionDatabaseKind`; leaving it out MUST
  make no claim. `ModuleDatabasePartAttribute`, on the module class and once per database, MUST name a database and a
  part's assembly name, and MAY name the part's public key; the module's build MUST grant each declared part its
  internals (`InternalsVisibleTo`), and MUST report `ELMOD031` for declarations that are not one part per SQL database
  or that come with a `Database`.
- **FR-002**: A host whose database is PostgreSQL or SQLite MUST refuse to build its provider, with the start check's
  other gaps, when a composed module, switched on or off, names another database.
- **FR-003**: Such a host MUST refuse a module with database parts, in one sentence for the module, the first that
  applies: composed parts for two databases, listing each database with its parts; no declared part for the host's
  database; a composed part for another database, naming the part to reference instead; the part for the host's
  database not referenced, naming it; the composed part's version, without build metadata, not the module's.
- **FR-004**: When FR-003 refuses a module, the start check MUST NOT also say the module's non-public required ports
  as unprovided.
- **FR-005**: A host on `UseInMemory()` MUST NOT be refused for a module's or a part's database.
- **FR-006**: `ElarionHostRequirements` MUST list one `Database` requirement per module that names a database or
  declares database parts, after the module's other requirements, with the reason, the remedy, what the host gives
  (its database, or the module's composed database parts), the declared parts and whether it is provided.
- **FR-007**: The composition document MUST name the database of each module (or `null`), its declared database parts
  (`databaseParts`), and the database each composed part is declared for (or `null`), in format `1`.
- **FR-008**: A `[RequiredPort]` or `[ExtensionPoint]` interface MAY be `internal` in the assembly that declares its
  `[AppModule]`; the module's own registrations MUST then require it inside the module's switch, the start check MUST
  refuse it as any port, and the composition document MUST list it while the module is switched on. An internal port
  anywhere else, or one nested in a private type, MUST still be `ELMOD017`.
- **FR-009**: A module that names no database MUST publish the same build output as before.
- **FR-010**: The `elarion-module` template MUST name `Database = ElarionDatabaseKind.PostgreSql` and its README MUST
  list the database among the host requirements.
- **FR-011**: The modules, hosting and migrations pages, the glossary and the changelog MUST describe the database a
  module names, the parts per database and the start check's sentences.

## Success criteria

- **SC-001**: A host on SQLite that composes a module written for PostgreSQL learns it from one sentence, before any
  migration stream runs.
- **SC-002**: A module that names no database composes in every existing host unchanged.

## Out of scope

- A host that references parts for several databases and composes the one for its database (ADR-0209 leaves it out
  until an application needs it).
- Picking a script per database inside one stream, or translating SQL.
- A part naming its own database: the module's declaration is the one source (ADR-0209).
- A database part for `UseInMemory()`: a test host registers a fake store from a test project instead.

## Decisions

- [ADR-0209](../docs/decisions/0209-a-module-targets-one-database-or-one-per-part.md): the decision this spec builds.
- [ADR-0140](../docs/decisions/0140-the-module-model.md), [ADR-0143](../docs/decisions/0143-module-migration-streams.md):
  module parts and a module's migration stream.
