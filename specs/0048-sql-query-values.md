---
type: Specification
title: "Spec 0048: reading one value of an interpolated statement"
description: "The interpolated SQL tier reads one value with QueryValueAsync<T>, QueryValueOrDefaultAsync<T> and QueryValuesAsync<T>, each read as a SQL record's property of that type is read (converters, enum storage, the provider's typed read), strict about rows, columns and NULL, and failing on a value of another type instead of answering default; ExecuteScalarAsync<T> is removed."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T21:00:00Z }
status: stable
---
# Spec 0048: reading one value of an interpolated statement

This spec changes how an interpolated statement on the SQL tier reads one value, described on the published
[SQL mapping](../docs/capabilities/sql-mapping.mdx#reads-and-writes) page (the table of read shapes). The
decision and its rejected alternatives are in
[ADR-0198](../docs/decisions/0198-an-interpolated-statement-reads-one-value-as-a-record-reads-a-column.md). How it is
built is in the [plan](0048-sql-query-values.plan.md).

## Intent

Today `ExecuteScalarAsync<T>` answers the first column of the first row, and `default` whenever the provider's value
is not already a `T`: `ExecuteScalarAsync<int>` over a PostgreSQL `sum()` (a `bigint`) answers 0, on SQLite every
`int`, `DateOnly` or `Guid` read answers `default`, a strongly typed id or an enum stored by name is never read, and
extra rows and columns are ignored. A developer reading one value gets a wrong answer with no error. With this
change the tier reads one value as it reads a SQL record's property of the same type, through the same converters,
enum storage and provider reads; a value it cannot read fails with an exception that names both types. Three methods
say in their names what the statement must return: exactly one value, one value or none, or one value per row. The
query methods read rows and the execute methods change them, so `ExecuteScalarAsync<T>` is removed.

## User scenarios

### Read one value (P1)

An application on PostgreSQL and one on SQLite, a table `invoices` with a `bigint` column `amount_cents`, an `int`
column `lines`, a `date` column `issued_on`, a `uuid` key `id` read as `InvoiceId` (a converted type), and a `status`
stored by its name as `InvoiceStatus`.

- Given rows, when `QueryValueAsync<long>($"SELECT count(*) FROM invoices")` runs, then it answers the count.
- Given an invoice, when `QueryValueAsync<int>`, `<DateOnly>`, `<InvoiceId>` and `<InvoiceStatus>` read its `lines`,
  `issued_on`, `id` and `status`, then each answers the stored value, on both providers.
- Given `QueryValueAsync<int>` over a `bigint` value the provider does not read as `int`, when it runs, then
  `InvalidCastException` is thrown naming the column's type and `int`; it never answers 0.
- Given `QueryValueAsync<int>` over a statement that returns no row, two rows, or one row of two columns, when it
  runs, then `InvalidOperationException` is thrown.
- Given `QueryValueAsync<long>` over `SELECT max(amount_cents)` on an empty table (one row, NULL), when it runs, then
  `InvalidOperationException` is thrown; given `QueryValueAsync<long?>`, then it answers `null`.
- Given `QueryValueAsync<string>` over a NULL, when it runs, then `InvalidOperationException` is thrown.

### Read one value or none (P1)

- Given `QueryValueOrDefaultAsync<string>($"SELECT etag FROM objects WHERE name = {name}")`, when no row has the name,
  then it answers `null`; when one has a NULL etag, then `null`; when one has an etag, then the etag.
- Given `QueryValueOrDefaultAsync<int>` and no row, when it runs, then it answers 0.
- Given `QueryValueOrDefaultAsync<int?>` over two rows, when it runs, then `InvalidOperationException` is thrown.

### Read one value per row (P2)

- Given `QueryValuesAsync<InvoiceId>($"SELECT id FROM invoices WHERE …")`, when it runs, then it answers every row's
  id in order, an empty list when there is none.
- Given `QueryValuesAsync<long?>` over a column with NULLs, when it runs, then each NULL is `null`; given
  `QueryValuesAsync<long>`, then a NULL throws `InvalidOperationException`.

### Be told what is not a value (P2)

- Given `QueryValueAsync<object>`, when it runs, then `NotSupportedException` is thrown.
- Given an enum no record, converter or `[SqlEnum]` gives a storage, when it is read, then `NotSupportedException`
  is thrown, as when it is bound.

## Requirements

- **FR-001**: `Elarion.Sql` MUST offer `QueryValueAsync<T>`, `QueryValueOrDefaultAsync<T>` and `QueryValuesAsync<T>`
  on `ISqlStatementSession` (a `DbConnection` reaches them through `AsSqlSession`), each taking an interpolated
  statement or a `SqlStatement` and an optional `CancellationToken`.
- **FR-002**: `ExecuteScalarAsync<T>` MUST NOT exist on `ISqlStatementSession`.
- **FR-003**: Each method MUST read a value as a SQL record's property of type `T` reads its column: through the
  conversion registered for `T` (a converter, an enum's storage), any other type
  by the provider's typed read.
- **FR-004**: A value the provider cannot read as `T` MUST throw `InvalidCastException` naming the column's type
  and `T`.
- **FR-005**: An enum without a registered storage, and `object` as `T`, MUST throw `NotSupportedException` before
  the statement runs.
- **FR-006**: A result of other than one column MUST throw `InvalidOperationException` before a value is answered.
- **FR-007**: `QueryValueAsync<T>` MUST throw `InvalidOperationException` when the statement returns no row or more
  than one, and for a NULL unless `T` is a nullable value type, for which it answers `null`.
- **FR-008**: `QueryValueOrDefaultAsync<T>` MUST answer `default(T)` when the statement returns no row or a NULL, and
  MUST throw `InvalidOperationException` when it returns more than one row.
- **FR-009**: `QueryValuesAsync<T>` MUST answer every row's value in order, an empty list when there is no row, each
  NULL as `QueryValueAsync<T>` reads it.
- **FR-010**: A fixed-text statement passed to the three methods MUST be registered for `db snapshot` and checked for
  refusal (`ELSQL037`), as one passed to `ExecuteScalarAsync<T>` was.
- **FR-011**: The methods MUST work on PostgreSQL and on SQLite, and in an application published with NativeAOT,
  without trim or AOT warnings.
- **FR-012**: The removal of `ExecuteScalarAsync<T>` MUST be listed in `CHANGELOG.md` as breaking, with the method
  that replaces each use.

## Success criteria

- **SC-001**: No read of one value answers anything but the stored value: a value of another type is read exactly
  or fails, on both providers.
- **SC-002**: Reading one value allocates no more than `ExecuteScalarAsync<T>` did for the same statement, on
  PostgreSQL and on SQLite.
- **SC-003**: Every use of `ExecuteScalarAsync<T>` in the repository's packages, samples and tests reads with one of
  the three methods, with no change to its SQL.

## Out of scope

- Values from declared queries: spec 0047 (declared-query answers, on its own branch) reads them with
  the same rules, through generated code.
- A first value with the rest ignored (`QueryFirstValueAsync`): `LIMIT 1` says it in the SQL.
- Single values through `QueryAsync<T>` and the other record methods, which read SQL records.
- Arrays, JSON and flattened value objects as `T`, beyond what the provider's typed read gives.
- A `DateTimeOffset` with an offset other than zero.

## Decisions

- [ADR-0198](../docs/decisions/0198-an-interpolated-statement-reads-one-value-as-a-record-reads-a-column.md): one value
  is read as a record reads a column; keeping `ExecuteScalarAsync<T>` (lenient or strict), `Convert.ChangeType`, an
  own widening table and constraint-split overloads are rejected.
- [ADR-0144](../docs/decisions/0144-mapped-types-are-generated-conversions.md): mapped types are generated
  conversions, registered per assembly.
