---
type: Plan
title: "Plan 0048: reading one value of an interpolated statement"
description: "How spec 0048 is built: a read conversion registered beside the bind conversion in SqlValueConversions and emitted by the SQL generator, one internal reader that reads a column as a record property of the type, the three query methods on the session and connection extensions, ExecuteScalarAsync removed and its callers moved, and the described-statement method list updated."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T21:00:00Z }
status: stable
---
# Plan 0048: reading one value of an interpolated statement

How [spec 0048](0048-sql-query-values.md) is built. The decision is
[ADR-0198](../docs/decisions/0198-an-interpolated-statement-reads-one-value-as-a-record-reads-a-column.md).

## State

Implemented 2026-12-12, not yet merged. Measured against `origin/main`'s `ExecuteScalarAsync<long>` with the same
statement (`PostgreSqlSqlValueBenchmarks`, `SqliteSqlValueBenchmarks`): PostgreSQL 2.09 KB per call against 2.2 KB, at
the same time; SQLite in memory 1.67 KB against 1.63 KB, at the same time. The 40 bytes on SQLite are the data reader
Microsoft.Data.Sqlite opens for the asynchronous read, where `ExecuteScalar` reads on the reader it keeps inside, so
SC-002 holds on PostgreSQL and misses by 40 bytes on SQLite.

## Modules that change

- `src/Elarion.Sql/SqlValueConversions.cs`: `SqlValueConversion<T>` gains `Read` (`Func<DbDataReader, int, T>`).
  `Register<T>` takes the read function as a third argument; a `where T : struct` registration also fills the
  `Nullable<T>` slot, so `QueryValueAsync<OrderId?>` needs no `MakeGenericType`.
- `src/Elarion.Sql.Generators/SqlRecordMapperGenerator.Emit.cs` (the registration, ~line 730): emits the read with the
  expression the mapper uses for a column of the type (`ReadExpression`): `Converter.FromProvider(reader.GetFieldValue
  <TProvider>(i))`, the enum's `FromText` or its number.
- New internal `SqlValueReader`: `EnsureReadable<T>` refuses `object` and an unregistered enum before the command runs;
  a read is `IsDBNull` first, then the registered read or `GetFieldValue<T>`, as the generated mapper reads a column. The
  provider's `InvalidCastException` is wrapped with the column's data type name and `T` (FR-004).
- `src/Elarion.Sql/SqlSessionExtensions.cs`: the three public methods, an interpolated and a `SqlStatement` overload
  each; the internal `SqlDbConnectionExtensions` runs them over `ExecuteReaderAsync(CommandBehavior.SingleResult)`,
  refuses `object` and an enum without storage before the command runs (FR-005), and checks `FieldCount != 1` before
  the first row (FR-006); the `ExecuteScalarAsync<T>` overloads removed.
- `SqlRecordMapperGenerator.Statements.cs`: `ExecuteMethodNames` lists the three names instead of
  `ExecuteScalarAsync` (FR-010).
- Callers moved (SC-003): `SqlPagingExtensions` (the page count), `SqlSettingsStore` (the `object` read →
  `QueryValueOrDefaultAsync<int?>` or the version's type), the PostgreSQL and SQLite migration tools, schema history,
  tenant and role provisioners, blob, WebDav, app password, authorization, client-event and settings stores, the
  samples (Billing, TimeTracking, EdgeTelemetry) and the tests; each picks the method its SQL needs (a `count(*)` →
  `QueryValueAsync<long>`, an optional row → `QueryValueOrDefaultAsync`).

## Tests

- `tests/Elarion.Tests/Sql/`: one test per acceptance scenario, on SQLite in memory and on PostgreSQL through
  Testcontainers (`Category=Integration`): the types (`int`, `long`, `DateOnly`, `Guid`, a converted id, an enum by
  name and by number, `DateTimeOffset`), the shapes (no row, two rows, two columns, NULL), the casts that fail.
- Generator tests: the registration emits a read for a converter and an enum; the cache test.
- `tests/Elarion.Benchmarks`: a value read against `ExecuteScalarAsync<T>`'s former path (SC-002).

## Documentation

- `docs/capabilities/sql-mapping.mdx`: the read-shapes table, the quick start and the `SqlWhere` examples;
  `src/Elarion.Sql/SqlWhere.cs` doc comment.
- `CHANGELOG.md`: Changed, breaking (FR-012).
- `GLOSSARY.md`: the term single value, if it is not already there from spec 0047.
