---
type: Plan
title: "Plan 0023: the schema snapshot, the drift check, records from the schema and the database commands"
description: "How spec 0023 is built: the snapshot model and file, the provider's database tools, the throwaway database the plan runs on, the commands inside the application, the generator's reading of the snapshot and the scripts, the drift check, records from the schema, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Plan 0023: the schema snapshot, the drift check, records from the schema and the database commands

How [spec 0023](0023-sql-schema-workflow.md) is built. The decision and its rejected alternatives are in
[ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md).

## State

Built on 2026-12-07, in the order of the spec's sub-steps: the snapshot and the commands with the run-time drift
check, then the drift check in the build together with records from the schema (one generator change, because both
read the same snapshot model), then the sample and the documentation. Every FR is built; nothing of the spec is
deferred. What the spec leaves out (`db seed`, drafting a migration from arguments, described queries, a drift check
of an EF Core model) is not started; the drift check of an EF Core model was built later as FR-026.

FR-022 to FR-024 (ADR-0188) were built on 2026-12-09: `migration add --from-dbcontext` in
`Commands/ElarionCommands.Baseline.cs` of `Elarion.Migrations`, over the seam `IModelScriptGenerator`, which
`Elarion.Migrations.EntityFrameworkCore` implements for `DbContext` and registers from its package defaults
(`AddEntityFrameworkCreateScripts()` without the composition entry); `db baseline` over `BaselineAsync`. The Billing
sample's schema moved from a hosted `EnsureCreated` to the script the command wrote.

FR-025 was built on 2026-12-10, after a trial move wrote the create script into the host's `Migrations/` while the
application's stream read its scripts from another assembly: `Commands/ElarionCommands.ScriptFolders.cs` finds the
folder of the stream's scripts. How, decided while building and revisable:

- The plan knows each script source's assembly and resource-name prefix (`AddScripts` for the application's stream, a
  module's scopes for its stream), not a folder. The folder is the prefix below the project's root namespace, in the
  project that builds the assembly: the content root for the host's own assembly; for another, the one `*.csproj` of
  the assembly's name (or declaring it in `<AssemblyName>`) under the root of the source tree, the nearest folder up
  with `.git`, else the highest with a solution file, at most eight levels up and eight down, skipping build output.
  `<RootNamespace>` is read from the project file when it is a literal.
- Rejected: an assembly attribute with the project directory, written at build (`AssemblyMetadata` from
  `$(MSBuildProjectDirectory)`): it puts a machine's path into every binary, breaks deterministic builds, and needs a
  build target in every project that embeds scripts. Rejected too: searching the tree for the stream's existing script
  files by name, which finds nothing for a stream's first script, the case the command is for.
- The written file is checked the other way: its resource name, computed as MSBuild names an embedded file, must start
  with a prefix of the stream's sources in the same assembly; otherwise a warning names the resource name, the sources
  and the folder to move it to. A default folder that cannot be found is exit code 2 with `--output` named, never a
  guess.
- Plain `migration add <name>` (without `--from-dbcontext`) kept writing to the content root's `Migrations/` until
  2026-12-10; it now takes the same folder, `--stream` and `--output` (`AddMigrationAsync` in
  `Commands/ElarionCommands.cs`, the stream checked by `RequireStream` in `ElarionCommands.Baseline.cs`). A host whose
  application stream reads `<RootNamespace>.Migrations.` of its own assembly, or that has no `AddScripts` yet, still
  gets `Migrations/` of the content root, the latter with the warning. Tests: `MigrationAddTests`.

FR-027 was built on 2026-12-10, after a trial move wrote a baseline script from a context that no longer mapped the
tables moved to the SQL tier, so a new database built from it lacked three of twelve tables: `CheckCoverageAsync` in
`Commands/ElarionCommands.Baseline.cs`. Decided while building, revisable:

- The tables the script creates come from the generator: `IModelScriptGenerator.GenerateCreateScript` returns a
  `ModelCreateScript` with the script and its `Tables`, which the EF Core generator takes from the relational model
  without the tables excluded from migrations. Rejected: the describer of the drift check (FR-026), which describes
  every mapped table, including those excluded from migrations that the script does not create; and parsing the
  script's `CREATE TABLE` statements, which is the provider's dialect.
- What the script must create is what the snapshot records for the stream (`SchemaTable.Stream`), tables and views:
  the baseline script stands for the stream's steps, views included. History tables are never in a snapshot, and the
  framework's stores (outbox, inbox, jobs) keep their tables in streams of their own, so no list of names is excluded.
  A table matches by schema and name without case, the script's unqualified table resolving to the snapshot's default
  schema; a name that differs only in case is the drift check's business.
- Refused with exit code 2, as an option the call lacks: `--partial` writes it anyway. Rejected: writing it with a
  warning by default, which is what the trial missed in its output.

FR-026 (ADR-0192) was built on 2026-12-10: the seam `IModelSchemaDescriber` and `SchemaDrift.CompareModel`
(`Schema/SchemaDrift.Model.cs`) in `Elarion.Migrations`, the commands' part in `Commands/ElarionCommands.Models.cs` (run by
`db status` once the snapshot is current, and by `db snapshot` after it wrote it), and in
`Elarion.Migrations.EntityFrameworkCore` the describer over `IDesignTimeModel` and the relational model with the public
`EntityFrameworkSchemaDrift` (`Describe`, `Compare`), registered beside the create script generator. Decided while
building: the describer turns Npgsql's store types into `pg_type` names itself (`character varying(n)` to `varchar`,
`integer[]` to `_int4`, an enum type without its schema) and leaves out PostgreSQL's system columns (`xmin` as a
concurrency token); the comparison drops modifiers on both sides, so a length or precision is not compared. A trial
move then found that a context that matched printed nothing, so the output did not show that it was compared: such a
context now prints `<Context> matches the schema snapshot (N table(s) compared).`, a sentence like the database's
`The database matches the schema snapshot …`, not a `model` line, which stays a difference and fails `db status`.
The same trial found that only the model's side of a one-sided table was noted: `SchemaDrift.UnmappedTables` now
gives the snapshot's tables no compared context maps, in a stream and schema that hold a compared table (views left
out), and `CompareModelsAsync` names them in one note after the contexts (ADR-0192, amended).

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Migrations` | `Schema/`: `SchemaSnapshot` and its tables, columns, enums, streams and steps, `SchemaSnapshotJson` (the file), `SchemaDrift` (`Compare`, `CheckAsync`). `IMigrationDatabaseTools`, `IMigrationScratchDatabase` and their options. `IMigrationRunner.DescribePlan()` and `MigrationStreamInfo`. `Commands/`: `RunElarionCommandAsync` and the commands. A reference to `Microsoft.Extensions.DependencyInjection` |
| `src/Elarion.Migrations.EntityFrameworkCore` | discovery disposes its scope asynchronously |
| `src/Elarion.Sql.PostgreSql` | `PostgreSqlMigrationDatabaseTools` (describe from `pg_catalog`, scratch database, `pg_dump`, reset); `BuildDataSource` extracted so the scratch database builds its data source as `AddElarionPostgreSql` does |
| `src/Elarion.Sql.Sqlite` | `SqliteMigrationDatabaseTools` (describe from `sqlite_schema` and the pragmas, a temporary file, an in-process dump, reset) |
| `src/Elarion.Sql` | `SqlRecordAttribute.FromSchema` and `Omit`; `buildTransitive/Elarion.Sql.targets` |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Schema.cs`: the snapshot reader, the script checksums, `Complete` (records from the schema and the drift check), `ELSQL021` to `ELSQL030` |
| `samples/EdgeTelemetry` | the command hook in `Program.cs`, the committed snapshot, `ProvisioningRow` from the schema, the drift check in its test |

## The snapshot

`SchemaSnapshot` is a plain record model with a `FileName` constant (`elarion-sql-schema.json`). `SchemaSnapshotJson`
writes it with `Utf8JsonWriter`, sorted by schema and name, columns in table order, defaults left out (`nullable` is
written always, `identity`, `computed`, `default`, `comment` and `values` only when set), LF only. It reads with
`JsonDocument` and refuses another `format`. No serializer metadata, so no reflection and nothing for AOT to keep.

## The database tools

`IMigrationDatabaseTools` is the provider seam: `DescribeAsync(SchemaDescribeOptions)`,
`CreateScratchDatabaseAsync(string? connectionString)`, `DumpAsync(SchemaDumpOptions)` and `ResetAsync()`. The
scratch database's `Redirect(IServiceCollection)` replaces the provider's registrations in a copy of the
application's services:

- **PostgreSQL**: `CREATE DATABASE elarion_scratch_<12 hex>` through the `postgres` database; `Redirect` removes
  `NpgsqlDataSource` and `IMigrationDatabaseTools` and adds both for the new database, the data source built by
  `BuildDataSource` with the application's configure callback, so EF Core contexts on the SQL session follow. Dispose
  clears the pools and drops the database `WITH (FORCE)`. Describe reads `pg_class`, `pg_attribute`, `pg_constraint`,
  `pg_index`, `pg_type`, `pg_enum` and `pg_description`; extension-owned relations and schemas
  (`pg_depend.deptype = 'e'`), partitions and the history tables are left out. A column with a `nextval(` default is
  an identity. `CHECK (col IN (…))` and `CHECK (col = ANY (ARRAY[…]))` give the column's values. Dump runs `pg_dump
  --schema-only --no-owner --no-privileges` with the connection in `PGHOST`, `PGPORT`, `PGUSER`, `PGPASSWORD` and
  `PGDATABASE`, never on the command line; it always dumps the whole database without the history tables, and
  `WithoutObjects` removes the entries of other streams from the script by the comment `pg_dump` writes before each one
  (`-- Name: …; Type: FUNCTION; Schema: …`). `DescribeObjectsAsync` runs `pg_dump` after each stream and reads the same
  comments, and once before the first, because what the database had before the plan ran belongs to no stream. So it knows
  every kind of entry and spells its name as the dump does; a catalog query would need a branch per kind and miss the next
  one. The options of `pg_dump` do not tell streams apart: none leaves a function or a type out,
  `--exclude-table` and `--exclude-schema` also drop the index another stream put on the table, `--schema` leaves out what
  the stream put on a table in another schema, and `--table` its functions and types. Besides the history tables, only
  `--adopted` uses `--exclude-table`: there the application's old indexes and constraints have to go with the table. A custom-format
  dump with `pg_restore --use-list` would need a second tool beside the one `--tool` names.
  Columns and checks are no entries: `pg_dump` writes them inside `CREATE TABLE`. `WithAdditionsAsync` reads the ones the
  stream gave another stream's table from the catalog and adds an `ALTER TABLE` for each before the first table; a default
  that reads a sequence follows at the end, since the sequences come with the tables.
- **SQLite**: a temporary file; `Redirect` replaces `DbDataSource`, `IMigrationDatabaseFactory` and the tools.
  Describe reads `sqlite_schema` and `PRAGMA table_xinfo`, `index_list` and `index_info`; a single `INTEGER PRIMARY
  KEY` of a rowid table is an identity. Dump writes the `sql` of `sqlite_schema` in order, without the objects of other
  streams, and first an `ALTER TABLE … ADD COLUMN` for each column on a table of another stream. Reset deletes the file
  with its `-wal`, `-shm` and `-journal` files.

## The commands

`ElarionCommands.RunAsync` parses `group verb [arguments] [--option value | --option=value | --flag]` and refuses
an option a command does not take. Each command builds a provider from a copy of `builder.Services`
(`IServiceCollection` copied descriptor by descriptor), so no hosted service starts and the builder stays usable.
`db snapshot` and `db dump` share `BuildOnScratchAsync`: it creates the scratch database, builds a second provider
redirected to it, sets the runner's internal `StreamCompleted` hook to describe the database after each stream and
attributes each new table and column, and for a dump each new entry of the dump, to that stream, migrates, describes,
and passes the provider to the dump before the scratch database is dropped. A dump runs the plan only up to its stream, so
what a later stream puts on the tables is not there yet. `db status` compares the plan with the snapshot's steps (`Stale`) before it compares the
database, and the database only when nothing is pending.

## The generator

`Elarion.Sql.targets` adds the snapshot and every embedded `.sql` file as `AdditionalFiles` and adds `ELSQL027`,
`ELSQL028` and `ELSQL030` to `WarningsNotAsErrors`. The generator keeps the file named `elarion-sql-schema.json`
(`ReadSchema`, with a small JSON reader of its own, so that the analyzer carries no `System.Text.Json` package) and the files whose name matches a migration script (`ReadScript`: SHA-256 over the
UTF-8 text without a byte order mark and with LF line endings, as the plan computes its checksums). A script whose
name and checksum the snapshot does not record makes the model `Stale` and reports `ELSQL027` once.

The record pipeline combines each record with the schema and the provider in `Complete`:

1. A record from the schema with a current snapshot that lacks its table is `ELSQL021`; without a snapshot, or with
   a stale one that lacks the table, `ELSQL030`, and the record keeps its declared columns (or emits nothing).
2. `Generate` adds a column for every table column the record neither declares nor omits: `MapSchemaType` maps the
   database type to a CLR type (`ELSQL029` when it cannot), `PropertyName` makes the PascalCase name (`ELSQL029` on a
   collision), and the property is emitted into `{Type}.SqlSchema.g.cs`. The primary key becomes the key when every
   key column is a non-null single value; identity and computed columns are generated; a non-null `int` or `long`
   `version` column is the version when the record has a key.
3. `Check` compares every column of the record with the table: `Holds` uses a compatibility table on PostgreSQL
   (`PostgreSqlHolds`) and the declared type's affinity on SQLite (`SqliteAffinity`); a column with a data type name
   must have that type; an enum stored by name needs a text column, or its data type name for an enum type.

The completed model feeds the mapper, the self-mapping members, the key statements and the registration, so a
generated property is mapped like a declared one.

## Tests

| Spec story | Tests |
|---|---|
| Write the schema snapshot | `SchemaCommandScenarios.Snapshot_MigratesAThrowawayDatabase_AndRecordsWhichStreamCreatedEachTable` (PostgreSQL and SQLite); `PostgreSqlSchemaCommandTests.Snapshot_RunsCodeAndEfCoreSteps_OnTheThrowawayDatabase`, `Describe_ReadsTypesKeysChecksEnumsAndComments_AndLeavesOutWhatIsNotTheApplicationsSchema`; `SqliteSchemaCommandTests.Describe_ReadsTheRowIdKeysChecksAndComputedColumns`; `SchemaSnapshotTests` (the file, `FindTable`, `CheckValues`) |
| Report the state of a database | `Status_ExitsNonZero_WhilePending_AndWhenTheDatabaseDrifted`, `Status_ExitsNonZero_WhenTheSnapshotIsOlderThanThePlan`; `SchemaSnapshotTests.Compare_*`, `Stale_*` |
| Check records when building | `SqlSchemaSnapshotGeneratorTests`: `AMatchingRecord_HasNoDiagnostic`, `WithoutASnapshot_NothingIsChecked`, `ATableTheSnapshotLacks_IsReported`, `AColumnTheTableLacks_IsReportedOnTheProperty`, `AType_IsCheckedAgainstTheColumn`, `Nullability_IsCheckedAgainstTheColumn`, `AViewsColumns_AreNotCheckedForNullability`, `AKey_MustBeThePrimaryKeyOrAUniqueKey`, `AnEnumStoredByName_IsCheckedAgainstTheValuesTheColumnAllows`, `OnSqlite_TheDeclaredTypesAffinityIsChecked` |
| Know when the snapshot is old | `AStaleSnapshot_WarnsOnce_AndSwitchesTheDriftCheckOff`, `AScriptChangedSinceTheSnapshot_MakesItStale_AndOtherSqlFilesDoNot`, `AScriptWithOnlyAnotherLineEnding_IsNotStale`, `AnUnreadableSnapshot_Warns_AndSwitchesTheDriftCheckOff` |
| Generate a record from the schema | `ARecordFromTheSchema_GetsAPropertyForEveryColumnItDoesNotDeclare`, `…_WithoutASnapshot_Warns_AndKeepsTheBuildGoing`, `…_WithATableTheCurrentSnapshotLacks_OrAColumnItCannotMap_IsAnError`, `…_DeclaresAJsonColumnItself`, `…_OnSqlite_TakesTheRowIdAsAGeneratedKey`, `…_RefusesAPropertyNameThatCollides` |
| Migrate, reset, dump and add a migration | `Reset_RebuildsTheDatabaseInDevelopment_AndRefusesElsewhere`, `Dump_WritesTheBaselineScriptOfOneStream`, `SqliteSchemaCommandTests.Dump_IsAScriptThatBuildsTheStreamsTables`, `Dump_LeavesOutWhatTheStoresStreamsCreate_AndANewDatabaseStartsFromIt` and `Dump_HasWhatTheApplicationPutOnTheTablesOfOtherStreams_AndANewDatabaseStartsFromIt` (PostgreSQL and SQLite), `PostgreSqlDumpFilterTests`, `MigrationAdd_WritesAnEmptyVersionedScript`, `UnknownCommand_ExitsWithTheUsageCode_AndOtherArgumentsAreNotCommands` |
| Move off EnsureCreated | `MigrationAddFromDbContextTests` (the script, written once, the refused `V` and the `B` on a stream with steps, a module's folder, the usage errors; FR-025: the folder of the prefix, another assembly's project, exit code 2 when it is not found, the warnings for an unread `--output` and for no script source; FR-027: a script that covers the snapshot's stream, one that lacks tables and a view refused, written with `--partial`, a table excluded from migrations, the line without a snapshot); `MigrationAddTests` (FR-025 for an empty script: the host's `Migrations/`, another assembly's project, exit code 2, the unread `--output`, a module's stream and an unknown one); `PostgreSqlSchemaCommandTests.MigrationAddFromDbContext_MigratesAFreshDatabaseToTheSchemaEnsureCreatedMakes_AndBaselineAdoptsOne` (the schema compared with `SchemaDrift.Compare` both ways and `pg_indexes`, then `db baseline` on the database `EnsureCreated` made) |
| Compare an EF Core model with the snapshot | `EntityFrameworkSchemaDriftTests` (an agreeing context, a renamed column, nullability, type, a unique key the database lacks, a table one side knows, a quoted PascalCase table in a schema, another provider, the store types, SQLite's case-insensitive names against a real database, `db status` and `db snapshot` on SQLite with a drifted second context, the line of the context that matches, the snapshot's tables no model maps beside the compared ones and the note `db status` prints for the SQL tier's table); `PostgreSqlSchemaCommandTests.SnapshotAndStatus_CompareEveryEfModelWithTheSnapshot_InTheCatalogsTypesAndSpelling` (the models against the catalog's own description, the drifted context failing `db status`; FR-027: a baseline script of one context refused against the snapshot `db snapshot` wrote, naming the other context's table) |
| Check a live database in a test | `samples/EdgeTelemetry`: `TelemetryApiTests` compares the database the host migrated with the committed snapshot through `SchemaDrift.CheckAsync` |

The PostgreSQL command tests run `pg_dump` inside the test container (`--tool "docker exec … pg_dump"`), so the
client's version always matches the server's. `MigrationPlanEntityFrameworkTests.Migrate_RunsTheEfStepsOfAContextOnTheSqlSession`
is the regression test of the asynchronous scope in EF Core discovery.

## Decisions taken while building

- A record from the schema without a snapshot is a warning (`ELSQL030`), not an error: the first `db snapshot` of a
  new application needs the build.
- An enum stored by name over a PostgreSQL enum type needs `[SqlColumn(TypeName = "…")]`: without it the generated
  statements bind text, which PostgreSQL does not cast to an enum type. The drift check says so as `ELSQL023`.
- `jsonb` and PostgreSQL enum types are not generated: the CLR type of a JSON document and the enum that matches the
  labels are the developer's. `ELSQL029` names the column.
- A table's stream is the first stream after which the table exists; a table a later stream alters stays the first
  stream's.
- The snapshot's step checksums are the plan's own (`MigrationStepInfo.Checksum`), so the generator's checksum of a
  script follows the plan's normalisation (no byte order mark, LF).

## Relies on

- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md), [ADR-0081](../docs/decisions/0081-one-migration-plan.md),
  [ADR-0139](../docs/decisions/0139-a-new-database-starts-from-a-baseline-script.md),
  [ADR-0143](../docs/decisions/0143-module-migration-streams.md),
  [ADR-0144](../docs/decisions/0144-mapped-types-are-generated-conversions.md),
  [ADR-0006](../docs/decisions/0006-incremental-source-generator-conventions.md).
- Creates [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md).
