---
type: Plan
title: "Plan 0027: test support for the SQL session, required data and seed data"
description: "How spec 0027 is built: the required-data step source and the rerun of the repeatable steps, the provider's table emptying, the seed command, the command listeners of the SQL tier, the two test packages with their pool, fixture, scope and statement log, the data-source ownership fix, the samples and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Plan 0027: test support for the SQL session, required data and seed data

How [spec 0027](0027-sql-test-support.md) is built. The decision and its rejected alternatives are in
[ADR-0154](../docs/decisions/0154-test-support-and-required-data.md). Built on 2026-12-07.

## What changes where

| Package | Change |
| --- | --- |
| `Elarion.Migrations` | `IRequiredData`, its step (`RequiredDataStep`, kind `data`) and step source; `AddRequiredData<T>()`, `MigrationOptions.AddRequiredData`; `ISeedData`, `AddSeedData<T>()`, `IServiceProvider.SeedAsync`; `IMigrationRunner.RunRepeatableStepsAsync`; `IMigrationDatabaseTools.EmptyTablesAsync` with `SchemaEmptyOptions`; `db seed` and `db reset --seed` |
| `Elarion.Sql` | `ISqlCommandListener` and `SqlCommandListeners`, notified where the tier creates a command |
| `Elarion.Sql.PostgreSql` | `EmptyTablesAsync` (one `TRUNCATE … RESTART IDENTITY`); the scratch redirect also replaces `DbDataSource`; `AddElarionPostgreSql(dataSource)` registers the instance |
| `Elarion.Sql.Sqlite` | `EmptyTablesAsync` (a `DELETE` per table with `defer_foreign_keys`, then `sqlite_sequence`) |
| `Elarion.Testing.Sql` (new) | `ElarionTestFixture`, `ElarionTestScope`, `ElarionTestDatabase`, `TestDatabaseServer` with `TestDatabaseLease`, `SqliteTestServer`, `SqlStatementLog`, `TestDatabaseUnavailableException` |
| `Elarion.Testing.PostgreSql` (new) | `PostgreSqlTestServer` and its options |

## Required data and the rerun

`AddElarionMigrations` collects the `IRequiredData` services and the ones the options hold into one
`IMigrationStepSource`, so required data joins the application's stream like code steps do. The step's checksum is
the revision, so the planner's rule for repeatable steps (run again when the checksum differs from the newest
history row) needs no change. A blank revision or description is a `MigrationValidationError`, which makes the plan
invalid as any other.

`RunRepeatableStepsAsync` takes the plan's lock, loads every stream's history, refuses when a baseline or versioned
step is pending, and applies every repeatable step of every stream in stream order, each with its history row. The
default interface member throws `NotSupportedException` for a runner outside the repository.

## Emptying the tables

The provider lists its tables the way `DescribeAsync` does (no system, extension or partition tables; on PostgreSQL
no inheritance child either, which its parent's `TRUNCATE` empties) and leaves out the plan's history tables
(`DescribePlan()` gives each stream's location) and the kept tables. PostgreSQL truncates them in one statement
without `CASCADE`; SQLite deletes per table in one transaction with foreign keys deferred, and clears their
`sqlite_sequence` rows.

## The fixture

`TestDatabaseServer` keeps idle databases per pool in a concurrent bag and the created ones in a set; a lease returned
with `Discard()` or after the server is disposed is dropped. `PostgreSqlTestServer` starts its container once
(lazy, with retries for a runtime that refuses a burst), creates `elarion_test_{run}_{n}` over an
`UnpooledNpgsqlSession`, and drops databases only on a named server. `SqliteTestServer` writes files under the
temporary folder; it compares a connection's file by folder and name because macOS resolves `/var` to `/private/var`.

`ElarionTestDatabase.Redirect` builds a provider over a copy of the registrations, asks its
`IMigrationDatabaseTools` for a scratch database on the test database's connection string, and lets the scratch
database redirect the registrations: the same seam the commands use for their throwaway database.
`EnsureHostUsesAsync` creates (does not open) a connection from the host's `ISqlDatabase` and asks the test
database whether it is its own.

`ElarionTestFixture.BeginScopeAsync` creates a dispatch scope (`CreateDispatchScope` with the caller set) and begins
the scope's `IUnitOfWork`; the handlers' units of work then nest as savepoints on the same session. The scope
disposes the unit of work without committing, which rolls back.

`SqlStatementLog` subscribes to `SqlCommandListeners` and keeps a count per statement text per connection, keyed by
reference; a connection is checked against the test database once, on its first command.

## Seed command

`db seed` and `db reset --seed` build a provider from the registrations, refuse pending steps through
`GetPendingAsync`, and call `SeedAsync`, which runs each seed in a new async scope. `RequireDevelopment` is shared by
`db reset` and `db seed`.

## Tests

- `tests/Elarion.Tests/Migrations/RequiredDataTests.cs`: required data runs, reruns on a new revision, blank
  revision or description, `RunRepeatableStepsAsync` with and without a pending step, DI registration once per type,
  seed order (FR-014–FR-016).
- `SchemaCommandScenarios` (SQLite and PostgreSQL): `db seed` pending, refused outside Development, run, `--force`,
  no seed data; `db reset --seed` (FR-017, FR-018).
- `tests/Elarion.Tests/Testing/ElarionTestFixtureScenarios.cs` with a SQLite and a PostgreSQL subclass: migrate and
  required data, rollback of a nested committed unit of work, reset with kept tables and restarted identities, a kept
  table that references an emptied one, a scope after a committing test and after seeding, the pool, a host on
  another database, the statement log; on PostgreSQL also an unreachable server (FR-001–FR-013, FR-021).
- `SqlPostgreSqlServiceCollectionExtensionsTests`: the given data source outlives the provider (FR-019).
- Samples: TimeTracking runs a command in a test scope, with and without a permitted caller, and resets for its HTTP
  tests; EdgeTelemetry runs its four tests with a reset each on a TimescaleDB server of its own (FR-010).
- FR-020: the packages build with `IsAotCompatible` and no warning.

## Samples

TimeTracking and EdgeTelemetry replace their container fixtures with a fixture subclass; TimeTracking's tests of
switched modules lease databases directly. Billing's actor tests stay as they are: they test the actor runtime
without a database, through an in-memory snapshot store, which is no case for a database fixture.

## Decisions taken while building

- The unread-column counter is not built (ADR-0154, Consequences).
- A reset reruns all repeatable steps, scripts included, not only required data: a repeatable script may hold
  required data, and views are recreated harmlessly.
- `TRUNCATE` without `CASCADE`: a kept table that references an emptied one fails the reset.
- The statement log listens process-wide and filters by database, so parallel fixtures do not see each other.
