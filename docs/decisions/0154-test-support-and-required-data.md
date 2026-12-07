---
type: Architecture Decision Record
title: "ADR-0154: Test support for the SQL session, and required data as a step of the plan"
description: "A test fixture in Elarion.Testing.Sql leases a migrated database per parallel worker from a pool and gives each test a rolled-back scope or a reset that empties the tables and reruns the repeatable steps; Elarion.Testing.PostgreSql holds the Testcontainers server; required data is a repeatable plan step (an R__ script or IRequiredData), seed data is ISeedData loaded by db seed; the caller who built a data source owns it."
status: stable
---
# ADR-0154: Test support for the SQL session, and required data as a step of the plan

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Related: [The SQL tier as the main path](../sql-tier.md) (sections 2.6 and 5, step 4 of its order),
  [ADR-0081](0081-one-migration-plan.md) (the plan the required data joins),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the session whose transaction a test scope holds),
  [ADR-0143](0143-module-migration-streams.md) (the streams a reset keeps the histories of),
  [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the commands `db seed`
  joins), [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md) (the `Elarion.Testing` package),
  [Schema migration workflows](../research/2026-12-06-schema-migration-workflows.md),
  [spec 0027](../../specs/0027-sql-test-support.md)

## Context

Every application on the SQL tier writes its own test fixture: start a PostgreSQL container, create a database,
start the host against it, migrate, and clean up between tests. Six of the nine applications surveyed for the SQL
tier did (section 5 of the SQL tier page); the framework's own samples did it three ways. Rails, Laravel, Django and
Ecto ship it: a database per parallel worker and a transaction rolled back around each test, with a second mode that
empties the tables (Laravel's `DatabaseTruncation`, Rails' non-transactional tests) for code that commits on a
connection of its own.

The plan had no place for the data an application cannot run without. Applications insert a first administrator,
roles and reference data in a hook at every start, which races once several instances start together and which EF
Core's documentation warns against. `db seed` was left out of the database commands (spec 0023) until this step:
there was nothing to tell development data from required data.

`Elarion.Testing` (ADR-0151) exists and holds the concurrent test call; it depends on `Elarion.Abstractions` only.
`AddElarionPostgreSql(dataSource)` registered the caller's data source through a factory, so the container disposed
it with the host, while the testing page told callers to clear it themselves.

## Decision

**Two packages beside `Elarion.Testing`.** `Elarion.Testing` stays the dependency-light core of test support.
`Elarion.Testing.Sql` holds the fixture, the database pool, the SQLite test server and the statement log; it depends
on `Elarion.Testing`, `Elarion.Sql` and `Elarion.Migrations`, has no container library, and is AOT-compatible.
`Elarion.Testing.PostgreSql` holds `PostgreSqlTestServer` and is the only package that references Testcontainers.
None references a test framework: the fixture's `InitializeAsync`/`DisposeAsync` are the ones xUnit's
`IAsyncLifetime` binds to.

**A database per parallel worker, from a pool.** A `TestDatabaseServer` creates databases (on one container per
test run, or on a server the run names, or as SQLite files) and leases them by pool name, the fixture type's name by
default. Test classes run in parallel with a fixture each, so each worker holds a database. A returned database goes
back to its pool; the next fixture of that pool gets it migrated and resets it, so a run migrates once per worker. A
database whose host failed to start is dropped.

**Two clean states, chosen per test.** `BeginScopeAsync(user)` opens a dispatch scope seeded like a transport's whose
SQL session began a transaction; the handlers a test sends run their units of work inside it as savepoints, and
disposing the scope rolls back. `ResetAsync` empties every table but the plan's histories and the kept tables
(`TRUNCATE … RESTART IDENTITY` on PostgreSQL, a `DELETE` per table with foreign keys deferred on SQLite) and runs the
plan's repeatable steps again, so the required data is back. The fixture remembers that a test committed
(`ResetAsync`, `RunInScopeAsync`, `SeedAsync`), and the next test scope resets first, so the modes mix in a class.

**The fixture refuses a host on another database.** Before it migrates or empties anything it checks that the
host's `ISqlDatabase` opens connections to the leased database. `ElarionTestDatabase.Redirect(services)` points a
hand-built host's provider registrations at it, through the provider's scratch-database seam the commands use.

**Required data is a repeatable step of the plan.** In SQL it is a repeatable script, as before. In C# it is an
`IRequiredData` with a `Revision` and a `Description`: a step of kind `data`, named by its type, whose checksum is
its revision, in the application's stream. It runs under the plan's lock after the versioned steps and again when its
revision changes. `IMigrationRunner.RunRepeatableStepsAsync` runs every repeatable step again on a database with
nothing pending, which is what a reset needs.

**Seed data is not a step.** An `ISeedData` is loaded by `db seed`, by `db reset --seed` and by the fixture's
`SeedAsync`, each seed in a scope of its own, in registration order. `db seed` refuses a database with a pending
step, and runs in Development only unless `--force`, like `db reset`.

**A statement log for a query per row.** `Elarion.Sql` tells the process-wide `SqlCommandListeners` about every
command the tier creates (one field read while none listens). The fixture's `SqlStatementLog` counts statement texts
per connection to its database; `Repeated(atLeast: 5)` lists the ones run that often on one connection. The tier's
statements are parameterised, so equal text is an equal statement.

**The caller who built a data source owns it.** `AddElarionPostgreSql(dataSource)` registers the given source as an
instance, so the container never disposes it; the connection-string overload builds one and the container disposes
it. One source can then serve several hosts, as a test server's does.

## Consequences

- A test project of an SQL-tier application is a fixture subclass of about twenty lines and tests that skip without
  a container runtime. The samples' hand-written container fixtures are gone.
- A reset empties rows that a versioned step inserted. Data the application needs belongs in required data; a table
  that must survive is named in `ResetOptions.KeptTables`. A kept table that references an emptied one fails the
  reset with the database's error instead of losing rows (no `CASCADE`).
- `IMigrationDatabaseTools` has a new member, `EmptyTablesAsync`; a provider outside the repository implements it.
  `IMigrationRunner.RunRepeatableStepsAsync` has a default that throws `NotSupportedException`.
- Breaking: a host that passed its own `NpgsqlDataSource` and relied on the container to dispose it now disposes it
  itself.
- The second counter of section 2.6, a result column no mapper read, is not built: the mapper does not publish the
  columns it reads, and the described queries of step 9 will know a statement's columns. The statement log covers
  the tier's statements only, not an EF Core context's.
- A test scope holds one transaction, so a handler that opens a session of its own (`db.OpenSessionAsync()`) or a
  store that writes on its own session commits outside it; such a test uses a reset.

## Rejected alternatives

- **A clone of a template database per test class** (`CREATE DATABASE … TEMPLATE`). It is fast on PostgreSQL but
  needs a template no one is connected to, has no SQLite equivalent, and gives no more isolation than a database per
  worker that is reset between classes. Section 5.3 of the SQL tier page chose the worker.
- **Only a rolled-back transaction, or only truncation.** The transaction cannot cover code that commits on another
  connection (HTTP, background services, the outbox); truncation per test is slower and forgets required data unless
  it is rerun. Every framework read ships both.
- **Truncation with `CASCADE`.** It silently empties a table the test asked to keep.
- **Rerunning the whole plan after a truncation, or recreating the database.** The histories would have to go too,
  and a migration of the whole plan per test is what the pool exists to avoid.
- **Required data as a start hook or a hosted service.** It races between instances, and it runs on every start.
- **Required data as a versioned code step.** It runs once; reference data that changes needs a new step every time,
  and a reset would not write it again.
- **Seed data as a step of the plan with an environment condition.** A plan that differs per environment is not the
  plan that was tested, and a mistaken environment name loads demo data into production.
- **Everything in `Elarion.Testing`.** It would bring the SQL tier, the migrations and, for PostgreSQL, Testcontainers
  into a package that is dependency-light by design (ADR-0151). A package per database follows the provider split of
  the runtime packages.
- **A fixture built on xUnit types.** It would tie the packages to one test framework; the two lifecycle methods are
  all xUnit needs.
- **Statement counting through `DiagnosticSource` or an `ActivityListener` on Npgsql's source.** It would see a
  provider's commands only on PostgreSQL, after they ran, and without the connection they ran on; the tier's own hook
  sees every provider and costs nothing while unused.
- **Leaving the data source to the container.** The container cannot know whether a source it was given serves other
  hosts; disposing it from under them breaks a shared source.
