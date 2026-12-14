---
type: Architecture Decision Record
title: "ADR-0209: A module targets one database, or one per part"
description: "A packaged module's data access and migrations are written for one database, which the module names; a module that targets several declares a module part per database, which implements its internal store and carries that database's scripts, and the start check refuses a host without the module's part for its database, at the module's version."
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

2. **A module that targets several databases declares a part per database.** The module's own assembly keeps its
   handlers and logic and reaches its data through a seam it declares, an `internal` `[RequiredPort]` interface such
   as `ITimeEntryStore`. Each database is a module part that implements the seam and carries that database's
   migration scripts. The module declares its parts, one per database, by assembly name:

   ```csharp
   [AppModule("TimeTracking", Schema = "time_tracking")]
   [ModuleDatabasePart(ElarionDatabaseKind.PostgreSql, "Suite.TimeTracking.PostgreSql")]
   [ModuleDatabasePart(ElarionDatabaseKind.Sqlite, "Suite.TimeTracking.Sqlite")]
   public static partial class TimeTrackingModule;
   ```

   ```text
   Suite.TimeTracking              the module: handlers, internal ITimeEntryStore
   Suite.TimeTracking.PostgreSql   [assembly: ModulePart("TimeTracking")]: a store and scripts for PostgreSQL
   Suite.TimeTracking.Sqlite       [assembly: ModulePart("TimeTracking")]: a store and scripts for SQLite
   ```

   The host references the module and the part for its database. The part's scripts are the module's stream on that
   database: each database has its own history, so the two parts' scripts need not keep the same versions. The seam
   stays in the module's implementation assembly, internal; it is not in the contract assembly, which is what other
   modules see. The generators grant every declared part the module's internals (`InternalsVisibleTo`, with the
   part's public key for a strong-named module), so the module's project keeps no list of its own. The module is the
   one place that says which part serves which database: the part names its module and nothing else.

3. **The runner picks no script per database.** A stream is written in one database's SQL; the runner keeps running
   scripts as written ([ADR-0057](0057-postgresql-sql-migration-runner.md),
   [ADR-0060](0060-database-neutral-migration-core.md)). A module that wants two databases uses parts.

4. **The host's requirements list the database, and the start check refuses a mismatch.** A module or part that names
   a database is a host requirement of a new kind, `Database`, beside required ports, capabilities and settings
   ([spec 0055](../../specs/0055-module-web-host.md)). A host whose database is a SQL database refuses to start before
   it migrates, with the start check's other gaps, when:

   - a module names another database:

     ```text
     - Module AiGateway is written for PostgreSQL, and the host's database is SQLite: compose it into a host on PostgreSQL.
     ```

   - a module with a part per database is composed without the part for the host's database, with the part for
     another, with parts for two, or declares no part for the host's database:

     ```text
     - Module TimeTracking's part for SQLite is not referenced: reference Suite.TimeTracking.Sqlite.
     - Module TimeTracking's part Suite.TimeTracking.PostgreSql is written for PostgreSQL, and the host's database is SQLite: reference Suite.TimeTracking.Sqlite instead.
     - Module TimeTracking has parts for PostgreSQL (Suite.TimeTracking.PostgreSql) and SQLite (Suite.TimeTracking.Sqlite): reference only the part for the host's database.
     - Module TimeTracking has no part for SQLite, only for PostgreSQL: compose it into a host on PostgreSQL.
     ```

   - the composed part's version is not the module's. The part implements a seam internal to the module, which has no
     compatibility discipline, so a part built against another version fails at run time instead:

     ```text
     - Module TimeTracking's part Suite.TimeTracking.Sqlite is version 1.2.0, and the module is version 1.3.0: reference Suite.TimeTracking.Sqlite of the module's version.
     ```

   Versions compare without their build metadata (`+commit`). One sentence is said per module, the first that applies;
   the module's internal store, which the host can neither see nor implement, is not said as an unprovided port. A
   host without a SQL database (`UseInMemory()`) is not refused: it runs no migrations, as for any module.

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
- `ElarionDatabaseKind` moves into a module's public surface. `[AppModule]` and `[ModuleDatabasePart]` live in
  `Elarion.Abstractions`, as the enum does, so no dependency is added.
- A part implements a seam that is internal to the module. The module knows its parts by name, which the friend list
  would force anyway; declaring them makes that the design and lets the start check name the part a host lacks. The
  set of parts is closed: a part's scripts follow the module's schema, so parts ship with their module.
- A part is coupled to its module's version, and the check says so before a type fails to load.
- Nothing changes for a module that names no database; existing modules keep composing as before.

## Rejected alternatives

- **The part names its database** (`[assembly: ModulePart("TimeTracking", Database = …)]`), as this ADR first
  proposed, with the friend list in the module's project. Rejected: the module must know its parts' names for
  `InternalsVisibleTo` anyway, so the database said on the part is a second source of truth that can disagree; and a
  host that composes no part learns only that an internal port it cannot see is unimplemented, since nothing names
  the part it lacks.
- **A public seam beside the module class**, exempted from the boundary warning. Rejected: a store's methods pass the
  module's rows and records, which would then have to be public too, and its protection is warnings where
  `InternalsVisibleTo` is the compiler's.
- **A general module variant** chosen by a property of the host (blob provider, broker, cloud). Rejected: those are
  seams the host provides, which a module consumes and never needs a variant of; the database is the one axis where
  a module's own private artefacts, its SQL, history and concurrency tokens, are bound to the dialect.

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
