---
type: Architecture Decision Record
title: "ADR-0173: Unique constraints are declared errors"
description: "[SqlUnique(constraint, typeof(Error))] maps a unique constraint or index of a record's table to a declared error; InsertAsync, UpsertAsync, UpdateAsync(row), OverwriteAsync and InsertOrGetAsync of such a record answer Result<T, TError…> and build the error from the row; on PostgreSQL in a transaction the statement runs behind a savepoint sent in the same round trip; an unmapped violation and the writes without a whole row still throw; the snapshot records constraints by name (ELSQL060 to ELSQL062); InsertOrGetAsync inserts or returns the row with the key."
status: stable
---
# ADR-0173: Unique constraints are declared errors

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0170](0170-declared-errors-are-the-cases-of-the-result.md) (the result union this answers),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the key statements it extends),
  [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot that records
  the constraints), [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

A handler that inserts a client with a taken e-mail address gets a `PostgresException` with SQLSTATE `23505`, or a
`SqliteException` with error 19, and translates it by hand into the error the caller should see: it catches the
provider's exception, compares a constraint name it typed again, and builds the error. The constraint is in a
migration script, the name in a string, the error in the handler, and nothing ties them together. On PostgreSQL the
violation also aborts the unit of work's transaction, so a handler that wants to go on must have set a savepoint
before the statement.

[ADR-0170](0170-declared-errors-are-the-cases-of-the-result.md) made a handler's own errors the cases of its result.
A unique violation is the most common of them, and the SQL tier sends the statement, knows the record and its table,
and since [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) has the schema
snapshot to check a name against.

## Decision

1. **The record maps the constraint.** `[SqlUnique("ux_clients_email", typeof(ClientEmailTaken))]` on the record, once
   per constraint, maps a unique constraint or unique index of the record's table, by the name the database knows, to
   a type marked `[DeclaredError]`. A record maps at most six, the declared errors a result holds; each constraint and
   each error type once, so the cases tell the constraints apart.
2. **The error is built from the row.** The generator takes the widest accessible constructor of the error whose
   parameters each match a property of the record by name (case ignored) with an implicit conversion, and sets each
   required member the same way; a parameterless error needs nothing. A property that may be null does not fill a
   parameter that may not. A mapping it cannot build is `ELSQL060`, with the reason.
3. **The writes that send a whole row answer the union.** `InsertAsync`, `UpsertAsync`, the versioned
   `UpdateAsync(row)`, `OverwriteAsync(row)` and `InsertOrGetAsync(row)` of a record with a mapping return
   `Result<T, TError1, …>` with the mapped errors in declaration order; their other answers are unchanged (the row,
   the not-found and conflict errors as the `AppError` case). A partial update, `InsertManyAsync` and `CopyInAsync` keep
   throwing: they have no whole row to build the error from, and a bulk write that fails on one row is a load error,
   not a case a caller handles.
4. **The statement runs behind a savepoint in the same round trip.** On PostgreSQL inside a transaction the statement
   is sent as `SAVEPOINT elarion_unique; statement; RELEASE SAVEPOINT elarion_unique`, one command; the reader skips
   the savepoint's empty result. A mapped violation is followed by `ROLLBACK TO SAVEPOINT`, which leaves the transaction
   as it was before the statement. Without a transaction, and on SQLite, which rolls back only the failed statement, no
   savepoint is needed.
5. **The violation is matched by name.** PostgreSQL reports `23505` with the constraint's name (for a unique index, the
   index's name). SQLite reports `UNIQUE constraint failed:` with `index 'name'` for an index over an expression and
   `table.column, …` otherwise; on the failure path the table and columns are compared with each mapped index's
   `pragma_index_info`. A violation of a constraint not mapped is rethrown, as is every other error.
6. **The snapshot records constraints by name.** Each table gets `uniqueConstraints`: name, columns (none for an
   expression), primary, partial; on PostgreSQL from `pg_index`, named by the constraint an index backs; on SQLite from
   `PRAGMA index_list`. `ELSQL061` (a warning, like ELSQL030 and ELSQL041, because the snapshot may lag the scripts) is a
   constraint the table does not have, and says to run `db snapshot` when the snapshot predates constraint names;
   `ELSQL062` (an error) is a constraint the snapshot records for another table, which a write to this table never
   violates.
7. **`InsertOrGetAsync(row)` inserts or returns the row with the key.** For a keyed record whose key is not generated:
   `INSERT … ON CONFLICT (key) DO NOTHING RETURNING`, then the find by key when nothing came back, answering
   `SqlInsertOrGet<T>(Row, Inserted)`. A row deleted between the two is tried once more; a second miss throws, because
   only a concurrent delete, or a repeatable-read snapshot that cannot see the committed row, gets there.

## Rejected alternatives

- **A convention from the constraint name** (`ux_clients_email` answers `ClientsEmailTaken`): saves one attribute and
  hides the link it is meant to show; a renamed index would silently stop answering.
- **The attribute on the error type** (`[UniqueViolation("ux_clients_email")]`): the error then knows a table of one
  module's schema, and a contract assembly would carry storage names. The record is where the table already is.
- **Catching and translating in a pipeline decorator**: the decorator does not know the row, so it cannot build the
  error's data, and the handler's return type would not name the case.
- **A separate `SAVEPOINT` command**: one more round trip on every guarded write inside a unit of work, the common
  case.
- **`ON CONFLICT ON CONSTRAINT … DO NOTHING` and reading what was not inserted**: needs a constraint, not an index (an
  index over an expression cannot be named there), handles one constraint per statement, and leaves the update cases
  out.
- **A union for every write of the record**: a partial update has no row to build the error from, and widening
  `InsertManyAsync` to per-row results is a different feature.

## Consequences

- A handler with a mapped constraint returns the write's result as its own: the declared error reaches the caller
  without code in the handler, and the schema and the client describe it (ADR-0170).
- The generated non-generic `InsertAsync` must be found before the generic one: it is when the caller's namespace
  contains the record's, or when both are imported in the same scope. Otherwise the generic one answers `T` and the
  assignment to the union does not compile.
- On SQLite a constraint is named by its index. A `UNIQUE` table constraint gets an automatic name
  (`sqlite_autoindex_…`), so a mapped one is declared with `CREATE UNIQUE INDEX name`; a primary key over the rowid
  has no index to name.
- A record from the schema builds its error from the properties it declares, since the generated ones are not known
  when the mapping is read.
- The guarded text differs from the plain one, so a command listener sees the savepoint in it.
