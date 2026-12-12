---
type: Architecture Decision Record
title: "ADR-0198: An interpolated statement reads one value as a record reads a column"
description: "ExecuteScalarAsync<T> is replaced by QueryValueAsync<T> (exactly one row of one column), QueryValueOrDefaultAsync<T> (none or NULL is default) and QueryValuesAsync<T> (one value per row), each reading through a data reader as a SQL record's property of that type is read: a read conversion registered per assembly beside the bind conversion for converters and enums, the provider's typed read otherwise, and an InvalidCastException naming both types instead of default. Keeping ExecuteScalarAsync (lenient or strict), Convert.ChangeType, an own widening table, constraint-split overloads and object as a value are rejected."
status: draft
---
# ADR-0198: An interpolated statement reads one value as a record reads a column

- Status: Proposed
- Date: 2026-12-12
- Related: [ADR-0144](0144-mapped-types-are-generated-conversions.md) (the conversions, registered per assembly),
  [spec 0048](../../specs/0048-sql-query-values.md)

## Context

`ExecuteScalarAsync<T>` runs `DbCommand.ExecuteScalarAsync` and answers `value is T result ? result : default`. A
value the provider returns as another type is silently `default`: a PostgreSQL `sum()` or `count()` is a `bigint`, so
`ExecuteScalarAsync<int>` answers 0; Microsoft.Data.Sqlite returns every integer as `long` and every date and `Guid`
as text, so `<int>`, `<DateOnly>` and `<Guid>` answer `default` there; a strongly typed id or an enum stored by name
is never read, because the tier registers conversions only for binding. Extra rows and columns are ignored. One
caller already worked around it by reading `object`. SQL records have none of these problems: their generated mapper
reads each column with the provider's typed getter and their conversions.

The project is before 1.0 and its owner prefers the better API to compatibility.

## Decision

1. **Three query methods, named by what the statement must return.** `QueryValueAsync<T>` reads exactly one row of
   one column; `QueryValueOrDefaultAsync<T>` reads at most one and answers `default` for none or NULL;
   `QueryValuesAsync<T>` reads one column of every row. They sit with `QueryAsync<T>`,
   `QuerySingleOrDefaultAsync<T>` and the rest, on `ISqlStatementSession`: the query methods read
   rows, the execute methods change them. `ExecuteScalarAsync<T>` is removed.
2. **Strict about the shape.** Other than one column throws; more than one row throws, as
   `QuerySingleOrDefaultAsync<T>` does. NULL in `QueryValueAsync<T>` throws unless `T` is a nullable value type: the
   run time cannot see a reference type's nullable annotation, so the name, not the annotation, says that a value may
   be missing.
3. **Read as a record reads a column.** Through a data reader, never `ExecuteScalar`: a registered read conversion
   for `T` when there is one (a converter's `FromProvider` over the provider type's typed read, an enum from its
   storage), otherwise the provider's typed read (`GetFieldValue<T>`). A value
   the provider cannot read as `T` throws `InvalidCastException` naming the column's type and `T`. An enum without a
   storage throws `NotSupportedException`, as binding it does, and so does `object`.
4. **The read conversion is registered beside the bind conversion.** The generator already registers, per assembly,
   how a converted type or an enum binds; it now registers how it reads in the same call, the expression the record
   mapper uses for a column of that type. A value type's registration also covers its nullable form.

## Consequences

- A value is never silently `default`: it reads as stored, or fails naming both types.
- Every `ExecuteScalarAsync<T>` caller moves to one of the three methods; the method's name now says whether a row,
  or a non-NULL value, is required. A `count(*)` reads with `QueryValueAsync<long>`; an optional lookup with
  `QueryValueOrDefaultAsync<string>`; an aggregate that may be NULL with `QueryValueAsync<long?>`.
- Whether `QueryValueAsync<int>` reads a PostgreSQL `bigint` is the provider's rule, the same rule a record property
  of type `int` meets; the exception tells the caller to ask for `long`.
- A read costs a data reader instead of `ExecuteScalar`: one more `Read` call to see that there is no second row.

## Rejected alternatives

- **Keep `ExecuteScalarAsync<T>` and fix only the conversion.** Its meaning, the first cell with the rest ignored,
  hides a missing `WHERE` and a wrong column list.
- **Keep the name with the strict meaning.** Everyone who knows ADO.NET or Dapper reads `ExecuteScalar` as "first
  cell"; a name that means something else misleads.
- **`Convert.ChangeType` or an own table of widening conversions.** It cannot read text as `DateOnly` or `Guid`, it
  boxes, it needs reflection for arbitrary types, and a scalar would read differently from a record property of the
  same type.
- **Overload pairs split by `where T : struct` and `where T : class`.** C# cannot overload on constraints and a
  return type alone, and the pairs would split the enum and converter paths.
- **`object` as a value.** It is how the bug was worked around; a value has a type.
