---
type: Architecture Decision Record
title: "ADR-0251: A query is read in batches through a cursor in the caller's transaction"
description: "QueryBatchesAsync<T>(query, batchSize = 10,000) on the SQL session reads a query through DECLARE … NO SCROLL CURSOR, one FETCH per batch and CLOSE at the end, in the caller's transaction, and hands out each batch only once it is read, so the loop body can write on the same connection; it refuses to run outside a transaction and on SQLite, and does not hold the cursor past the commit."
status: stable
---
# ADR-0251: A query is read in batches through a cursor in the caller's transaction

- Status: Accepted
- Date: 2026-12-21
- Related: [ADR-0250](0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md) (the insert from a query and
  the copy-in of a stream, which the loop body writes with; same spec),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (SQLite goes without, by name),
  [ADR-0158](0158-a-page-of-a-hand-written-statement.md) and
  [ADR-0168](0168-described-pages-and-null-orders-on-the-sql-tier.md) (keyset pages, the other way to read a large
  result), [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (the tenant setting),
  [ADR-0193](0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md) (how commands are sent),
  [spec 0091](../../specs/0091-insert-from-a-query-and-a-streamed-copy-in.md), the research note
  [Streaming rows to and from PostgreSQL](https://github.com/swimmesberger/Elarion/blob/feat/bulk-upsert-read-back/docs/research/2026-12-21-streaming-rows-to-and-from-postgresql.md)
  (sections "A cursor and FETCH n" and "Experiments", E-C and E-D)

## Context

The SQL session reads a query in two ways: `QueryAsync` buffers every row into a list, and `QueryUnbufferedAsync`
streams them from the socket. While a stream is open, Npgsql runs no other command on its connection ("A command is
already in progress", E-A), and inside an Elarion scope that connection is the session's only one. A job that reads rows,
transforms them in .NET and writes the result in the same transaction therefore has to buffer everything, or open a
second connection outside the unit of work, or write the cursor statements by hand. The published page said so: "This
thin API deliberately does not wrap the cursor". No ADR had decided that.

JDBC answers this with a fetch size: pgjdbc reads the whole result by default, and a fetch size becomes a portal read in
steps, which takes effect only outside autocommit, inside a transaction. PostgreSQL's `DECLARE … CURSOR` and `FETCH n`
give the same steps over SQL. The research note measured both. Reading 1,000,000 rows with `FETCH` 100, 1,000 and
10,000 took 14.7 s, 2.39 s and 1.60 s, against 1.58 s for one stream (E-C). `FETCH 10000`, a transform and a binary
`COPY` of each batch into another table, 100 times in one transaction, wrote 1,000,000 rows in 7.2 s (E-D). Between two
fetches the session was `idle in transaction`, holding its snapshot: dead rows in an unrelated table could not be
vacuumed until the commit (E-D).

## Decision

1. **A third read mode: `QueryBatchesAsync<T>(query, batchSize)`**, on the SQL session beside `QueryAsync` and
   `QueryUnbufferedAsync`, taking an interpolated statement or a `SqlStatement`, and answering an
   `IAsyncEnumerable<IReadOnlyList<T>>`. Batches, not rows: the job this is for writes per batch, and a caller who wants
   rows flattens with `SelectMany`.
2. **One cursor per enumeration.** `DECLARE elarion_batches_<n> NO SCROLL CURSOR FOR <query>` when the enumeration
   starts, with the query's parameters bound on that command. Then `FETCH <batchSize> FROM` it for each batch, and
   `CLOSE` when the enumeration ends, read to its end or left early. The name's number comes from a process-wide counter,
   so two enumerations on one connection, one nested in the other, do not clash.
3. **A batch is read before it is handed out.** Each `FETCH`'s reader is read to the end into a list and disposed
   before the batch is yielded, so the loop body has the connection: an insert from a query, `CopyInAsync` or any other
   statement runs between two batches, in the same transaction. Every batch comes from the snapshot of the `DECLARE`
   (all PostgreSQL cursors are insensitive), so what the loop body writes into the table being read is not read back.
4. **The caller's transaction, or a refusal.** A cursor without `WITH HOLD` exists only inside a transaction block.
   Inside a unit of work, a transactional session or an ambient `TransactionScope` the read uses that transaction.
   Without one it throws `InvalidOperationException`, saying to run it in a unit of work or a transaction, before
   anything is sent.
5. **Ten thousand rows a batch by default** (`SqlBatches.DefaultSize`). At 10,000 the research note's read cost
   what a stream costs (1.60 s against 1.58 s for 1,000,000 rows), and the batch, at a few hundred bytes a row, holds a
   few megabytes. At 1,000 the round trips add half; below that they dominate. The mapped read is faster, so what the
   server spends on storing each batch shows: about 40 ns a row, 27 % for rows of 20 bytes (measured in the plan of
   spec 0091).
6. **PostgreSQL only.** SQLite has no server-side cursor, so the read refuses it with `NotSupportedException` that
   names the provider, before any statement, and points at `QueryUnbufferedAsync` and keyset pages (ADR-0226).
7. **The tenant and row-level security as for `QueryAsync`.** The query is the caller's and is not rewritten. Under
   `EnforceTenantRows()` the session's tenant setting applies to every `FETCH`, so the forced policy filters the rows.
8. **Checked as any read.** A fixed-text query passed to it is described and checked at build time as the same query
   passed to `QueryAsync`. The module write check needs nothing: it is a read, and the loop body's writes are calls of
   their own.
9. **A failure is never hidden by the close.** The `CLOSE` runs when the enumeration is disposed, and a failure of it
   is swallowed. A cursor without `WITH HOLD` ends with its transaction anyway, and the usual reason a close fails is a
   transaction the caller's exception already aborted.

## Consequences

- Read, transform and write in one transaction is a loop over `QueryBatchesAsync` with ordinary writes in its body: no
  cursor statement, no second connection, no transaction of the call's own.
- What the read holds is the price of that loop, and the published page says so. Its snapshot lasts the whole
  transaction and holds back vacuum in every table of the database. The session sits `idle in transaction` while the
  loop body works, so `idle_in_transaction_session_timeout` applies. `cursor_tuple_fraction` (0.1 by default) makes the
  planner prefer a plan that starts fast. Each batch is a round trip, and the command timeout applies to each `FETCH`,
  not to the read.
- **Against keyset pages** (`QueryKeysetPageAsync`), which hold nothing between pages and restart from the last key,
  the read in batches is the choice when the batches must share one snapshot, when the query has no unique sort key, or
  when the query is a costly sort or join that should not run again per page. When the rows can move in SQL, an insert
  from a query does it without a round trip per batch (3.0 s against 7.2 s in E-D).
- An early `break` inside a transaction costs a `CLOSE`. Leaving `QueryUnbufferedAsync` early there reads the rest of
  the result, because a cancel would abort the transaction.
- The test fixture's statement log lists a `FETCH` repeated five times as a repeated statement. A test around a read of
  five batches or more allows for it.
- The query's parameters are bound on the `DECLARE`, which PostgreSQL accepts, and two enumerations open on one connection
  have cursors of their own; the tests of spec 0091 hold both.

## Rejected alternatives

- **A transaction of the call's own outside a unit of work.** The loop body's writes would run on the same connection
  inside it without knowing it. They would commit when the enumeration ends, and roll back with an exception from the
  read, against the session's promise that a write runs in the transaction its scope declared. A pure read without
  writes is better served by `QueryUnbufferedAsync` anyway.
- **`WITH HOLD`**, so the read needs no transaction. The `COMMIT` copies the whole remaining result into memory or a
  temporary file on the server (410–661 ms for 1,000,000 rows, E-D2), which gains nothing over buffering it in the
  client. The held cursor also outlives the transaction and must be closed before a pooled connection goes back.
- **A portal with a row limit**, as pgjdbc binds one (Execute with a maximum row count). Npgsql does not expose it, and
  it would need the provider's protocol in a provider-neutral package.
- **Rows instead of batches** (`IAsyncEnumerable<T>` fetched in steps underneath). The connection would not be free at
  a point the caller can see, so the loop body could not safely write. A batch boundary is that point.
- **A fetch size option on `QueryUnbufferedAsync`.** One call would then sometimes need a transaction and sometimes
  hold the connection, depending on an argument. Different costs get different names.
- **Leaving it hand-written**, as the page said. The cursor name, the close on an early exit, the mapping of each
  fetch and the transaction check are each small and each easy to get wrong, and the read, transform and write loop is
  the one that needs it.
- **An emulation on SQLite** by `LIMIT`/`OFFSET` or by buffering. Neither gives one snapshot and a free connection at
  the same cost; SQLite goes without, by name.
