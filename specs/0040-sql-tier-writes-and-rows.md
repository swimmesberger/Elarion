---
type: Specification
title: "Spec 0040: writes and rows of the SQL tier"
description: "What a developer on the SQL tier gets from four additions: a unique violation answered as a declared error built from the row, with InsertOrGetAsync; binary COPY from the session; update and delete of many rows by key in one statement, all or nothing at their versions; and a row record whose properties are written from its statement's description in the schema snapshot."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T12:00:00Z }
status: stable
---
# Spec 0040: writes and rows of the SQL tier

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page.
It extends the key statements of [spec 0010](0010-sql-key-statements.md), the rows by keys of
[spec 0030](0030-sql-related-rows.md), the schema snapshot of [spec 0023](0023-sql-schema-workflow.md) and the
described statements of [spec 0032](0032-sql-described-queries.md). The decisions are
[ADR-0173](../docs/decisions/0173-unique-constraints-are-declared-errors.md) (unique constraints),
[ADR-0174](../docs/decisions/0174-binary-copy-on-the-sql-session.md) (COPY),
[ADR-0175](../docs/decisions/0175-many-rows-by-key-are-one-statement.md) (many rows by key) and
[ADR-0176](../docs/decisions/0176-a-row-record-is-written-from-its-statement-s-description.md) (rows from described
statements). How it is built is in the [plan](0040-sql-tier-writes-and-rows.plan.md).

## Intent

The SQL tier writes the SQL and the application keeps the truth in its SQL text. Four gaps made an application write
code the tier could write for it. A unique violation was an exception a handler caught and translated by hand, so the
error a caller sees was nowhere in the handler's type. A bulk load ran one statement per row. Changing or deleting a
set of rows by key meant a loop of statements, or SQL that drops the version check. And a projection of a joined
query was a record written by hand, whose columns nothing compared with the query. With this change the declared
error of a unique violation is a case of the write's result, built from the row; a session copies rows with binary
COPY; one statement updates or deletes many rows by key, at their versions; and a row record gets its properties from
its statement's description in the schema snapshot.

## User scenarios

### A unique violation is a declared error (P1)

A record maps a unique constraint or index of its table to a declared error: `[SqlUnique("ux_clients_email",
typeof(EmailTaken))]`.

- Given a row whose e-mail address another row has, when the handler inserts it, then the result is the `EmailTaken`
  case built from the row, and nothing was written.
- Given that violation inside a unit of work on PostgreSQL, when the handler writes another row and commits, then
  both succeed: the transaction stayed usable.
- Given a violation of a constraint the record does not map, when the handler writes the row, then the provider's
  exception is thrown, as before.
- Given a versioned row changed by someone else, when the handler updates it, then the result is the conflict error,
  as before.
- Given a unique index over an expression (`lower(handle)`), when a row violates it, then the result is its case, on
  PostgreSQL and on SQLite.
- Given a keyed record, when the handler calls `InsertOrGetAsync(row)` for a key no row has, then the row is inserted
  and the answer says so; for a key a row has, then that row is returned as stored, unchanged, and the answer says it
  was not inserted.

### Be told at build time what a mapping gets wrong (P1)

- Given `[SqlUnique]` with a type that is not a declared error, a constraint or an error type named twice, more than
  six mappings, or an error the row cannot build, then the build fails with `ELSQL060`.
- Given a current snapshot that does not record the constraint for the record's table, then the build warns with
  `ELSQL061`; given a snapshot that records it for another table, then the build fails with `ELSQL062`.

### Copy many rows (P1)

- Given a list of rows and a session on PostgreSQL, when the handler calls `CopyInAsync(rows)`, then every row is
  written with binary COPY inside the session's transaction, and the answer is the number of rows.
- Given a record with a `[SqlGenerated]` column, then the copy leaves it to the database.
- Given a record with enums, converters, JSON columns, arrays and a flattened value object, then the copied rows read
  back equal to the rows given.
- Given a session on SQLite, when the handler calls `CopyInAsync(rows)`, then the rows are inserted by the batched
  insert, and the answer is the number of rows.
- Given a table whose row-level security applies to the login (a forced policy, a login without `SUPERUSER` or
  `BYPASSRLS`), when the handler calls `CopyInAsync(rows)`, then the rows are written and checked by the policy, in the
  session's transaction or one of the copy's own, and the answer is the number of rows.

### Update and delete many rows by key (P1)

- Given keys, when the handler calls `DeleteManyAsync(keys)`, then one statement deletes the rows with those keys, and
  the answer is how many it deleted; a key no row has is not an error.
- Given keys and assignments, when the handler calls `UpdateManyAsync(keys, Order.Set.Status(…))`, then one statement
  assigns the values to every row with one of the keys, increments a numeric version, and answers how many it changed.
- Given rows of a record without a version, when the handler calls `OverwriteManyAsync(rows)`, then one statement on
  PostgreSQL writes every row, and the answer is how many rows it wrote.
- Given rows of a versioned record, when the handler calls `UpdateManyAsync(rows)` and every row is at its version,
  then every row is written and the rows are returned as stored; when one row changed or is gone, then no row is
  written and the result is the conflict error, whose data names the positions of the changed and of the missing rows.
- Given composite keys, then each of these takes them as `unnest` arrays on PostgreSQL.

### A row record from its statement (P2)

- Given `[SqlRecord(FromStatement = nameof(Query))]` on a partial record whose static `Query` builds its statement
  from a fixed text, and a snapshot that describes the statement, when the project builds, then the record has one
  property per result column, named from the column, of the type the column holds, nullable when the column can be
  NULL.
- Given a column from the outer side of an outer join, then its property is nullable, because `db snapshot` read the
  join from the statement's plan.
- Given a property the record declares, then the generator writes none for its column and checks the declared one.
- Given a snapshot without the statement's description, or a stale one, then the build warns, and the record has the
  properties it declares.

## Requirements

- **FR-001**: `[SqlUnique(constraint, typeof(Error))]` MUST map a constraint or unique index of the record's table to
  a type marked `[DeclaredError]`; a record MUST map at most six, each constraint and each error type once.
- **FR-002**: `InsertAsync`, `UpsertAsync`, `UpdateAsync(row)`, `OverwriteAsync(row)` and `InsertOrGetAsync(row)` of a
  record with `[SqlUnique]` MUST answer `Result<T, TError…>` whose cases are the mapped errors in declaration order,
  and MUST answer a violation of a mapped constraint as its case, built from the row by name.
- **FR-003**: A violation of a constraint the record does not map, and a violation in a write that sends no whole row,
  MUST throw the provider's exception as before.
- **FR-004**: After a mapped violation inside a transaction the transaction MUST stay usable, on PostgreSQL and on
  SQLite.
- **FR-005**: The schema snapshot MUST record each table's unique constraints and unique indexes by name, with their
  columns, whether one is the primary key, and whether one is partial.
- **FR-006**: The build MUST report `ELSQL060` for an invalid mapping, `ELSQL061` as a warning that stays a warning
  under `TreatWarningsAsErrors` for a constraint a current snapshot does not record for the table, and `ELSQL062` for
  one it records for another table.
- **FR-007**: A keyed record whose key is not generated MUST offer `InsertOrGetAsync(row)`, answering
  `SqlInsertOrGet<T>(Row, Inserted)`, with `ON CONFLICT (key) DO NOTHING` and the find by key.
- **FR-008**: `CopyInAsync(rows)` MUST write the rows with binary COPY inside the session's transaction on PostgreSQL
  for a record generated under the Npgsql provider, through a writer the generator emits without reflection, skipping
  `[SqlGenerated]` columns, and MUST answer the number of rows written. On a table whose row-level security applies
  to the login, where PostgreSQL refuses `COPY … FROM`, it MUST copy into a temporary table and move the rows with
  one `INSERT … SELECT` in the same transaction (ADR-0174, amendment of 2026-12-21).
- **FR-009**: The copy MUST write each column with its PostgreSQL type: the one the property declares, else the
  column's type in the snapshot, else the type the provider infers from the value.
- **FR-010**: `CopyInAsync` on another provider, or for a record generated without the Npgsql provider, MUST insert
  the rows as `InsertManyAsync` does.
- **FR-011**: A keyed record MUST offer `DeleteManyAsync(keys)` and `UpdateManyAsync(keys, assignments)`, each one
  statement, answering the number of rows affected; on PostgreSQL the keys MUST be bound as one array per key column.
- **FR-012**: A keyed record without a version MUST offer `OverwriteManyAsync(rows)`; a versioned record MUST offer
  `UpdateManyAsync(rows)` that writes every row at its version or none, answering the rows as stored or the conflict
  error with `StaleRowsData` of the positions of the changed and the missing rows.
- **FR-013**: `UpdateManyAsync(rows)` and `OverwriteManyAsync(rows)` MUST be one statement on PostgreSQL, unless the
  record has an array column, and MUST refuse a key given twice before any statement is sent.
- **FR-014**: `[SqlRecord(FromStatement = nameof(Member))]` MUST name a static member of the record that returns a
  `SqlStatement` built from one fixed-text interpolated string; the statement MUST be registered for `db snapshot` to
  describe.
- **FR-015**: With a current snapshot that describes the statement, the generator MUST write one property per result
  column the record does not declare, its type mapped from the column's type and nullable when the description says
  the column can be NULL or does not say it cannot.
- **FR-016**: `db snapshot` on PostgreSQL MUST mark a result column that comes from the nullable side of an outer join
  as nullable, from the statement's generic plan.
- **FR-017**: The build MUST report `ELSQL063` as an error for an invalid `FromStatement`, and `ELSQL064` as a warning
  that stays a warning under `TreatWarningsAsErrors` when the snapshot is missing, stale, or does not describe the
  statement.
- **FR-018**: Every addition MUST work in an application published with NativeAOT and trimming.

## Success criteria

- **SC-001**: A handler that inserts a row with a taken e-mail address returns the declared error without a
  `try`/`catch`.
- **SC-002**: Copying 10 000 rows on PostgreSQL is at least ten times faster than inserting them one command per row,
  as `InsertManyAsync` did when this spec was written (measured numbers on the
  [SQL mapping](../docs/capabilities/sql-mapping.mdx) page). Since ADR-0179, `InsertManyAsync` sends one statement per
  chunk of rows on PostgreSQL and is within a few tens of percent of the copy; the copy stays the fastest call.
- **SC-003**: Changing the status of a set of orders is one statement whatever the number of keys.
- **SC-004**: A projection of a joined query has no property written by hand.

## Out of scope

- Mapping a check, foreign-key or exclusion constraint to a declared error.
- Answering a unique violation of a partial update, `InsertManyAsync` or `CopyInAsync` as a declared error.
- COPY of a result out of the database, and COPY with conflict handling (staging tables).
- An upsert of many rows.
- Describing statements on SQLite, and row records from a statement on SQLite.

## Decisions

- [ADR-0173](../docs/decisions/0173-unique-constraints-are-declared-errors.md): unique constraints are declared errors.
- [ADR-0174](../docs/decisions/0174-binary-copy-on-the-sql-session.md): binary COPY on the SQL session.
- [ADR-0175](../docs/decisions/0175-many-rows-by-key-are-one-statement.md): many rows are updated and deleted by
  key.
- [ADR-0176](../docs/decisions/0176-a-row-record-is-written-from-its-statement-s-description.md): a row record is
  written from its statement's description.
