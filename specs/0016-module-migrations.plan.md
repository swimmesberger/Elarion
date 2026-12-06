---
type: Plan
title: "Plan 0016: module migrations"
description: "How spec 0016 is built: the stream model and its validation, the assignment of steps to streams, per-stream planning and execution in the runner, the history by location in the providers, the schema in the module manifest and the stream registration in the bootstrapper, the sample and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: draft
---
# Plan 0016: module migrations

How [spec 0016](0016-module-migrations.md) is built. The decision and its rejected alternatives are in
[ADR-0143](../docs/decisions/0143-module-migration-streams.md). Built on 2026-12-06.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `AppModuleAttribute.Schema` |
| `src/Elarion.Generators` | the manifest's module record carries the schema; `AppModuleDiscoveryGenerator` emits `AddElarionMigrationStream` per module with a schema |
| `src/Elarion.Migrations` | `MigrationStream`, `MigrationStreamScope`, `MigrationHistoryLocation`, `IMigrationHistory`; `MigrationStreamSet` and `MigrationCatalog` (internal); per-stream planning in `MigrationRunner`; `Stream` on `MigrationStepInfo`, `MigrationValidationError`, `MigrationFailedStateException`; `stream` on `BaselineAsync` and `ResolveFailedAsync`; `MigrationStep.OwnerType` |
| `src/Elarion.Migrations.EntityFrameworkCore` | the EF step's `OwnerType` is its `DbContext` |
| `src/Elarion.Sql.PostgreSql`, `src/Elarion.Sql.Sqlite` | `GetHistory(location)`; the history classes take a schema and a table; PostgreSQL creates the schema |
| `samples/TimeTracking` | the module declares `time_tracking`, keeps its entries in PostgreSQL and ships `V1__create_time_entries.sql` |
| `tests/Elarion.Tests` | the tests below |

## The model

- `MigrationStream` is a record: name, optional schema, optional history table name, `DependsOn`, scopes.
  `MigrationStreamScope(Assembly, string? Namespace)` is ADR-0140's unit of membership: an assembly under a
  namespace, or a whole assembly for a part.
- `MigrationStreamSet.Create` validates the streams together (FR-014) and orders them (FR-008) with Kahn's
  algorithm over `DependsOn`, taking the ordinal-smallest ready stream next, and the ordinal-smallest remaining one
  when a cycle leaves none ready. The application's stream is added last, at `(null, HistoryTableName)`.
- `StreamOf(step)` reads the step's origin: a `ScriptMigrationStep` carries its `SourceAssembly` and resource name,
  any other step its `OwnerType` (a code step's type, an EF step's context). The longest matching namespace wins; a
  whole-assembly scope counts as the shortest; two streams at the same length are a conflict (FR-004).
- `MigrationCatalog.Build` discovers every source once, assigns each step to its stream, and builds one
  `MigrationStepCatalog` per stream with `FromSteps`, so duplicate checks run per stream (FR-006).
- The runner adds the streams' scopes to the configured script sources in one `ScriptStepSource`, which already
  de-duplicates by resource (FR-005).

## The runner

- `MigrateAsync` opens one session under the lock, then for every stream: history, `EnsureTableAsync`,
  `LoadAsync`, plan. Only then it checks every plan for blocking errors (FR-009), and applies the streams in order,
  each with its own next rank (FR-010).
- `ValidateAsync` and `GetPendingAsync` read each stream's history only when it exists; they never create a schema.
- `BaselineAsync` and `ResolveFailedAsync` find the stream by name (`Find` throws for an unknown one) and work on
  its history only (FR-012).
- Errors are tagged with the stream (`Stream`, and the message prefixed `Migration stream 'X': `); failure messages
  and the resolve call name the stream (FR-013).

## The providers

`IMigrationSession.GetHistory(MigrationHistoryLocation)` replaces the six history methods. PostgreSQL's
`SchemaHistory` takes the schema (the stream's, or the connection's for the application's stream) and whether it
owns it: for a stream's schema it checks `to_regnamespace` and creates the schema before the table, under the lock.
SQLite's `SqliteSchemaHistory` names the table `{schema}_{table}`.

## The generator

- `[AppModule(..., Schema = "x")]` is read in `AppModuleDiscovery` and written as an appended, count-gated field of
  the module record of `Elarion.Manifest.Module.v2`, so an older manifest still reads.
- `AppModuleDiscoveryGenerator` probes the host compilation for `Elarion.Migrations.MigrationStream`. When present,
  `AddElarion` emits, right after the start check and before any module switch, one
  `MigrationServiceCollectionExtensions.AddElarionMigrationStream(services, new MigrationStream { … })` per module
  with a schema, in module order: scopes as `typeof(<module class>).Assembly` with the module's namespace and
  `typeof(<part registrar>).Assembly` without one, and `DependsOn` as the transitive closure of the module's
  dependencies, kept to modules that have a stream (FR-002, FR-003).
- `AddElarionMigrations` passes the registered `MigrationStream` services to the runner.

## Tests

| Scenario | Test |
|---|---|
| Ordering, ties, cycles, application last | `MigrationStreamSetTests` |
| Validation of the stream set, unknown stream | `MigrationStreamSetTests` |
| Membership: longest namespace, whole assembly, equal claim | `MigrationStreamSetTests` |
| Versions per stream | `MigrationStreamSetTests.Versions_AreUniqueWithinAStream_NotAcrossStreams` |
| Two modules in dependency order, separate histories, a code step in a stream | `{PostgreSql,Sqlite}MigrationStreamTests.Streams_RunInDependencyOrder_EachWithAHistoryOfItsOwn` |
| A failure leaves the others consistent | `…AStreamThatFails_LeavesTheStreamsBeforeItComplete_AndTheRestUntouched` |
| A baseline script per stream | `…ABaselineScript_BuildsAStreamOnANewDatabase_AndADeployedOneIgnoresIt` |
| Validation per stream | `…Validation_NamesTheStreamOfAnEditedStep_AndMigrateRefusesBeforeAnyStreamRuns` |
| `BaselineAsync` per stream | `…BaselineAsync_MarksOneStream_AndAnUnknownStreamIsRefused` |
| Failed rows per stream | `…AFailedNoTransactionStep_BlocksTheRun_UntilResolvedInItsStream` |
| A stream from the container | `…AStreamRegisteredInTheContainer_JoinsThePlan` |
| The bootstrapper's registration, outside the switch, with transitive dependencies | `ModuleModelGeneratorTests` |
| A switched-off module's steps run; the history in the module's schema | `samples/TimeTracking/TimeTracking.Tests` |

The provider scenarios are one abstract class, `MigrationStreamScenarios`, run on PostgreSQL (Testcontainers) and
SQLite, with the scripts in `Scripts/Streams` and `SqliteScripts/Streams`.
