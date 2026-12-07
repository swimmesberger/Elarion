---
type: Specification
title: "Spec 0027: test support for the SQL session, required data and seed data"
description: "What a developer gets once a test fixture gives each test class a migrated database of its own and each test a clean state, required data is a step of the migration plan, and db seed loads the development data."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Spec 0027: test support for the SQL session, required data and seed data

This spec builds step 4 of [The SQL tier as the main path](../docs/sql-tier.md) (section 2.6, the bullets on
required data and test support) and the `db seed` command that [spec 0023](0023-sql-schema-workflow.md) left to this
step. The baseline is the published [Migrations](../docs/capabilities/migrations.mdx) page and the
[Commands](../docs/reference/commands.mdx) reference: today a test project writes its own container fixture, the plan
has no place for required data, and `db seed` does not exist. Why, and what was rejected, is in
[ADR-0154](../docs/decisions/0154-test-support-and-required-data.md).

## Intent

A developer tests an application on the SQL session against the database it runs on, with a test fixture of a few
lines: each test class gets a migrated test database of its own, the real host started against it, and each test a
clean state, either a test scope that is rolled back or a test reset for code that commits. Without a container
runtime the tests skip. Rows the application cannot run without are required data, a step of the migration plan
that runs under the plan's lock and again when it changes, and a test reset writes them again. Development data is
seed data, loaded by `db seed` and never by the plan. The statement log tells a test that a handler ran one query per
row.

## User scenarios

### Run handlers against a migrated database, rolled back (P1)

- Given a fixture subclass that starts the host against the database it is given, when a test class shares it, then
  the database is migrated with the host's plan and its required data is written before the first test.
- Given an initialized fixture, when a test opens a test scope with a caller and sends a command whose handler
  commits its unit of work, then the scope sees the handler's rows, and once the scope is disposed no row is left.
- Given a test scope, when the test sends a command the caller is not permitted to send, then the result is the
  same refusal a transport would get.
- Given a host whose unit of work cannot roll back, when a test opens a test scope, then it fails with an
  `InvalidOperationException` that names the missing SQL session.

### Reset for code that commits (P1)

- Given rows written by HTTP requests and a changed required-data row, when the test calls `ResetAsync`, then every
  table is empty but the plan's history tables and the kept tables, identities start again at 1, and the required
  data is as the plan writes it.
- Given a test that committed (it reset, ran code in a committing scope, or loaded the seed data), when the next test
  opens a test scope, then the scope starts from a reset.
- Given a kept table that references an emptied one, when the test resets, then the reset fails with the database's
  error and the kept rows are untouched.

### A database per worker, from a pool (P1)

- Given a fixture that ended, when another fixture of the same pool starts, then it gets the same database back,
  migrated and reset; a fixture of another pool gets another database.
- Given a host that connects to another database than the leased one, when the fixture initializes, then it fails
  with an `InvalidOperationException` before it migrates or empties anything, and the database is not leased again.
- Given a PostgreSQL test server whose server cannot be reached, when a fixture initializes, then it does not throw,
  `UnavailableReason` says why, and the fixture's database refuses with an `InvalidOperationException`.
- Given a server image named in the options, when a fixture leases a database, then the database lives on a container
  of that image.

### Redirect a host built by hand (P2)

- Given services that register the PostgreSQL or SQLite provider over another connection string, when the test calls
  `Redirect(services)` with the leased database, then the host built from them connects to the leased database.

### Report a query per row (P2)

- Given a test scope in which the same statement runs six times, when the test asks for the repeated statements, then
  the statement is listed once with the count 6, and statements run on a connection to another database are not
  counted.

### Required data in the plan (P1)

- Given an `IRequiredData` with revision 1, when the plan is migrated, then it runs after the versioned steps as a
  step of kind `data`, and a second migration runs nothing.
- Given the same required data with revision 2, when the plan is migrated, then only that step runs again.
- Given a required data with a blank revision or description, when the plan is validated, then it is invalid and a
  migration fails.
- Given a database with nothing pending, when `RunRepeatableStepsAsync` runs, then every repeatable step runs again;
  with a pending step it fails and runs nothing.
- Given a required data registered twice with `AddRequiredData<T>()`, when the plan is built, then it holds one step.

### Load seed data (P1)

- Given a registered `ISeedData` and a migrated database in Development, when the developer runs `db seed`, then the
  seed runs, its description is listed, and the command exits with 0.
- Given a pending step, when the developer runs `db seed`, then it exits with 1 and says to run `db migrate` first.
- Given the Production environment, when the developer runs `db seed` without `--force`, then it exits with 1 and
  writes nothing; with `--force` it runs.
- Given no registered seed data, when the developer runs `db seed`, then it says so and exits with 0.
- Given seed data, when the developer runs `db reset --seed`, then the database is rebuilt and the seed data loaded.
- Given two seeds, when they run, then they run in registration order, each in a scope of its own.

### Own the data source one built (P2)

- Given a data source a caller built and passed to `AddElarionPostgreSql`, when the host's service provider is
  disposed, then the data source still opens connections; it is disposed only by the caller.

## Requirements

- **FR-001**: The package `Elarion.Testing.Sql` MUST offer `ElarionTestFixture`, which leases a test database, starts
  the host through an abstract `StartHostAsync`, migrates the database with the host's plan, and resets a database
  the pool handed back.
- **FR-002**: The fixture MUST refuse a host whose SQL database connects to another database than the leased one,
  before it migrates or empties anything.
- **FR-003**: `BeginScopeAsync(user)` MUST return a test scope seeded with the caller, whose SQL session began a
  transaction that is rolled back when the scope is disposed, and in which handlers' units of work nest.
- **FR-004**: `BeginScopeAsync` MUST throw `InvalidOperationException` when the host's unit of work cannot roll back.
- **FR-005**: `ResetAsync` MUST empty every table of the database but the plan's history tables and the tables
  `ResetOptions.KeptTables` names, restart their identities, and run every repeatable step of the plan again.
- **FR-006**: A reset MUST NOT empty a table it was told to keep through a foreign key; such a reset MUST fail.
- **FR-007**: After `ResetAsync`, `RunInScopeAsync` or `SeedAsync`, the next `BeginScopeAsync` MUST reset first.
- **FR-008**: A test server MUST lease databases by pool name and MUST hand a returned database to the next lease of
  the same pool; a database whose host failed to start MUST NOT be leased again.
- **FR-009**: When its server is unavailable, the fixture's `InitializeAsync` MUST NOT throw and MUST set
  `UnavailableReason`.
- **FR-010**: `Elarion.Testing.PostgreSql` MUST offer `PostgreSqlTestServer`, which creates the databases on a
  container of a configurable image started on first use, or on a server named by a connection string.
- **FR-011**: `Elarion.Testing.Sql` MUST offer `SqliteTestServer`, which creates the databases as files in a
  temporary folder.
- **FR-012**: `ElarionTestDatabase.Redirect(services)` MUST point the registrations of the PostgreSQL and the SQLite
  provider at the test database.
- **FR-013**: The fixture's statement log MUST count the statements the SQL tier sends to the fixture's database per
  connection, and `Repeated(atLeast)` MUST list every statement text run at least that often on one connection.
- **FR-014**: `IRequiredData` MUST be a repeatable step of the plan of kind `data`, named by its type, that runs again
  when its `Revision` changes; a blank revision or description MUST make the plan invalid.
- **FR-015**: `AddRequiredData<T>()` and `MigrationOptions.AddRequiredData` MUST add required data to the plan, once
  per type.
- **FR-016**: `IMigrationRunner.RunRepeatableStepsAsync` MUST run every repeatable step again on a database with
  nothing pending, and MUST throw `MigrationException` when a step is pending.
- **FR-017**: `db seed` MUST run every registered `ISeedData`, each in a scope of its own, in registration order, and
  MUST exit with 1 when a step is pending or, without `--force`, outside the Development environment.
- **FR-018**: `db reset --seed` MUST load the seed data after it migrated the rebuilt database.
- **FR-019**: `AddElarionPostgreSql(dataSource)` MUST NOT dispose the data source it was given.
- **FR-020**: `Elarion.Testing.Sql` MUST NOT depend on a container library or a test framework, and MUST build without
  a trim or AOT warning.
- **FR-021**: Every scenario of this spec that does not name PostgreSQL MUST hold on PostgreSQL and on SQLite.

## Success criteria

- **SC-001**: An application's test project needs no container code and no cleanup code of its own.
- **SC-002**: A run of many test classes migrates once per parallel worker, not once per class or per test.
- **SC-003**: A test cannot empty a database other than its own.
- **SC-004**: Required data reaches every database the plan migrates, and returns after every reset.
- **SC-005**: Development data never reaches a database by migrating it.

## Out of scope

- A clone of a template database per test class or per test.
- Data factories, and fixtures in the Rails sense of rows loaded from files.
- The counter of result columns no mapper read; it comes with the described queries (step 9 of the SQL tier).
- Counting the statements of an EF Core context.
- A fixture for an EF Core host without the SQL session.
- A database other than PostgreSQL and SQLite.

## Decisions

- [ADR-0154](../docs/decisions/0154-test-support-and-required-data.md): the packages, the pool, the two clean states,
  required data and seed data, the statement log, and who owns a data source.
- [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md): the
  commands `db seed` joins.
- [ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md): the `Elarion.Testing` package this
  sits beside.
