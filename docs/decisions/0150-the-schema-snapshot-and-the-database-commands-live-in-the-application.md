---
type: Architecture Decision Record
title: "ADR-0150: The schema snapshot and the database commands live in the application"
description: "The database commands (db migrate, db status, db snapshot, db dump, db reset, migration add) run inside the application before it builds its host; db snapshot runs the whole migration plan on a throwaway database and writes elarion-sql-schema.json, which the SQL generator reads to check every record (the drift check) and to write the properties of a record from the schema; a snapshot older than the scripts is a warning that switches the check off, and db status fails on it instead."
status: stable
---
# ADR-0150: The schema snapshot and the database commands live in the application

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Related: [ADR-0058](0058-aot-sql-row-mapping.md) (the planned snapshot and drift check this builds),
  [ADR-0081](0081-one-migration-plan.md) (the plan the commands run),
  [ADR-0139](0139-a-new-database-starts-from-a-baseline-script.md) (the baseline script `db dump` writes),
  [ADR-0143](0143-module-migration-streams.md) (streams), [ADR-0144](0144-mapped-types-are-generated-conversions.md)
  (the types the drift check compares), [The SQL tier as the main path](../sql-tier.md) (2.3, 2.6 and section 6),
  [spec 0023](../../specs/0023-sql-schema-workflow.md)

## Context

A table is described twice on the SQL tier: in a migration script and in a `[SqlRecord]`. Nothing compared the two
until a query failed at run time. ADR-0058 planned a schema snapshot (`elarion-sql-schema.json`) written from a
migrated database and read by the generator, and did not build it. The tier also had no command line: a new script
was named by hand, and there was no way to ask whether a database was up to date, to rebuild a development database,
or to write the baseline script of ADR-0139.

Three facts shape where the commands live. The migration plan is more than scripts: it has code steps written in C#,
EF Core migrations as steps, and the streams of modules and framework stores (ADR-0143, ADR-0145), and the schema a
plan produces depends on all of them. Only the application can run them, with its own registrations. Second, the
generator runs at build time without a database, so the snapshot has to be a file in the project. Third, the
command that writes the snapshot needs a built application, so a stale snapshot must not stop the build.

## Decision

**The commands live in the application.** The host calls
`if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;` after its registrations and before
`Build()`. Arguments that start with `db` or `migration` run a command and end the process with its exit code; any
other arguments return `null` and the application starts as before. A command builds its own service provider from a
copy of the builder's registrations and starts no hosted service. The commands are `db migrate`, `db status`,
`db snapshot`, `db dump`, `db reset` and `migration add`; exit code 0 means done, 1 means something to act on (a
pending step, a stale snapshot, drift, a failed step), 2 a usage error. `db reset` runs only in the Development
environment unless `--force` is given.

**`db snapshot` runs the whole plan on a throwaway database.** It creates a database beside the configured one (a
new database on the same PostgreSQL server, a temporary file on SQLite), replaces the provider's registrations in
the copied services so that every step, EF Core contexts included, runs there, migrates it, describes it, writes the
snapshot and drops it. The configured database is never touched. `--database` names an empty database to use
instead, which is neither created nor dropped. A table
records the stream whose steps created it, so `db dump` can write the baseline script of one stream.

**The snapshot is one sorted JSON file per application** (`elarion-sql-schema.json`, in the content root, format 1):
the provider, the default schema, every stream with its history table and its steps (kind, version, name, checksum),
every table and view with its columns (type, nullability, default, identity, computed, comment, the values a
`CHECK … IN (…)` allows), its primary key and unique keys, and every PostgreSQL enum type with its labels. Line
endings are LF and the order is stable, so a change reads as a diff and two branches conflict only where both
changed the schema.

**The generator reads the snapshot and the scripts as additional files.** `Elarion.Sql` ships a `buildTransitive`
file that hands the generator the snapshot (the `ElarionSqlSchemaSnapshot` property, by default the project's
`elarion-sql-schema.json`) and the embedded `.sql` files. A script whose name and checksum the snapshot does not
record makes the snapshot stale: warning `ELSQL027`, and the drift check is off for the build. An unreadable
snapshot is warning `ELSQL028`. Both stay warnings under `TreatWarningsAsErrors`, because `db snapshot` needs the
build. `db status` fails on a stale snapshot, so the pipeline stops where the build did not.

**The drift check is a build error per mismatch.** For every record whose table is in the snapshot: a mapped column
the table does not have (`ELSQL022`), a property type the column does not hold (`ELSQL023`), a non-null property over
a nullable column or a nullable property over a `NOT NULL` column the database does not fill (`ELSQL024`), a key that
is neither the primary key nor a unique key (`ELSQL025`), and an enum stored by name whose names differ from the
column's `CHECK` values or its PostgreSQL enum type's labels (`ELSQL026`). A record that names its table or has a key,
and whose table is not in the snapshot, is `ELSQL021`; a projection that names no table is not checked against a
table. Types are compared by a compatibility table on PostgreSQL and by affinity on SQLite. A view skips the
nullability and key checks, because a view's columns carry neither.

**A record from the schema is opt-in and partial.** `[SqlRecord("orders", FromSchema = true)] public sealed partial
record Order;` gets one `init` property per column it does not declare and does not leave out with `Omit`, named in
PascalCase, documented by the column's comment, and `required` when the column is non-null and not filled by the
database. The primary key is the key, identity and computed columns are generated, and an `int` or `bigint` column
named `version` is the version, unless the record declares its own. A property the record declares is not generated
and gets the drift check instead: that is where a converted type, a different name, a JSON column or logic goes. A
column the generator cannot map (PostgreSQL `jsonb`, an enum type) is `ELSQL029`: the record declares that property.
A record from the schema without a snapshot, or with a stale snapshot that lacks its table, is warning `ELSQL030`
and has only the properties it declares, so the first `db snapshot` of a new table can build.

**The run-time check is the same comparison.** `db status` compares the configured database with the snapshot
after it found nothing pending; `SchemaDrift.CheckAsync(services, snapshot)` does the same for a test or a health
check.

**A provider brings the database tools.** `IMigrationDatabaseTools` in `Elarion.Migrations` describes a database,
creates a throwaway one, writes a dump and resets the database; `AddElarionPostgreSql` and `AddElarionSqlite`
register it. PostgreSQL is described from `pg_catalog` and dumped with `pg_dump --schema-only` (the database's own
tool, `--tool` replaces the command line); SQLite is described with its pragmas and dumped in process.

## Rejected alternatives

- **A tool outside the application** (`dotnet elarion`, like `dotnet ef`). It cannot run the plan's code steps or EF
  Core steps without loading the application, and loading it is what `dotnet ef` documents as its main cost: finding
  the startup project, building it, and a design-time factory when the host does not build. Rails, Laravel and
  Django put the entry point into the application for that reason. Revisable if an application needs commands
  without a runnable host.
- **The snapshot from scripts alone**, parsed or run without the application. It misses every schema change made by
  a code step, an EF Core step or a module stream, and those are exactly what this framework adds to a script runner.
- **The snapshot from the configured database**, or rewritten by every `db migrate`. A developer's database holds
  experiments and steps of other branches; a file written from it describes that database, not the plan. An earlier
  state of the SQL tier page had `db migrate` rewrite the snapshot, which made the build wait for a command that
  needs the build.
- **The build writes the snapshot itself**, as jOOQ's Gradle plugin can. It costs a database at every build that
  touches a script and a built application inside the build that produces it. Revisable as an opt-in target.
- **A stale snapshot as a build error.** It deadlocks: the build fails until `db snapshot` runs, and `db snapshot`
  needs the build. The warning keeps the build going and `db status` in the pipeline fails instead.
- **Records generated for every table**, or the record's source file rewritten in place. Every table would get a
  type nobody named, and no tool read edits a hand-written file. The opt-in partial record is what jOOQ and sqlc do
  with generated files nobody edits, kept beside the declarations the developer owns.
- **One snapshot per stream or per module.** A module's tables are checked by the records of the application that
  composes it, and one file is one diff and one place to look. The stream of each table is recorded instead.

## Consequences

- The workflow is: write the script, `dotnet run -- db snapshot`, commit both, then use the new column in a record.
  A record that uses a column before the snapshot has it fails the drift check; declaring the property and waiting
  for the snapshot both work.
- `db snapshot` and `db dump` need a database server the configured credentials may create a database on (PostgreSQL)
  or a writable temporary folder (SQLite). On PostgreSQL the database is created through the `postgres` maintenance
  database and dropped `WITH (FORCE)`.
- `db dump` on PostgreSQL needs `pg_dump` on the `PATH`, or `--tool` with a command line that runs it (for example
  inside a container); the connection reaches it through the `PG*` environment variables, never the command line.
- `Elarion.Migrations` gains a dependency on `Microsoft.Extensions.DependencyInjection`, to build the commands' own
  providers. The commands are AOT-safe: no reflection, and the generator's input is files.
- A merge conflict in the snapshot is resolved by taking either side and running `db snapshot` again.
- EF Core discovery of the migration plan now disposes its scope asynchronously, because a context created on the
  SQL session lives on a service that is only asynchronously disposable; this showed up when the commands built
  their own providers.
- Not decided here, and not built: `db seed` (the test-support step of the SQL tier page), a migration drafted from
  `column:type` arguments, described queries, and a drift check for an EF Core model.
