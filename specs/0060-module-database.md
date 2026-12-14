---
type: Specification
title: "Spec 0060: a module names the database it is written for"
description: "[AppModule] and [assembly: ModulePart] get a Database property; a host on another SQL database, or one that composes parts of one module for two databases, refuses to start before it migrates, with a sentence that names the module or the parts; the database is a host requirement, in ElarionHostRequirements, the composition document and the module template's README."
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
compose it into. A module written for several databases puts each database's store and scripts in a module part that
names its database and implements a required port the module declares; a host that references the part for another
database, or parts for two, is refused the same way. Whoever composes a module reads the database among its host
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

- Given a module that declares an `internal` `[RequiredPort]` beside its module class and grants
  `InternalsVisibleTo` to a part with `[assembly: ModulePart("TimeTracking", Database = ElarionDatabaseKind.Sqlite)]`
  that implements it, when a host on SQLite references the module and the part, then the host builds, and nothing
  reports `ELMOD017`.
- Given the same module and a host that references no part, then the host refuses to start with
  `Module TimeTracking requires ITimeEntryStore, and no implementation is registered.`
- Given a host on SQLite that references the module's part for PostgreSQL, then it refuses with
  `Module TimeTracking's part Suite.TimeTracking.PostgreSql is written for PostgreSQL, and the host's database is SQLite: reference the module's part for SQLite instead.`
- Given a host that references the module's parts for PostgreSQL and SQLite, then it refuses with
  `Module TimeTracking has parts for PostgreSQL (Suite.TimeTracking.PostgreSql) and SQLite (Suite.TimeTracking.Sqlite): reference only the part for the host's database.`
  and says nothing else about those parts.

### The database is a host requirement (P2)

- Given a module that names PostgreSQL, when `ElarionHostRequirements.Of(services, module)` lists its requirements,
  then the list ends with a `Database` requirement: `written for PostgreSQL`, remedy
  `compose it into a host on PostgreSQL`, provided when the host is on PostgreSQL or names no SQL database.
- Given a module created with `dotnet new elarion-module`, then its module class names PostgreSQL and its README's
  host requirements list `**ElarionDatabase** (written for PostgreSQL): compose it into a host on PostgreSQL.`
- Given a host that composes a module and a part that name databases, when `dotnet run -- composition` writes the
  document, then the module's entry and the part's entry carry `"database"`.

## Requirements

- **FR-001**: `AppModuleAttribute` and `ModulePartAttribute` MUST have a `Database` property of type
  `ElarionDatabaseKind`; leaving it out MUST make no claim.
- **FR-002**: A host whose database is PostgreSQL or SQLite MUST refuse to build its provider, with the start check's
  other gaps, when a composed module, switched on or off, names another database.
- **FR-003**: Such a host MUST refuse when a composed part names another database, naming the part and the database to
  reference it for.
- **FR-004**: Such a host MUST refuse, once per module, when composed parts of one module name different databases,
  listing each database with its parts.
- **FR-005**: A host on `UseInMemory()` MUST NOT be refused for a module's or a part's database.
- **FR-006**: `ElarionHostRequirements` MUST list a `Database` requirement per module and per composed part that names
  a database, after the module's other requirements, with the reason, the remedy, the host's database and whether it
  is provided.
- **FR-007**: The composition document MUST name the database of each module and each part, or `null`, in format `1`.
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
- A diagnostic at build time for a part whose database disagrees with its module's: the host's start check says it.

## Decisions

- [ADR-0209](../docs/decisions/0209-a-module-targets-one-database-or-one-per-part.md): the decision this spec builds.
- [ADR-0140](../docs/decisions/0140-the-module-model.md), [ADR-0143](../docs/decisions/0143-module-migration-streams.md):
  module parts and a module's migration stream.
