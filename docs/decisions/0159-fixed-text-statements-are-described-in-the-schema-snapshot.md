---
type: Architecture Decision Record
title: "ADR-0159: Fixed-text statements are described in the schema snapshot"
description: "The generator registers every statement whose text the build knows; db snapshot describes them on the same throwaway database and writes the parameter and result column types into elarion-sql-schema.json; the build then fails on a statement the database refuses and on a result column that does not fit the record it reads. A sort order is made of generated column tokens only (SqlOrderBy), and text that is not a compile-time constant spliced through SqlStatement.Verbatim or a hand-made token is a warning that a justified suppression allows."
status: stable
---
# ADR-0159: Fixed-text statements are described in the schema snapshot

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Related: [ADR-0168](0168-described-pages-and-null-orders-on-the-sql-tier.md) (amends this one: the paging calls
  are described calls; `SqlOrderBy` gains null orders and its reverse), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot and
  `db snapshot` this extends), [ADR-0058](0058-aot-sql-row-mapping.md) (the SQL tier, no query DSL),
  [ADR-0006](0006-incremental-source-generator-conventions.md) (the generator conventions),
  [The SQL tier as the main path](../sql-tier.md) (2.3 item 3, 2.7 and step 9 of section 4),
  [spec 0032](../../specs/0032-sql-described-queries.md)

## Context

The drift check of ADR-0150 compares a record with its table. A hand-written statement is still text: a column
renamed in a migration breaks it when it runs, and a record that reads an aggregate is checked against nothing.
sqlx (`cargo sqlx prepare`), sqlc and Prisma's typed SQL solve this by asking the database to prepare each statement
and recording what it answers: the types of the parameters and of the result columns. All of them stop at statements
whose text is fixed when the program is built, and say so.

On this tier a statement is an interpolated string (`$"{Order.Select} WHERE id = {id}"`), turned into text with `@pN`
placeholders by `SqlInterpolatedStringHandler` at run time. Its text is known at build time when every hole is either a
value (a parameter) or a generated fragment the generator itself wrote. The generator also sees only the compilation
before its own output, so `Order.Select` and the record's query constraint do not bind in what it reads, and it cannot
run a database.

Two smaller gaps sit next to this one (2.7 of the SQL tier page). A sort column taken from a request is spliced today
through `SqlStatement.Verbatim(column)`, which accepts any text. And `Verbatim` is the one place where text that is not
a compile-time constant enters a statement, which nothing reports.

## Decision

**A fixed-text statement is recognised at build time.** It is an interpolated string passed directly to a query or
execute method of the tier (`QueryAsync`, `QueryFirstOrDefaultAsync`, `QuerySingleOrDefaultAsync`,
`QueryUnbufferedAsync`, `ExecuteAsync`, `ExecuteScalarAsync`, on the session and on a connection), whose holes are
literal text, values, collections (described as a list of one), `SqlArray`, a record's `Table`, `Select` and column
tokens (a referenced assembly's read from its mapper's constants), `Verbatim` of a constant, `SqlStatement.Empty`, and
string concatenations of those. A `SqlWhere`, a `SqlOrderBy`, a fragment held in a variable or returned by a method,
and a hole typed `object` or a type parameter make the statement dynamic: it is not described, and the documentation
says so. The generator rebuilds the text exactly as the handler renders it.

**The descriptions live in the schema snapshot.** `elarion-sql-schema.json` gains an optional `statements` array,
format 1 unchanged: per statement its text, the parameter types, the result columns (name, type, and for a column read
straight from a table its table, column and nullability), or the error the database answered. A description holds only
against the schema it was made on, so it is written with that schema, and a stale snapshot switches its check off with
the drift check.

**`db snapshot` writes them.** After it describes the throwaway database it asks the provider to describe the
application's statements on the same database, before dropping it. A statement is parsed and planned, never run. On
PostgreSQL the parameter types come from a Parse and Describe (`DeriveParameters`), the result columns from a
schema-only read, and the names of types and table columns from `pg_catalog`, a domain by its base type, as the
schema snapshot names them. A statement the database refuses is recorded with the SQLSTATE and the message.

**The statement list reaches the command through a module initializer.** For a project with a snapshot whose provider
is not SQLite, the generator emits a module initializer that registers the project's fixed-text statements in
`SqlDescribedStatements`. Two seams carry the rest: `ISchemaStatementSource` (in `Elarion.Migrations`, registered by
`AddElarionPostgreSql` over that registry and replaceable) says what to describe, and
`IMigrationDatabaseTools.DescribeStatementsAsync` says how; its default answers `null`, "this provider describes
nothing", which is what SQLite does.

**The build checks each statement against its description.** With a current snapshot that has a `statements` key:

- a statement the database refused is the error `ELSQL037`, with the SQLSTATE and the message;
- a statement read into a `[SqlRecord]` by the record's own mapper is checked against that record: a mapped column the
  result does not have is `ELSQL038`, a result column whose type does not hold the property's type is `ELSQL039` (the
  type table of the drift check), and a non-null property over a result column read from a nullable table column is
  `ELSQL040`;
- a fixed-text statement the snapshot does not hold is the warning `ELSQL041`, kept a warning under
  `TreatWarningsAsErrors` for the same reason as `ELSQL027`: `db snapshot` needs the build. `db status` fails on it
  instead, as it fails on a stale snapshot.

**Parameter types are recorded, not compared.** PostgreSQL resolves operators across the numeric types, and a value's
declared type is not always the type it binds (an enum by name, a converted type), so a comparison would report what
works.

**A column token names a column from the record's mapping.** The generator writes a nested `SqlColumns` class on every
self-mapping record, one `SqlColumn<TRecord>` per mapped column (`Order.SqlColumns.CreatedAt`), with `.Qualified` for
`orders.created_at`. A token interpolated into a statement splices as the column's name, where a string binds as a
parameter, and a statement built from tokens stays fixed text. The name `SqlColumns` keeps clear of a property a record
may call `Columns` and of the mapper's `Columns` constants; `ELSQL011` now reserves it.

**`SqlOrderBy` accepts column tokens only.** It is immutable and not generic: `SqlOrderBy.Ascending(token)`,
`Descending`, `By(token, descending)` and `ThenAscending`, `ThenDescending`, `ThenBy` for further columns, splicing as
`ORDER BY a ASC, b DESC`, and `null` splices nothing. `Terms` exposes the columns and directions for code built on an
order, such as a keyset page. The handler maps a request's sort value to a token in a `switch`.

**Text that is not a compile-time constant spliced into SQL is the warning `ELSQL042`.** The analyzer reports the
argument of `SqlStatement.Verbatim` and of `new SqlColumn<T>(table, name)` when it is not a constant. A scope that
must splice such text (a schema name from configuration) allows it with
`[SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "…")]` on the member, the type or the assembly. Severity
Warning, enforced under `TreatWarningsAsErrors`, as `ELSQL012` is.

## Rejected alternatives

- **A file of its own for the descriptions** (sqlx's `.sqlx` folder, one file per statement). A description holds only
  against a schema; a second file can drift from the snapshot it was made on, and needs its own staleness rule. One file
  is one diff and one place where the generator reads.
- **A command of its own** (`db describe`). It would need a second throwaway database and a second migration of the
  whole plan, or the developer's database, which holds other branches' steps. `db snapshot` already has the database.
- **The command finds the statements by reading the source.** It would need the compiler in the application and the
  rules of the generator twice. A generated list is the generator's own reading. Its costs, accepted: the first
  `db snapshot` of a project without a snapshot registers nothing, so it needs a second run; a schema change that
  changes the `Select` of a record from the schema can need two runs; and a statement in an assembly that is not loaded
  when the command runs is not described. Statements of referenced assemblies (framework stores) are left out on
  purpose: the list is per project, and only the project with the snapshot registers.
- **Comparing parameter types**, as sqlx does for Rust types. See above: it reports statements that run.
- **Describing statements composed at run time**, by recording the texts a test run produced. No test run sees every
  combination, and a description that covers some of them reads as a guarantee. sqlx, sqlc and Prisma stop at fixed
  text too. A view with a generated record and a test against a real database remain the answer for that case.
- **Diagnostics for a statement in SQLite.** SQLite can prepare a statement, but its column types are affinities and
  its parameters untyped; a check on that is weaker than the drift check already done. Revisable when an application
  needs it.
- **A string sort column validated against a list** (`SqlOrderBy.Of("created_at", allowed)`). The text stays a string
  that can be passed unchecked one call later; a token cannot be made from a request without `ELSQL042`.
- **The mapper's `const string` columns as the tokens.** A `const string` interpolates as a parameter, and a typed token
  is what lets the handler and `SqlOrderBy` tell a column from a value.
- **A generic `SqlOrderBy<TRecord>`.** A join sorts by columns of two records; one non-generic order with tokens of any
  record composes both, and the token's own type keeps the column a column.
- **A custom attribute to allow non-constant text** (in the role of jOOQ's `@Allow.PlainSQL`). The standard
  `SuppressMessage` with a justification does the same, is understood by every tool, scopes the same way, and needs no
  new type in the package.
- **`ELSQL042` as an error.** A justified use exists (a schema or a table name from configuration), and the warning is
  an error under `TreatWarningsAsErrors`, which the repository and the samples use.

## Consequences

- The workflow is unchanged: write the script and the statement, `dotnet run -- db snapshot`, commit both. A new or
  changed statement warns until the snapshot is written again, and `db status` fails in the pipeline.
- A query whose table or column does not exist, and a record read from a result that does not fit it, fail the build,
  on PostgreSQL. Statements composed at run time, statements on SQLite and the outer side of an outer join (a result
  column read from a `NOT NULL` column that the join can fill with NULL) are not checked; the last is a known false
  negative.
- `Elarion.Sql` gains `SqlColumn<TRecord>`, `SqlOrderBy`, `SqlOrderTerm` and `SqlDescribedStatements`; every
  `[SqlRecord]` gains `SqlColumns`; `Elarion.Migrations` gains `ISchemaStatementSource`, `SchemaStatement`,
  `SchemaStatementColumn`, `SchemaStatementError` and the default method `DescribeStatementsAsync`.
- Diagnostics `ELSQL037` to `ELSQL042` are new; `ELSQL035` and `ELSQL036` are left to the related rows of step 6.
- Not decided here: the unread-column counter of the test fixture (2.6 of the SQL tier page), which can now read a
  statement's columns from the snapshot; `NULLS FIRST`/`LAST` and a reversed order on `SqlOrderBy`, decided since in
  [ADR-0168](0168-described-pages-and-null-orders-on-the-sql-tier.md) (`SqlNullOrder`, `Reversed()`), which also adds
  the paging calls of ADR-0158 to the described calls; a record generated from a described statement, as sqlc writes
  one per query.
