---
type: Architecture Decision Record
title: "ADR-0143: A module that owns a schema has a migration stream of its own"
description: "A module that declares its schema gets a migration stream: its own version sequence and history in its schema, on the application's one connection under the plan's one lock; streams run in module dependency order, the application's stream last, and a switched-off module's steps still run."
status: stable
---
# ADR-0143: A module that owns a schema has a migration stream of its own

- Status: Accepted
- Date: 2026-12-06
- Amends: [ADR-0081](0081-one-migration-plan.md) ("one version sequence, one history": now one per stream, under
  one lock)
- Related: [ADR-0140](0140-the-module-model.md) (membership and the derived dependency order this reuses),
  [ADR-0139](0139-a-new-database-starts-from-a-baseline-script.md) (baseline scripts, which work per stream),
  [ADR-0060](0060-database-neutral-migration-core.md) (the provider seam this reshapes),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier),
  [Packaged modules](../packaged-modules.md) (sections 5 and 13, step 3),
  [The SQL tier as the main path](../sql-tier.md) (section 6, "The version of a module's step"),
  [spec 0016](../../specs/0016-module-migrations.md)

## Context

A packaged module owns its data: its tables are in a schema named after it, and its migrations come with it
([Packaged modules](../packaged-modules.md), section 5). The [migration plan](../capabilities/migrations.mdx) had
one version sequence and one history per database (ADR-0081). A module's steps could only join that sequence,
and [The SQL tier as the main path](../sql-tier.md) (section 6) left open how:

- **Copied into the application with versions of its own**, as Rails engines (`railties:install:migrations`) and
  Laravel packages (`vendor:publish`) do. The order is visible, but an upgrade of the module becomes a command
  and a review of copied files, and the module no longer owns its migrations.
- **Kept with the module's versions and ordered by the plan.** No command, but two modules' versions interleave
  in ways nobody chose: a module's timestamp, written in another repository, lands between two of the
  application's steps, and an upgrade of the module can bring a version below one the database already ran.

A schema of its own was not available either: the schema was the connection's search path, so a second schema
meant a second connection, a second history and no shared transaction (section 12 of the same page).

ADR-0140 gave the framework what a stream needs: a type belongs to a module by its namespace in the declaring
assembly or by `[assembly: ModulePart]`, and the modules' dependencies and order are derived at build time and
emitted by the bootstrapper.

## Decision

**A module that declares its schema, `[AppModule("TimeTracking", Schema = "time_tracking")]`, has a migration
stream: its own version sequence and its own history, kept in its schema, on the application's one connection,
under the plan's one lock. Steps that belong to no stream form the application's stream.**

1. **Declaring the schema is the opt-in.** The schema is part of the module's model (`AppModuleAttribute.Schema`),
   recorded in its manifest, not the connection's search path. A module without one stays in the application's
   stream, as before. A `MigrationStream` can also be registered by hand (`MigrationOptions.AddStream`,
   `AddElarionMigrationStream`), with a schema or with a history table name of its own, for a framework store
   that needs a stream without a module.
2. **A stream's history lives in its schema.** On PostgreSQL it is `time_tracking.elarion_schema_history`, and the
   runner creates the schema when it is missing, before it creates the table. SQLite has no schemas: there the
   history is the table `time_tracking_elarion_schema_history`. The application's stream keeps today's history
   table, where the connection points, so an existing database sees no change.
3. **A step belongs to a stream by ADR-0140's membership rule, applied to where the step comes from.** A script by
   its assembly and resource name, a code step by its type, an EF Core step by its `DbContext`. A module's stream
   covers its own assembly under its namespace and each of its parts as a whole; the longest namespace wins, and
   two streams claiming a step equally is a validation error. The scripts inside a stream's scope are discovered
   without an `AddScripts` call: `TimeTracking/Migrations/V1__create_time_entries.sql` is embedded as
   `TimeTracking.Migrations.V1__create_time_entries.sql` and belongs to TimeTracking.
4. **Versions are per stream.** Each stream has its own `V1`; duplicates, ordering, out-of-order checks, baseline
   scripts, repeatable scripts and failed rows are all judged within one stream.
5. **Streams run in module dependency order, ties by name, never interleaved.** A stream's `DependsOn` is the
   modules it depends on that have streams, through modules that have none, as the generators derived them. The
   application's stream runs last: the application composes its modules and may build on their tables, and no
   module depends on the application. A cycle, which only a hand-written stream can produce, is broken by name.
6. **The whole plan is checked before any step runs, and a failure stops it.** Every stream's history is read and
   planned first; a checksum mismatch or a failed row in any stream refuses the run before a step runs. A step
   that fails stops the run: the streams before it are complete, its own stream stops at the step before, and the
   streams after it have not run.
7. **A switched-off module's steps still run.** The bootstrapper registers each stream outside the module's
   switch. Switching is configuration, which may differ between the nodes of one database, and a module switched
   on again must find its schema current. Presence changes visibility, never data (Packaged modules, section 5).
8. **Every operation of the plan works per stream.** `GetPendingAsync`, `ValidateAsync` and the history rows name
   the stream (`MigrationStepInfo.Stream`, `MigrationValidationError.Stream`); `BaselineAsync` and
   `ResolveFailedAsync` take the stream as an argument, the application's stream when it is `null`; a failure
   message names the stream and the call that resolves it.
9. **The order reaches the plan without reflection.** The generated `AddElarion` emits one
   `AddElarionMigrationStream(services, new MigrationStream { … })` per module with a schema, with its scopes as
   `typeof(…).Assembly` and its dependencies as names, when the host references `Elarion.Migrations`. The runner
   reads the registered streams from the container.
10. **The provider seam asks for a history by location.** `IMigrationSession.GetHistory(MigrationHistoryLocation)`
    returns an `IMigrationHistory` for one schema and table; the session methods that read and wrote the one
    history are gone.

### How an existing application moves a module into a stream

Until a module declares its schema, nothing changes. A module whose steps already ran in the application's
stream moves in one release: it declares its schema, deletes its old steps (a deployed database keeps their rows,
and the plan ignores a recorded step that is no longer planned), and starts its stream with a step that moves its
tables into the schema on a deployed database and creates them on a new one (`ALTER TABLE … SET SCHEMA` when the
old table exists). Its stream's history starts empty on every database, so that first step runs everywhere once.

## Consequences

- A module ships its migrations with its package. Upgrading the module is raising its package version; the next
  start runs its new steps, in its own order, without a copy or a command.
- A module's versions never meet the application's. Two modules may both have a `V1`, and a module's timestamp
  never lands between two of the application's steps.
- One database holds one history table per stream. A baseline script of a module's stream is a dump of the
  module's schema without its history table; a baseline script of the application's stream leaves the modules'
  schemas out.
- A failure leaves earlier streams complete. A deployment that needs two modules' changes to land together
  depends on the order of the streams, not on one transaction across them.
- A code step or an EF Core context that a module registers inside its own `ConfigureServices` is switched with
  the module, so it does not run while the module is off; scripts always run. A module whose stream has code or
  EF steps registers them where the host can always see them.
- The SQLite history name `{schema}_{table}` can collide with a table of the application named the same way; the
  name is long and prefixed, and the runner refuses two streams with one history.
- `IMigrationSession` lost its history methods, and `BaselineAsync` and `ResolveFailedAsync` gained an optional
  `stream` before the cancellation token: a provider outside the framework, or a caller that passed the token by
  position, changes.
- This answers "The version of a module's step" in [The SQL tier as the main path](../sql-tier.md), section 6.

## Rejected alternatives

- **Copy a module's steps into the application with versions of its own** (Rails engines, Laravel packages).
  Rejected: the module no longer owns its migrations, each upgrade is a command whose output someone reviews and
  commits, and the copies drift from the package. It makes the order visible, which dependency order gives
  without the copy.
- **One interleaved version space, the module keeping its versions.** Rejected: the order of two modules' steps
  is decided by the clocks of two repositories, nobody chose it, and an upgrade that brings a version below the
  database's highest one is out of order in the application's history.
- **A stream for every module, with or without a schema.** Rejected: every existing module's steps would leave
  the application's history, and every deployed database would run them again. Declaring the schema is the moment
  a module takes its data with it.
- **The schema as the connection's search path, a connection per module.** Rejected: a second connection has its
  own transaction, so a handler that calls a module contract could no longer write both modules' rows atomically
  (Packaged modules, section 5).
- **One history table with a stream column.** Rejected: it changes the shape of every deployed history table,
  which then needs a migration of its own, and a module's history would not be in the module's schema, so a dump
  of the schema would lose it.
- **SQLite: an attached database per schema.** Rejected: a second file to create, back up and ship beside the
  application's one, for a provider used for local and embedded databases.
- **Skip a switched-off module's steps.** Rejected: switching is configuration, two nodes of one database may
  disagree, and a module switched on later would serve requests against a schema behind its code.
- **The application's stream first.** Rejected: the application composes its modules and may build views, seed
  rows or reports on their tables; a module never builds on the application.
- **Interleave the streams by version or by time.** Rejected: it brings back the interleaving that streams exist
  to remove, and a failure would leave several streams half done.
