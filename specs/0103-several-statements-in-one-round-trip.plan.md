---
type: Plan
title: "Plan 0103: several statements in one round trip"
description: "How spec 0103 would be built: SqlBatch and SqlBatchResult<T> in Elarion.Sql over DbBatch, how results and failures are matched to statements without Npgsql, the statement-by-statement form on SQLite, the generator's method names, the offset page and the job claim on the batch, the places in the packages that could follow, the tests per requirement and the measurements."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T22:00:00Z }
status: stable
---
# Plan 0103: several statements in one round trip

How [spec 0103](0103-several-statements-in-one-round-trip.md) would be built. The design and its rejected alternatives are
in [ADR-0263](../docs/decisions/0263-statements-share-a-round-trip-through-a-batch-with-typed-results.md). The
spec is approved (2026-12-23) and nothing is built; the driver's behavior was checked with a throwaway program against
PostgreSQL 18.7 and Npgsql 10.0.3.

## Modules that change

- **`src/Elarion.Sql`**
  - `SqlBatchExtensions.CreateBatch(this ISqlStatementSession)`; `SqlBatch`, sealed, holding the session and its items;
    `SqlBatchResult`, abstract, with the position and the statement's text; `SqlBatchResult<T>`, sealed, with `Value`.
  - An item is its `SqlStatement` and a reader, `Func<DbDataReader, CancellationToken, Task<T>>`, static per kind of read.
    The bodies come from `SqlDbConnectionExtensions` and `SqlValueReader`: the reading part of each method moves into a
    function over a reader, and the session's method and the batch call the same one.
  - Adding calls `EnsureBuilt` and, for values, `SqlValueReader.EnsureReadable<T>`, so both fail where the statement is
    written.
  - `RunAsync` takes the connection from `GetConnectionAsync`, never from anywhere else: this opens the tenant's store and
    sets `elarion.tenant` before the batch, so a batch cannot get past either. It opens and closes a closed connection of
    the caller's as the other methods do, and sets `CurrentTransaction` on the batch.
  - Each statement goes through `CreateCommandToRun` and hands its text and parameters to a batch command, as the
    internal helper does. Listeners are told there, and never of a marker.
  - `QueryOffsetPageAsync` runs `CountPrefix…` and `OffsetStatement` as a batch when the connection can create one, and
    keeps today's two statements otherwise.
- **`src/Elarion.Sql.Generators`**: `ExecuteMethodNames` and `ExecuteTypeNames` in
  `SqlRecordMapperGenerator.Statements.cs` gain the batch's methods and type; `RecordOf` works by the prefix `Query` as it
  is. An analyzer for a batch that is never run (`ELSQL079` if still free): a local initialized by `CreateBatch()`, used
  in the member only as the receiver of the adding methods.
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
| Added with a read, text that begins with `SELECT`, `WITH`, `VALUES` or `TABLE` | Its rows were read to the end |
| Any text that begins with `INSERT`, `UPDATE`, `DELETE` or `MERGE` | `DbBatchCommand.RecordsAffected` is 0 or more. With `RETURNING` it stays -1 until its rows are read |
| Anything else, not last | The marker after it, `SHOW server_version_num`, arrived |
| The last statement | Nothing follows it |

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
- A comment before the first word makes the tier send a marker it did not need. That is harmless.

An alternative would be to ask Npgsql for a public way to see which statement a result belongs to. It would remove the
marker, and is worth an issue there.

## Transactions, errors, cancellation

- Without a transaction no `BEGIN` is sent. The implicit transaction ends with the batch, so a read that fails in the
  client comes too late to take a write back (FR-018). An explicit transaction would cost a second round trip for every
  batch to cover a programming error.
- The batch is disposed on every path, which reads what is left, so the connection is usable afterwards.
- `RunAsync` passes its token to the driver, which cancels the running statement. The time limit is the connection's
  command timeout, as for a command; a test has to show whether it counts per statement or for the batch, and the page
  says which.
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

## What the generated statements would need

- **`InsertAsync`**: the tenant's stamp when the row is added, the row read back when the database generates a column, and
  `EntityWriterAnalyzer`. The generated overload that answers a declared error needs a savepoint around the insert.
- **Find by key**: small, but a method per keyed record from the generator.
- **Update and delete by key**: one statement when it succeeds; a miss runs a second one to tell a changed row from a
  missing one. In a batch that second statement would follow the run, or the answer would be weaker.
- **Declared queries**: a `[SqlQuery]` method could take a `SqlBatch` first and answer `SqlBatchResult<T>`, so that its
  signature says how it runs. The generator writes the second body.

## Steps

1. The batch on both providers, the described statements, the warning and the page (FR-001 to FR-023, FR-025 to FR-027).
2. The offset page (FR-024).
3. The job claim on the public form and the helper removed, after ADR-0260's change is on `main`. Bar: no lower rate than
   with the helper in the load mode of the jobs benchmark at one and at ten nodes.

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
| FR-026 | a batch in the EdgeTelemetry sample, which CI publishes with NativeAOT |

## Measured, and to measure

Prototype on Apple silicon, PostgreSQL on the same machine, no container, `synchronous_commit` off, Release, five to seven
rounds of 2,000 runs each, medians. Other sessions worked on the machine, so the figures are rough:

| | One by one | One batch |
| --- | --- | --- |
| Three short reads | 147 µs | 60 µs |
| Three updates in a transaction | 230 µs | 95 µs |
| Count and page over 20,000 rows without an index | 705 µs | 635 µs |
| `SET` and a read, without and with a marker | | 49 and 53 µs; again 38 and 39 µs |

The prototype sends plain text through ADO.NET. A benchmark with the tier's own code comes with step 1
(`tests/Elarion.Benchmarks`, time and allocations of the batch against the session's calls), and the web benchmark with
step 2, since the page is on the request path.
