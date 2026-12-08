---
type: Plan
title: "Plan 0040: writes and rows of the SQL tier"
description: "How spec 0040 is built: the unique constraints in the snapshot and the guarded writes in Elarion.Sql, the generated COPY writer, the many-rows statements over unnest arrays, and the row records written from a described statement, with the tests of each."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T12:00:00Z }
status: stable
---
# Plan 0040: writes and rows of the SQL tier

How [spec 0040](0040-sql-tier-writes-and-rows.md) is built, one commit per part. The decisions and their rejected
alternatives are in ADR-0173 to ADR-0176.

## State

- Unique constraints as declared errors (FR-001 to FR-007): built.
- Binary COPY (FR-008 to FR-010): built.
- Many rows by key (FR-011 to FR-013): built.
- Row records from a described statement (FR-014 to FR-017): built.

## Unique constraints as declared errors (FR-001 to FR-007)

| Project | Change |
|---|---|
| `src/Elarion.Migrations` | `SchemaTable.UniqueConstraints` of `SchemaUniqueConstraint` (name, columns, primary, partial), written as `uniqueConstraints` only when there is one |
| `src/Elarion.Sql.PostgreSql` | The describe reads every unique index from `pg_index`, named by its constraint when it backs one; an index over an expression has no columns |
| `src/Elarion.Sql.Sqlite` | The describe lists every unique index of `PRAGMA index_list`, the primary key's and partial ones included; a rowid key has no index |
| `src/Elarion.Sql` | `SqlUniqueAttribute`, `SqlInsertOrGet<T>`, `SqlKeyStatements.InsertOrGetAsync`, and `SqlUniqueStatements`: the guard that sends `SAVEPOINT; statement; RELEASE` in one round trip on PostgreSQL in a transaction, matches the violation (`23505` and `ConstraintName` on PostgreSQL; the `UNIQUE constraint failed` message on SQLite, by index name or by comparing the table and columns with `pragma_index_info`), and rolls back to the savepoint |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Unique.cs`: reads `[SqlUnique]`, builds the error's factory from the row (the widest constructor whose parameters match properties by name and type, and the required members), `ELSQL060` to `ELSQL062`; the mapper gets `UniqueConstraintNames` and the `InsertOrGet` text; the key statements of a record with a mapping answer the union, and `{Type}SqlUniqueStatements.InsertAsync` beats the generic one by overload resolution |
| `tests/Elarion.Tests` | `Generators/SqlWritesGeneratorTests.cs`; `Sql/SqlWritesTests.cs` with `SqliteWritesTests` and `PostgreSqlWritesTests`; the snapshot JSON and both describe tests |

The generated `InsertAsync(this ISqlStatementSession, Row, CancellationToken)` and the generic
`InsertAsync<T>(this ISqlStatementSession, T, CancellationToken)` are both applicable; C# prefers the non-generic one
when both are found in the same scope, and finds the generated one first when the caller's namespace contains the
record's. The record's namespace imported in a narrower scope than `Elarion.Sql` keeps the generic one; the result
type then differs, so the mistake does not compile silently.

## Binary COPY (FR-008 to FR-010)

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlCopyIn<T>` (an abstract writer over `DbConnection`: `CanCopy`, `CopyAsync`), `ISqlRecord<T>.CopyIn` as a static virtual that is `null` by default, and `CopyInAsync` on `SqlSessionExtensions`: the writer when it can copy on the connection, opening a closed one; `InsertManyAsync`'s path otherwise |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Copy.cs`: under the Npgsql provider the mapper gets the `CopyIn` text, a nested `CopyWriter` and `CopyRowsAsync`, one typed `WriteAsync` per column that is not `[SqlGenerated]` with the provider value the parameter binds (null checks for nullable values and flattened groups); `ColumnModel.SnapshotType` carries the column's type from a PostgreSQL snapshot when the parameter declares none |
| `tests/Elarion.Tests` | `Generators/SqlWritesGeneratorTests.cs` (the text, the snapshot type, the Portable provider without a writer); `Sql/SqlWritesTests.cs` (generated columns, the unit of work, a violation fails the copy); `Sql/SqlMappedTypesTests.cs` and the PostgreSQL class (every mapped type, arrays, ranges, an enum type, nulls) |
| `tests/Elarion.Benchmarks` | `SqlMapping/PostgreSqlSqlCopyInBenchmarks.cs`: `InsertManyAsync`, `CopyInAsync` and a hand-written importer, 1k and 10k rows |

## Many rows by key (FR-011 to FR-013)

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `StaleRowsData { Changed, Missing }`, registered in `ElarionFrameworkJsonContext` |
| `src/Elarion.Sql` | `SqlManyRows<T>` (the one statement over arrays, or none, and the one-row text) and `SqlManyStatements`: the delete and partial update over a `SqlKeysStatement` with a `DELETE`/`UPDATE … SET` head, the overwrite, and the versioned update behind a savepoint (or a transaction of its own) that rolls back and classifies the stale rows with the rows-by-keys load |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Many.cs`: the delete and update-by-keys texts as `RowsByKeys` instances (its constructor now takes the texts), `PartialUpdateIncrement`, `UpdateManyRows` (`UPDATE … FROM unnest(…) AS elarion_v(p0, …)`) and `BindManyRows` under the Npgsql provider for a record without an array column, and `{Type}SqlManyStatements` |
| `tests/Elarion.Tests` | `Sql/SqlWritesTests.cs` (counts, versions, stale positions in a unit of work, a key given twice, composite keys) and `Sql/SqlMappedTypesTests.cs` (every mapped type through the arrays; the row-by-row path of a record with array columns on PostgreSQL) |

## Row records from a described statement (FR-014 to FR-017)

| Project | Change |
|---|---|
| `src/Elarion.Sql.PostgreSql` | `DescribeStatementsAsync` plans each described statement with `EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)`; `OuterJoinColumns` walks the plan, collects the aliases under the nullable input of each `Left`, `Right` and `Full` join, and marks the root output positions that read `alias.column` of one; such a column is recorded with `Nullable = true` (ADR-0176); the text goes to the session function `pg_temp.elarion_plan` as a value, its `@pN` written as `$N+1` by `Positional`, so the parameters stay unbound |
| `src/Elarion.Sql` | `SqlRecordAttribute.FromStatement`; `ELSQL064` joins the warnings `Elarion.Sql.targets` keeps out of `TreatWarningsAsErrors` |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Rows.cs`: `ReadRowStatement` reads the named member's `new SqlStatement($"…")` into statement parts when the record's model is read; `ResolveRowStatements` builds each text against every record as declared (the `SqlRowStatements` node), and the catalog registers it with the call sites' texts; `CompleteFromStatement` takes the record's description and writes a column and a property per result column it does not declare, with the `FromSchema` type mapping and nullable unless the description says `false`, then checks the declared ones with `CheckResult`; `ELSQL063` and `ELSQL064` |
| `tests/Elarion.Tests` | `Migrations/PostgreSqlOuterJoinNullabilityTests.cs` over plan shapes of PostgreSQL 18 and the placeholders; `Migrations/PostgreSqlSchemaCommandTests.cs` (a left join with parameters, and end to end with `Migrations/RowRecordGeneration.cs`: the generator registers a row record's statement, `db snapshot` describes it, the generator writes its properties); `Generators/SqlRowStatementGeneratorTests.cs` (the registered text, the generated properties compiled with code that reads them, a declared property replacing and checked, each reason to wait, a refused statement, each invalid `FromStatement`, a column it cannot map or name, the cached pipeline) |
