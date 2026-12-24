---
type: Specification
title: "Spec 0102: array parameters in declared queries"
description: "What a developer on the SQL tier gets from array parameters in declared queries: a [SqlQuery] method takes a T[], List<T>, IReadOnlyList<T> or IReadOnlyCollection<T> and binds it as one PostgreSQL array value for = ANY(@ids), <> ALL(@ids), the array operators and unnest(@ids), with its elements bound as a column of their type; an empty array, a null element and a null array each have one meaning, a null array is an optional filter, IN (@ids) is a build error that names = ANY(@ids), and a database without array parameters refuses the query by name."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T20:00:00Z }
status: stable
---
# Spec 0102: array parameters in declared queries

This spec changes the declared queries of [spec 0043](0043-sql-declared-queries.md) and
[spec 0044](0044-sql-query-variants.md), described on the published
[SQL mapping](../docs/capabilities/sql-mapping.mdx#declared-queries) page. The decision and its rejected alternatives
are in [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), amended for
this step. How it is built is in the [plan](0102-sql-declared-query-arrays.plan.md).

## Intent

A declared query takes one value per parameter, so a query that selects rows by a list of ids has to stay an
interpolated statement: its text is composed on every call and none of it is checked when the project builds. With this
change a declared query takes a collection and binds it as one array value, where PostgreSQL expects one:
`id = ANY(@ids)`, `status <> ALL(@statuses)`, the array operators and `unnest(@ids)`. The text stays fixed however many
values a call passes, so the query keeps everything a declared query has: it is described and checked against the
schema, the database prepares it once, and the SQL reads as it runs. The gain is less garbage per call, checks at build
time and readable SQL; the database runs the same statement as before.

## User scenarios

### Select rows by a list of values (P1)

A handler on PostgreSQL declaring:

```csharp
[SqlQuery("SELECT id, customer, status FROM orders WHERE id = ANY(@ids) ORDER BY id")]
private static partial Task<List<OrderRow>> OfIdsAsync(
    ISqlStatementSession db, IReadOnlyList<OrderId> ids, CancellationToken ct);
```

- Given orders in the table, when the query runs with the ids of some of them, then it answers those orders, whether the
  parameter is a `T[]`, a `List<T>`, an `IReadOnlyList<T>` or an `IReadOnlyCollection<T>`.
- Given a parameter whose elements are a type with a SQL converter, an enum stored as text or as a number, or a
  `DateTimeOffset`, when the query runs, then each element is bound as a column of that type is.
- Given an empty collection, when a query with `= ANY(@ids)` runs, then it answers no row, and one with
  `<> ALL(@ids)` answers every row the rest of its `WHERE` clause selects.
- Given a parameter of a non-nullable collection type, when a caller passes `null` all the same, then the call throws
  `ArgumentNullException` naming the parameter, and no statement runs.
- Given one prepared connection, when the query runs with collections of different lengths, then the database holds one
  prepared statement for it.
- Given array operators (`@>`, `<@`, `&&`) with array parameters, when the query runs, then it answers the rows they
  select.
- Given an `ISqlCommandListener`, when the query runs, then the listener observes the declared SQL and one parameter
  per collection.

### Leave a list filter out (P1)

- Given `(@statuses IS NULL OR status = ANY(@statuses))` with `statuses` of a nullable collection type, when the query
  runs with `null`, then the filter is left out, and with values, the query answers the rows with one of them.
- Given the same query, when it runs with an empty collection, then the filter applies and the query answers no row.
- Given the same query, when the project builds, then it has one query variant with the filter and one without, as an
  optional filter over a single value has.
- Given the same query with `FoldOptionalFilters = false`, when it runs with `null` and with values, then it answers the
  same rows as the folded query.

### Be told what cannot be bound (P1)

- Given `id IN (@ids)`, `id IN @ids`, `id IN ('a', @ids)` or `id NOT IN (@ids)` with `ids` a collection, when the
  project builds, then it fails with `ELSQL078`, which names `= ANY(@ids)`, or `<> ALL(@ids)` for `NOT IN`.
- Given `id IN (SELECT unnest(@ids))`, when the project builds, then it reports nothing.
- Given a parameter of type `IEnumerable<T>`, `HashSet<T>`, `SqlArray`, a multi-dimensional array or a collection whose
  elements are records, collections, `char`, `uint` or a type only PostgreSQL has, when the project builds, then it
  fails with `ELSQL070`, which says what a parameter may be.
- Given a parameter of type `byte[]`, when the query runs, then it is bound as one binary value, as before.

### Write several rows from one array per column (P2)

```csharp
[SqlQuery("""
    INSERT INTO orders (id, status, shipped_at)
    SELECT id, status, shipped_at FROM unnest(@ids, @statuses, @shippedAt) AS given (id, status, shipped_at)
    """)]
private static partial Task<int> InsertAllAsync(ISqlStatementSession db, IReadOnlyList<OrderId> ids,
    OrderStatus[] statuses, DateTimeOffset?[] shippedAt, CancellationToken ct);
```

- Given arrays of one length, when the query runs, then it writes one row per position.
- Given a collection whose element type is nullable, when one of its elements is `null`, then the database receives NULL
  in its place.

### A query with an array is checked against the schema (P2)

An application on PostgreSQL with a schema snapshot that describes statements.

- Given a declared query with an array parameter, when the developer runs `db snapshot`, then the snapshot describes it
  as a fixed-text statement whose parameter has the array type the database gives it.

### Refuse a database without arrays (P2)

- Given a declared query with an array parameter, when it runs on SQLite, then the call throws `NotSupportedException`
  naming the query, the parameter and the provider, whatever the values are, and no statement runs.

### Publish as a native binary (P2)

- Given an application published with NativeAOT, when it runs declared queries with array parameters, then they answer
  as they do under the runtime, and publishing reports no trim or AOT warning.

## Requirements

- **FR-001**: A value parameter of a `[SqlQuery]` method MUST accept a `T[]`, `List<T>`, `IReadOnlyList<T>` or
  `IReadOnlyCollection<T>` whose element type is a value a column binds, and MUST bind it as one array value.
- **FR-002**: Each element MUST be bound as a column of its type is: converted by its SQL converter, an enum in the
  form its type is stored in, a `DateTimeOffset` in UTC.
- **FR-003**: A `null` element of a nullable element type MUST be bound as NULL.
- **FR-004**: An empty collection MUST be bound as an empty array.
- **FR-005**: A `null` passed for a non-nullable collection MUST throw `ArgumentNullException` with the parameter's
  name before a statement runs; `null` for a nullable collection MUST be bound as NULL.
- **FR-006**: An optional filter ([spec 0044](0044-sql-query-variants.md), FR-001) MUST be folded for a nullable
  collection as for a nullable single value, by whether the collection is null. An empty collection is not null.
- **FR-007**: The SQL the database receives MUST NOT depend on the number of elements, nor on their values beyond
  FR-006.
- **FR-008**: The build MUST report `ELSQL078` as an error for an array parameter that stands as the list of an `IN` or
  as an item of that list, with the text to write instead.
- **FR-009**: The build MUST report `ELSQL070` for a collection of another type and for an element type no array
  parameter holds: a record, a collection, `byte` outside `byte[]`, `char`, `uint` and the types only PostgreSQL has.
- **FR-010**: A `byte[]` MUST stay one binary value, and `byte[][]` MUST be an array of binary values.
- **FR-011**: On a provider without array parameters, a declared query with one MUST throw `NotSupportedException`
  before the connection is opened, naming the query, the parameter and the provider. In a batch (spec 0103) the run
  throws it, before any statement runs.
- **FR-012**: A declared query with an array parameter MUST be a fixed-text statement for `db snapshot`, `db status` and
  the build checks, as every declared query is.
- **FR-013**: Array parameters MUST work in a project that does not reference Npgsql, and in an application published
  with NativeAOT without trim or AOT warnings. In a project that does not declare its provider, a null collection in a
  query run as one text MAY need a cast where the SQL tests it before anything gives it a type
  (`@ids::uuid[] IS NULL`).
- **FR-014**: A `T[]` whose elements are bound as they are MUST be bound without a copy; any other collection SHOULD
  cost one array.
- **FR-015**: The SQL mapping page SHOULD document array parameters with declared queries, and SHOULD say that
  `<> ALL` over an array that holds NULL selects no row.

## Success criteria

- **SC-001**: A declared query with an array parameter answers the same rows as the interpolated statement with the same
  SQL and the same values.
- **SC-002**: A call with an array parameter allocates less than the interpolated statement it replaces.
- **SC-003**: A query that names a renamed column next to an array parameter fails the build once the snapshot is
  current.

## Out of scope

- An `IN` list whose length follows the collection: the text of a declared query is fixed. An interpolated statement
  expands one (`WHERE id IN {ids}`).
- Emulating array parameters on SQLite.
- Arrays of records or of composite types, arrays of arrays, and a choice of the array's PostgreSQL type other than by a
  cast in the SQL.
- Reading an array column into the answer; that is the record's mapping.
- Moving the framework's own statements to the new form.

## Decisions

- [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), amended
  2026-12-23: a collection binds as one array value without a wrapper; expanding `IN`, requiring `SqlArray`, accepting
  `IEnumerable<T>` and emulating arrays on SQLite are rejected.
- [ADR-0077](../docs/decisions/0077-sql-array-parameters.md): array parameters of interpolated statements,
  explicit through `SqlArray.Of` and refused by providers without them. It stays as it is.
- [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): PostgreSQL first; SQLite
  refuses by name where it has no close equivalent.
