---
type: Architecture Decision Record
title: "ADR-0289: Many rows of a SQL record are upserted in one set-based write"
description: "A SQL record that has UpsertAsync gets UpsertManyAsync(rows), which inserts or updates by key in one set-based write and refuses a key given twice; UpsertManyAsync(rows, clause) takes the caller's ON CONFLICT clause; a list is one statement over arrays whatever its length, a stream is staged through COPY; InsertManyAsync with a suffix keeps its behavior; reading the stored rows back is left out."
status: stable
---
# ADR-0289: Many rows of a SQL record are upserted in one set-based write

- Status: Accepted
- Date: 2026-12-27
- Related: [ADR-0174](0174-binary-copy-on-the-sql-session.md) (the copy and its staging),
  [ADR-0175](0175-many-rows-by-key-are-one-statement.md) (many rows by key),
  [ADR-0179](0179-many-rows-are-inserted-in-one-statement-per-chunk.md) (many rows over arrays, and the suffix),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (rows per tenant),
  [ADR-0249](0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md) (the
  bulk verbs of the EF tier), [ADR-0250](0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md) (the copy of a
  stream), [spec 0140](../../specs/0140-upsert-many-rows-on-the-sql-session.md)

## Context

The SQL session inserts many rows in one statement per chunk (ADR-0179) and copies them (ADR-0174), but it had no
set-based write that also updates. `InsertManyAsync` with a `DO UPDATE` suffix sends one insert per row, on purpose:
PostgreSQL refuses a statement whose `ON CONFLICT DO UPDATE` meets one row twice (SQLSTATE `21000`), and the suffix is
free text, so the session cannot know whether two rows of the list meet. One insert per row updates in turn and never
fails. The EF tier's `ExecuteUpsertAsync` is set-based, fails on a key given twice, matches on any unique index and takes
a stream.

The closest calls that exist do not cover it. `UpsertFromAsync` (ADR-0250) is set-based and matches on the key, but its rows
are a query's, so rows an application holds would first have to be copied into a table. `CopyInAsync` takes the
application's rows, but `COPY` has no conflict clause. `UpsertAsync` and `OverwriteManyAsync` (ADR-0175) take one row, or
only rows that are stored.

Two questions had to be answered: what a key given twice means, and how much of the EF tier's builder the SQL tier needs.

## Decision

1. **A call of its own.** Every SQL record that has `UpsertAsync` gets `UpsertManyAsync(rows)`, for a list and for an
   `IAsyncEnumerable<T>`, generated with the same conflict clause. A record with a version or a generated key has neither,
   so the call does not build. `InsertManyAsync` is unchanged with and without a suffix.
2. **A key given twice is refused** with `ArgumentException`, and nothing is stored. A list is compared in .NET before
   anything is sent, as `OverwriteManyAsync` does. On PostgreSQL the statement finds the rest, a stream's keys and keys
   only the database takes for equal, and its `21000` becomes the same exception.
3. **A list is one statement whatever its length**, `INSERT … SELECT * FROM unnest(…) AS src (…) ORDER BY key ON CONFLICT
   …`. One statement is what lets PostgreSQL find a key twice, and it needs no transaction around it. A stream, whose
   arrays would have to be collected, and a record with an array column, which `unnest` takes apart, are copied into the
   staging table of ADR-0174 and moved with the same clause.
4. **The rows are written in the order of the key**, so two upserts of the same rows take their locks in one order.
5. **The caller writes any other conflict clause.** `UpsertManyAsync(rows, $"ON CONFLICT (…) DO UPDATE SET … WHERE …")`
   exists for every SQL record and covers the EF builder's `Match`, `SetProperties`, `SetAllExcept`, `SetProperty`,
   `Where` and `DoNothing`. Its values are parameters. The clause is the caller's, so its `21000` is not translated.
6. **PostgreSQL first.** Off PostgreSQL, and for a record generated without the Npgsql provider, `UpsertManyAsync(rows)`
   upserts row by row in one transaction and compares all keys in .NET. The overload with a clause throws
   `NotSupportedException` there: row by row the clause would mean something else for two rows that meet, and
   `InsertManyAsync(rows, suffix)` already offers that.
7. **A tenant's rows stay a tenant's.** Rows are stamped and checked as by every insert. The generated clause updates a
   stored row of the same tenant only, so fewer rows stored than given means another tenant holds a key: the write is
   undone, behind a savepoint in a caller's transaction, and `TenantScopeViolationException` is thrown. A caller's clause
   that updates and never names the tenant column is refused before anything is sent.
8. **The stored rows are not read back.** With keys the application assigns, `FindManyAsync(keys)` in the same transaction
   reads them. Keys the database generates need `MERGE … RETURNING` (PostgreSQL 17) to match a returned row to its source,
   and an answer of its own, because a SQL record is immutable. Revisit when an application imports parents with generated
   keys.

## Consequences

Measured with `--filter "*SqlUpsertMany*"`: six columns, half the rows stored, 100,000 other rows in the table, medians of
ten writes on an Apple M4 Pro with .NET 11 and PostgreSQL 18 on the same machine. The machine was busy (load 28 → 38) and
the spread is wide, so the numbers give the order of magnitude:

| Rows | `InsertManyAsync` with `DO UPDATE` | `UpsertManyAsync(list)` | `UpsertManyAsync(stream)` | Allocated |
| --- | --- | --- | --- | --- |
| 10 | 0.8 ms | 0.6 ms | 3.4 ms | 32 KB → 9 KB, 11 KB |
| 1,000 | 22.5 ms | 8.9 ms | 9.7 ms | 2,918 KB → 220 KB, 58 KB |
| 10,000 | 976 ms | 53 ms | 61 ms | 29,157 KB → 2,060 KB, 480 KB |

At 10,000 rows the set-based write takes about an eighteenth of the time. At 10 it is level for a list, and a stream pays
about 3 ms for its temporary table.

- The insert over arrays names its columns (`AS src (…)`), so that the statement can be ordered. Its text changed once for
  every record, also for `InsertManyAsync`.
- A stream goes through the generated COPY writer and the staging table of the streamed `CopyInAsync` (ADR-0250); the
  upsert adds only its conflict clause to the move.
- A list of any length is bound as arrays, so its values are in memory twice while the call runs. A caller with more rows
  than that allows passes a stream.
- A record of key columns only has nothing to update. Its clause is `DO NOTHING`, so a key a stream yields twice is
  stored once and not reported.
- SQLite compares keys by .NET's equality alone: two spellings under a `NOCASE` collation update in turn there.

## Rejected alternatives

- **Make the `DO UPDATE` suffix of `InsertManyAsync` set-based.** A list with a key twice works today and would fail, and
  nothing in the text says which lists do.
- **Let the last row win.** It hides a mistake in the source, and for a stream it means a second sort in the staging
  table. A caller who wants it writes one `GroupBy`.
- **Chunks of 5,000 rows, as the insert has.** A key twice in different chunks would update in turn and in the same chunk
  fail: the result would depend on where a chunk ends.
- **Stage a long list too, from a threshold on.** The EF tier does. There the measured gain at 10,000 to 100,000 rows was
  within a tenth of the arrays' time, and a threshold is one more path to test. The caller's type says it: a list is in
  memory already, a stream is not.
- **A typed builder, as the EF tier has.** The SQL session keeps SQL as SQL; a second way to write a conflict clause would
  have to grow with every form the clause has.
