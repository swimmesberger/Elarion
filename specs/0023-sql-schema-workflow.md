---
type: Specification
title: "Spec 0023: the schema snapshot, the drift check, records from the schema and the database commands"
description: "What a developer on the SQL tier gets for the schema: one committed file that describes the schema the migration plan produces, a build that checks every SQL record against it, records whose properties are written from it, a check of a live database against it, and the commands that migrate, report, snapshot, dump, reset and add a migration from inside the application."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Spec 0023: the schema snapshot, the drift check, records from the schema and the database commands

This spec changes the SQL tier and the migration plan described on the published
[SQL mapping](../docs/capabilities/sql-mapping.mdx) and [Migrations](../docs/capabilities/migrations.mdx) pages,
which are the baseline: today a table is described in a migration script and again in a `[SqlRecord]`, nothing
compares the two until a query fails, and the plan has no command line. It is step 3 of
[The SQL tier as the main path](../docs/sql-tier.md), section 4, and covers its gaps 2.3 (items 1, 2, 4 and 5) and
2.6 (the commands). The baseline script of 2.6 is [spec 0012](0012-baseline-scripts.md); `db dump` writes it. Why
the design is what it is, and what was rejected, is in
[ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md).

## Intent

A developer writes a migration script, runs `dotnet run -- db snapshot`, and commits the script with the schema
snapshot it changed. From then on the build knows the schema: a `[SqlRecord]` whose column, type, nullability, key
or enum names do not match its table is a compile error, and a record declared with `FromSchema = true` gets its
properties written from the table. The snapshot describes what the whole migration plan produces, its code steps,
EF Core steps and module streams included, because the application itself writes it. The same application answers
`db status` in a pipeline with a non-zero exit code when a step is pending, the snapshot is older than the scripts or
the database differs from it, and gives the everyday commands of Rails and Laravel: migrate, reset a development
database, dump a baseline script and add a migration.

## User scenarios

### Write the schema snapshot (P1)

The application registers a provider (`AddElarionPostgreSql` or `AddElarionSqlite`), the migration plan, and calls
`builder.RunElarionCommandAsync(args)` before it builds.

- Given a plan with scripts in the application's stream and a module stream, when the developer runs
  `db snapshot`, then `elarion-sql-schema.json` is written to the content root with every table, its columns, keys
  and the stream that created it, and every step of every stream.
- Given a configured database, when `db snapshot` runs, then the configured database is unchanged and no throwaway
  database is left behind.
- Given a plan with a code step and an EF Core step that create tables, when `db snapshot` runs on PostgreSQL, then
  the snapshot has their tables.
- Given a PostgreSQL schema with enum types, domains, identity and serial columns, arrays, `CHECK … IN` constraints,
  unique indexes, a view, a partitioned table and comments, when it is described, then the snapshot holds each with
  its type, its values and its comment, and leaves out partitions, history tables and the objects of extensions.
- Given a SQLite schema with an `INTEGER PRIMARY KEY`, `CHECK` constraints and computed columns, when it is
  described, then the row id is an identity key and the computed columns are marked computed.

### Report the state of a database (P1)

- Given a step that is not applied, when the developer runs `db status`, then it lists the step and exits with 1.
- Given a migrated database that matches the snapshot, when `db status` runs, then it exits with 0.
- Given a migrated database with a column the snapshot does not have, when `db status` runs, then it names the
  difference and exits with 1.
- Given a script added after the snapshot was written, when `db status` runs, then it names the script, says to run
  `db snapshot`, and exits with 1.

### Check records against the snapshot when building (P1)

- Given a record that matches its table, when the project builds, then there is no diagnostic.
- Given no snapshot in the project, when it builds, then no record is checked.
- Given a record that names a table the snapshot does not have, when it builds, then `ELSQL021` names the table.
- Given a property whose column the table does not have, when it builds, then `ELSQL022` is reported on the property.
- Given a property whose type the column does not hold, when it builds, then `ELSQL023` names both types.
- Given a non-null property over a nullable column, or a nullable property over a `NOT NULL` column the database does
  not fill, when it builds, then `ELSQL024` says which; a record over a view is not checked for nullability.
- Given a key that is neither the primary key nor a unique key of the table, when it builds, then `ELSQL025` names
  the key.
- Given an enum stored by name whose names differ from the values the column's `CHECK` allows or from the labels of
  its PostgreSQL enum type, when it builds, then `ELSQL026` names the names the column refuses and the values the
  enum cannot read.
- Given a project on SQLite, when it builds, then a property's type is checked against the affinity of the declared
  column type.

### Know when the snapshot is old (P1)

- Given a migration script added or changed since the snapshot was written, when the project builds, then the
  warning `ELSQL027` is reported once and no record is checked.
- Given another `.sql` file embedded in the project that is not named like a migration script, when it builds, then
  the snapshot is not stale.
- Given a script whose content differs from the recorded one only in line endings or a byte order mark, when it
  builds, then the snapshot is not stale.
- Given a snapshot that cannot be read, such as one with merge conflict markers, when the project builds, then the
  warning `ELSQL028` is reported and no record is checked.

### Generate a record from the schema (P1)

- Given `[SqlRecord("devices", FromSchema = true)] public sealed partial record Device;`, when it builds, then the
  record has one `init` property per column, named in PascalCase, with the column's comment as its documentation,
  `required` when the column is non-null and the database does not fill it; the primary key is the key, identity
  and computed columns are generated, and an integer `version` column is the version.
- Given the record declares a property for one column and leaves another out with `Omit`, when it builds, then
  neither column gets a generated property, and the declared one is checked against its column.
- Given a `jsonb` column, when it builds, then `ELSQL029` says to declare the property; given the record declares
  it as `[SqlJson]`, the record builds.
- Given a table the current snapshot does not have, when it builds, then `ELSQL021` is reported.
- Given no snapshot yet, when it builds, then the warning `ELSQL030` is reported and the build succeeds, so that
  `db snapshot` can run.
- Given a column whose property name collides with a member of the record, when it builds, then `ELSQL029` says to
  declare the property under another name.
- Given a SQLite table with an `INTEGER PRIMARY KEY`, when the record is generated, then the key is generated by
  the database.

### Migrate, reset, dump and add a migration (P2)

- Given pending steps, when the developer runs `db migrate`, then every step is applied and listed.
- Given the Development environment, when the developer runs `db reset`, then the configured database is dropped,
  created and migrated; in any other environment it refuses with exit code 1 unless `--force` is given.
- Given a migrated plan, when the developer runs `db dump`, then a baseline script `B{newest version}__baseline.sql`
  of the application's stream (or of `--stream`) is written to `Migrations`, and running it on an empty database
  creates the stream's tables.
- Given `migration add AddStatusToOrders`, when it runs, then `Migrations/V{yyyyMMddHHmmss}__add_status_to_orders.sql`
  is written with the time in UTC.
- Given an unknown command, when it runs, then the usage is printed and the exit code is 2; given arguments that do
  not start with `db` or `migration`, the application starts as usual.

### Move off EnsureCreated (P2)

- Given an application that registers an EF Core context, when the developer runs
  `migration add create_schema --from-dbcontext <context>`, then `Migrations/V{yyyyMMddHHmmss}__create_schema.sql` holds
  the context's create script, written without opening a connection, and running it through the plan on an empty
  database gives the tables, columns, keys and indexes `EnsureCreated` gives.
- Given that script written, when the developer runs the command again, then it refuses with exit code 1 and writes
  nothing.
- Given a stream with versioned steps, when the developer runs the command for it, then it refuses with exit code 1
  and names `--kind B`; with `--kind B` it writes `B{yyyyMMddHHmmss}__{name}.sql`.
- Given `--stream <name>` of a stream embedded from the application's project, when the command runs, then the script
  is written to the `Migrations` folder under the stream's namespace.
- Given an application's stream that reads its scripts with `AddScripts(assembly, prefix)` from another project of the
  source tree, when the command runs without `--output`, then the script is written to the folder of that project the
  prefix names, and the output names the full path.
- Given such a stream whose project the command cannot find, when it runs without `--output`, then it refuses with exit
  code 2, names the project file it looked for and says to pass `--output`, and writes nothing.
- Given an `--output` folder whose scripts the stream does not read, or no script source at all, when the command
  runs, then it writes the script and prints a warning that names what the stream reads and what to change.
- Given a schema snapshot that records tables or views for the stream the create script does not create (tables moved
  to the SQL tier, which the context no longer maps or excludes from its migrations), when the command runs, then it
  refuses with exit code 2, names each of them and `--partial`, and writes nothing; with `--partial` it writes the
  script and prints a warning that names them.
- Given a create script that creates every table and view the snapshot records for the stream, when the command runs,
  then it prints nothing about the snapshot; given no snapshot, it writes the script and prints one line saying the
  script was not checked against one.
- Given a database `EnsureCreated` made and the plan with the create script, when the developer runs `db migrate`, then
  it fails with exit code 1; after `db baseline <version>`, `db migrate` applies nothing; `db baseline` again refuses
  with exit code 1.

### Compare an EF Core model with the snapshot (P2)

- Given an EF Core context whose tables the plan creates, and a current snapshot that agrees with its model, when
  `db status` runs, then it prints no `model` line for it but one line saying it matches the snapshot, with the number
  of tables compared, and exits with 0 when nothing else is wrong; `db snapshot` prints the same line.
- Given a context whose model maps a column the snapshot does not have, misses one it has, spells one otherwise on
  PostgreSQL, or differs in type, nullability, primary key or a unique key it declares, when `db status` runs, then it
  prints a `model` line for each and exits with 1; `db snapshot` prints the same lines against the snapshot it wrote
  and exits with 0.
- Given a table only the model or only the snapshot describes, when `db status` runs, then it is not a difference; a
  model table the snapshot lacks is a `note`, and so, in one `note` after the contexts, are the snapshot's tables no
  context maps in the stream and schema of a compared table; views, other streams' tables and other schemas' tables
  are not named.
- Given a PascalCase table in a PascalCase schema, as EF Core creates it on Npgsql, when it is compared, then it matches
  the snapshot's table of the same spelling, and a snapshot that spells it in lower case is a difference.

### Check a live database in a test (P2)

- Given the application's services after startup migrated the database, when a test calls
  `SchemaDrift.CheckAsync(services, snapshot)`, then it returns no difference, and returns each difference when the
  snapshot describes another schema.

## Requirements

- **FR-001**: `RunElarionCommandAsync` MUST run a command when the arguments start with `db` or `migration`, and MUST
  return `null` for any other arguments.
- **FR-002**: A command MUST exit with 0 when it is done, 1 when it found something to act on or failed, and 2 for a
  usage error.
- **FR-003**: `db snapshot` MUST run the whole migration plan, code steps, EF Core steps and every stream included,
  on a throwaway database, MUST NOT change the configured database, and MUST remove the throwaway database.
- **FR-004**: The snapshot MUST record every stream with its steps (kind, version, name, checksum), every table and
  view with its columns, types, nullability, identity and computed columns, comments and `CHECK … IN` values, its
  primary key and unique keys, the stream that created it, and every PostgreSQL enum type with its labels.
- **FR-005**: The snapshot MUST leave out history tables, `__EFMigrationsHistory`, system objects, partitions and
  the objects of PostgreSQL extensions.
- **FR-006**: The snapshot file MUST be written in a stable order with LF line endings, so that the same schema
  writes the same bytes.
- **FR-007**: `db status` MUST exit with 1 when a step is pending or invalid, when the snapshot does not record a
  planned step with its checksum, or when the configured database differs from the snapshot.
- **FR-008**: The build MUST report `ELSQL021` to `ELSQL026` for every record whose table, column, type,
  nullability, key or enum names do not match the snapshot, as errors.
- **FR-009**: The build MUST NOT check records when the project has no snapshot, and MUST check nothing but report
  the warning `ELSQL027` once when an embedded migration script is not recorded in the snapshot with its checksum.
- **FR-010**: Line endings and a byte order mark MUST NOT change a script's checksum.
- **FR-011**: An unreadable snapshot MUST be the warning `ELSQL028`, and no record is checked.
- **FR-012**: `ELSQL027`, `ELSQL028` and `ELSQL030` MUST stay warnings when warnings are treated as errors.
- **FR-013**: A partial record with `FromSchema = true` MUST get one property per column it neither declares nor
  leaves out with `Omit`, and its key, generated columns and version MUST be taken from the table unless it declares
  them.
- **FR-014**: A column a record from the schema cannot map or name MUST be the build error `ELSQL029`.
- **FR-015**: A record from the schema without a snapshot, or with a stale snapshot that lacks its table, MUST be
  the warning `ELSQL030`, and the project MUST build.
- **FR-016**: `db reset` MUST refuse outside the Development environment unless `--force` is given.
- **FR-017**: `db dump` MUST write a baseline script of one stream, named after the stream's newest version, that
  creates everything the stream's steps create on an empty database. The script MUST hold no table, view, function,
  sequence, type or schema that another stream created, because the streams of modules and stores run before the
  application's on a new database. It MUST hold the indexes, triggers, columns and constraints that the stream put on a
  table of another stream, and none that a later stream put on its own tables.
- **FR-018**: `migration add <name>` MUST write an empty script named `V{UTC timestamp}__{snake_case name}.sql` and
  MUST NOT overwrite an existing file.
- **FR-019**: `SchemaDrift.CheckAsync` MUST compare a live database with a snapshot by the same rules as `db status`.
- **FR-020**: The snapshot, the drift check and records from the schema MUST work on PostgreSQL and SQLite.
- **FR-021**: Nothing of this spec MAY use reflection at run time.
- **FR-022**: `migration add <name> --from-dbcontext <context>` MUST write the create script of the registered EF Core
  context of that simple or full name (`Database.GenerateCreateScript()`) as `V{UTC timestamp}__{snake_case name}.sql`
  of the application's stream, or of `--stream`, without opening a connection; `--kind B` MUST write it as
  `B{UTC timestamp}__{snake_case name}.sql` (ADR-0188).
- **FR-023**: That command MUST refuse, with exit code 1 and without writing, when the folder holds a script of that
  description, when the stream has versioned steps and the kind is `V`, and when no generator of create scripts is
  registered; and with exit code 2 for an unknown context, an unknown stream or another kind.
- **FR-024**: `db baseline <version> [--stream <name>]` MUST record the stream as at that version on each database it
  acts on, so its steps at or below it never run there, and MUST refuse with exit code 1 when the stream's history is
  not empty.
- **FR-025**: Without `--output`, `migration add`, with or without `--from-dbcontext`, MUST write into the folder the
  stream (the application's, or `--stream`) reads its embedded scripts from (the folder an `AddScripts` prefix names in
  the project of its assembly, the `Migrations` folder under a module's namespace), MUST exit with 2 naming `--output`
  when it cannot find that folder, MUST print the full path it wrote, and MUST print a warning when no script source of
  the stream covers the written file.
- **FR-026**: `db status` MUST compare every EF Core context the application registers with a current snapshot, for
  each table both describe (columns by real spelling, the type without modifiers, nullability, primary key, the unique
  keys the model declares), print each difference and exit with 1 on one, and print for a context without a
  difference one line saying it matches the snapshot, with the number of tables compared; `db snapshot` MUST print the same
  differences against the snapshot it wrote and still exit with 0; a table only one side describes MUST NOT be a
  difference, and MUST be named in a `note` when the model maps it, or when no context maps it and it is a table of
  the stream and schema of a compared table; `EntityFrameworkSchemaDrift.Compare` MUST compare a context by the same rules (ADR-0192).
- **FR-027**: When a schema snapshot exists (the content root's, or `--snapshot <file>`) and records the stream,
  `migration add <name> --from-dbcontext <context>` MUST compare the tables the create script creates with the tables
  and views the snapshot records for that stream, and when the script lacks any MUST refuse with exit code 2, naming
  each and `--partial`, without writing; with `--partial` it MUST write the script and print a `warning:` line naming
  them. Without a snapshot, or with one that does not record the stream, it MUST write the script and print one line
  saying it was not checked (ADR-0188).

## Success criteria

- **SC-001**: Every scenario above has a passing test: the commands against a PostgreSQL container and against
  SQLite, the build diagnostics against snapshots, and a sample that uses a record from the schema and checks its
  database against its committed snapshot.
- **SC-002**: A developer adds a column to a table and uses it in a record with one script, one command and one
  build, and a pipeline stops on a script committed without its snapshot.

## Out of scope

- `db seed` and development data; they belong with the test support of step 4.
- A migration drafted from `column:type` arguments, and any migration drafted from a record.
- Described queries (section 2.3, item 3); they are step 9.
- Writing the snapshot from the build itself.
- Foreign keys, indexes that are not unique, triggers and functions in the snapshot; the dump of `db dump` carries
  them.

## Decisions

- [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md): the
  commands live in the application; the snapshot is written from a throwaway database by the whole plan; a stale
  snapshot is a warning in the build and a failure of `db status`; records from the schema are opt-in and partial.
- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md): the planned snapshot and drift check, and no reflection.
- [ADR-0139](../docs/decisions/0139-a-new-database-starts-from-a-baseline-script.md): the baseline script
  `db dump` writes.
- [ADR-0143](../docs/decisions/0143-module-migration-streams.md): the streams the snapshot records.
- [ADR-0188](../docs/decisions/0188-a-schema-ensurecreated-made-starts-a-stream-from-its-create-script.md): the create
  script of an EF Core context, a versioned script by default, and `db baseline`.
- [ADR-0192](../docs/decisions/0192-db-status-compares-every-ef-core-model-with-the-schema-snapshot.md): `db status`
  compares every registered EF Core model with the snapshot; a table only one side knows is a note.
