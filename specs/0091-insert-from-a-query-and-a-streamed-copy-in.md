---
type: Specification
title: "Spec 0091: insert the rows of a query by column name, copy in a stream of rows, and read a query in batches"
description: "Every SQL record gets InsertFromAsync and InsertFromReturningAsync, a keyed one InsertMissingFromAsync and UpsertFromAsync: the rows of the caller's query are inserted in one statement, matched to the record's columns by name, with the conflict clause from the key and the tenant from the session; CopyInAsync takes an IAsyncEnumerable as well; the module write check sees both; QueryBatchesAsync reads a query in batches through a cursor in the caller's transaction, so the connection is free between batches; an import through an import table is the acceptance scenario."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T18:00:00Z }
status: stable
---
# Spec 0091: insert the rows of a query by column name, copy in a stream of rows, and read a query in batches

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): `EnforceTenantRows()` and tenant-scoped records are gone, and with them every scenario and requirement here that names them.

## Intent

The published page [SQL mapping](../docs/capabilities/sql-mapping.mdx) is the baseline: `ExecuteAsync($"INSERT INTO …
SELECT …")` runs a hand-written insert from a query, and `CopyInAsync(rows)` copies an `IEnumerable<T>` with binary
`COPY`. A hand-written `INSERT … SELECT` binds the query's columns to the table's by position and converts types
silently, so two swapped columns of one type are stored swapped; its column list drifts from the record; it stamps no
tenant; and its conflict clause and the mapping of returned rows are written by hand. After this change a SQL record
inserts the rows of a query in one statement, an **insert from a query**: the tier writes the record's column list,
takes each column from the query's output column of the same name, adds the conflict clause from the record's key and
the current tenant of a tenant-scoped record; the query stays the caller's SQL. `CopyInAsync` also takes an
`IAsyncEnumerable<T>`, so an upload streams into the database without blocking on each row. Together they make an
import restartable: chunks of an upload are copied into an import table and committed one by one, and one insert from a
query publishes them into the real table in a short transaction at the end. The module write check (`ELMOD032`) sees
both calls. A third read mode joins `QueryAsync` (buffered) and `QueryUnbufferedAsync` (streamed): `QueryBatchesAsync`
reads a query in batches through a server-side cursor in the caller's transaction, as JDBC's fetch size does, and hands
out each batch only once it has been read to its end, so the loop body can write on the same connection, in the same
transaction, between two batches: read, transform in .NET, write.
[ADR-0250](../docs/decisions/0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md) and
[ADR-0251](../docs/decisions/0251-a-query-is-read-in-batches-through-a-cursor-in-the-callers-transaction.md) record why;
the research note [Streaming rows to and from PostgreSQL](https://github.com/swimmesberger/Elarion/blob/feat/bulk-upsert-read-back/docs/research/2026-12-21-streaming-rows-to-and-from-postgresql.md)
(on the branch of pull request #325) is the input.

## User scenarios

### An upload is imported through an import table and published at once (P1)

The records: `ImportLine`, the import table `import_lines`, keyed by `(import_id, line)`, with the columns `sku`,
`quantity` and `price_cents`; `StockLevel`, the table `stock_levels`, keyed by `sku`, with `quantity` and
`price_cents`, no version.

- Given an upload of 25,000 lines read as an `IAsyncEnumerable<ImportLine>`, cut into chunks of 10,000, when each chunk
  is copied with `CopyInAsync` on a session without a transaction, then each chunk is committed when its call returns,
  and `import_lines` holds 25,000 rows of the import.
- Given those rows, when one transaction runs `InsertMissingFromAsync<StockLevel>($"SELECT sku, quantity, price_cents
  FROM {ImportLine.Table} WHERE import_id = {id}")` and deletes the import's lines, then `stock_levels` holds a row for
  every new `sku`, an existing `sku` keeps its row unchanged, the call answers the number of rows it inserted, and the
  import table holds none of the import's lines after the commit.
- Given the same rows, when `UpsertFromAsync<StockLevel>` runs instead, then an existing `sku` gets the quantity and the
  price of its line and the call answers the rows inserted or updated.
- Given an upload whose third chunk fails (the client disconnects, a row violates a constraint), when the copy of that
  chunk throws, then the first two chunks stay in the import table and nothing of the third is stored; when the upload
  resumes after the highest `line` stored, then the import table holds every line once.
- Given a publish whose query yields a row that violates a constraint of `stock_levels`, when the transaction runs, then
  the call throws the database's error, no row of the import reaches `stock_levels`, and the import table keeps the
  import's lines.

### The rows of a query are inserted by column name (P1)

- Given `StockLevel` and a query whose output columns are `price_cents, quantity, sku`, in that order, when
  `InsertFromAsync<StockLevel>` runs, then each row's `quantity` and `price_cents` are stored in the columns of those
  names.
- Given a query that also answers a column `StockLevel` does not map, when the insert runs, then that column is ignored.
- Given a query without a `price_cents` output column, when the insert runs, then it throws the database's error and no
  row is stored.
- Given a query that answers `price_cents` as `text`, which PostgreSQL does not assign to an integer column, when the
  insert runs, then it throws the database's error and no row is stored.
- Given a record with a `[SqlGenerated]` key and a query that also answers that column, when the insert runs, then the
  database assigns every row's key, as an insert of one row does.
- Given a query that answers no row, when the insert runs, then it answers 0 and stores nothing.
- Given a record whose column needs quoting (`"PriceCents"`), when the query answers `AS "PriceCents"`, then the value
  is stored in that column.

### The inserted rows are read back (P2)

- Given a record with a `[SqlGenerated]` key, when `InsertFromReturningAsync<T>` runs, then it answers every inserted
  row as stored, with the keys the database assigned.
- Given a query that answers no row, when it runs, then it answers an empty list.

### A conflict on the key is resolved by the call's name (P1)

- Given `stock_levels` holding the `sku` `A`, when `InsertMissingFromAsync<StockLevel>` inserts the `sku`s `A` and `B`,
  then `B` is inserted, `A` is unchanged, and the call answers 1.
- Given a query that answers the `sku` `C` twice, when `InsertMissingFromAsync<StockLevel>` runs, then one row `C` is
  stored and the call answers 1.
- Given `stock_levels` holding `A`, when `UpsertFromAsync<StockLevel>` writes `A` and `B`, then `A` gets the new
  quantity and price, `B` is inserted, and the call answers 2.
- Given a query that answers the `sku` `C` twice, when `UpsertFromAsync<StockLevel>` runs, then it throws the
  database's error and no row is stored.
- Given a record without a key, a record whose key is `[SqlGenerated]`, or, for `UpsertFromAsync`, a record with a
  `[SqlVersion]`, when application code calls the conflict call, then the code does not build.

### A tenant-scoped record is written in the current tenant only (P1)

- Given a tenant-scoped `StockLevel` and a session in tenant `t1`, when an insert from a query runs over a query that
  does not answer the tenant column, then every row is stored with the tenant `t1`.
- Given the same session and a query that answers a tenant column with another tenant's value, when the insert runs,
  then every row is stored with the tenant `t1`.
- Given a row of tenant `t2` with the `sku` `A`, when `UpsertFromAsync` or `InsertMissingFromAsync` runs in `t1` over
  a query that answers `A`, then the row of `t2` is unchanged, no row `A` is stored for `t1`, and the row is not counted.
- Given a session in the system scope, or with no tenant, when any insert from a query of a tenant-scoped record is
  called, then it throws `TenantScopeViolationException` and nothing is sent.
- Given `EnforceTenantRows()` and a login the forced policy applies to, when an insert from a query runs in `t1`, then
  the rows are stored, and the policy restricts the rows the query reads from a tenant-scoped table to `t1`.

### The query cannot do more than read (P2)

- Given a query that renders to nothing, when any insert from a query is called, then it throws `ArgumentException`
  before the connection is obtained.
- Given a query that is a `DELETE … RETURNING`, or that starts with a data-modifying `WITH`, when the insert runs, then
  it throws the database's error and no row is deleted or stored.

### A stream of rows is copied without being held (P1)

- Given an `IAsyncEnumerable<T>` that yields 200,000 rows, when `CopyInAsync` copies it on PostgreSQL, then every row is
  stored, the call answers 200,000, and the process never holds more than a few rows of the stream.
- Given a stream that yields no row, when it is copied, then nothing is sent to the database and the call answers 0.
- Given a stream that throws after 1,000 rows, when it is copied on a session without a transaction, then the call
  throws that exception, no row is stored, and the next statement on the session succeeds.
- Given a stream copied inside a unit of work that throws, when the unit of work rolls back, then no row is stored.
- Given a cancelled token, when the copy is running, then the stream's enumeration and the copy stop, the call throws
  `OperationCanceledException`, and no row is stored.
- Given a tenant-scoped record and a session in `t1`, when the stream yields a row whose tenant is unset, then it is
  stored with `t1`; when it yields a row of `t2`, then the call throws `TenantScopeViolationException` and no row is
  stored.
- Given `EnforceTenantRows()` and a login the forced policy applies to, when a stream is copied, then the rows are
  stored through the staged copy.
- Given SQLite, or a record generated without the Npgsql provider, when a stream is copied, then its rows are inserted
  as `InsertManyAsync` inserts them, and the stream is read while they are inserted.

### A query is read in batches and written between them on one connection (P1)

The records of the import story, and `StockMovement`, the table `stock_movements`, one row per change of a stock level,
without a key.

- Given 25,000 lines of an import in `import_lines`, when one transaction enumerates
  `QueryBatchesAsync<ImportLine>($"SELECT … FROM {ImportLine.Table} WHERE import_id = {id} ORDER BY line", 10_000)`,
  maps each batch in .NET to `StockMovement` rows and copies them with `CopyInAsync` before the next batch, then
  publishes with `UpsertFromAsync<StockLevel>` and commits, then `stock_movements` holds 25,000 rows, `stock_levels` the
  import's levels, and the enumeration yielded batches of 10,000, 10,000 and 5,000 rows.
- Given the same enumeration, when the mapping of the second batch throws, then the exception reaches the caller, the
  unit of work rolls back, and neither `stock_movements` nor `stock_levels` holds a row of the import.
- Given a statement on the session inside the loop body (an insert from a query, `ExecuteAsync`, `QueryAsync`), when
  it runs between two batches, then it succeeds on the same connection and in the same transaction.
- Given rows the loop body inserts into the table the query reads, when the next batch is fetched, then it does not
  contain them: the batches are read from the snapshot taken when the enumeration started.

### Batches end, stop early and nest (P1)

- Given a query that answers no row, when it is enumerated in batches, then no batch is yielded.
- Given a query that answers 20,000 rows and a batch size of 10,000, when it is enumerated, then two batches are
  yielded and no empty batch follows.
- Given an enumeration left after its first batch (`break`, `Take`, an exception of the caller), when the session runs
  its next statement in the same transaction, then it succeeds and the cursor is gone.
- Given two enumerations open on one session at the same time, one inside the loop body of the other, when both are
  read to their end, then each yields its own rows.
- Given an interpolated value in the query, when it is enumerated, then the value is bound as a parameter and the rows
  are those the value selects.
- Given a batch size that is zero or negative, when the call is enumerated, then it throws
  `ArgumentOutOfRangeException` before anything is sent.
- Given a cancelled token, when an enumeration is fetching, then it throws `OperationCanceledException`.

### A read in batches needs a transaction and PostgreSQL (P2)

- Given a session without a transaction, neither its own nor an ambient `TransactionScope`, when `QueryBatchesAsync` is
  enumerated, then it throws `InvalidOperationException` that says to run it in a unit of work or a transaction, and
  nothing is sent.
- Given a session on SQLite in a transaction, when it is enumerated, then it throws `NotSupportedException` that names
  SQLite, and nothing is sent.
- Given a session in tenant `t1` under `EnforceTenantRows()`, when a query over a tenant-scoped table is enumerated in
  batches, then the forced policy restricts its rows to `t1`, as it does for `QueryAsync`.

### A write into another module's table is reported (P2)

- Given `StockLevel` marked `[WrittenBy("Inventory")]`, when code of the module `Sales` calls
  `InsertFromAsync<StockLevel>`, `InsertMissingFromAsync<StockLevel>`, `UpsertFromAsync<StockLevel>` or
  `InsertFromReturningAsync<StockLevel>`, then the build reports `ELMOD032`; under no module, `ELMOD033`.
- Given the same record, when code of `Sales` calls `CopyInAsync` with an `IAsyncEnumerable<StockLevel>`, then the build
  reports `ELMOD032`.
- Given code of `Sales` whose query reads `stock_levels` and whose insert writes a record of `Sales`, when it builds,
  then nothing is reported.

### Both databases (P2)

- Given SQLite, when the scenarios of inserting by column name, reading back, resolving a conflict and stamping the
  tenant run, then they behave as on PostgreSQL, with SQLite's errors; a `text` value for an integer column is stored
  as SQLite's type affinity stores it.

## Requirements

### Insert from a query

- **FR-001**: Every SQL record MUST have `InsertFromAsync<T>(query)` on the SQL session, taking the query as an
  interpolated statement or a `SqlStatement`, which inserts the rows the query answers into the record's table in one
  statement and answers the number of rows inserted.
- **FR-002**: An insert from a query MUST write exactly the columns an insert of one row of the record writes, and MUST
  take each column's value from the query's output column of the same name, whatever their order in the query.
- **FR-003**: An output column of the query that the insert does not write MUST be ignored; a column the insert writes
  that the query does not answer MUST fail the statement with the database's error, storing no row.
- **FR-004**: The tier MUST NOT convert a value of the query: it reaches its column as an assigned value does, and a
  value the database cannot assign fails the statement, storing no row.
- **FR-005**: A keyed SQL record whose key is not `[SqlGenerated]` MUST have `InsertMissingFromAsync<T>(query)`, which
  inserts only the rows whose key the table does not hold, inserts a key the query answers more than once only once,
  and answers the number of rows inserted.
- **FR-006**: A keyed SQL record that has `UpsertAsync` MUST have `UpsertFromAsync<T>(query)`, which inserts the rows
  whose key is new, assigns the columns `UpsertAsync` assigns of the rows whose key exists, and answers the number of
  rows inserted or updated.
- **FR-007**: `UpsertFromAsync` over a query that answers one key more than once MUST fail with the database's error,
  storing no row.
- **FR-008**: Every SQL record MUST have `InsertFromReturningAsync<T>(query)`, which answers the inserted rows as stored,
  values the database assigned included, read through the record's generated mapper.
- **FR-009**: `InsertMissingFromAsync` of a record without a key or with a `[SqlGenerated]` key, and `UpsertFromAsync`
  of a record that has no `UpsertAsync`, MUST NOT build.
- **FR-010**: The tier MUST NOT add a predicate, a join, an ordering or a column list of its own to the query; the
  query's interpolated values MUST be bound as parameters, as in every interpolated statement of the tier.
- **FR-011**: A query that renders to nothing MUST be refused with `ArgumentException` before the connection is
  obtained.
- **FR-012**: A query that modifies data, a `DELETE`, `UPDATE` or `INSERT` with `RETURNING`, or a data-modifying `WITH`,
  MUST fail with the database's error before any row is changed.
- **FR-013**: Each insert from a query MUST be one statement on the session's connection, inside the session's
  transaction when one is active and committed on its own otherwise.
- **FR-014**: For a tenant-scoped record, an insert from a query MUST store every row with the session's current tenant
  and MUST NOT read the tenant column from the query.
- **FR-015**: For a tenant-scoped record, `InsertMissingFromAsync` and `UpsertFromAsync` MUST NOT change a row of
  another tenant: a row whose key another tenant's row holds is neither stored nor counted.
- **FR-016**: For a tenant-scoped record, an insert from a query in the system scope, or in a session without a tenant,
  MUST throw `TenantScopeViolationException` before anything is sent.
- **FR-017**: An insert from a query MUST succeed under `EnforceTenantRows()` on a login the forced policy applies to.
- **FR-018**: On SQLite, an insert from a query MUST behave as on PostgreSQL, except for the database's errors and for
  the conversion of a value, which follows SQLite's type affinity.

### Copy-in of a stream

- **FR-019**: The SQL session MUST have `CopyInAsync<T>(IAsyncEnumerable<T> rows)`, which writes every row the stream
  yields as `CopyInAsync(IEnumerable<T>)` writes its rows, binary `COPY` and the staged copy included, and answers the
  number of rows written.
- **FR-020**: The copy of a stream MUST NOT buffer it: on PostgreSQL it reads the next row only when the previous one
  was written to the copy, and where it inserts as `InsertManyAsync` does it holds at most one statement's rows.
- **FR-021**: The copy of a stream MUST await the stream's first row before it obtains the connection; a stream that
  yields no row MUST send nothing and answer 0.
- **FR-022**: The copy of a stream MUST pass its cancellation token to the stream's enumeration and to the copy.
- **FR-023**: When the stream throws, or the token is cancelled, the copy MUST throw that exception, MUST commit no row
  of the stream, and on a session without a transaction MUST leave the session usable for the next statement.
- **FR-024**: Where `CopyInAsync(IEnumerable<T>)` inserts its rows in a transaction of its own, the copy of a stream
  MUST do so for every stream that yields a row.
- **FR-025**: For a tenant-scoped record, the copy of a stream MUST stamp and check each row as it is yielded, as
  `CopyInAsync(IEnumerable<T>)` does: a row of another tenant aborts the copy, and no row of it is committed.

### The module write check

- **FR-026**: The module write check MUST report `InsertFromAsync`, `InsertMissingFromAsync`, `UpsertFromAsync` and
  `InsertFromReturningAsync` of a record whose `[WrittenBy]` names another module (`ELMOD032`), or called from code
  under no module (`ELMOD033`), by the record named as the call's type argument.
- **FR-027**: The module write check MUST report `CopyInAsync` of an `IAsyncEnumerable<T>` as it reports the copy of an
  `IEnumerable<T>`.
- **FR-028**: The module write check MUST NOT report the tables an insert from a query reads.

### Reads in batches

- **FR-029**: The SQL session MUST have `QueryBatchesAsync<T>(query, batchSize)`, taking the query as an interpolated
  statement or a `SqlStatement`, which answers an `IAsyncEnumerable<IReadOnlyList<T>>` of the query's rows, in the
  query's order, in batches of `batchSize` rows, the last one possibly smaller, each row read through the record's
  generated mapper.
- **FR-030**: `batchSize` MUST default to 10,000, and a value below 1 MUST be refused with
  `ArgumentOutOfRangeException` before anything is sent.
- **FR-031**: The enumeration MUST read the query through one server-side cursor: it is declared when the enumeration
  starts, each batch is one fetch of `batchSize` rows from it, and it is closed when the enumeration ends, whether it
  is read to its end or left early.
- **FR-032**: Each batch MUST be read to its end, and the connection MUST be free for any other statement of the
  session, before the batch is handed to the caller.
- **FR-033**: Every batch of one enumeration MUST be read from one snapshot, taken when the enumeration starts: rows the
  caller writes between two batches are not read.
- **FR-034**: An enumeration MUST NOT yield an empty batch, so a query that answers no row yields no batch.
- **FR-035**: The query's interpolated values MUST be bound as parameters, as in every interpolated statement of the
  tier.
- **FR-036**: Two enumerations open at the same time on one session MUST NOT interfere with each other.
- **FR-037**: An enumeration on a session without a transaction, neither the session's nor an ambient
  `TransactionScope`, MUST throw `InvalidOperationException` before anything is sent.
- **FR-038**: An enumeration on a connection that is not PostgreSQL's MUST throw `NotSupportedException` that names the
  database, before any statement is sent.
- **FR-039**: An enumeration left early MUST leave the session's transaction usable for its next statement.
- **FR-040**: An exception of the caller, of a fetch or of a cancellation MUST reach the caller unchanged, and MUST NOT
  be replaced by a failure to close the cursor.
- **FR-041**: The cancellation token MUST be passed to every statement of the enumeration.
- **FR-042**: The tenant and row-level security MUST apply to a read in batches as they apply to `QueryAsync` of the
  same query.
- **FR-043**: A fixed-text query passed to `QueryBatchesAsync` MUST be checked at build time as the same query passed to
  `QueryAsync` is.

## Success criteria

- **SC-001**: An upload of one million rows streamed into one copy keeps the process's memory within the bound of an
  upload of ten thousand rows.
- **SC-002**: Publishing 100,000 rows of an import table with an insert from a query takes no more than 10 % longer
  than the same statement written by hand with its columns in order.
- **SC-003**: The acceptance import of the first scenario is written without a column list, a tenant value or a
  conflict clause in application code.
- **SC-004**: A column added to a record and its table is written by every insert from a query of that record without
  a change to the calling code.
- **SC-005**: Two columns of one type swapped in a query's output are stored in the columns they are named for.
- **SC-006**: Reading one million rows in batches of 10,000 takes no more than 10 % longer than streaming them with
  `QueryUnbufferedAsync`.
- **SC-007**: A read in batches of one million rows holds no more than one batch of rows in the process at a time, when
  the caller keeps none.
- **SC-008**: The second acceptance scenario, read, transform and write in one transaction, is written without a cursor
  statement, a transaction of its own or a row mapping in application code.

## Out of scope

- A column list or a subset of the record's columns given by the caller: a partial insert stays hand-written.
- A conflict target other than the record's key, such as a `[SqlUnique]` constraint, and a conflict clause of the
  caller's.
- Reading back the rows of `InsertMissingFromAsync` and `UpsertFromAsync`.
- An insert from a query that works across tenants in the system scope; it stays hand-written.
- A move, a delete and an insert in one statement: the archive's moves cover their case, other moves stay hand-written.
- A [declared query](../docs/capabilities/sql-mapping.mdx) as the source, with its columns checked against the schema
  snapshot at build time.
- A chunking helper over an `IAsyncEnumerable<T>` (a count and a time limit); the application chunks with
  `AsyncEnumerable.Chunk` or a loop of its own.
- An `IAsyncEnumerable<T>` overload of `InsertManyAsync`.
- The EF Core tier: it has no insert from a query (EF Core's own design keeps it separate, dotnet/efcore#27320).
- Cancelling the command of `QueryUnbufferedAsync` when an enumeration stops early, and the corrections to the
  streaming paragraph of the published page, which the research note also proposes.
- `ArchiveWhereAsync` and `RestoreWhereAsync` in the module write check, which misses them today as well.
- A cursor that outlives its transaction (`WITH HOLD`), a scrollable cursor, and a read in batches outside a
  transaction.
- A read in batches on SQLite, which has no server-side cursor.
- A read in batches with an explicit mapper, of single values, or row by row: a caller who wants rows flattens the
  batches (`SelectMany`).
- A batch cut by time or by size in bytes rather than by a count of rows.
- A read in batches on the EF Core tier.

## Decisions

- [ADR-0250](../docs/decisions/0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md): the insert
  from a query, its four calls, matching by name, the key as the only conflict target, the tenant, the stream overload
  of the copy and the write check. It amends [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md)
  (decision 9) and [ADR-0174](../docs/decisions/0174-binary-copy-on-the-sql-session.md).
- [ADR-0251](../docs/decisions/0251-a-query-is-read-in-batches-through-a-cursor-in-the-callers-transaction.md): the read
  in batches through a cursor, its transaction, its default batch size, SQLite and the rejected `WITH HOLD`.
- [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): SQLite goes without a feature it has no close
  equivalent of, and says so by name.
- [ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md): how the tier writes rows per tenant.
- [ADR-0107](../docs/decisions/0107-a-shared-entity-names-the-module-that-writes-it.md): the module write check.
- [ADR-0155](../docs/decisions/0155-a-deleted-row-moves-to-an-archive-table.md): the precedent of a set-based statement
  with the caller's SQL between the generator's column lists.
