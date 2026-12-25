---
type: Plan
title: "Plan 0103: several statements in one round trip"
description: "How spec 0103 is built: SqlBatch and SqlBatchResult<T> in Elarion.Sql over DbBatch, how results and failures are matched to statements without Npgsql, the statement-by-statement form on SQLite, the generator's method names, the offset page and the job claim on the batch, the places in the packages that could follow, the tests per requirement and the measurements."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T22:00:00Z }
status: stable
---
# Plan 0103: several statements in one round trip

How [spec 0103](0103-several-statements-in-one-round-trip.md) is built. The design and its rejected alternatives are
in [ADR-0263](../docs/decisions/0263-statements-share-a-round-trip-through-a-batch-with-typed-results.md). Steps 1,
2 and 4 are built; step 3 waits for ADR-0260's change. The driver's behavior was first checked with a throwaway program
against PostgreSQL 18.7 and Npgsql 10.0.3, and is now held by `PostgreSqlBatchTests`.

## Modules that change

- **`src/Elarion.Sql`**
  - `SqlBatchExtensions.CreateBatch(this ISqlStatementSession)`; `SqlBatch`, sealed, holding the session and its items;
    `SqlBatchResult`, abstract, with the position and the statement's text; `SqlBatchResult<T>`, sealed, with `Value`.
  - An item is its statement (`SqlStatement`, or a declared query's, below) and a reader, `Func<DbDataReader, CancellationToken, ValueTask<T>>`, static per kind of read, or none for `Execute`.
    The bodies come from `SqlDbConnectionExtensions` and `SqlValueReader`: the reading part of each method moves into a
    function over a reader, and the session's method and the batch call the same one.
  - Adding calls `EnsureBuilt` and, for values, `SqlValueReader.EnsureReadable<T>`, so both fail where the statement is
    written.
  - `RunAsync` takes the connection from `GetConnectionAsync`, never from anywhere else: this opens the tenant's store and
    sets `elarion.tenant` before the batch, so a batch cannot get past either. It opens and closes a closed connection of
    the caller's as the other methods do, and sets `CurrentTransaction` on the batch.
  - `SqlStatement.AddToRun` adds a statement to the batch in the form `CreateCommandToRun` gives a command. Only with a
    listener does it go through that method, which tells the listener; none is told of a marker.
  - `QueryOffsetPageAsync` runs the count and the page as a batch on a connection of Npgsql's (`SqlBatch.IsSentAsOne`),
    and keeps today's two statements otherwise.
- **`src/Elarion.Sql.Generators`**: `ExecuteMethodNames` and `ExecuteTypeNames` in
  `SqlRecordMapperGenerator.Statements.cs` gain the batch's methods and type; `RecordOf` works by the prefix `Query` as it
  is. An analyzer for a batch that is never run (`ELSQL079`, `SqlNotRunAnalyzer`): a local initialized by `CreateBatch()`, used
  in the member only as the receiver of the adding methods or as the argument of a declared query.
- **`src/Elarion.Generators`**: no change. `EntityWriterAnalyzer` looks at session methods that take a row, and the batch
  has none. It changes when `Insert` joins.
- **`src/Elarion.Jobs`**: the claim, in the last step.
- **Docs with the code**: a section *Several statements in one round trip* on the SQL mapping page, its paging and
  observability sections, `docs/reference/diagnostics.mdx`, `CHANGELOG.md`, the `elarion` skill, and the SQL tier line of
  `framework.instructions.md`, which today says that batch APIs do not grow: a batch is for a handful of different
  statements, not for many rows.

## Matching results to statements

Npgsql's reader stops only at statements that return rows. The state of a statement, seen through ADO.NET:

| Statement | How the tier knows that it is done |
| --- | --- |
| Added with a read, text that begins with `SELECT`, `WITH`, `VALUES` or `TABLE` and does not hold the word `INTO` or `RETURNING` | Its rows were read to the end |
| Any text that begins with `INSERT`, `UPDATE`, `DELETE` or `MERGE` and does not hold the word `RETURNING` | `DbBatchCommand.RecordsAffected` is 0 or more |
| Anything else, the last one included | The marker after it, `SHOW server_version_num`, arrived |

The rules that follow:

- A read whose command already has a count returned no rows, and so did one that finds its marker or no result left: each
  is FR-009's error, and it names that statement. Without the marker after a read such as `SET`, the next statement's rows
  would be taken for its own, and a last `Execute` of a `SELECT` would hide it; the prototype has this case.
- The statement that failed is the first that is not done. When all are done, the commit failed and `Failed` is `null`.
- A statement counts as done **before** the reader moves on, since moving on is what throws the next one's error. The
  first version of the prototype had this wrong and blamed the statement before.
- `SHOW` and not `SELECT`: a `SELECT` takes a snapshot, which under repeatable read would be older than a lock the next
  statement waits for, and PostgreSQL refuses `SET TRANSACTION ISOLATION LEVEL` after one. Both were run, and neither
  happens after `SHOW`.
- A comment before the first word makes the tier send a marker it did not need. That is harmless, and so is one after a
  read that holds `INTO` for another reason: `SELECT … INTO` returns no rows, and the next statement's would be taken for
  its own.
- A write with `RETURNING` gets a marker. Its count does not tell: when no row matched, Npgsql has the count while the
  reader still stands on the empty result, so a read of it would look like a write that returns nothing, and after an
  `Execute` of it the next statement would take the empty result for its own.
- The last statement gets a marker as well. The first form left it out, and a constraint checked at the commit was then
  blamed on a last `SET`.
- A statement that names `server_version_num` itself gets `SHOW max_index_keys` as its marker, so its own row does not
  pass for one.
- The rows a first-row read leaves are read before the statement counts as done: an error among them is still its own.
- `Failed` is set only for an error the server gave (a `SqlState`, also inside the cancellation) or a timeout. A lost
  connection has neither, nor has a value the driver cannot bind, which fails before anything is sent; and the class `57P`, the server's farewell to a connection it ends, does not count.

An alternative would be to ask Npgsql for a public way to see which statement a result belongs to. It would remove the
marker, and is worth an issue there.

## Transactions, errors, cancellation

- Without a transaction no `BEGIN` is sent. The implicit transaction ends with the batch, so a read that fails in the
  client comes too late to take a write back (FR-018). An explicit transaction would cost a second round trip for every
  batch to cover a programming error.
- The batch is disposed on every path, which reads what is left, so the connection is usable afterwards.
- `RunAsync` passes its token to the driver, which cancels the running statement. The time limit is the connection's
  command timeout. It counts for the whole batch, because PostgreSQL holds small answers back until the batch ends: two
  statements of 1.4 seconds each run into a limit of two.
- On SQLite the transaction is the provider's default, which takes the write lock at its start. A deferred one could fail
  when a read is followed by a write. A batch of reads therefore waits for a writer (FR-025).

## The internal helper

`SqlStatementBatch.CreateBatchToRun` is on the branch of ADR-0260 and not on `main`. The claim sends `BEGIN ISOLATION
LEVEL READ COMMITTED`, a lock with the renewal, the claim and `COMMIT`, and reads two results by hand. On the public form
these are `Execute`, `QueryValueOrDefault`, `Query` and `Execute` on a session the claim opens for itself. A failure leaves
that session's connection in a failed transaction, which the pool resets, as today. It costs one marker, after `BEGIN`.
The page tells applications not to do this; the framework needs it because it names the isolation level in one round trip.

## Places in the packages that could follow

Each is a change of its own, measured, and none is needed for the spec:

| Place | Statements | Gain |
| --- | --- | --- |
| `WorkflowAdvance.RunCoreAsync` | the run, its steps | one round trip per advance, the most frequent of these |
| `PostgreSqlDavCollectionStore.RecordAsync` | one insert per change, then the prune | a sync of many objects, under the collection's lock; a multi-row insert is the other option |
| `DurableObjectStore.LockAsync` with its lock timeout | the setting, the lock and the read | plan 0074 already wanted it |
| `PostgreSqlBlobStore.MoveBlobAsync` | the statements after the metadata was written | under a row lock |
| `PostgreSqlPairingCodeStore` | two locks and the insert | under an advisory lock |
| `JobQueues.ReadAsync`, `WorkflowRunBrowser.FindAsync` | three reads each | operator screens |

## Declared queries in a batch

A declared query's method answers a value, `SqlQuery<T>`, that knows neither the session nor the batch; the call decides
(ADR-0194, point 8). The first build of this step gave the method a `SqlBatch` as its first parameter; it was replaced
before it was on `main`.

- **`SqlQuery<T>`** (`src/Elarion.Sql/SqlQuery.cs`) is a `readonly struct`: the query's definition, one object per declared
  query, and its values as ADO.NET takes them, four in fields and the rest in an array. ADO.NET boxes each value for
  `DbParameter.Value` anyway, so taking the box at the call moves an allocation and adds none; only a query of more than four
  values allocates the array.
- **`SqlQueryDefinition<T>`** is data the generator writes: the text of each query variant in both forms with the order of
  its parameters, each parameter's name and what types it, and the function that reads the answer. Choosing the variant,
  creating and binding the command, and running it are library code, once.
- **On the session**, `RunAsync` is an extension of `ISqlStatementSession`. On an open connection it creates the command
  before it waits for anything: an async method keeps what it was given while it waits, and the values are the largest part
  of a query. A connection that has to be opened takes the longer way.
- **In a batch**, `SqlBatch.Add` keeps the definition and the values in one object, `ISqlBatchStatement`, that creates the
  command when the batch runs. A declared query's entry takes the parameters over from its command, as a statement with a
  listener does; Npgsql reuses that command.
- **The analyzer** (`ELSQL079`) reports a query whose value goes nowhere as it reports a batch that is never run.

## What the generated statements would need

- **`InsertAsync`**: the tenant's stamp when the row is added, the row read back when the database generates a column, and
  `EntityWriterAnalyzer`. The generated overload that answers a declared error needs a savepoint around the insert.
- **Find by key**: small, but a method per keyed record from the generator.
- **Update and delete by key**: one statement when it succeeds; a miss runs a second one to tell a changed row from a
  missing one. In a batch that second statement would follow the run, or the answer would be weaker.

## Steps

1. The batch on both providers, the described statements, the warning and the page (FR-001 to FR-023, FR-025 to FR-027).
2. The offset page (FR-024).
3. The job claim on the public form and the helper removed, after ADR-0260's change is on `main`. Bar: no lower rate than
   with the helper in the load mode of the jobs benchmark at one and at ten nodes.

4. Declared queries in a batch (FR-028 to FR-031).

## Tests

`SqlBatchTests` in `tests/Elarion.Tests/Sql`, run on both databases by a class each, as `SqlWritesTests` is.

| Requirement | Test |
| --- | --- |
| FR-001 to FR-005, FR-008 | every read and `Execute` against the session's method for the same statement; mixed orders; a value read too early |
| FR-006, FR-024 | PostgreSQL: one span of the source `Npgsql` for a batch and for an offset page |
| FR-007 | a second run, adding afterwards, an empty batch on a connection that cannot open |
| FR-009, FR-010 | an `UPDATE` without `RETURNING` read as rows, two reads of one type after it; `Execute` of a `SELECT` before and after reads |
| FR-011, FR-012, FR-017 | in a unit of work that commits and one that fails; outside one with a failing last statement; cancelled during `pg_sleep` |
| FR-014, FR-015, FR-016 | a failure at each position, after `SET`, while rows are read, and of a deferred constraint; a deadlock through the pipeline; no bound value in any text |
| FR-019 | a listener on both databases; no marker in what it sees |
| FR-020 | `PostgreSqlTenantRowPolicyTests` with a batch in two tenants on one pooled connection; the tenant store tests |
| FR-021, FR-022 | generator and analyzer tests, and the incremental cache test |
| FR-025 | the SQLite class, with a read that fails after a write |
| FR-028 to FR-031 | generator tests for the generated body and each refusal; every answer against the same query on the session, on both databases; a variant with and without its value; a list changed before the run; a listener; the analyzer |
| FR-026 | a batch in the EdgeTelemetry sample, which CI publishes with NativeAOT |

## Measured

Prototype on Apple silicon, PostgreSQL on the same machine, no container, `synchronous_commit` off, Release, five to seven
rounds of 2,000 runs each, medians. Other sessions worked on the machine, so the figures are rough:

| | One by one | One batch |
| --- | --- | --- |
| Three short reads | 147 µs | 60 µs |
| Three updates in a transaction | 230 µs | 95 µs |
| Count and page over 20,000 rows without an index | 705 µs | 635 µs |
| `SET` and a read, without and with a marker | | 49 and 53 µs; again 38 and 39 µs |

The prototype sends plain text through ADO.NET. `PostgreSqlSqlBatchBenchmarks` measures the tier's own code against PostgreSQL 17 in a container on the same machine, means of ten iterations (2026-12-23). Other
sessions worked on the machine again; the three writes one by one spread most, by ±257 µs:

| | One by one | One batch | Batch by hand on `NpgsqlBatch` |
| --- | --- | --- | --- |
| Three reads by key | 486 µs, 5.9 KB | 182 µs, 5.3 KB | 182 µs, 2.5 KB |
| Three writes by key, one by one in a transaction | 755 µs, 6.9 KB | 186 µs, 5.9 KB | |

The same three reads as declared queries (2026-12-24, the machine shared again): 190 µs and 3.2 KB in one batch, against
185 µs and 5.3 KB for the interpolated ones and 193 µs and 2.5 KB by hand. The text is not built per run, which is the
memory saved.

Since a declared query is a value (2026-12-25), it allocates less than when its method ran it. Bytes per run, the least of
three rounds of 500 after a warm-up, one program on the same database before and after; no times, as other sessions loaded
the machine too heavily:

| | Method ran it | Value | By hand on the provider's command |
| --- | --- | --- | --- |
| One row by key | 1,552 | 1,424 | 1,768 |
| Two optional filters, one set | 1,608 | 1,552 | |
| Partial update | 1,488 | 1,464 | 1,824 |
| Three reads in one batch | 3,398 | 3,232 | 2,710 |

By hand on `NpgsqlBatch` stays the cheapest for a batch: the tier keeps one result per statement.

`QueryOffsetPageAsync` before and after it sends both statements in one batch, a page of 20 out of 10,000 rows (2026-12-25;
medians of two alternating runs each, with the page written by hand as two statements as the control):

| | Two round trips | One batch | By hand, two round trips |
| --- | --- | --- | --- |
| Time | 667 and 683 µs | 495 and 508 µs | 680 to 709 µs |
| Allocated | 9,440 B | 9,424 B | about 7,000 B |

The batch costs the page no memory. What it allocates over the page by hand was there before: it wraps the caller's text for
the count, composes it a second time with the order and the limit, and looks the requested sort up.

SC-002 asks for less than two thirds; the writes take a quarter, since `BEGIN` and `COMMIT` are round trips as well. The
web benchmark runs on SQLite in memory, where the page still sends two statements, so it cannot show the round trip.
