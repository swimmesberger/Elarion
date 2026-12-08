---
type: Plan
title: "Plan 0031: pagination on the SQL session"
description: "How spec 0031 is built: the shared sort grammar and page size in a provider-neutral Elarion.Paging, the sortable columns the SQL generator writes, SqlSortMap and the paging calls in Elarion.Sql, the schema export, the sample, the tests and the benchmark."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T21:00:00Z }
status: stable
---
# Plan 0031: pagination on the SQL session

How [spec 0031](0031-sql-pagination.md) is built. The decision and its rejected alternatives are in
[ADR-0158](../docs/decisions/0158-a-page-of-a-hand-written-statement.md).

## State

Built on 2026-12-07. Every FR is built; nothing of the spec is deferred.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Paging` | No EF Core reference, `IsAotCompatible`. `SortKeySet` (the keys, the cap, the parse and `Validate`; `SortKey`, `SortRefusal`, `PagingErrorCodes` move into its file), `SortMap<T>` derives from it, `PageSize` (`DefaultMax`, `Fallback`, `Normalize`), `CursorWriter.WriteBoolean` and `CursorReader.TryReadBoolean` |
| `src/Elarion.EntityFrameworkCore` | `Paging/QueryablePagingExtensions.cs`, moved from `Elarion.Paging` in the namespace `Elarion.Paging`; references `Elarion.Paging`; the size rule is `PageSize.Normalize` |
| `src/Elarion.Sql` | References `Elarion.Paging`. `SqlSortColumn<TRecord>` and `SqlSortColumn.Of` (the column name and a typed value accessor, one closed subclass per cursor type), `SqlSortMap<T>` with its builder, `SqlPagingExtensions` |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Sort.cs` writes the `SortBy` class; `SortBy` joins the reserved member names of `ELSQL011` |
| `src/Elarion.JsonRpc` | The schema export finds a sort map by its base type `Elarion.Paging.SortKeySet` |
| `src/Elarion.Generators` | `ELRPC012` counts `SortMap`, `SqlSortMap` and any other `SortKeySet` |
| `samples/EdgeTelemetry` | `ListDevices` (offset, `GET /devices`, a preset, a validated sort), `ListReadings` (keyset, `GET /devices/{deviceId}/readings`), `TelemetryJsonContext` for the two generic envelopes; two end-to-end tests |
| `tests/Elarion.Tests` | `Sql/SqlPagingRows.cs`, `Sql/SqlPagingTests.cs` (the scenarios, abstract over the database), `Sql/PostgreSqlPagingTests.cs` (and the plan check), `Sql/SqlitePagingTests.cs`, `Generators/SqlSortColumnsGeneratorTests.cs`, `JsonRpc/SqlSortMapSchemaTests.cs`, an `ELRPC012` test in `Generators/UploadLimitsGeneratorTests.cs` |
| `tests/Elarion.Benchmarks` | `SqlMapping/PostgreSqlSqlPagingBenchmarks.cs` |

The sample's schema snapshot does not change: the sample adds no table or column.

## The statements

The handler's statement is spliced as a segment, so its parameters are renumbered into the paging statement and its
text is not copied into a string first. The line breaks around it keep a trailing line comment from swallowing the
closing parenthesis.

- Count: `SELECT count(*) FROM (\n<sql>\n) AS elarion_count`, read with `ExecuteScalarAsync<long>`.
- Offset: `SELECT * FROM (\n<sql>\n) AS elarion_page ORDER BY <terms> LIMIT @n OFFSET @m`; the offset is a `long`,
  so a hostile page number reads past the data instead of wrapping.
- Keyset: `SELECT * FROM (\n<sql>\n) AS elarion_page [WHERE <seek>] ORDER BY <terms> LIMIT @size+1`, the directions
  reversed for a backward page, whose rows are then reversed. The seek is `(a, b) > (@a, @b)` (or `<`) when every
  term has the same effective direction, a single comparison for one term, and otherwise
  `(a > @a) OR (a = @a AND b < @b) OR …`.

`SELECT *` maps by column name through the record's mapper, which reads the columns the statement selected.

## The sort

`SqlSortMap<T>.Resolve(sort)` turns the request's sort into terms: the default entry with its tiebreakers when the
sort is blank or refused; otherwise each named key's column with its requested or declared direction, followed by
the last key's tiebreakers, a column named twice kept at its first place. The terms are what the order, the seek and
the cursor share.

A sortable column is a `SqlSortColumn<TRecord>` built by `SqlSortColumn.Of<TRecord, TValue>(name, accessor)`, which
checks the name is a plain or quoted identifier and picks the subclass for `TValue` with `typeof` comparisons the JIT
and the AOT compiler fold, so there is no reflection and no boxing in the accessor. A `short` and a `byte` are written
to a cursor as an `int` and range-checked when read back; a `bool` is one byte.

## The cursor

The EF tier's codec (`CursorWriter`, `CursorReader`): a version byte, a tag, then each term's value. The tag is
FNV-1a over the record's full name and, per term, the column name, the value type name and the direction, stable
across processes. A cursor whose tag differs, whose values do not read, or with bytes left over is refused with
`MalformedCursorException`.

## What the generator emits

For every record with a self-mapping and a sortable column, after the mapper's members:

```csharp
public static class SortBy {
    /// <summary>The column <c>created_at</c>.</summary>
    public static global::Elarion.Sql.SqlSortColumn<Order> CreatedAt { get; } =
        global::Elarion.Sql.SqlSortColumn.Of<Order, global::System.DateTimeOffset>(
            "created_at", static row => row.CreatedAt.ToUniversalTime());
}
```

The accessor is the expression the mapper binds the column with. A column is left out when it is nullable, JSON, an
array, has a declared `TypeName` or an `NpgsqlDbType`, its read type is outside the cursor types, or its name is not
an identifier the column accepts.

## Tests

- `SqlPagingTests` holds every scenario of the first five stories once, run by `PostgreSqlPagingTests`
  (Testcontainers) and `SqlitePagingTests` (a file per test). Every sort is compared with a hand-written statement
  with the same `ORDER BY`. A command listener counts the statements of an empty offset page and checks that a
  hostile sort never reaches a statement.
- `PostgreSqlPagingTests.KeysetPage_OneDirection_SeeksWithARowValueTheIndexServes` reads the statement text and its
  `EXPLAIN`: the index on `(batch, created_at, id)` is used and there is no sort step.
- `SqlSortColumnsGeneratorTests` checks the emitted columns and their values, the excluded kinds, `ELSQL011`, and
  that a sort map over anything but the record's sortable columns does not compile.
- `SqlSortMapSchemaTests` and `UploadLimitsGeneratorTests.WarnsWhenAJsonRpcHandlerDeclaresASortMapOfEachTier` cover
  the schema and `ELRPC012`.
- The sample's `TelemetryApiTests` run both lists over HTTP on TimescaleDB.

## Benchmark

`PostgreSqlSqlPagingBenchmarks` compares the session's offset page with the hand-written count and page, and its
keyset page with a hand-written seek from values it holds, over 10,000 rows with an index on the sort. The gate is
within noise in time; the extra allocation is the cursors, the order text and the envelope.

## ADRs

[ADR-0158](../docs/decisions/0158-a-page-of-a-hand-written-statement.md) records the design. It relies on ADR-0034
(behavior stays out of Abstractions), ADR-0100 (the schema exports a handler's sort keys) and ADR-0137 (the
generated members of a SQL record).

## Described pages (FR-022 to FR-024)

The SQL generator's statement reader (`SqlRecordMapperGenerator.Statements.cs`) adds the three paging calls of
`SqlPagingExtensions` to the described calls. A site carries the prefix and suffix its call runs the statement inside,
copies of `SqlPagingExtensions.PagePrefix`, `PageSuffix`, `CountPrefix` and `CountSuffix`; the runtime builds its page
and count statements from those constants, and a generator test compares the registered text with them. A page's record
is the call's type argument or, when the call infers it, the type argument of its `SqlSortMap<T>` argument, whose type
binds before the generator's output does. The sample's snapshot gains the three page reads its lists run. The
PostgreSQL command test describes a page read and expects each column's table through the derived table. Recorded in
[ADR-0168](../docs/decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md).
