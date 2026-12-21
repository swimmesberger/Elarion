---
type: Research note
title: "Streaming rows to and from PostgreSQL: socket streaming, cursors, keyset pages, one COPY or chunks, and an INSERT … SELECT helper"
description: "What a large read and a large streamed write hold on the client, on the server and on the connection with Npgsql 10 and EF Core 10 on PostgreSQL 17 (socket streaming, DECLARE/FETCH, the protocol's row limit, pgjdbc's fetch size, keyset pages, EF Core's internal buffering; one binary COPY for a whole upload against chunked calls, with backpressure from Kestrel to the server and the timeouts on the way), with experiments, and what an INSERT … SELECT helper on the SQL tier could add; input for the published bulk page and a later spec."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T16:30:00Z }
status: draft
stale_after: 2027-12-31
sources:
  - https://www.postgresql.org/docs/17/protocol-flow.html#PROTOCOL-FLOW-EXT-QUERY
  - https://www.postgresql.org/docs/17/protocol-flow.html#PROTOCOL-FLOW-PIPELINING
  - https://www.postgresql.org/docs/17/sql-declare.html
  - https://www.postgresql.org/docs/17/runtime-config-query.html#GUC-CURSOR-TUPLE-FRACTION
  - https://www.postgresql.org/docs/17/monitoring-stats.html#MONITORING-PG-STAT-ACTIVITY-VIEW
  - https://www.postgresql.org/docs/17/monitoring-stats.html#WAIT-EVENT-CLIENT-TABLE
  - https://www.postgresql.org/docs/17/routine-vacuuming.html#VACUUM-FOR-SPACE-RECOVERY
  - https://www.postgresql.org/docs/17/routine-vacuuming.html#VACUUM-FOR-WRAPAROUND
  - https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-STATEMENT-TIMEOUT
  - https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-TRANSACTION-TIMEOUT
  - https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-IDLE-IN-TRANSACTION-SESSION-TIMEOUT
  - https://www.postgresql.org/docs/17/explicit-locking.html
  - https://www.postgresql.org/docs/17/sql-insert.html
  - https://github.com/postgres/postgres/blob/f5dd479799f98df24d1e313e09bd62e90dfdb8c8/src/backend/tcop/postgres.c#L514-L601
  - https://www.sqlite.org/lang_upsert.html
  - https://www.npgsql.org/doc/performance.html#reading-large-values
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlBinaryImporter.cs#L55-L63
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlWriteBuffer.cs#L36-L58
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlWriteBuffer.cs#L92-L93
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlWriteBuffer.cs#L125-L153
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlReadBuffer.cs#L91-L92
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L1906-L1910
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L2861-L2882
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L2899-L2903
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlCommand.cs#L1114
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlDataReader.cs#L1081-L1103
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnection.cs#L1138-L1155
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnectionStringBuilder.cs#L950-L960
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnectionStringBuilder.cs#L1166-L1201
  - https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlOperationInProgressException.cs
  - https://learn.microsoft.com/en-us/ef/core/performance/efficient-querying#buffering-and-streaming
  - https://learn.microsoft.com/en-us/ef/core/querying/single-split-queries#characteristics-of-split-queries
  - https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore/Query/QueryCompilationContext.cs#L75
  - https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore/Storage/ExecutionStrategy.cs#L161-L168
  - https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore.Relational/Query/RelationalShapedQueryCompilingExpressionVisitor.ShaperProcessingExpressionVisitor.cs#L217-L220
  - https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore.Relational/Storage/RelationalCommand.cs#L754-L760
  - https://github.com/dotnet/efcore/issues/29897#issuecomment-7151680302
  - https://github.com/dotnet/efcore/issues/27320
  - https://jdbc.postgresql.org/documentation/query/#getting-results-based-on-a-cursor
  - https://github.com/pgjdbc/pgjdbc/blob/REL42.7.15/pgjdbc/src/main/java/org/postgresql/jdbc/PgStatement.java#L470-L480
  - https://github.com/pgjdbc/pgjdbc/blob/REL42.7.15/pgjdbc/src/main/java/org/postgresql/core/v3/QueryExecutorImpl.java#L2190-L2202
  - https://github.com/pgjdbc/pgjdbc/blob/REL42.7.15/pgjdbc/src/main/java/org/postgresql/core/v3/QueryExecutorImpl.java#L2904-L2945
  - https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options#minimum-request-body-data-rate
  - https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options#maximum-request-body-size
  - https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs#L20-L30
  - https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs#L349-L360
  - https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/Internal/Http/MessageBody.cs#L203-L258
  - https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Insert.cs#L443-L446
  - https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Insert.cs#L1719-L1723
  - https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Insert.cs#L2015-L2018
  - https://www.jooq.org/doc/latest/manual/sql-building/sql-statements/insert-statement/insert-select/
  - https://www.jooq.org/javadoc/3.19.37-SNAPSHOT/org.jooq/org/jooq/InsertValuesStep22.html
  - https://github.com/DapperLib/Dapper/blob/main/Readme.md
---

# Streaming rows to and from PostgreSQL

## The question

Asked on 2026-12-21, while the bulk verbs of
[ADR-0249](../decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md)
were in review: when many rows move between a .NET application and PostgreSQL as a stream, what is better, and why?

1. **Reads.** Socket streaming (an Npgsql `DbDataReader`, EF Core's `AsAsyncEnumerable()`), a cursor or fetch size
   (`DECLARE … CURSOR` / `FETCH n`, the protocol's row limit, pgjdbc's `setFetchSize`), or keyset pages.
2. **Writes**, the actual case: rows streamed from a user (an HTTP upload, a parsed file), transformed, and written.
   One `ExecuteInsertAsync(IAsyncEnumerable)`, which is one binary `COPY` for the whole stream; chunked calls; or the
   SQL tier's `CopyInAsync`.
3. **An `INSERT … SELECT` helper** for the SQL tier, to move rows from table to table without a client round trip.

The versions are those this repository builds against (`Directory.Packages.props`): Npgsql 10.0.3, EF Core 10.0.16,
Npgsql's EF Core provider 10.0.3. The server in the experiments is PostgreSQL 17.12. Source links are pinned to the
Npgsql tag `v10.0.3`, the tip of EF Core's and ASP.NET Core's `release/10.0` branches and of PostgreSQL's
`REL_17_STABLE` on 2026-12-21, and pgjdbc's tag `REL42.7.15`. [Experiments](#experiments) has the setup; numbers in
the text carry the experiment's letter, as (E-A).

## Reads

### What Npgsql sends: one Execute with no row limit

The extended query protocol lets a client cap the rows one Execute returns: Execute carries "a maximum result-row
count (zero meaning "fetch all rows")", and a portal that stops at the cap answers PortalSuspended, after which "another
Execute should be issued against the same portal"
([protocol flow](https://www.postgresql.org/docs/17/protocol-flow.html#PROTOCOL-FLOW-EXT-QUERY)). Npgsql never uses
the cap. Every command it sends is written with `WriteExecute(0, …)`
([`NpgsqlCommand.cs` L1114](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlCommand.cs#L1114)), and a
PortalSuspended message is treated as "Internal Npgsql bug: unexpected value"
([`NpgsqlConnector.cs` L1906–L1910](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L1906-L1910)).
Npgsql exposes no fetch size, and there is none to set through EF Core.

### Socket streaming

The query runs once and the server produces rows as fast as the client accepts them. It does not send the whole
result up front: it writes until the socket buffers between the two processes are full, then blocks.

**On the client.** Npgsql reads through its read buffer, 8,192 bytes by default and at least 4,096
([`NpgsqlReadBuffer.cs` L91–L92](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlReadBuffer.cs#L91-L92);
`Read Buffer Size`,
[`NpgsqlConnectionStringBuilder.cs` L1166–L1185](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnectionStringBuilder.cs#L1166-L1201)).
A row larger than the buffer gets an "oversize buffer", unless the command runs with
`CommandBehavior.SequentialAccess`, under which "the same 8K read buffer will be used regardless of the row's total
size", the columns read in order and each once ([Npgsql performance](https://www.npgsql.org/doc/performance.html#reading-large-values)).
Reading 1,000,000 rows of six columns (128 MB of table) allocated less than 1 MB in the reader itself (E-A, E-C):
the memory a stream costs is what the application keeps of each row.

**On the server.** While the application does not read, the backend is `active` and waits in `Client`/`ClientWrite`
("Waiting to write data to the client",
[wait events](https://www.postgresql.org/docs/17/monitoring-stats.html#WAIT-EVENT-CLIENT-TABLE)), and its
`backend_xmin` is set for the whole statement (E-A). A statement's snapshot holds back cleanup: "the row version must
not be deleted while it is still potentially visible to other transactions"
([vacuuming](https://www.postgresql.org/docs/17/routine-vacuuming.html#VACUUM-FOR-SPACE-RECOVERY)), and the manual's
remedy for a held horizon is to find rows in `pg_stat_activity` "where `age(backend_xid)` or `age(backend_xmin)` is
large" ([wraparound](https://www.postgresql.org/docs/17/routine-vacuuming.html#VACUUM-FOR-WRAPAROUND)). Measured: with
a reader paused after 10 rows, `VACUUM` of an unrelated table reported its 10,000 deleted rows "dead but not yet
removable"; once the reader finished, the same `VACUUM` removed them (E-A). The horizon is the whole database's, not
the read table's.

**The plan does not change this.** A sequential scan delivered its first row after 4 ms; a sort of the same table
after about a second, the sort finished before the first row (E-A). In both cases the backend then waited in
`ClientWrite` with `backend_xmin` set: a plan that must finish first (sort, hash aggregate) moves the work before the
first row, and the snapshot is held until the last row is read either way.

**Timeouts.** `statement_timeout` "is measured from the time a command arrives at the server until it is completed by
the server" ([client settings](https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-STATEMENT-TIMEOUT)),
so it counts the time a slow reader takes. While the backend is blocked writing to the client, though, it acts only on
a termination: `ProcessClientWriteInterrupt` handles `ProcDiePending` and nothing else, so as not to "lead to loss of
protocol sync" ([`postgres.c` L560–L601](https://github.com/postgres/postgres/blob/f5dd479799f98df24d1e313e09bd62e90dfdb8c8/src/backend/tcop/postgres.c#L514-L601)).
With `statement_timeout = 2s` and a reader paused for 5 s, nothing happened during the pause; after the reader
resumed it read 31,940 more rows, the data already in the socket buffers, about 4 MB, and then got `57014 canceling
statement due to statement timeout` (E-B). On the client, Npgsql's `Command Timeout` (30 s by default,
[L950–L960](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnectionStringBuilder.cs#L950-L960)) is
set on the read and write buffers at the start of each operation
([`NpgsqlConnector.cs` L2899–L2903](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L2899-L2903)),
so it bounds each wait for data, not the whole read: with `Command Timeout=1` a reader that paused 1.5 s four times
read all 1,000,000 rows, and a query that took 2 s before its first row timed out after 1.02 s (E-I).

**On the connection.** The connection runs nothing else until the reader is consumed or disposed. Starting a command
while the connector is `Executing`, `Fetching` or `Copy` throws `NpgsqlOperationInProgressException`
([`NpgsqlConnector.cs` L2861–L2882](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L2861-L2882);
[the exception](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlOperationInProgressException.cs):
"Thrown when trying to use a connection that is already busy performing some other operation"). Npgsql has no
equivalent of SQL Server's MARS; no Npgsql documentation page says so in one sentence, the source does. Reproduced
with a raw reader and with EF Core: a command inside `await foreach (… AsAsyncEnumerable())` on the same context failed
with "A command is already in progress: SELECT b.id, …" (E-A, E-F).

**Leaving early.** Disposing a reader before its end consumes the remaining rows: `Close` calls `Consume`
([`NpgsqlDataReader.cs` L1081–L1103](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlDataReader.cs#L1081-L1103)).
Breaking out after 10 of 1,000,000 rows, the dispose took 1,470 ms; with `NpgsqlCommand.Cancel()` before the dispose,
3 ms (E-A2). A `break` from `await foreach` over a stream reads the rest of the result unless the command is
cancelled.

### EF Core's internal buffering

`AsAsyncEnumerable()` streams through the same reader, with one trap, which the EF Core documentation names: "In
certain situations, EF will itself buffer the resultset internally, regardless of how you evaluate your query", when
a retrying execution strategy is in place ("to make sure the same results are returned if the query is retried
later"), and when a split query is used, "unless MARS (Multiple Active Result Sets) is enabled on SQL Server"
([efficient querying](https://learn.microsoft.com/en-us/ef/core/performance/efficient-querying#buffering-and-streaming);
for split queries also [their characteristics](https://learn.microsoft.com/en-us/ef/core/querying/single-split-queries#characteristics-of-split-queries)).
In EF Core 10's source:

- the query is compiled as buffering when `ExecutionStrategy.Current?.RetriesOnFailure ??
  dependencies.IsRetryingExecutionStrategy`
  ([`QueryCompilationContext.cs` L75](https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore/Query/QueryCompilationContext.cs#L75));
- a buffering query gets reader columns
  ([shaper L217–L220](https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore.Relational/Query/RelationalShapedQueryCompilingExpressionVisitor.ShaperProcessingExpressionVisitor.cs#L217-L220)),
  and a command with reader columns wraps its reader in a `BufferedDataReader` and initializes it before returning
  ([`RelationalCommand.cs` L754–L760](https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore.Relational/Storage/RelationalCommand.cs#L754-L760)),
  which reads the whole result;
- `RetriesOnFailure` is true when no strategy is running or the running one is this one
  ([`ExecutionStrategy.cs` L161–L168](https://github.com/dotnet/efcore/blob/8fc973b29e5f9a8bd1ac8a27d79fabe10333a438/src/EFCore/Storage/ExecutionStrategy.cs#L161-L168)),
  so a query inside the application's own `strategy.ExecuteAsync(…)`, the pattern a user transaction needs under
  retries, still buffers.

Measured with `EnableRetryOnFailure()`: the first of 1,000,000 rows arrived after 850–946 ms, with 236 MB allocated and
about 192 MB live by then; without it, after 12–19 ms with nothing allocated yet (E-F). Npgsql has no MARS, so on
PostgreSQL a split query always buffers. Elarion's bulk verbs run none of their commands through the execution
strategy (`BeginOwnTransactionAsync` in
[`BulkWriteExecutor.cs`](../../src/Elarion.EntityFrameworkCore.BulkOperations/BulkWriteExecutor.cs)), so a stream they
write is neither buffered nor retried; Elarion does not enable a retrying strategy itself.

### A cursor and FETCH n

`DECLARE` names a portal the client can fetch from in steps. Without `WITH HOLD` "PostgreSQL reports an error if such
a command is used outside a transaction block"; with it, "the rows represented by a held cursor are copied into a
temporary file or memory area" when the creating transaction commits
([DECLARE](https://www.postgresql.org/docs/17/sql-declare.html)). The planner plans a cursor for fast start:
`cursor_tuple_fraction` is 0.1 by default, biasing toward plans that "retrieve the first few rows quickly while perhaps
taking a long time to fetch all rows"
([query planning](https://www.postgresql.org/docs/17/runtime-config-query.html#GUC-CURSOR-TUPLE-FRACTION)).

What it changes against socket streaming:

| | Socket streaming | `FETCH n` in a transaction |
|---|---|---|
| Client memory | the read buffer, and what the application keeps | the same; a batch is read as a result, not held unless the application holds it |
| Round trips | one | one per batch: 1,000,000 rows took 1,001 trips with `FETCH 1000` (E-C) |
| Time for 1,000,000 rows (E-C) | 1.58 s | `FETCH 100` 14.7 s, `FETCH 1000` 2.39 s, `FETCH 10000` 1.60 s |
| Other commands between batches | no | **yes**: the connection is idle between fetches |
| Server state between batches | `active`, `ClientWrite` | `idle in transaction`, `ClientRead` (E-D) |
| Snapshot | until the last row | until the transaction ends, `backend_xmin` set and, once it writes, `backend_xid` too (E-D) |
| Timeouts that apply | `statement_timeout` (deferred while blocked) | `idle_in_transaction_session_timeout` while the application works between fetches ([client settings](https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-IDLE-IN-TRANSACTION-SESSION-TIMEOUT)), `transaction_timeout` |

The one thing only a cursor gives is the connection between batches. Read, transform and write on one connection in
one transaction works: `FETCH 10000`, transform, binary `COPY` of the batch into another table, 100 times, then
commit, wrote 1,000,000 rows in 7.2 s (E-D). The cost is a transaction as long as the whole job, holding the snapshot
(the unrelated table's dead rows again not removable, E-D) and the write locks. A server-side
`INSERT … SELECT` with the same transform took 3.0 s (E-D), the rows never leaving the server.

`WITH HOLD` takes the snapshot problem away after the commit and pays at the commit: declaring a held cursor over
1,000,000 rows took 6–25 ms, the `COMMIT` that materialized them 410–661 ms; afterwards the idle session held no
`backend_xmin` (E-D2). The copy goes to memory or a temporary file and lives until `CLOSE` or the session's end, so a
pooled connection must close it.

**pgjdbc, for comparison.** pgjdbc's documentation: "By default, the driver collects all the results for the query at
once", and a fetch size takes effect only when the connection uses the V3 protocol, "the `Connection` must not be in
autocommit mode", the statement is `TYPE_FORWARD_ONLY`, and the query is a single statement
([pgjdbc, cursor](https://jdbc.postgresql.org/documentation/query/#getting-results-based-on-a-cursor)). The 42.7.15
source is slightly wider than the page: it also sets the forward cursor when the server is already in a transaction
with autocommit on, and never for a scrollable or holdable result set
([`PgStatement.java` L470–L480](https://github.com/pgjdbc/pgjdbc/blob/REL42.7.15/pgjdbc/src/main/java/org/postgresql/jdbc/PgStatement.java#L470-L480)).
It does not send `DECLARE`: it binds a named portal (`C_n`) and sends Execute with the fetch size as the row limit
([`QueryExecutorImpl.java` L2190–L2202](https://github.com/pgjdbc/pgjdbc/blob/REL42.7.15/pgjdbc/src/main/java/org/postgresql/core/v3/QueryExecutorImpl.java#L2190-L2202)),
and each further batch is Execute, Sync and a flush, one round trip
([L2904–L2945](https://github.com/pgjdbc/pgjdbc/blob/REL42.7.15/pgjdbc/src/main/java/org/postgresql/core/v3/QueryExecutorImpl.java#L2904-L2945)).
So JDBC's fetch size is a cursor with the same transaction requirement; its reason to exist is that the driver
otherwise buffers the whole result, which Npgsql does not.

### Keyset pages

Each page is its own statement, `WHERE key > @last ORDER BY key LIMIT n`, so each holds a snapshot only while it
runs; nothing is held between pages, the connection is free, and a failed job restarts from the last key it wrote. On
1,000,000 rows with an index on the key: pages of 1,000 took 2.49 s, pages of 10,000 1.27 s, against 1.58 s for one
stream (E-C). Elarion has keyset pages on both tiers (`QueryKeysetPageAsync` on the SQL tier,
[`SqlPagingExtensions.cs`](../../src/Elarion.Sql/SqlPagingExtensions.cs)).

The price is consistency. Under READ COMMITTED each page sees the data as of its own start: a row inserted behind the
last key is not read, and a row whose key changes may be read twice or not at all. One consistent view over all pages
needs REPEATABLE READ around them, one snapshot for the transaction, which brings the long snapshot back; a cursor in
that transaction costs the same and has no index requirement.

### When to use which

| Case | Choice | Why |
|---|---|---|
| Export to a sink that keeps up (an HTTP response, a file, a channel), nothing else on the connection | Socket streaming: `QueryUnbufferedAsync`, `AsAsyncEnumerable()` | One round trip, constant memory, fastest |
| Each row passes through .NET and is written back, in one transaction | `DECLARE` / `FETCH` 1,000–10,000 | The only way to use the connection between batches |
| Long jobs, slow consumers, restartable work, no consistent view needed | Keyset pages of a few thousand rows | No long snapshot, no long transaction, restart from the last key |
| Rows move from table to table, the transform is expressible in SQL | `INSERT … SELECT` | No round trip per row; 3.0 s against 7.2 s through the client (E-D) |
| A slow consumer must not hold the database | `WITH HOLD`, or keyset pages | The snapshot ends at the commit; the copy costs memory or a temporary file |

A slow consumer of a socket stream holds a connection from the pool, a snapshot that stops vacuum database-wide, and a
statement whose `statement_timeout` acts only when the consumer reads again. Under a retrying execution strategy or a
split query, EF Core reads the whole result first, and the stream is a list.

## Writes

### How a stream is written today

`ExecuteInsertAsync(IAsyncEnumerable<T>)` awaits the first row before it touches the connection, so an empty stream
sends nothing, and never takes the arrays, because a stream has no count and must not be held
([`BulkWriteExecutor.cs`](../../src/Elarion.EntityFrameworkCore.BulkOperations/BulkWriteExecutor.cs), FR-010 of
[spec 0090](../../specs/0090-bulk-insert.md)). On a table whose row-level security does not apply it is one binary
`COPY` into the table, inside the context's transaction when there is one; otherwise, and for an upsert, the rows are
copied into a temporary table and moved with one `INSERT … SELECT`, all in one transaction. Each row is written to the
importer as the stream yields it. The importer's timeout is the context's command timeout (`ApplyTimeout`).

The SQL tier's `CopyInAsync` takes an `IEnumerable<T>` only
([`SqlCopyIn.cs`](../../src/Elarion.Sql/SqlCopyIn.cs), `SqlSessionExtensions.CopyInAsync`): a stream from an upload
cannot be passed to it without blocking on each row, so on that tier a streamed upload is chunked by the application
today.

### Backpressure end to end

Every stage between the client and the table has a bounded buffer, and a full one stops the stage before it:

1. **Npgsql to the server.** The importer writes into the write buffer, 8,192 bytes by default
   ([`NpgsqlWriteBuffer.cs` L92–L93](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlWriteBuffer.cs#L92-L93);
   `Write Buffer Size`), and flushes it when it is full ("Npgsql always writes "sequentially", that is, filling up the
   8K buffer and flushing it when full", [performance](https://www.npgsql.org/doc/performance.html#reading-large-values)).
   When the server reads slowly (a lock, I/O, triggers), the flush waits on the socket, so the next
   `MoveNextAsync` of the stream is not called.
2. **The transform and the parser** run inside that `MoveNextAsync`, so they stop with it, and so does the read of the
   request body.
3. **Kestrel.** Kestrel buffers at most `MaxRequestBufferSize`, 1 MB by default, of a request it has read from the
   socket ([`KestrelServerLimits.cs` L20–L30](https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs#L20-L30));
   beyond it, TCP's window stops the client. The same file sets `MaxRequestBodySize` to 30,000,000 bytes, which an
   upload endpoint raises ([options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options#maximum-request-body-size)).
4. **`MinRequestBodyDataRate`** is 240 bytes per second with a 5 s grace period
   ([L349–L360](https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs#L349-L360));
   "Kestrel checks every second if data is arriving at the specified rate", and a slower client is timed out
   ([options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options#minimum-request-body-data-rate)).
   The timing runs only while the application awaits a read that is not already complete
   (`StartTimingReadAsync` and `StopTimingRead`,
   [`MessageBody.cs` L203–L258](https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/Internal/Http/MessageBody.cs#L203-L258)),
   so a slow database does not trip it; a stalled client does.

The other direction, a slow client, leaves the server waiting: during a `COPY` whose producer yielded a row every
1.5 s, the backend was `active` in `Client`/`ClientRead` with `backend_xmin` set, and `backend_xid` still null, because
the four 8-byte rows were all still in Npgsql's write buffer (E-G). The server sees nothing of a slow stream until 8 KB
have gathered.

### What one COPY for the whole stream holds

- **The connection**, in state `Copy`, for the whole upload: no other command runs on it until the importer is
  disposed ([`NpgsqlConnection.cs` L1138–L1155](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlConnection.cs#L1138-L1155)).
  Inside an Elarion scope that is the session's one connection. Even `CompleteAsync` does not release it: a commit
  after `CompleteAsync` and before the importer's dispose failed with "The connection is already in state 'Copy'"
  (E-G).
- **A snapshot** for the whole upload (`backend_xmin`, E-G), with the vacuum effect measured for reads above.
- **A transaction** with a transaction id once rows reach the server, and `ROW EXCLUSIVE` on the table, the lock "any
  command that modifies data in a table" takes, which conflicts with `SHARE` and stronger, so a `CREATE INDEX` without
  `CONCURRENTLY` or an `ALTER TABLE` on the table waits for the upload
  ([locking](https://www.postgresql.org/docs/17/explicit-locking.html)).
- **All or nothing.** A bad row anywhere, a dropped client or a cancelled request rolls back every row. Nothing can be
  retried: the stream is consumed, and the bulk verbs never run under the retrying strategy.
- **Constant client memory**: one row, the 8 KB write buffer, Kestrel's 1 MB.

**Timeouts on a COPY.** Npgsql's `NpgsqlBinaryImporter.Timeout` sets the write buffer's and the read buffer's
timeout ([`NpgsqlBinaryImporter.cs` L55–L63](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlBinaryImporter.cs#L55-L63)),
which the write buffer sets as the socket's send timeout and arms for each flush
([`NpgsqlWriteBuffer.cs` L36–L58](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlWriteBuffer.cs#L36-L58),
[L125–L153](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/Internal/NpgsqlWriteBuffer.cs#L125-L153)).
It bounds each write and the wait for the server's answer, not the import: with `Command Timeout=1` and
`importer.Timeout = 1 s`, a producer yielding a row every 1.5 s imported its four rows in 6.1 s without a timeout (E-G).
The server's `statement_timeout` does bound the whole `COPY`, late: with `statement_timeout = 2s`, the same producer's
copy failed with `57014` at 6.0 s, when `CompleteAsync` sent the rows, not at 2 s (E-G), the read-side counterpart of
the deferral above (`ProcessClientReadInterrupt` acts on interrupts outside command reads only for a termination,
[`postgres.c` L514–L553](https://github.com/postgres/postgres/blob/f5dd479799f98df24d1e313e09bd62e90dfdb8c8/src/backend/tcop/postgres.c#L514-L601)).
A role or database with a `statement_timeout` therefore caps the length of an upload streamed into one `COPY`, and
`transaction_timeout` (0 by default) terminates "any session that spans longer than the specified amount of time in a
transaction" ([client settings](https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-TRANSACTION-TIMEOUT)).
Under staging (row-level security, every upsert), the final `INSERT … SELECT` is an ordinary command, so Npgsql's
command timeout bounds the wait for its answer, which is the whole merge: an upsert of 100,000 rows took 0.64 s in the
benchmark, so the default 30 s is reached at a few million rows.

### Chunks: what they cost

ADR-0249's benchmark on the same kind of machine gives a plain direct insert of 100,000 rows of eight columns 119–125
ms (about 1.2 µs a row), the arrays from 0.9 ms at 100 rows, and a staged upsert of 100,000 rows 643 ms (6.4 µs a row)
with about 3 ms fixed at 100 rows
([Benchmarks](../decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md#benchmarks)).
Here, 200,000 rows of six columns with raw Npgsql copies took 183–251 ms as one `COPY`, and 1,046–1,112 ms in 2,000
copies of 100 rows, about 0.45 ms fixed per copy; chunks of 20,000 took 206–209 ms in one transaction and 191–199 ms
with a commit per chunk, no slower than one copy (E-H). The fixed cost per call is the round trips: a `COPY` is two
(start, complete), the bulk verb adds its row-level security check, and a chunk with a transaction of its own a
commit. On this machine a round trip costs tenths of a millisecond; across a network about a millisecond.

The overhead of chunking at a fixed cost *f* per call and 1.2 µs a row (plain insert):

| Rows per chunk | Rows' time | *f* = 1 ms (local) | *f* = 4 ms (four round trips at 1 ms) | Memory held per chunk at ~200 B a row |
|---|---|---|---|---|
| 1,000 | 1.2 ms | +83 % | +330 % | 0.2 MB |
| 5,000 | 6 ms | +17 % | +67 % | 1 MB |
| 10,000 | 12 ms | +8 % | +33 % | 2 MB |
| 50,000 | 60 ms | +1.7 % | +7 % | 10 MB |
| 100,000 | 120 ms | +0.8 % | +3 % | 20 MB |

For a staged upsert (6.4 µs a row, a few milliseconds fixed) the same overheads are five times smaller. These are
upper bounds for an upload: a client sending 10 MB/s of 100-byte rows delivers 100,000 rows a second, a fifth or less
of what one connection ingests, so the database waits for the client most of the time and the chunking cost
disappears into that wait.

`WriteBehindBuffer<T>` ([`src/Elarion/Buffering/`](../../src/Elarion/Buffering/WriteBehindBuffer.cs)) is not the tool
for an upload: it is "loss-tolerant by contract", drops the oldest item past its capacity, and drops a batch whose
flush failed. It fits telemetry samples. An upload is chunked by a loop that collects up to *n* rows or *t* seconds
from the stream and awaits each write before reading on, which keeps the backpressure.

### All or nothing, or restartable

| | One call for the stream | Chunks, each its own transaction | Chunks inside one transaction |
|---|---|---|---|
| A failure at row 900,000 | nothing stored | the committed chunks stay | nothing stored |
| Restart | from the start | from the last committed chunk, when the rows are idempotent | from the start |
| Snapshot and locks | for the upload | per chunk | for the upload |
| Round trips | 2–3 | 2–4 per chunk | 2–3 per chunk |
| Statement timeouts | count the whole upload | count one chunk | count one chunk; `transaction_timeout` the upload |

Chunks inside one transaction buy nothing over one call but more round trips; they make sense only when each chunk
must be visible to later statements of the same transaction.

A restartable import needs a replay guard, since a client retry or a resumed upload sends rows already stored. Two
forms: a key the source gives (an import id and a line number, or a natural key) and an upsert with `DoNothing` on it,
so a replayed chunk stores nothing twice; or a staging table per import, chunks copied into it and committed one by
one, then one `INSERT … SELECT` into the real table, which publishes all or nothing in a short transaction at the end.
The second keeps the upload's long wait out of the real table's transaction, which is also the case for the helper
below.

### Recommendation

- **Default: one `ExecuteInsertAsync(stream)`** for an upload the endpoint bounds, measured in seconds to a few
  minutes: constant memory, one statement, all or nothing, nothing to tune. Know what it holds: a pooled connection,
  a snapshot that stops vacuum database-wide, and `ROW EXCLUSIVE` on the table, for as long as the client takes;
  `statement_timeout` and `transaction_timeout` of the role count the whole upload; nothing retries it. The context's
  command timeout bounds each write and the final answer, not the upload.
- **Chunks of 10,000 to 50,000 rows, or 1–5 seconds, whichever comes first, each its own transaction,** for uploads
  that are large, slow or unbounded, or where a failure should keep what was stored: the overhead is under 10 % at a
  millisecond fixed cost and under 1 % of an upload's own wall time; each chunk holds 2–10 MB. Pair it with a replay
  guard (an upsert with `DoNothing` on a source key), or stage per import and publish with one `INSERT … SELECT`.
- **Below 5,000 rows per chunk** the fixed cost dominates (+17 % to +330 %), and below 2,000 rows a list takes the
  arrays, not the copy (ADR-0249), which costs differently.

## The `INSERT … SELECT` helper

### What the session can do today

`ExecuteAsync($"INSERT INTO {Archived.Table} (id, customer, total) SELECT id, customer, total FROM {Order.Table} WHERE
…")` runs today, with values bound and identifiers spliced from the records' fragments
([sql-mapping, Reads and writes](../capabilities/sql-mapping.mdx)). The tier already generates one such statement
family: an archive move is `WITH moved AS (DELETE … RETURNING …) INSERT INTO archive (…) SELECT … FROM moved`, with the
caller's predicate (`ArchiveWhereAsync<T>($"…", stamp)`, [`SqlArchiveTexts.cs`](../../src/Elarion.Sql/SqlArchiveTexts.cs),
[ADR-0155](../decisions/0155-a-deleted-row-moves-to-an-archive-table.md)). Hand-written, the statement has four
weaknesses the record could remove:

1. **Columns bind by position.** "The values supplied by the `VALUES` clause or *query* are associated with the explicit
   or implicit column list left-to-right", and "automatic type conversion will be attempted"
   ([INSERT](https://www.postgresql.org/docs/17/sql-insert.html)). Two swapped columns of one type are stored swapped;
   an `integer` selected into a `text` column is converted silently, and only a conversion that does not exist fails
   (`42804`, checked here).
2. **The column list is written by hand**, and drifts from the record when a column is added.
3. **A tenant-scoped target** gets no tenant stamp: an insert through the record stamps the current tenant, a
   hand-written statement stamps what it selects.
4. **`ON CONFLICT` and `RETURNING`** are written by hand, and the returned rows are read through a hand-written
   mapping.

And one gap in the build: the module write check (`ELMOD032`, [ADR-0107](../decisions/0107-a-shared-entity-names-the-module-that-writes-it.md))
sees SQL session calls whose name starts with `Insert`, `Update`, `Upsert`, `Delete` or `CopyIn` and finds the written
record among the call's arguments
([`EntityWriterAnalyzer.cs`](../../src/Elarion.Generators/EntityWriterAnalyzer.cs)); a statement in SQL text is not
seen, so an `INSERT … SELECT` into another module's table passes.

### What other libraries offer

- **linq2db**: `IQueryable<TSource>.Insert(ITable<TTarget>, Expression<Func<TSource, TTarget>> setter)`, "Inserts
  records from source query into target table", answering the number of rows
  ([L1719–L1723](https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Insert.cs#L1719-L1723));
  the fluent `source.Into(target).Value(…)…Insert()`
  ([L2015–L2018](https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Insert.cs#L2015-L2018));
  and `InsertWithOutput(source, target, setter)`, the inserted rows as an `IEnumerable<TTarget>`, with PostgreSQL among
  the supported databases ([L443–L446](https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Insert.cs#L443-L446)).
  The setter is a typed member initializer: the mapping is by target member, not by position.
- **EF Core** has no such operation. The `ExecuteInsert` design for client rows says "Query sources / `INSERT ...
  SELECT` remain separate work under #27320. Never enumerate an EF query as an implicit local-source fallback"
  ([#29897 design](https://github.com/dotnet/efcore/issues/29897#issuecomment-7151680302)). So the question's premise,
  that `ExecuteInsert` is planned with a query source, is not what the design says. [#27320](https://github.com/dotnet/efcore/issues/27320)
  (backlog, labelled `area-bulkupdate`) sketches `ctx.Blogs1.Where(…).InsertInto(ctx.Blogs2, b => …)`, wants the
  column list always explicit because table column order is unreliable, and asks for static checking that the
  columns match.
- **jOOQ**: `create.insertInto(AUTHOR_ARCHIVE).select(selectFrom(AUTHOR).where(…)).execute()`
  ([INSERT … SELECT](https://www.jooq.org/doc/latest/manual/sql-building/sql-statements/insert-statement/insert-select/));
  with a column list, `select` takes a `Select<? extends Record22<T1, …, T22>>`, so the compiler checks the degree and
  the types up to 22 columns, and it returns `InsertOnDuplicateStep`, where the conflict clause and `RETURNING` chain
  ([`InsertValuesStep22`](https://www.jooq.org/javadoc/3.19.37-SNAPSHOT/org.jooq/org/jooq/InsertValuesStep22.html)).
- **Dapper** runs the SQL text the caller writes; it has no statement builder for this, and says that "many features
  that ORMs ship with are stripped out" ([README](https://github.com/DapperLib/Dapper/blob/main/Readme.md)).

### A minimal design

One family of session methods per record, generated from its mapping like the archive texts, taking the source query
as an interpolated statement:

```csharp
// INSERT INTO daily_totals (day, customer_id, total_cents)
// SELECT src.day, src.customer_id, src.total_cents FROM (<the query>) AS src
long inserted = await db.InsertFromAsync<DailyTotal>(
    $"SELECT o.closed_on AS day, o.customer_id, sum(o.total_cents) AS total_cents FROM {Order.Table} o WHERE o.closed_on = {day} GROUP BY 1, 2",
    ct);

// … ON CONFLICT (day, customer_id) DO NOTHING, the record's key
long added = await db.InsertFromAsync<DailyTotal>($"SELECT …", SqlOnConflict.DoNothing, ct);

// … RETURNING every column, read by position into the record
List<DailyTotal> stored = await db.InsertFromReturningAsync<DailyTotal>($"SELECT …", ct);
```

- **Columns by name.** The generated text wraps the query, `SELECT src.c1, …, src.cn FROM (<query>) AS src`, with
  the columns an insert of the record writes (not `[SqlGenerated]`). The query's output names are matched to the
  record's columns, in any order; a missing one fails with `42703 column src.qty does not exist`. The planner flattens
  the subquery: the plan of the wrapped statement was the plain index scan (checked here). Types are still converted
  as an assignment does, which the [schema snapshot](../capabilities/sql-mapping.mdx) can check for a declared,
  fixed-text query as it checks other described statements.
- **Conflicts from the key.** `DoNothing` appends `ON CONFLICT (<key>) DO NOTHING`; an update reuses the record's
  upsert assignments, with `EXCLUDED`. A source that yields one key twice fails under `DO UPDATE` ("cannot affect row a
  second time", checked here and [INSERT](https://www.postgresql.org/docs/17/sql-insert.html)): documented, not
  hidden.
- **Returning** reads the rows by position with the generated mapper, as the key statements do.
- **Tenant rows.** For a `[SqlTenantScoped]` target the tenant column is not expected from the query; the text appends
  `@elarion_tenant` as the session's other inserts stamp it, and the system scope refuses with
  `TenantScopeViolationException`. Under `EnforceTenantRows()` the policy checks every row as well
  ([ADR-0190](../decisions/0190-the-sql-tier-scopes-rows-per-tenant.md)). Which tenant's rows the *source* reads is the
  caller's predicate, as in any hand-written statement.
- **The write check.** A name starting with `Insert` puts it among the session's writes, but the analyzer finds the
  record in an argument, and here it is only the type argument; the analyzer would read the type argument, as it
  already does for EF Core's set methods.
- **SQLite.** An upsert over a `SELECT` needs a `WHERE` clause
  to resolve "a potential parsing ambiguity", "even if that WHERE clause is just "WHERE true""
  ([SQLite upsert](https://www.sqlite.org/lang_upsert.html)), which the wrapping adds.

What it should refuse:

- **A data-modifying source.** The wrapping refuses it by construction: PostgreSQL rejects a `DELETE … RETURNING` as a
  subquery (a syntax error) and a data-modifying `WITH` inside one ("`0A000` WITH clause containing a data-modifying
  statement must be at the top level", checked here). A move (`DELETE` then insert) is the archive's statement family,
  or hand-written.
- **A column list of the caller's**, or a subset of the record's columns: the point is the record's list; a partial
  insert stays hand-written.
- **A predicate of its own**: the tier writes no predicate but the key (framework instructions, Persistence and SQL);
  the query is the caller's, as the archive moves take the caller's predicate.
- **An empty statement**, as `ArchiveWhereAsync` refuses an empty predicate.

### Is it worth building now?

The gain per call is modest: a column list, name matching, a tenant stamp, a conflict clause and a mapping the caller
would otherwise write. It becomes worth a spec when the staged import above is the recommended shape for restartable
uploads: `CopyInAsync` into a staging record, committed per chunk, then `InsertFromAsync<Target>($"SELECT … FROM
{Staging.Table} WHERE import_id = {id}", SqlOnConflict.DoNothing)` to publish. The recommendation is to specify it with
that pattern as its acceptance scenario, together with an `IAsyncEnumerable` overload of `CopyInAsync`, and to keep
the first version to the three calls above. The trade-off: one more generated statement family to test per record
shape (keys, tenant, generated columns, SQLite), against a statement that application code otherwise writes by
position, which is the bug class the tier exists to remove.

## Experiments

**Setup.** PostgreSQL 17.12 (`postgres:17-alpine`, default settings) in a local podman machine (7 vCPUs, 8 GB) on an
Apple M4 Pro, port-forwarded to the host; a console project on .NET 11.0.0 referencing Npgsql 10.0.3, EF Core 10.0.16
and Npgsql's EF Core provider 10.0.3, workstation GC, outside the repository. Table `big`: 1,000,000 rows of `id bigint
PRIMARY KEY, name text` (64 characters), `qty int, amount numeric(18,2), created timestamptz, flag boolean`, 128 MB
of heap; `target` with the same columns and key; `victim`, 10,000 rows with autovacuum off, whose deleted rows show
whether `VACUUM` can remove them (`VACUUM (VERBOSE)`, its `tuples:` line read through Npgsql's notice event). A second
connection read `pg_stat_activity` for the measured backend. Times are wall-clock from `Stopwatch`, memory from
`GC.GetTotalAllocatedBytes(true)` and `GC.GetTotalMemory(false)`. The machine was shared with other work: the load
average was 70 during a first run of E-H, which was discarded; the E-H numbers are from a rerun at a load of about 9,
the others from runs at loads of 9 to 30. One run each, unless the text gives a range.

| | Outline | Result |
|---|---|---|
| E-A | Read 10 rows of `SELECT * FROM big`, then of `… ORDER BY name`; pause 1.5 s; read `pg_stat_activity`; delete `victim`'s rows from another connection and `VACUUM` it; run `SELECT 1` on the reading connection; read to the end; `VACUUM` again | Scan: first row 4 ms; sort: 995 ms. Both paused: `active`, `Client`/`ClientWrite`, `backend_xmin` set, `backend_xid` null. `VACUUM` during the pause: "0 removed, 10000 remain, 10000 are dead but not yet removable"; after: "10000 removed". `SELECT 1`: `NpgsqlOperationInProgressException: A command is already in progress: SELECT * FROM big`. 1,000,000 rows read with under 1 MB allocated, peak heap 1–2 MB |
| E-A2 | Read 10 of 1,000,000 rows, dispose the reader; again with `NpgsqlCommand.Cancel()` first | 1,470 ms; with `Cancel()` 3 ms |
| E-B | `SET statement_timeout = '2s'`, read 10 rows, pause 5 s, read on | During the pause `ClientWrite`, no error; on resuming, 31,940 more rows, then `57014 canceling statement due to statement timeout` at 5,056 ms |
| E-C | Read all of `big`: one reader; `DECLARE cur NO SCROLL CURSOR` and `FETCH 100/1000/10000` in a transaction; keyset pages `WHERE id > @last ORDER BY id LIMIT 1000/10000`, prepared; one integer column read per row | Stream 1,579 ms, 1 trip. `FETCH 100` 14,709 ms, 10,001 trips; `FETCH 1000` 2,390 ms; `FETCH 10000` 1,595 ms. Keyset 1,000: 2,493 ms, 1,001 trips; 10,000: 1,267 ms. All under 5 MB allocated |
| E-D | In one transaction: `DECLARE`, then 100 times `FETCH 10000`, upper-case the name, double the quantity, binary `COPY` of the batch into `target`, on the same connection; `pg_stat_activity` and `VACUUM victim` between two fetches; commit. Then the same transform as one `INSERT … SELECT` in psql | Between fetches: `idle in transaction`, `Client`/`ClientRead`, `backend_xmin` and `backend_xid` set. `VACUUM`: 10,000 dead, not removable. 1,000,000 rows in 7,225 ms, all in `target` after commit. `INSERT … SELECT`: 2,989 and 2,991 ms |
| E-D2 | `DECLARE held NO SCROLL CURSOR WITH HOLD FOR SELECT * FROM big`, commit, read the idle session's `pg_stat_activity` | Declare 6–25 ms, commit 410–661 ms (two runs); afterwards `idle`, `backend_xmin` null |
| E-F | EF Core, `AsNoTracking().AsAsyncEnumerable()` over `big`, with and without `EnableRetryOnFailure()`, two runs each after a warm-up; then `ExecuteSqlRawAsync("SELECT 1")` inside the loop | Without: first row after 12–19 ms, 0 MB allocated by then; 1,000,000 rows in 0.94–1.24 s, 389–391 MB allocated in all. With: first row after 850–946 ms, 236 MB allocated and ~192 MB live by then; 480 MB in all. Inside the loop: `NpgsqlOperationInProgressException: A command is already in progress: SELECT b.id, b.amount, …` |
| E-G | `COPY slow (id) FROM STDIN (FORMAT BINARY)` from an `IAsyncEnumerable` yielding a row every 1.5 s, four rows, `Command Timeout=1` and `importer.Timeout = 1 s`, in a transaction; `pg_stat_activity` after the second row. Then the same with `SET statement_timeout = '2s'` | No timeout: 4 rows in 6,091 ms. During: `active`, `Client`/`ClientRead`, `backend_xmin` set, `backend_xid` null. A commit before the importer's dispose: "The connection is already in state 'Copy'". With `statement_timeout`: `57014` at 6,010 ms, at `CompleteAsync` |
| E-H | 200,000 rows of six columns (a 45-character name), built in memory first, copied into the truncated `target` (primary key) as one `COPY` or in chunks of 100, 1,000, 5,000 and 20,000, in one transaction or one per chunk; three runs each | One copy: 251 ms median (183–546). 100: 1,100 (1,046–1,112). 1,000: 725 (526–763); per chunk 599 (549–810). 5,000: 275 (274–3,378). 20,000: 207 (206–209); per chunk 197 (191–199) |
| E-I | `Command Timeout=1`: read all of `big`, pausing 1.5 s every 250,000 rows; then `SELECT big.* FROM pg_sleep(2), big` | All 1,000,000 rows in 6,457 ms, no timeout. The sleeping query: `NpgsqlException: Exception while reading from stream` (`TimeoutException`) after 1,022 ms |

Statements run in psql against the same server for the helper: the wrapped `INSERT … SELECT src.… FROM (…) AS src`
plans as the inner index scan; a missing source column fails with `42703`; `integer` into `text` is converted, `text`
into `integer` fails with `42804`; a data-modifying `WITH` inside the wrapping fails with `0A000`, a `DELETE …
RETURNING` as a subquery is a syntax error; a source with one key twice fails under `ON CONFLICT … DO UPDATE`.

Not measured: a server across a network; a real HTTP upload through Kestrel (its behavior is from its source and
documentation); `SequentialAccess` and larger buffers; PostgreSQL 16 and 18; concurrency.

## What Elarion should document or change

### For the published bulk page

- **A stream is one `COPY`, and what it holds.** `ExecuteInsertAsync(stream)` holds the session's connection, a
  snapshot and `ROW EXCLUSIVE` on the table until the stream ends; while it waits for a slow client the server cannot
  vacuum rows deleted after the copy began, in any table (E-A, E-G; [vacuuming](https://www.postgresql.org/docs/17/routine-vacuuming.html#VACUUM-FOR-SPACE-RECOVERY)).
- **Correct the timeout sentence.** "The context's command timeout bounds every statement" holds for the commands,
  not for the `COPY`: the importer gets the command timeout per write and for the final answer
  ([`NpgsqlBinaryImporter.cs` L55–L63](https://github.com/npgsql/npgsql/blob/v10.0.3/src/Npgsql/NpgsqlBinaryImporter.cs#L55-L63)),
  so a copy of any length that keeps moving does not time out (E-G). What bounds the whole copy is the server's
  `statement_timeout`, and it fires only when the next data arrives (E-G).
- **Backpressure.** The stream is read only as fast as the database accepts rows (8 KB write buffer); in ASP.NET Core
  Kestrel holds 1 MB of an unread body and `MinRequestBodyDataRate` (240 B/s, 5 s grace) counts only while the handler
  waits for the client, so a slow database does not time out the upload
  ([`MessageBody.cs`](https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/Internal/Http/MessageBody.cs#L203-L258),
  [`KestrelServerLimits.cs`](https://github.com/dotnet/aspnetcore/blob/1af772f29710fd18a9257150f56fa143722304ed/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs#L20-L30)).
  `MaxRequestBodySize` is 30,000,000 bytes by default; an upload endpoint raises it.
- **One call or chunks**, with the table of [Chunks](#chunks-what-they-cost): one call for bounded uploads; chunks of
  10,000–50,000 rows or 1–5 s, each its own transaction, with `DoNothing` on a source key as the replay guard, for large
  or slow ones; not `WriteBehindBuffer<T>`, which drops rows by contract.
- **The retrying strategy trap**, in the section on a stream from a query: under `EnableRetryOnFailure()`, and for any
  split query on PostgreSQL, EF Core reads the whole result into memory before the first row
  ([EF Core docs](https://learn.microsoft.com/en-us/ef/core/performance/efficient-querying#buffering-and-streaming);
  E-F: first row after 0.85–0.95 s and 236 MB instead of 12–19 ms). The bulk verbs themselves never run through the
  strategy, so a stream they write is neither buffered nor retried.
- **`break` reads the rest.** Leaving an `await foreach` over a query early drains the result unless the command is
  cancelled (E-A2: 1.47 s against 3 ms), worth one sentence beside keyset paging.
- **A cursor as the fourth way** in "A stream from a query on the same connection": `DECLARE … CURSOR` and `FETCH`
  10,000 inside the transaction reads and writes on the one connection (E-D), at the price of a snapshot for the whole
  job; keyset pages hold none.

### For the SQL tier

- **Fix the streaming paragraph** under [Insert many rows](../capabilities/sql-mapping.mdx): memory is bounded by the
  8 KB read buffer, plus an oversize buffer for a row larger than it unless `SequentialAccess` is used, not "roughly one
  row at a time"; JDBC's driver buffers the whole result *by default* and its fetch size is a cursor that needs a
  transaction ([pgjdbc](https://jdbc.postgresql.org/documentation/query/#getting-results-based-on-a-cursor)); and the
  server already produces rows incrementally for a plain query, blocking in `ClientWrite`, so what a cursor adds is the
  connection between batches and a fast-start plan, not bounded server work.
- **`QueryUnbufferedAsync` should cancel on an early exit.** The enumerator disposes the reader, which reads the rest
  of the result (E-A2). Cancelling the command when the enumeration stops before the end turns 1.5 s per 1,000,000
  remaining rows into a few milliseconds; it needs a test that the connection is usable after.
- **`CopyInAsync(IAsyncEnumerable<T>)`**, as the EF Core verb has: today a streamed upload on the SQL tier must be
  chunked or blocked on.
- **The `INSERT … SELECT` helper** ([A minimal design](#a-minimal-design)), specified with the staged import as its
  acceptance scenario.

### Open

- Whether `QueryUnbufferedAsync` and the bulk verbs should say anything about `statement_timeout` set on a role, which
  the application does not see.
- Whether the chunked, restartable upload deserves a helper (a chunking loop with a count and a time limit over an
  `IAsyncEnumerable`), or a sample is enough.
- The numbers across a real network, where every round trip is worth more and the chunk sizes above move up.
- Whether `WITH HOLD` is worth documenting for exports to slow consumers on a pooled connection, given that the held
  cursor outlives the transaction and must be closed before the connection returns to the pool.
