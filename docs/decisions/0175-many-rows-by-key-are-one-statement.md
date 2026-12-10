---
type: Architecture Decision Record
title: "ADR-0175: Many rows by key are one statement"
description: "A keyed SQL record gets DeleteManyAsync(keys) and UpdateManyAsync(keys, assignments) over the rows-by-keys texts of ADR-0157, and OverwriteManyAsync(rows) or, when versioned, UpdateManyAsync(rows): one UPDATE … FROM unnest(…) on PostgreSQL with one array per column, row by row in a savepoint elsewhere and for a record with an array column; the versioned write is all or none and answers concurrency.conflict with StaleRowsData, the positions of the changed and of the missing rows; a key given twice is refused."
status: stable
---
# ADR-0175: Many rows by key are one statement

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the key statements of one row),
  [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md) (the rows-by-keys texts this reuses),
  [ADR-0173](0173-unique-constraints-are-declared-errors.md), [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

The key statements write one row per call. A handler that archives a selection, marks a page of rows as read or saves
an edited grid loops over them, one round trip per row, and a versioned grid has no way to say "all of these at the
versions I read, or none". [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md) already loads rows by a set of keys
with one statement: one array parameter per key column on PostgreSQL (`= ANY(@id)`, `IN (SELECT * FROM unnest(…))`),
an expanded `IN` list elsewhere.

## Decision

1. **The delete and the partial update by a set of keys reuse the rows-by-keys texts.** `DeleteManyAsync(keys)` is
   `DELETE FROM t` with the same predicate; `UpdateManyAsync(keys, Order.Set.X(v))` is the partial update's assignments,
   its version increment, and the predicate. Both answer the number of rows affected; a key no row has is not an error;
   no key sends no statement. They compare no version, like the delete and the partial update by one key.
2. **Many whole rows are one `UPDATE … FROM unnest(…)` on PostgreSQL.** The generator writes one array parameter per key,
   assigned and version column, filled from the rows with each column's provider conversion, and
   `UPDATE t SET a = elarion_v.p1, …, version = version + 1 FROM unnest(@id, @a, …, @version) AS elarion_v(p0, p1, …)
   WHERE id = elarion_v.p0 AND version = elarion_v.pN RETURNING …`. The unnested columns get names of their own so the
   unqualified columns of the increment and of `RETURNING` stay the table's. `OverwriteManyAsync(rows)` (a record
   without a version) answers the number of rows written; `UpdateManyAsync(rows)` (a versioned record) answers the rows
   as stored, in the order given.
3. **All or none, with the stale rows named.** The versioned write runs behind a savepoint inside the session's
   transaction, or in a transaction of its own. When fewer rows come back than went in, it rolls back to the savepoint,
   loads the rows that were not written by key, and answers `concurrency.conflict` with `StaleRowsData { Changed,
   Missing }`: the zero-based positions, in the rows given, of the rows another writer changed and of the rows that are
   gone. The caller's transaction goes on. `StaleRowsData` lives in `Elarion.Abstractions` beside `ValidationErrorData`,
   registered in the framework's JSON context, so the error crosses the wire with its data.
4. **Row by row where one statement cannot.** SQLite has no array parameters, and `unnest` takes an array column's
   values apart into rows: there the write sends the record's one-row update once per row inside the same savepoint or
   transaction, with the same answers. The overwrite is all or none there too.
5. **A key given twice is refused** with `ArgumentException` before any statement: the database would write one of the
   two rows and the answer could not say which.

## Rejected alternatives

- **`UPDATE … FROM (VALUES (…), (…))` on PostgreSQL**: one parameter per value and a text per count of rows, so neither
  the plan cache nor the 65,535-parameter limit is on its side; arrays are one text whatever the count.
- **Reporting stale rows by key instead of position**: the key type is generated per record and a position works for
  every record and for the client that sent the grid; the caller has the rows to look the keys up.
- **Writing the rows that are current and reporting the rest**: a grid saved half is a state nobody chose; all or none
  is what the version is for. A caller that wants the partial write sends the rows one by one.
- **A batch of single-row commands on PostgreSQL** (`NpgsqlBatch`): still one statement per row on the server, and the
  stale rows need the same savepoint; the array form is one plan.
- **A predicate of the caller's for the update** (`UpdateWhereAsync`): a set-based update with any other predicate stays
  hand-written SQL (ADR-0058); the generator writes key predicates only.

## Consequences

- A handler that writes a selection sends one statement and gets a count, or the rows and a conflict it can answer.
- The generated mapper of a keyed record grows by the delete and update-by-keys texts, one `RowsByKeys` instance per
  text, and the writer of many rows.
- On SQLite the writes of many rows cost a round trip per row, as the loop they replace did, but are all or none.
