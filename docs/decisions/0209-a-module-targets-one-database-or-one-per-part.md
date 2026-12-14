---
type: Architecture Decision Record
title: "ADR-0209: A module targets one database, or one per part"
description: "A packaged module's data access and migrations are written for one database, which the module names; a module that targets several puts each database's store and scripts in a module part of its own behind a seam, and the start check refuses a host whose database no composed part or module is written for."
status: draft
---
# ADR-0209: A module targets one database, or one per part

- Status: Proposed
- Date: 2026-12-14
- Related: [ADR-0057](0057-postgresql-sql-migration-runner.md) (no dialects in the runner),
  [ADR-0060](0060-database-neutral-migration-core.md) (a second database is a provider package, never a dialect
  setting), [ADR-0140](0140-the-module-model.md) (module parts), [ADR-0143](0143-module-migration-streams.md) (a
  module's migration stream), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (a store
  for another database is a new implementation behind the same seam),
  [ADR-0203](0203-a-module-s-ef-core-context-takes-its-provider-from-the-host.md) (a module's EF Core context takes
  the host's provider), [ADR-0025](0025-distributed-scheduler-coordination.md) (the one-PostgreSQL scale
  positioning), [spec 0055](../../specs/0055-module-web-host.md) (a module's host requirements)

## Context

A host runs on PostgreSQL or on SQLite ([ADR-0060](0060-database-neutral-migration-core.md)), and the migration
runner runs a script as it is written: the migrations page tells an application to write PostgreSQL for the
PostgreSQL provider and SQLite for the SQLite provider. An application knows its database, so that is no
constraint for it.

A packaged module does not know its host. Its migration stream ([ADR-0143](0143-module-migration-streams.md)) is one
set of scripts (`V1__….sql`, `V2__….sql`), so a module is usable only on the database its scripts are written in.
A trial that moved a sizeable gateway into a packaged module found this as its last open gap. The scripts are not the
only part tied to the database: the gateway's optimistic concurrency token is PostgreSQL's `xmin`, its stores run SQL
of their own, and module boundary enforcement
([ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md)) has no SQLite form, since SQLite has no
roles.

Two questions follow. How does a module that wants two databases ship them? And what happens to a host that composes
a module written for another database? Today it starts migrating, and the first statement its database does not
understand (`CREATE SCHEMA`, a schema-qualified table, a PostgreSQL type) fails startup with that database's own
syntax error, which names neither the module nor the cause. Streams that ran before it have already committed.

Elarion has answered the first question for its own stores. Settings and Web Push run on both databases from one
package, with code steps that choose the SQL per database; every other store is a seam with a PostgreSQL
implementation in a package of its own, and [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md)
says a store for another database is a new implementation behind the same seam. A module already has the unit such
an implementation fits in: a module part ([ADR-0140](0140-the-module-model.md)), an implementation assembly that
names its module with `[assembly: ModulePart("Name")]`, whose services register inside the module's switch and whose
embedded scripts join the module's stream.

The applications that are meant to share modules all run PostgreSQL, which is Elarion's positioning: one PostgreSQL
the application already runs, SQLite for single-node and edge hosts.

## Decision

1. **A module targets one database by default, and names it.** Its stores and its migration stream are written in
   that database's SQL, and `[AppModule]` gets a `Database` property, an `ElarionDatabaseKind`:

   ```csharp
   [AppModule("AiGateway", Schema = "ai_gateway", Database = ElarionDatabaseKind.PostgreSql)]
   public static partial class AiGatewayModule;
   ```

   `dotnet new elarion-module` sets it to `PostgreSql`, the database its scripts and reference host use. A module that
   leaves it out makes no claim and is composed as today; that suits a module without a schema, and one whose
   migrations are EF Core operations the host's provider translates
   ([ADR-0203](0203-a-module-s-ef-core-context-takes-its-provider-from-the-host.md)).

2. **A module that targets several databases puts each in a part of its own.** The module's own assembly keeps its
   handlers and logic and reaches its data through a seam it declares, a `[RequiredPort]` interface such as
   `ITimeEntryStore`. Each database is a module part that implements the seam and carries that database's migration
   scripts, and names its database on the part:

   ```text
   Suite.TimeTracking              [AppModule("TimeTracking", Schema = "time_tracking")]    handlers, ITimeEntryStore
   Suite.TimeTracking.PostgreSql   [assembly: ModulePart("TimeTracking", Database = ElarionDatabaseKind.PostgreSql)]
   Suite.TimeTracking.Sqlite       [assembly: ModulePart("TimeTracking", Database = ElarionDatabaseKind.Sqlite)]
   ```

   The host references the module and the part for its database. The part's scripts are the module's stream on that
   database: each database has its own history, so the two parts' scripts need not keep the same versions. The seam
   stays in the module's implementation assembly, internal, made visible to the parts with `InternalsVisibleTo`; it is
   not in the contract assembly, which is what other modules see.

3. **The runner picks no script per database.** A stream is written in one database's SQL; the runner keeps running
   scripts as written ([ADR-0057](0057-postgresql-sql-migration-runner.md),
   [ADR-0060](0060-database-neutral-migration-core.md)). A module that wants two databases uses parts.

4. **The host's requirements list the database, and the start check refuses a mismatch.** A module or part that names
   a database is a host requirement of a new kind, `Database`, beside required ports, capabilities and settings
   ([spec 0055](../../specs/0055-module-web-host.md)). A host whose database is a SQL database refuses to start before
   it migrates, with the start check's other gaps, when:

   - a module or a composed part names another database:

     ```text
     - Module AiGateway is written for PostgreSQL, and the host's database is SQLite: compose it into a host on PostgreSQL.
     ```

   - parts of one module name different databases:

     ```text
     - Module TimeTracking has parts for PostgreSQL (Suite.TimeTracking.PostgreSql) and SQLite (Suite.TimeTracking.Sqlite): reference only the part for the host's database.
     ```

   A module whose seam no part implements is refused as any unprovided required port is; when the module has parts
   for other databases than the one composed, the remedy names the part to reference. A host without a SQL database
   (`UseInMemory()`) is not refused: it runs no migrations, as for any module.

The decision is revisable. In particular, whether a host may reference parts for several databases and compose the
one for its database, instead of being refused, is left out until an application needs it.

## Consequences

- One database stays the cheap default: a module author writes and tests every migration once, on the database the
  module names, which is what the module template's reference host already does.
- A second database is a part added beside the module, without touching the handlers or the other database's part,
  and it can come later: a module written for PostgreSQL moves its store behind a seam and into a part when the first
  host on SQLite appears.
- Its cost is the same as for Elarion's own stores: every store, query and migration written and tested once per
  database. Elarion pays it for two of its stores; a module should pay it only when a host needs it.
- A host on the wrong database learns it before any stream migrates, from one sentence that names the module or the
  part, instead of from a SQL syntax error partway through the plan.
- `ElarionDatabaseKind` moves into a module's public surface. `[AppModule]` and `[ModulePart]` live in
  `Elarion.Abstractions`, as the enum does, so no dependency is added.
- A part implements a seam that is internal to the module, so the module grants its parts `InternalsVisibleTo`; the
  module documentation and the template say so when the check is built.
- Nothing changes for a module that names no database; existing modules keep composing as before.

## Rejected alternatives

- **Scripts per database in one stream** (`V1__create.postgresql.sql` beside `V1__create.sqlite.sql`, an unmarked
  script running on both; the runner takes the one for the host's database). Rejected: it splits only the scripts,
  while the stores' SQL, concurrency tokens and boundary enforcement differ too and would branch inside one assembly;
  a part separates everything that differs, with the tests that go with it. It also makes every module's stream
  carry databases most of its hosts never run.
- **Branching in code steps inside one package**, as Elarion's settings store does. Not forbidden for a module whose
  differences are a few statements, but not the pattern: the helper that tells the databases apart is internal to
  Elarion, and branching scales badly past the migrations into every store method.
- **One whole module package per database** (`Suite.AiGateway.PostgreSql` and `Suite.AiGateway.Sqlite`, each
  declaring the module). Rejected: two packages that declare one module compete for its name, contract and schema,
  and their duplicated handlers drift. Parts split only what depends on the database.
- **A dialect setting or SQL translation in the runner.** Rejected by [ADR-0057](0057-postgresql-sql-migration-runner.md)
  and [ADR-0060](0060-database-neutral-migration-core.md): a translated script is not the script that was reviewed,
  and the engines differ in more than syntax.
- **Inferring the database from the scripts.** Rejected: telling PostgreSQL from SQLite by parsing SQL is guesswork,
  and a module without scripts (EF Core migrations, code steps) would still be unknown.
- **Requiring every module with a schema to name its database.** Rejected: it breaks every existing module for no
  gain where the module runs on both (EF Core operations through the host's provider), and an unmarked module keeps
  today's behavior, which is no worse than before. The template sets it, so new modules start with it.
- **Leaving it undecided.** Rejected: the failure a wrong host gets today (a syntax error partway through the plan)
  is the kind of default that fails late and unclear, and the check costs one attribute property on two attributes
  and one requirement kind.
