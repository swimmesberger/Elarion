---
type: Architecture Decision Record
title: "ADR-0179: Many rows are inserted in one statement per chunk"
description: "InsertManyAsync sends one INSERT … SELECT * FROM unnest(…) per chunk of 5,000 rows on PostgreSQL for a record without an array column, a DbBatch of single-row inserts per chunk of 1,000 where the provider has one, and one reused command per row elsewhere; a suffix other than DO NOTHING takes the batch; several chunks share a transaction of their own. The keys ByKeys makes hold the values they were given, so a set-based statement binds an array or a list of them as its array parameter without a copy."
status: stable
---
# ADR-0179: Many rows are inserted in one statement per chunk

- Status: Accepted (implemented 2026-12-09)
- Date: 2026-12-09
- Related: [ADR-0051](0051-postgresql-bulk-insert.md), [ADR-0174](0174-binary-copy-on-the-sql-session.md) (copy-in),
  [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md) (rows by keys),
  [ADR-0175](0175-many-rows-by-key-are-one-statement.md) (many rows by key as one statement),
  [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

The benchmark of idiomatic Elarion.Sql against idiomatic EF Core on PostgreSQL found two gaps. `InsertManyAsync` sent
one command per row: 1,000 rows took twice as long as EF Core's `SaveChanges`, which batches. The set-based delete and
update by keys allocated 1.3 to 1.8 times what EF Core's `ExecuteDelete` and `ExecuteUpdate` allocate for 1,000 keys,
because `ByKeys` built an array of key structs, and the statement then copied it into an array of values for the
parameter.

## Decision

1. **PostgreSQL inserts many rows as one statement per chunk.** For a record without an array column, the generator
   writes `INSERT INTO t (…) SELECT * FROM unnest(@a, @b, …)`, with one array parameter per column that is not
   `[SqlGenerated]`, filled from the rows with each column's provider conversion, like the update of
   [ADR-0175](0175-many-rows-by-key-are-one-statement.md). `ISqlRecord<T>.InsertMany` exposes it through the
   `SqlManyRows<T>` writer the update already uses. `InsertManyAsync` sends one statement per 5,000 rows. The text is
   the same for every count, so the server prepares it once.
2. **A batch of single-row inserts where unnest does not hold.** A record with an array column (`unnest` would take its
   values apart into rows), a record generated without Npgsql, and a suffix that does not end in `DO NOTHING` take a
   `DbBatch` of the one-row insert, 1,000 rows per batch, where the provider has `DbBatch`. `ON CONFLICT … DO UPDATE`
   fails when one statement touches a row twice. In a batch, each row is its own statement and the rows apply in turn,
   as they did before. `DO NOTHING` skips a key given twice inside one statement, so it keeps the array form.
3. **One reused command per row elsewhere.** A provider without `DbBatch` (Microsoft.Data.Sqlite) sends one command,
   its parameters bound again per row, inside one transaction. SQLite has no round trip to save; the transaction is what
   saves the time.
4. **Several chunks are all or none.** When the rows take more than one chunk and no transaction is given, the write
   runs in a transaction of its own. A given transaction, or the session's unit of work, is joined. One chunk needs no
   transaction of its own: it is one statement, or one batch, which the server applies atomically. The row count, the
   suffix, the converters, enums, JSON and `[SqlEmbedded]` columns behave as before. An array, or a `List<T>`, is
   sliced without a copy; any other sequence is read one chunk at a time into a pooled buffer.
5. **The keys of `ByKeys` hold their values.** `ByKeys(values)` answers a `SqlKeys<TKey>`, a read-only list of keys. It
   holds an array or a `List<T>` of values as it is, and copies any other sequence into an array once. For a one-column
   key, the generated statement binds the values as its array parameter. They are bound without a copy when the column
   has no converter; a converted key fills one array of provider values. A key without values (a composite key, or keys
   from `ToList` of key structs) binds as before. Where the keys expand into an `IN` list (SQLite), the keys of the
   values are made into a pooled array for the binding and returned after it, so a statement copies none of them into
   an array of its own; the values are still read when the statement runs.

`CopyInAsync` stays the fastest way to load many rows on PostgreSQL. It does not take a suffix, and it does not run in
a batch, so `InsertManyAsync` stays the call that does.

## Consequences

- 1,000 rows of a nine-column record: 7.1 ms with unnest, 20.3 ms as a batch, 124.7 ms one command per row. EF Core's
  `SaveChanges` took 47.8 ms and copy-in 6.9 ms. 100,000 rows: 692 ms with unnest, 2.0 s as a batch, 14.1 s one per
  row. EF Core took 2.7 s and copy-in 595 ms. All were measured on a native PostgreSQL 18 on the same machine
  (`SqlVersusEfCoreBatchInsertBenchmarks`). The unnest form allocates 140 KB for 1,000 rows; the batch allocates
  3.3 MB, one parameter object per value.
- `ByKeys` answers `SqlKeys<TKey>` instead of `TKey[]`: code that read `.Length` reads `.Count`, and code that needed
  an array calls `ToArray()`. A list given to `ByKeys` is read when the statement runs, not when the keys are made.
- The insert depends on the record being generated under Npgsql for the array form, as the update of ADR-0175 does.

## Rejected alternatives

- **A batch on PostgreSQL for every record**: one statement per row on the server, and one parameter object per value.
  It was measured at three times the time of unnest for 1,000 rows and at 23 times its allocations.
- **Multi-row `VALUES (…), (…)`**: one text per count of rows, and one parameter per value against the limit of 65,535.
  The array form is one text.
- **Copy-in inside `InsertManyAsync`**: copy-in takes no `ON CONFLICT` suffix, and one row that exists fails the whole
  copy. The two calls stay separate, and the documentation sends bulk loads to copy-in.
- **Keeping the array return of `ByKeys` and caching the value array beside it**: the values would be copied out of
  the keys for every statement, or cached on a type that is an array. A list type of its own carries them.
- **Chunks of the same size for both forms**: a batch of 5,000 single-row inserts holds 5,000 commands and their
  parameters in memory at once. The array form holds one array per column.
