---
type: Plan
title: "Plan 0032: described queries, column tokens and SqlOrderBy on the SQL tier"
description: "How spec 0032 is built: the column token, SqlOrderBy and the statement registry in Elarion.Sql, the statements in the schema snapshot and db snapshot in Elarion.Migrations, the description on PostgreSQL, the generator's reading of fixed-text statements and its checks, the Verbatim analyzer, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T20:00:00Z }
status: stable
---
# Plan 0032: described queries, column tokens and SqlOrderBy on the SQL tier

How [spec 0032](0032-sql-described-queries.md) is built. The decision and its rejected alternatives are in
[ADR-0159](../docs/decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md).

## State

Built on 2026-12-07. Every FR is built. The EdgeTelemetry sample's snapshot describes its four fixed-text statements;
no sample sorts by a request's column, so no sample uses `SqlOrderBy`.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlColumn<TRecord>` (the token, `Qualified`, the internal `ISqlColumnText`), `SqlOrderBy` and `SqlOrderTerm`, `SqlDescribedStatements` (the registry the generated module initializer fills). `SqlInterpolatedStringHandler` gains `AppendFormatted(SqlOrderBy?)`, `AppendFormatted<TRecord>(SqlColumn<TRecord>)` and both in its `object` switch. `buildTransitive/Elarion.Sql.targets` adds `ELSQL041` to `WarningsNotAsErrors` |
| `src/Elarion.Migrations` | `SchemaSnapshot.Statements` with `SchemaStatement`, `SchemaStatementColumn`, `SchemaStatementError`, written and read by `SchemaSnapshotJson` only when present. `IMigrationDatabaseTools.DescribeStatementsAsync` (default `null`), `ISchemaStatementSource`. `ElarionCommands`: `db snapshot` describes after describing the schema and prints what was refused; `db status` adds the statements the snapshot lacks to its stale messages |
| `src/Elarion.Sql.PostgreSql` | `PostgreSqlMigrationDatabaseTools.Statements.cs` (the description); `AddElarionPostgreSql` registers `ISchemaStatementSource` over the registry with `TryAdd` |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Statements.cs` (`ELSQL037` to `ELSQL041`, the sites, the texts, the checks, the module initializer); the snapshot input is read once and split into the schema and the statements; `EmitSelfMapping` writes `SqlColumns`; `SqlColumns` joins the reserved member names. `SqlVerbatimAnalyzer.cs` (`ELSQL042`) |
| `src/Elarion.Messaging.Outbox` | The claimed-column list spliced through `Verbatim` gets a justified suppression |
| `tests/Elarion.Tests` | `Generators/SqlDescribedStatementsGeneratorTests.cs`, `Analyzers/SqlVerbatimAnalyzerTests.cs`, `Sql/SqlOrderByTests.cs`; `Migrations/SchemaSnapshotTests.cs` (the JSON and `Undescribed`); `Migrations/PostgreSqlSchemaCommandTests.cs` (the description and `db status`, Docker-gated) |
| `samples/EdgeTelemetry` | The snapshot written again with its statements |

## Reading a fixed-text statement

The generator sees the compilation without its own output, so `Order.Select`, `Order.Table` and
`Order.SqlColumns.X` do not bind, and a call `QueryAsync<Order>(…)` fails overload resolution on the
`T : ISqlRecord<T>` constraint. A site is therefore found by syntax (an invocation whose name is one of the query and
execute methods) and confirmed by the candidate symbols: every candidate is a method of `SqlSessionExtensions`,
`SqlDbConnectionExtensions` or `SqlWriteExtensions`, and the argument that maps to the handler parameter (by position or
name) is an interpolated string. The record read is the type argument written in the call when no candidate takes a
row mapper, and only when that type carries `[SqlRecord]`.

The interpolation's operation tree gives the parts: literal text, and one `AppendFormatted` per hole. A hole whose call
did not bind (an unbound `Order.Select`) is read from its syntax: `X.Select`, `X.Table`, `X.SqlColumns.Y` and
`X.SqlColumns.Y.Qualified` for a record `X` of this project resolve to the record's model when the text is built; a
record of a referenced assembly is resolved through the constants of its generated mapper. Any other hole is a value
(a parameter), a collection (an expansion), `SqlArray` (a parameter), a `SqlStatement` read from `Verbatim` of a
constant or `SqlStatement.Empty`, or it makes the statement dynamic. String concatenation of interpolations is read
part by part.

The text is then built as the handler renders it: literals as written, each parameter as `@pN`, an expansion as
`(@pN)` (one item), a record's `Select` and `Table` from its model, a token as its column. Each site's resolution is one
pipeline step over the site, the sorted record models and the snapshot input, so an edit elsewhere leaves a site's
cached result in place (`SqlStatementSites`, `SqlStatementsChecked`).

## The registry and the command

Only a project with a readable snapshot whose provider is not SQLite emits `ElarionSqlStatements.g.cs`: an internal
class with a `[ModuleInitializer]` that calls `SqlDescribedStatements.Register(texts)`. A framework store in a
referenced assembly has no snapshot and registers nothing, so its statements do not enter the application's
snapshot. The command reads `ISchemaStatementSource.Statements`, which on PostgreSQL is the registry; a test replaces
it.

## The description on PostgreSQL

One connection on the throwaway database. Per statement: `NpgsqlCommandBuilder.DeriveParameters` (one Parse and
Describe; Npgsql has no asynchronous form), then a second command with the same parameter names, untyped and `NULL`,
read with `CommandBehavior.SchemaOnly` and `GetColumnSchemaAsync` for the type OID, table OID and attribute number of
each column. The second command does not reuse the derived parameters, because the slim data source cannot write an
array-typed derived parameter. A `PostgresException` becomes the statement's error. Two queries over `pg_catalog`
resolve the type OIDs (a domain to its base type) and the table columns (schema-qualified name, `attnotnull`); the
nullability is recorded only for an ordinary, partitioned or foreign table, because a view's column carries none.

## The checks

`ELSQL037` for a recorded error. For a site with a record, every mapped column of the record is looked up in the
result by name (case-insensitive, as the mapper resolves ordinals): missing is `ELSQL038`; a type the drift check's
compatibility table does not accept is `ELSQL039`; a non-null property over a column whose origin is nullable is
`ELSQL040`. A site whose text the snapshot lacks is `ELSQL041`. All are reported at the site's location only with a
current snapshot that holds the `statements` key, and only on PostgreSQL.

## Tests

- `SqlDescribedStatementsGeneratorTests`: the registered texts for each kind of hole, composed statements not
  registered, no registry without a snapshot or on SQLite, each diagnostic, no record check for a write or a mapper
  read, no check with a stale snapshot, tokens with `SqlOrderBy` and `SqlWhere` compile, `ELSQL011` for `SqlColumns`,
  and the cache of the steps across an unrelated edit.
- `SqlVerbatimAnalyzerTests`: a value and a hand-made token reported, constants not, a justified suppression allowing
  its scope.
- `SqlOrderByTests`: token names, rendering in a statement, the order's rendering and immutability, composition with
  `SqlWhere` and bound values, `null`, and a sorted query on SQLite.
- `SchemaSnapshotTests`: the JSON round trip with and without statements, and the undescribed statements `db status`
  names.
- `PostgreSqlSchemaCommandTests` (Docker-gated): `db snapshot` describes types, origins, nullability, a computed
  column, an array parameter, a join, and two refusals; an application without statements gets an empty list;
  `db status` fails on a statement the snapshot lacks.

## Relies on and creates

Relies on ADR-0150 (the snapshot, `db snapshot`), ADR-0058 (no query DSL) and ADR-0006 (generator conventions).
Creates ADR-0159.

## Null orders and the reverse (FR-020 to FR-023)

`SqlNullOrder` and the optional argument on every `SqlOrderBy` method that adds a column; `SqlOrderTerm` gains `Nulls`
with a default, so existing positional constructions keep compiling. One internal `SqlOrderBy.AppendTerm` renders a
term, used by `ToSql` and by the session's paging order. `Reversed()` maps each term through `SqlOrderTerm.Reversed()`.
The rendering is unit-tested in `SqlOrderByTests`; the placement of NULLs and the exact reverse run on both databases in
the shared `SqlPagingTests` over the nullable `note` column. The paging calls as described calls (FR-020) are planned in
[plan 0031](0031-sql-pagination.plan.md). Recorded in
[ADR-0168](../docs/decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md).
