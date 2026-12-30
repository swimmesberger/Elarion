---
type: Specification
title: "Spec 0103: several statements in one round trip"
description: "What a developer on the SQL tier gets to send several different statements together: a statement batch created from the session, whose statements, hand-written or declared, each answer a typed result that is read after the run; it joins the session's transaction or is all or nothing on its own, names the statement that failed without changing the exception, and works on SQLite one statement at a time; an offset page reads its count and its rows in one round trip without a code change."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T22:00:00Z }
status: stable
---
# Spec 0103: several statements in one round trip

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): `EnforceTenantRows()` and tenant-scoped records are gone, and with them every scenario and requirement here that names them.

This spec adds to the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page. The
decision and its rejected alternatives are in
[ADR-0263](../docs/decisions/0263-statements-share-a-round-trip-through-a-batch-with-typed-results.md); how it is built,
and where the need was found, is in the [plan](0103-several-statements-in-one-round-trip.plan.md).

## Intent

Each statement on the SQL session waits for the database's answer before the next one is sent. When the statements do
not need each other's answers, that waiting is wasted: a screen with three unrelated reads waits for the network three
times, and a transaction that writes three times holds its locks for three waits. With this change a handler collects
such statements in a **statement batch**, sends them together and reads each result as the type it asked for. The batch
runs on the session, so it keeps what the session gives a single statement: the transaction, the tenant, values bound as
parameters, the generated mappers and the checks at build time. A page with its count, the most common pair, gets the
same gain through the paging call it already uses.

It saves waiting for the network, not work in the database: three slow reads stay slow. It is no way to write many rows;
`InsertManyAsync` and `CopyInAsync` stay the calls for that.

## User scenarios

### Several unrelated reads for one screen (P1)

```csharp
var batch = db.CreateBatch();
var open = batch.Query<OrderRow>(
    $"{OrderRow.Select} WHERE customer_id = {id} AND status = {OrderStatus.Open} ORDER BY created_at DESC LIMIT 5");
var balance = batch.QueryValue<long>(
    $"SELECT coalesce(sum(total_cents), 0)::bigint FROM {Invoice.Table} WHERE customer_id = {id}");
var contact = batch.QuerySingleOrDefault<ContactRow>($"{ContactRow.Select} WHERE customer_id = {id} AND is_primary");
await batch.RunAsync(ct);

return new Response(open.Value, balance.Value, contact.Value);
```

- Given statements that read records, one row, one value and a list of values, when the batch has run, then each result
  holds what the session's method of the same name would have answered for that statement alone.
- Given a PostgreSQL database, when the batch runs, then all its statements reach the database in one round trip.
- Given a result, when its value is read before the batch has run, then it throws and says that the batch has not run.
- Given a statement added only under a condition, when the batch runs, then the other results are not affected by whether
  it was added.
- Given a batch without statements, when it runs, then it succeeds and sends nothing.

### A page with its count in one round trip (P1)

- Given a handler that calls `QueryOffsetPageAsync` on PostgreSQL, when it reads a page, then the count and the rows
  arrive in one round trip, and the page holds what it held before this change.
- Given a list without a matching row, when the page is read, then it is empty and its total is 0.

### Several writes in one transaction (P1)

- Given a command in a unit of work, when it runs a batch and then fails, then nothing the batch wrote stays.
- Given a batch in a unit of work, when a statement after it runs, then that statement sees what the batch wrote.
- Given a batch outside a transaction whose last statement violates a constraint, when it runs, then nothing its earlier
  statements wrote stays.
- Given a batch whose second statement reads what the first wrote, when it runs, then the second result holds it.
- Given `Execute` in a batch, when the batch has run, then its result is the number of rows the statement changed.

### Find the statement that failed (P1)

- Given a batch of three statements whose second violates a unique constraint, when it runs, then it throws the
  exception the statement alone would throw, and `batch.Failed` is the result that the second statement answered with.
- Given a batch in a command, when one of its statements ends in a deadlock or a serialization failure, then the command
  answers, or runs again, as it does for a single statement.
- Given a failed batch, when the value of any of its results is read, then it throws and names the statement that failed.
- Given a single-row read that finds two rows, when the batch runs, then the error names that statement.

### A batch stays in its tenant (P1)

- Given row-level security for tenants, when a batch runs in the scope of a tenant, then each of its statements sees and
  writes that tenant's rows only.
- Given a store per tenant, when a batch runs, then it runs in the store of the tenant in scope.
- Given a fixed-text statement over a tenant-scoped record that never names the tenant column, when it is added to a
  batch, then the build reports `ELSQL068`, as it does for the session's methods.

### Statements in a batch are checked at build time (P2)

- Given a schema snapshot that describes statements, when a fixed-text statement in a batch names a column that does not
  exist, then the build fails as it does for the same statement on the session.
- Given a batch that a method creates and never runs, returns or passes on, when the project builds, then it reports a
  warning.

### A declared query in a batch (P2)

```csharp
[SqlQuery("SELECT id, status, total FROM orders WHERE customer_id = @customerId")]
private static partial SqlQuery<List<OrderRow>> OpenOrders(CustomerId customerId);

var open = batch.Add(OpenOrders(id));
```

- Given a declared query, when it is added to a batch, then nothing is sent, and once the batch has run its result holds
  what the same query run on the session would have answered.
- Given a declared query with an optional filter, when it is added with and without the value, then each time the query
  variant of the values it was called with runs.
- Given a list passed to a declared query and changed before the batch runs, when the batch runs, then the statement binds
  what the list held at the call.
- Given a declared query whose SQL names a column that does not exist, when the project builds against a schema snapshot, then
  the build fails as it does for the same query on the session.
- Given a batch to which only declared queries are added and that never runs, when the project builds, then it reports the
  warning of a batch that is never run.

### Run on SQLite (P2)

- Given an application on SQLite, when it runs a batch, then its results are those of the same batch on PostgreSQL.
- Given a batch on SQLite outside a transaction, when a statement fails, then nothing the batch wrote stays.

### Publish as a native binary (P2)

- Given an application published with NativeAOT, when it runs a batch, then it answers as under the runtime, and
  publishing reports no trim or AOT warning.

## Requirements

### Building a batch

- **FR-001**: `CreateBatch()` MUST be available on every session a statement of the SQL tier runs on, and MUST answer a
  `SqlBatch` of that session without using the connection.
- **FR-002**: `SqlBatch` MUST offer `Query`, `QueryFirstOrDefault`, `QuerySingleOrDefault`, `QueryValue`,
  `QueryValueOrDefault`, `QueryValues` and `Execute`, and `Query` and `QueryFirstOrDefault` with a mapper of the
  caller's. Each MUST take what the session's method of that name takes, an interpolated string or a `SqlStatement`, and
  MUST answer a `SqlBatchResult<T>`.
- **FR-003**: A value in an interpolated string MUST be bound as a parameter, by the same rules as on the session.
- **FR-004**: A statement that cannot be built, such as one with an empty `IN` list, MUST throw where it is added.

### Running it

- **FR-005**: `RunAsync` MUST run the statements in the order they were added, each seeing what the ones before it wrote.
- **FR-006**: On PostgreSQL, `RunAsync` MUST send all statements in one round trip on every session of a database that the
  PostgreSQL package registered, and on one that was given its batch driver (`ISqlBatchDriver`). Without a driver it MUST
  run them one after another as FR-025 says. It MUST NOT send a statement the caller did not add.
- **FR-007**: A batch MUST run at most once: running it again, or adding to it afterwards, MUST throw
  `InvalidOperationException`. A batch without statements MUST complete without using the connection.
- **FR-008**: After a successful run, `SqlBatchResult<T>.Value` MUST be what the session's method would have answered.
  Before the run and after a failed one it MUST throw `InvalidOperationException`; after a failed one the message MUST
  name the statement that failed, and the exception MUST carry the original error.
- **FR-009**: A statement added with a method that reads rows and that returns none, such as an `UPDATE` without
  `RETURNING`, MUST make the run fail. No result MUST ever hold the answer of another statement.
- **FR-010**: `Execute` MUST accept a statement that returns rows, and MUST ignore them.

### Transactions

- **FR-011**: While a transaction is open on the session, the batch MUST run in it, and MUST neither commit nor roll it
  back.
- **FR-012**: Without one, the batch MUST be a transaction of its own: when a statement fails in the database, nothing any
  of them wrote stays. It runs at the database's default isolation level, as a single statement does.
- **FR-013**: The documentation SHOULD say that at read committed each statement of a batch sees what was committed when
  it began, so two reads are not of one moment, and how a transaction at repeatable read gives that.

### Errors and cancellation

- **FR-014**: When a statement fails in the database, `RunAsync` MUST throw the exception that statement would throw on
  its own, of the same type and with the same error code, so that the handling of concurrency failures and of declared
  errors does not change.
- **FR-015**: After a failed run, `SqlBatch.Failed` MUST be the result of the statement that failed. It MUST be `null`
  when the error does not tell a single statement: a connection lost before any answer, a constraint checked at the
  commit, or, in one round trip, a value the driver cannot bind, which fails before anything is sent.
- **FR-016**: The text a `SqlBatchResult<T>` or an error shows for its statement MUST hold the position and the SQL with
  its placeholders, and MUST NOT hold a bound value.
- **FR-017**: Cancelling the token MUST cancel the statement that runs and MUST throw `OperationCanceledException`. A
  batch cancelled outside a transaction MUST have written everything or nothing.
- **FR-018**: The documentation SHOULD say that an error found while reading an answer, such as two rows for a single-row
  read, comes after the database committed a batch outside a transaction on PostgreSQL, as for a single
  `UPDATE … RETURNING` today.

### What sees the statements

- **FR-019**: An `ISqlCommandListener` MUST be told of each statement of a batch once, in order and before any is sent,
  with the text and the parameters it would see on the session.
- **FR-020**: A batch MUST run under the tenant of its session, by the same rules as a single statement on it: the store
  the scope belongs to and the row-level security of the tenant.
- **FR-021**: A fixed-text statement added to a batch MUST be described by `db snapshot` and checked by the build as one
  passed to the session is, `ELSQL068` included.
- **FR-022**: The build SHOULD warn about a batch that is created and neither run, returned nor passed on. Adding a
  statement or a declared query to it does not run it.
- **FR-023**: The tier MUST add no span or metric of its own for a batch; the observability section SHOULD say what the
  provider's own show for one.

### Paging, SQLite and native binaries

- **FR-024**: On PostgreSQL, `QueryOffsetPageAsync` MUST read the count and the page in one round trip, with the answer
  it gave before.
- **FR-025**: On SQLite, and on a session without a batch driver, a batch MUST run its statements one after another, in the
  open transaction or in one of its own, with the same results and the same `Failed`, except that it can name the statement
  whose value cannot be bound. The page SHOULD say that a read that fails there takes the batch's own transaction back, and
  that on SQLite such a batch waits for another writer even when it only reads.
- **FR-026**: A batch MUST work in an application published with NativeAOT without trim or AOT warnings.
- **FR-027**: The documentation SHOULD say when a batch is the wrong tool: a statement that needs an earlier answer, many
  rows of one record, slow reads, and statements that begin or end a transaction.

### Declared queries

- **FR-028**: `SqlBatch` MUST offer `Add`, which takes what a declared query's method answers, a `SqlQuery<T>` or a
  `SqlQuery`, adds its statement and MUST NOT use the connection. The same declaration MUST run on the session.
- **FR-029**: `Add` MUST answer `SqlBatchResult<T>` for a `SqlQuery<T>`, and `SqlBatchResult` for a `SqlQuery`.
- **FR-030**: Everything a declared query offers MUST hold in a batch as it does on the session: the types of its
  parameters and its answer, array parameters, optional filters, its checks at build time and its description by
  `db snapshot`. FR-005 to FR-020 and FR-025 apply to it as to any statement of a batch. On a provider without arrays, a
  query with an array parameter MUST make the run throw `NotSupportedException` before any statement runs.
- **FR-031**: The values a statement of the batch binds MUST be those the declared query's method took when it was called
  (spec 0043, FR-022).
- **FR-032**: Adding a text that holds no statement, only blanks, semicolons or comments, MUST throw `ArgumentException`.

## Success criteria

- **SC-001**: A screen with three unrelated reads waits for the database once instead of three times.
- **SC-002**: Three writes that commit together outside a unit of work take less than two thirds of the time they take one
  by one, on a database on the same machine.
- **SC-003**: Every list page with a total is at least one round trip faster, with no change to its code.
- **SC-004**: From a failed batch a developer can tell which statement failed without running the statements one by one.
- **SC-005**: Moving a statement from the session into a batch changes how it is called and nothing in its SQL.

## Out of scope

- The generated statements in a batch: by key, `InsertAsync`, by keys and the tenant's rows; the plan says what each needs.
- An isolation level for a batch. An application that needs one opens a transaction at that level and runs the batch in
  it, for one round trip more.
- Statements that go on after one failed, each committed by itself.
- Streaming a result; a batch holds all its results in memory.
- Statements that use another statement's answer. That is one statement in SQL, or two round trips.
- Batches of the framework's EF Core tier.
- Moving the framework's own stores to batches, except the job claim's internal helper; each is a change of its own, with
  a measurement.

## Decisions

- [ADR-0263](../docs/decisions/0263-statements-share-a-round-trip-through-a-batch-with-typed-results.md): a
  batch with typed results, and what was rejected.
- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md) and
  [ADR-0193](../docs/decisions/0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md): the tier, and the
  form each statement runs in.
- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md): why the exception stays as it is.
- [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md) and
  [ADR-0197](../docs/decisions/0197-a-declared-query-s-answer-follows-what-its-statement-returns.md): declared queries and
  what they answer.
- [ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md): how statements are scoped to a tenant.
- [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): the closest semantics on SQLite.
