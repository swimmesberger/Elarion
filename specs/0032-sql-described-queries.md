---
type: Specification
title: "Spec 0032: described queries, column tokens and SqlOrderBy on the SQL tier"
description: "What a developer on the SQL tier gets once fixed-text statements are described: db snapshot records each statement's parameter and result column types in the schema snapshot on PostgreSQL, the build fails on a statement the database refuses and on a result that does not fit its record, a sort order is made of generated column tokens only, and text that is not a constant spliced into SQL is reported."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T20:00:00Z }
status: stable
---
# Spec 0032: described queries, column tokens and SqlOrderBy on the SQL tier

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page
and extends the schema snapshot and `db snapshot` of [spec 0023](0023-sql-schema-workflow.md). Why statements are
described in the snapshot, and what was rejected, is in
[ADR-0159](../docs/decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md). Where this stands
among the tier's other gaps is in [The SQL tier as the main path](../docs/sql-tier.md), 2.3 item 3, 2.7 and step 9 of
section 4.

## Intent

A developer on the SQL tier writes a statement as an interpolated string, and today learns that a column was renamed
when the statement runs. With this change, every statement whose text is fixed when the project builds is described
by PostgreSQL when `db snapshot` runs, and the description is committed in the schema snapshot. The build then fails
on a statement whose table or column does not exist, and on a record read from a result that does not fit it, before
the application ships. A statement composed at run time is not described, and the documentation says so. A sort
column taken from a request becomes a column token the record's mapping generated, never text, through `SqlOrderBy`;
and text that is not a compile-time constant spliced into SQL is reported, unless the developer writes down why it is
trusted.

## User scenarios

### Describe the application's statements (P1)

An application on PostgreSQL has a schema snapshot and hand-written statements.

- Given a statement read into a record, when the developer runs `db snapshot`, then the snapshot holds the
  statement's text with its parameter types and its result columns, each with its type, and for a column read from a
  table its table, its column and whether it allows NULL.
- Given a statement that names a column the schema does not have, when `db snapshot` runs, then the snapshot records
  the database's error for it and the command lists it as refused, and the command still succeeds.
- Given a statement with a computed column (`count(*) AS n`), when `db snapshot` runs, then the column is described
  with its type and without a table, column or nullability.
- Given an application with no fixed-text statement, when `db snapshot` runs, then the snapshot holds an empty list of
  statements.
- Given an application on SQLite, when `db snapshot` runs, then the snapshot holds no list of statements.
- Given a described snapshot and an application with a statement it does not hold, when the developer runs
  `db status`, then the command exits with 1 and names the statement.

### Be told at build time what a statement gets wrong (P1)

- Given a current snapshot that records the database's error for a statement, when the project builds, then it fails
  with `ELSQL037` at the statement, naming the SQLSTATE and the message.
- Given a statement read into a record whose mapped column the result does not have, when the project builds, then it
  fails with `ELSQL038`.
- Given a result column whose type does not hold the property's type, when the project builds, then it fails with
  `ELSQL039`.
- Given a non-null property read from a result column that reads a nullable table column, when the project builds,
  then it fails with `ELSQL040`; given the same column under `COALESCE`, then the build has no error.
- Given a described snapshot and a fixed-text statement it does not hold, when the project builds, then it reports the
  warning `ELSQL041`, which stays a warning when warnings are errors.
- Given a stale snapshot, a snapshot without a list of statements, or none, then no statement is checked.
- Given a statement that a write executes, or a query that reads its rows by a mapper the developer passes, then its
  description is checked for `ELSQL037` only.
- Given a statement composed at run time (with a `SqlWhere`, a `SqlOrderBy` or a fragment held in a variable), then it
  is not described and not checked.

### Sort by a column a request names (P1)

- Given a record, when the developer writes `Order.SqlColumns.CreatedAt`, then it is a column token of the record's
  `created_at` column, and `Order.SqlColumns.CreatedAt.Qualified` is `orders.created_at`.
- Given a token interpolated into a statement, then the statement holds the column's name, not a parameter.
- Given `SqlOrderBy.Descending(Order.SqlColumns.CreatedAt).ThenAscending(Order.SqlColumns.Id)` interpolated after a
  `SqlWhere`, then the statement renders `… WHERE (…) ORDER BY created_at DESC, id ASC` with the where's values bound
  as parameters.
- Given a `null` order interpolated, then the statement holds nothing in its place.
- Given a query sorted by an order a handler chose from a request's value, then the rows come back in that order.

### Sort a nullable column, and read an order backwards (P2)

- Given `SqlOrderBy.Descending(Order.SqlColumns.ShippedAt, SqlNullOrder.Last)`, then it renders
  `ORDER BY shipped_at DESC NULLS LAST`; given no null order, then it renders no `NULLS` clause.
- Given an order over a nullable column with `SqlNullOrder.First` or `SqlNullOrder.Last` in either direction, when a
  query runs on PostgreSQL and on SQLite, then both put the rows without a value at the same end.
- Given an order, when the handler calls `Reversed()`, then every direction flips and every explicit null order moves
  to the other end, the original is unchanged, and a query sorted by it returns the rows in exactly the reverse order,
  on PostgreSQL and on SQLite, with or without an explicit null order.
- Given a null order that is not one of `Default`, `First` and `Last`, then building the term fails.

### Be told where text enters SQL (P2)

- Given `SqlStatement.Verbatim(text)` or `new SqlColumn<Order>(table, name)` with an argument that is not a
  compile-time constant, when the project builds, then it reports `ELSQL042` at the argument.
- Given the same call with a literal, a `const`, or a constant interpolated string, then nothing is reported.
- Given a suppression of `ELSQL042` with a justification on the member, then the call inside that member is not
  reported, and a call outside it is.

## Requirements

- **FR-001**: `db snapshot` on PostgreSQL MUST describe every fixed-text statement of the application on the database
  it migrated, without running any statement, and MUST record each statement's text, parameter types and result
  columns in the schema snapshot.
- **FR-002**: A result column read from a table MUST be recorded with its table, its column and whether that column
  allows NULL; any other result column MUST be recorded with its type only.
- **FR-003**: A statement the database refuses MUST be recorded with the SQLSTATE and the message, and MUST NOT fail
  `db snapshot`.
- **FR-004**: A provider that does not describe statements MUST leave the list of statements out of the snapshot.
- **FR-005**: `db status` MUST exit with 1 when the snapshot holds a list of statements and the application has a
  fixed-text statement the list does not hold.
- **FR-006**: A fixed-text statement MUST be an interpolated string passed directly to a query or execute method of
  the SQL tier, made only of literal text, values, collections, array parameters, a record's `Table`, `Select` and
  column tokens, `Verbatim` of a constant, and `SqlStatement.Empty`.
- **FR-007**: A statement with any other hole MUST NOT be described or checked.
- **FR-008**: With a current snapshot that holds a list of statements, the build MUST report `ELSQL037` as an error for
  a statement the database refused.
- **FR-009**: With such a snapshot, the build MUST report `ELSQL038`, `ELSQL039` and `ELSQL040` as errors for a
  statement read into a `[SqlRecord]` by its own mapper, as the scenarios describe.
- **FR-010**: With such a snapshot, the build MUST report `ELSQL041` as a warning that stays a warning under
  `TreatWarningsAsErrors` for a fixed-text statement the list does not hold.
- **FR-011**: Without a snapshot, with a stale one, or with one that holds no list of statements, the build MUST NOT
  report `ELSQL037` to `ELSQL041`.
- **FR-012**: Every `[SqlRecord]` MUST offer `SqlColumns`, one column token per mapped column, and each token MUST
  offer `Qualified`.
- **FR-013**: A column token interpolated into a statement MUST render the column's name, or `table.column` when
  qualified.
- **FR-014**: `SqlOrderBy` MUST accept column tokens only, MUST render `ORDER BY` with each column and its direction in
  order, MUST be immutable, and MUST render nothing when `null` is interpolated.
- **FR-015**: `SqlOrderBy` MUST expose its columns and directions in order.
- **FR-016**: The build MUST report `ELSQL042` as a warning for an argument of `SqlStatement.Verbatim` or of the
  `SqlColumn<TRecord>` constructor that is not a compile-time constant.
- **FR-017**: A suppression of `ELSQL042` with a justification MUST allow such an argument in its scope.
- **FR-018**: A member a record declares under the name `SqlColumns` MUST be reported as `ELSQL011`.
- **FR-019**: The description, the checks, the tokens and `SqlOrderBy` MUST work in an application published with
  NativeAOT and trimming, without a reflection fallback.
- **FR-020**: The paging calls `QueryOffsetPageAsync`, `QueryKeysetPageAsync` and `QueryCountAsync` MUST be described
  calls of FR-006, described as spec 0031 FR-022 says.
- **FR-021**: Every method of `SqlOrderBy` that adds a column MUST take an optional `SqlNullOrder`; `First` MUST render
  `NULLS FIRST`, `Last` MUST render `NULLS LAST`, and `Default` MUST render no `NULLS` clause. `SqlOrderTerm` MUST
  expose the null order.
- **FR-022**: An explicit null order MUST order the column's NULLs at the same end on PostgreSQL and on SQLite.
- **FR-023**: `SqlOrderBy.Reversed()` MUST return a new order whose every direction is flipped and whose every
  explicit null order is moved to the other end, so that a query sorted by it returns the rows of a unique order in
  exactly the reverse order on PostgreSQL and on SQLite.

## Success criteria

- **SC-001**: A statement that names a column a migration dropped fails the build of an application with a current
  snapshot, on PostgreSQL.
- **SC-002**: A record that reads a statement's result fails the build when the result does not fit it.
- **SC-003**: A sort column from a request reaches a statement only as a column the record maps.
- **SC-004**: Every place where text that is not part of the program enters a statement is either reported by the
  build or carries a written reason.

## Out of scope

- Describing a statement composed at run time, or recording the texts a test run produced.
- Describing statements on SQLite.
- Comparing parameter types with the values bound.
- Records generated from a described statement.
- Keyset pagination (spec 0031) and nullable keyset sort keys (ADR-0168 keeps them out).
- A diagnostic for an order by a nullable column without a null order.
- The unread-column counter of the test fixture.

## Decisions

- [ADR-0159](../docs/decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md): fixed-text
  statements are described in the schema snapshot; column tokens, `SqlOrderBy` and `ELSQL042`.
- [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md): the
  snapshot and `db snapshot` this extends.
- [ADR-0168](../docs/decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md): the paging calls are
  described calls; `SqlNullOrder` and `SqlOrderBy.Reversed()`.
