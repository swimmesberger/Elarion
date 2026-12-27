---
type: Plan
title: "Plan for spec 0091: the insert from a query, the copy-in of a stream, the write check, and the read in batches"
description: "How spec 0091 is built: generated texts that wrap the caller's query in the record's column list, two contracts that make the conflict calls exist only where the record allows them, one runtime class on the session, an IAsyncEnumerable path through the COPY writer and the staged copy, the write check reading the type argument, a read in batches over DECLARE, FETCH and CLOSE on the session's connection, and where the tests and the benchmarks sit."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T18:20:00Z }
status: stable
---
# Plan for spec 0091: the insert from a query, the copy-in of a stream, the write check, and the read in batches

Builds [spec 0091](0091-insert-from-a-query-and-a-streamed-copy-in.md) as decided in
[ADR-0250](../docs/decisions/0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md) and
[ADR-0251](../docs/decisions/0251-a-query-is-read-in-batches-through-a-cursor-in-the-callers-transaction.md). The
branch starts from `main`. Four work packages over disjoint files: A (the insert from a query), B (the copy-in of a
stream), C (the write check), D (the read in batches). A, B and D each add public methods to the SQL session's surface
but in different files; C depends on none of them, but its tests name the methods of A and B, so it lands after them.
D's acceptance test uses A and B, so it lands last or with them.

## Package A: the insert from a query (FR-001 to FR-018)

### The statement

For a record `StockLevel(sku, quantity, price_cents)` keyed by `sku`:

```sql
INSERT INTO stock_levels (sku, quantity, price_cents)
SELECT src.sku, src.quantity, src.price_cents FROM (
<the caller's query>
) AS src WHERE true
-- InsertMissingFromAsync:   ON CONFLICT (sku) DO NOTHING
-- UpsertFromAsync:          ON CONFLICT (sku) DO UPDATE SET quantity = EXCLUDED.quantity, price_cents = EXCLUDED.price_cents
-- InsertFromReturningAsync: RETURNING <every column, in the mapper's order>
```

- **The column list** is the one `InsertSql(model)` writes (every mapped column that is not `[SqlGenerated]`, flattened
  value objects as their columns, quoted where ADR-0185 says), so FR-002 and SC-004 hold by construction. The select
  list is the same names prefixed `src.`.
- **The line breaks** around the query are the paging calls' (ADR-0168): without the second one, a `-- comment` on the
  query's last line would swallow the closing parenthesis.
- **`WHERE true`** is there for SQLite, whose parser needs a `WHERE` between a `SELECT` and `ON CONFLICT`
  ([SQLite upsert](https://www.sqlite.org/lang_upsert.html)); PostgreSQL ignores it. One text for both databases, so
  the provider is not consulted (FR-018).
- **The conflict clauses** reuse what the key statements already compute: `shape.ConflictTarget`, the upsert's
  assignments, and `TenantUpsertAction` for a tenant-scoped record (`DO UPDATE … WHERE stock_levels.tenant_id =
  EXCLUDED.tenant_id`), which is what makes FR-015 hold for the upsert. For `DO NOTHING`, another tenant's row with the
  key is a conflict, so nothing is stored for it (FR-015).
- **The tenant** (FR-014): the tenant column stays in the column list; in the select list its place holds
  `@elarion_tenant` (`SqlTenantColumn.ParameterName`) instead of `src.tenant_id`. The runtime puts the current
  tenant, converted by `SqlTenantColumn.Parse`, in its place as a value of the composed `SqlStatement`, so the statement
  that runs names it `@p0` and the query's parameters follow: one numbering, and the text the build describes is the text
  that runs.
- **A data-modifying query** (FR-012) fails by construction: PostgreSQL refuses `DELETE … RETURNING` as a subquery
  (a syntax error) and a data-modifying `WITH` inside one (`0A000`); SQLite has neither in a subquery. Nothing is
  parsed by the tier. The research note checked both PostgreSQL errors and that the planner flattens the wrapping (the
  plan of the wrapped statement is the inner index scan).

### Generator (`src/Elarion.Sql.Generators`)

- New partial `SqlRecordMapperGenerator.InsertFrom.cs`: for every record, the constants `InsertFromPrefix`
  (`INSERT INTO … SELECT src.… FROM (`), `InsertFromSuffix` (`) AS src WHERE true`) and `InsertFromReturning`
  (` RETURNING …`, from `shape.Returning` or the mapper's column list); with `HasInsertOrGet`, `InsertMissingFromSuffix`;
  with `HasUpsert`, `UpsertFromSuffix`. Emitted from `Keys.cs`'s existing helpers, which move to a shared place where
  needed rather than being copied.
- The record's generated partial implements `ISqlRecord<T>.InsertFromTexts` and, explicitly, the two new contracts
  below where the record qualifies. A record of a view or a row record from a statement gets the texts too; inserting
  fails at the database, as `InsertAsync` of such a record does today.
- Generator tests in `tests/Elarion.Tests/Generators/` (beside `SqlWritesGeneratorTests.cs`): the texts of a plain, a
  keyed, a versioned, a generated-key, a tenant-scoped, a quoted-name and a flattened record, as verified snapshots in
  the style the neighbouring tests use; and that `InsertMissingFromAsync<T>`/`UpsertFromAsync<T>` of a record without
  the contract is a compile error (FR-009), through the compilation-diagnostics helper those tests use.

### Contracts (`src/Elarion.Sql`)

- `ISqlRecord<TSelf>`: `static virtual SqlInsertFromTexts InsertFromTexts`, `[EditorBrowsable(Never)]`, generated for
  every record. The default throws `NotSupportedException` naming a record generated by an older generator.
- `ISqlKeyConflictRecord<TSelf> : ISqlRecord<TSelf>` with `static abstract string InsertMissingFromSuffix`, implemented
  by a keyed record whose key is not `[SqlGenerated]`.
- `ISqlUpsertableRecord<TSelf> : ISqlRecord<TSelf>` with `static abstract string UpsertFromSuffix`, implemented by a
  record that has `UpsertAsync`.
- One type parameter each, so the call names the record alone (`<StockLevel>`), as `ISqlArchivableRecord<TSelf>` does
  for `ArchiveWhereAsync<T>`; `ISqlKeyedRecord<TSelf, TKey>` would force the key type into the call.
- `SqlInsertFromTexts`: the prefix, the suffix and the returning clause, a sealed class like `SqlArchiveTexts`.

### Runtime (`src/Elarion.Sql`)

- New `SqlInsertFromExtensions` (public, static), on `ISqlStatementSession`, each call with an interpolated and a
  `SqlStatement` overload: `InsertFromAsync<T>` and `InsertMissingFromAsync<T>`, `UpsertFromAsync<T>` → `Task<long>`;
  `InsertFromReturningAsync<T>` → `Task<List<T>>`, matching `CopyInAsync` and `QueryAsync`.
- The body follows `SqlArchiveStatements.ArchiveWhereAsync`: `EnsureBuilt`, refuse an empty statement
  (`EnsurePredicate`'s rule, FR-011), `SqlTenantRows.For<T>(session)` before the connection, then refuse the system
  scope (FR-016) with a message that says to enter `ITenantContext.Scope(id)` per tenant; compose prefix + query +
  suffix with `SqlInsertFromTexts.Compose` (the archive's binds its stamp by name, this one the tenant as a value); open the
  connection if closed; one command with `session.CurrentTransaction` (FR-013); bind `elarion_tenant`; run.
- The count: `ExecuteNonQueryAsync`'s `int`, widened. `RETURNING`: read with `T.SqlMapper` as the insert with
  `InsertReturningCommandText` reads, into a list.
- No command listener change: the statement is a `DbCommand`, so listeners and the statement log see it as one.
- The build-time statement checks (`SqlRecordMapperGenerator.Statements.cs`, `ExecuteMethodNames`) find statements by
  the name of the call. The four calls join that list, and the described text is the wrapped statement, prefix and
  suffix composed by the generator as the paging calls compose theirs, so a fixed-text query that lacks a column the
  record writes is reported at build time. `ELSQL068` reads the caller's query alone: the insert around it names a tenant
  column of its own, which would hide a source over a tenant-scoped table that names none. An insert into a record of
  another project is not described, because the compilation has no model of that record.

### Where the tests are

`SqlInsertFromTests.cs` holds the scenarios of packages A and B that both databases share, with a derived class per database:
`SqliteInsertFromTests.cs`, and `PostgreSqlInsertFromTests.cs`, which also holds PostgreSQL's own errors, the reads in
batches and the two import stories. `SqlInsertFromCallTests.cs` holds what is refused before a connection is asked for, and
the composed text. The lists of tests below say what each package's tests cover; these files replace the names they give.

### Tests (`tests/Elarion.Tests/Sql`)

- `SqlInsertFromRows.cs`: the records of the scenarios (`ImportLine`, `StockLevel`, a generated-key record, a
  tenant-scoped `StockLevel`, a quoted-name record).
- `SqlInsertFromTests.cs`: database-free (empty statement refused before the connection, tenant refusals before
  anything is sent, against a session that throws if a connection is asked for).
- `PostgreSqlInsertFromTests.cs` and `SqliteInsertFromTests.cs`, one test per acceptance scenario, named after it:
  order independence, ignored columns, a missing column (`42703` on PostgreSQL), an unassignable value (`42804` on
  PostgreSQL), generated key, empty source, quoted name, returning, both conflict calls with a repeated key (PostgreSQL
  `21000` for the upsert), the tenant scenarios, the data-modifying queries (`42601`, `0A000`).
- `PostgreSqlTenantRowPolicyTests.cs` gains the forced-policy scenario (FR-017), on the `NOSUPERUSER NOBYPASSRLS`
  login that file already sets up.
- `PostgreSqlImportTableTests.cs`: the first story end to end, chunks via `AsyncEnumerable.Chunk` over a generated
  stream, a failing third chunk, the resume after the highest stored line, a failing publish.

### Benchmark (SC-002)

`tests/Elarion.Benchmarks/SqlMapping/PostgreSqlSqlInsertFromBenchmarks.cs`: 100,000 rows from an import table into an
empty target, `InsertFromAsync` and `InsertMissingFromAsync` against the hand-written statement with the column list in
order through `ExecuteAsync`. The difference should be the composition alone; a larger one means the wrapping was not
flattened, which the test of the plan above would then also show.

### Published pages

- `docs/capabilities/sql-mapping.mdx`: a section **Insert from a query** after "Copy many rows", with the import-table
  pattern as its example, the table of the four calls (which records have them, what they answer), the name matching
  and its errors, the tenant rules, the repeated-key failure of the upsert, and that the conflict calls exist only
  where the record allows; a row in the "Reads and writes" table and in "What the generator emits".
- `docs/capabilities/multi-tenancy.mdx`: the insert from a query among the writes of a tenant-scoped record, and the
  refusal of the system scope.
- `docs/capabilities/bulk-operations.mdx` (as PR #325 leaves it): link the import table pattern from "one call
  or chunks".
- `CHANGELOG.md`: an `Added` entry.

## Package B: the copy-in of a stream (FR-019 to FR-025)

### Runtime (`src/Elarion.Sql`)

- `SqlSessionExtensions.CopyInAsync<T>(this ISqlStatementSession, IAsyncEnumerable<T> rows, CancellationToken)`.
  Order: tenant (`SqlTenantRows.For<T>`, no I/O) → `rows.WithCancellation(ct).GetAsyncEnumerator()` →
  `MoveNextAsync()`; false → dispose, answer 0, connection never asked for (FR-021) → connection → the same branch as
  the `IEnumerable` overload (writer, staging, fallback), with the first row put back in front.
- `SqlCopyIn<T>` gains `CopyAsync(DbConnection, IAsyncEnumerator<T> first-row-consumed, SqlTenantStamp?, ct)` and the
  staged counterpart as virtual members, generated under the Npgsql provider beside the existing ones. The generated
  writer's loop becomes `await foreach`-shaped: `StartRowAsync`, the columns, then the next `MoveNextAsync`. One
  generated body per shape, not one per overload: the `IEnumerable` overload can call the async one through an
  adapter only if the benchmark below shows no cost; otherwise both are emitted from one template.
- `SqlCopyStaging.CopyIfRowSecurityAsync` gains the stream form; the `row_security_active` check runs after the first
  row, as the connection is not touched before it.
- The fallback (SQLite, no writer): an internal stream form of `InsertManyAsync`'s path that reads up to one statement's
  rows (5,000 under the arrays, 1,000 per batch, one on SQLite) before it sends them (FR-020), always in the session's
  transaction or one of its own once a row exists (FR-024).
- Failure (FR-023): the importer is disposed without `CompleteAsync`, which cancels the `COPY`; a transaction of the
  call's own is rolled back with `CancellationToken.None`, as `CopyIfRowSecurityAsync` does today. The test checks that
  a `SELECT 1` on the session succeeds after a failed copy without a transaction.
- Overload resolution: a type that implements both `IEnumerable<T>` and `IAsyncEnumerable<T>` is ambiguous; the
  published page says to cast. No such type is in the tier.

### Tests

- `tests/Elarion.Tests/Sql/SqlWritesTests.cs` and its PostgreSQL counterpart: one test per scenario of the stream story.
  Memory (FR-020, SC-001): a stream of 200,000 rows of about 1 KB produced on the fly, `GC.GetTotalAllocatedBytes`
  before and after against the rows' size, and the producer's count of rows pulled while the copy has not completed,
  read through a hook in the producer.
- `PostgreSqlTenantRowPolicyTests.cs`: the staged copy of a stream.
- The generator snapshot tests of the COPY writer change with the new members.

### Benchmark

`PostgreSqlSqlCopyInBenchmarks.cs` gains the stream form beside the list form at the same row counts, to show the
`IAsyncEnumerable` costs what its `MoveNextAsync` costs and nothing more.

### Published pages

`docs/capabilities/sql-mapping.mdx` "Copy many rows": the stream overload, what one copy holds while the stream is slow
(the connection, a snapshot, `ROW EXCLUSIVE`), and that `statement_timeout` bounds the whole copy; link the import table
pattern. `CHANGELOG.md`.

## Package C: the write check (FR-026 to FR-028)

### Analyzer (`src/Elarion.Generators/EntityWriterAnalyzer.cs`)

- In the session branch of `AnalyzeInvocation`: when `WrittenArgument` finds no record, take
  `method.TypeArguments.FirstOrDefault()` and ask `state.Written` of it, as the EF set branch does. This covers the four
  calls of A, whose arguments carry no record (FR-026), and the stream copy (FR-027).
- `ElementType` also unwraps `IAsyncEnumerable<T>`, so a stream passed to a non-generic generated method is seen too.
- The query is an argument of type `SqlInterpolatedStringHandler` or `SqlStatement`; neither is a record, so the tables
  it reads are never reported (FR-028).
- Tests in `tests/Elarion.Tests/Analyzers/EntityWriterAnalyzerTests.cs`: each call of A from another module, from no
  module, and from the writing module (nothing); the stream copy; a query over another module's table into the
  module's own record (nothing).

### Published pages

`docs/reference/diagnostics.mdx`, `ELMOD032`: "runs an insert from a query into it"; `docs/concepts/solution-structure.mdx`
"One module writes a shared entity": the limit still excludes SQL text run with `ExecuteAsync`.

## Package D: the read in batches (FR-029 to FR-043)

### The statements

For one enumeration, on the session's connection, in its transaction:

```sql
DECLARE elarion_batches_17 NO SCROLL CURSOR FOR <the caller's query>   -- once, with the query's parameters
FETCH 10000 FROM elarion_batches_17                                    -- once per batch, until fewer rows than asked
CLOSE elarion_batches_17                                               -- when the enumeration ends, early or not
```

- **The cursor's name** is `elarion_batches_` and a number from a process-wide `Interlocked.Increment`, so two
  enumerations on one connection never share a name (FR-036). It is generated, never the caller's, so it is spliced
  into the text as an identifier, not bound.
- **`FETCH n`** takes the count as a literal: `FETCH` accepts no parameter for it, and the count is an `int` the call
  checked (FR-030).
- **The parameters** of the query are bound on the `DECLARE` command, sent as every tier command is (positional on
  PostgreSQL, `SqlCommandExecution`, ADR-0193). PostgreSQL binds them inside `DECLARE … FOR`, which the test of FR-035 shows. A line
  break stands before the query, as above.
- **The end** is a fetch that answers fewer rows than asked: it is yielded when it has any, and no further `FETCH` is
  sent. A fetch of exactly `n` rows is followed by one more, which may answer none, and nothing is yielded for it
  (FR-034).
- **The snapshot** (FR-033) is PostgreSQL's: a cursor reads from the snapshot of its `DECLARE`, and "In PostgreSQL,
  all cursors are insensitive" ([DECLARE](https://www.postgresql.org/docs/17/sql-declare.html)); the test writes into
  the table being read and checks the next batch.

### Runtime (`src/Elarion.Sql`)

- `SqlSessionExtensions.QueryBatchesAsync<T>(this ISqlStatementSession, SqlStatement sql, int batchSize =
  SqlBatches.DefaultSize, CancellationToken)` and the interpolated overload, `T : ISqlRecord<T>`, returning
  `IAsyncEnumerable<IReadOnlyList<T>>`. An `async` iterator with `[EnumeratorCancellation]`, like
  `QueryUnbufferedAsync`.
- Order on the first `MoveNextAsync`: `EnsureBuilt`, `batchSize` (FR-030), the transaction
  (`session.CurrentTransaction is null && Transaction.Current is null` → `InvalidOperationException`, FR-037, the same
  test #327 uses for the cancel), the connection, the provider (`SqlProviderDetection.IsNpgsql`, else
  `NotSupportedException` naming the provider and pointing at `QueryUnbufferedAsync` and keyset pages, as
  `ThrowIfArrayParametersUnsupported` does, FR-038), then `DECLARE`.
- Each batch: one `FETCH` command with `session.CurrentTransaction`, its reader read to the end into a new `List<T>`
  through `T.SqlMapper`, the reader disposed, then `yield return` (FR-032). The caller owns the list. It gets its capacity
  up front, 10,000 at most for the first batch and `batchSize` once a batch was full: a list that grows copies its array,
  onto the large object heap past 85 KB. The connection is asked of the session before each `FETCH`, so that a loop body
  that ran in another tenant leaves the next batch in the enumeration's own (FR-042).
- `finally`: `CLOSE`, with `CancellationToken.None`. A failure of the `CLOSE` is swallowed, never thrown from the
  dispose (FR-040): a cursor without `WITH HOLD` ends with its transaction, so a failed close loses nothing, and the
  common reason it fails is a transaction the caller's exception already aborted (`25P02`).
- The tenant (FR-042): nothing of its own. The session sets `elarion.tenant` before its statements under
  `EnforceTenantRows()`, so the policy applies to the `FETCH`es as to any read, and a hand-written query is not
  rewritten, as with `QueryAsync`.
- `SqlBatches.DefaultSize = 10_000`, public, so a caller can name it.

### Generator

- `QueryBatchesAsync` joins `ExecuteMethodNames` in `SqlRecordMapperGenerator.Statements.cs`, with the query itself as
  the described text (FR-043), as `QueryUnbufferedAsync` has.
- The module write check needs nothing: the name starts with `Query`, not a write prefix, and the writes of the loop
  body are calls of their own.

### Tests (`tests/Elarion.Tests/Sql`)

- `PostgreSqlQueryBatchesTests.cs`, one test per scenario of the two batch stories and the PostgreSQL ones of the
  third, first of all the parameter binding inside `DECLARE` (FR-035) and two nested enumerations (FR-036). The early
  exit reads `pg_cursors` after the `break` to show the cursor is closed, and runs a statement after it (FR-039). The
  snapshot test inserts into the table being read between two batches (FR-033).
- `SqlQueryBatchesTests.cs`, database-free: the batch size and the transaction refusals before a connection is asked
  for; `SqliteQueryBatchesTests.cs`: the refusal by name (FR-038).
- `PostgreSqlTenantRowPolicyTests.cs`: a read in batches under the forced policy (FR-042).
- `PostgreSqlImportTableTests.cs` (package A) gains the read, transform and write scenario.
- Generator: a fixed-text query passed to `QueryBatchesAsync` is described and reported as one passed to `QueryAsync`
  (FR-043).
- The fixture's statement log lists a text run five times on one connection (`Repeated(atLeast: 5)`, ADR-0154): a read
  of five batches or more repeats its `FETCH`. A test that asserts no repeats around a read in batches excludes the
  cursor's statements; the log itself does not change.

### Benchmark (SC-006, SC-007)

A new `tests/Elarion.Benchmarks/SqlMapping/PostgreSqlSqlBatchesBenchmarks.cs` (no benchmark reads unbuffered yet):
1,000,000 rows read with `QueryBatchesAsync` at 1,000 and 10,000 rows a batch, against `QueryUnbufferedAsync` as the
baseline, in a transaction for both, with the allocated bytes. The research note's E-C measured raw Npgsql at 2.39 s (1,000) and 1.60 s (10,000)
against 1.58 s for a stream.

**SC-006 is not met for small rows.** PostgreSQL keeps each `FETCH`'s rows in a tuple store before it sends them, and a
batch keeps its rows alive where a stream drops each one. 1,000,000 rows of three columns and about 20 bytes took 140 ms
as a stream and 178 ms in batches of 10,000, 27 % longer (medians of 15 alternating reads, Apple M4 Pro, PostgreSQL 18 on
the same machine, which other work loaded). Giving the lists their capacity up front took 17 % off the allocated bytes. The
same `FETCH`es without any list were still at least 20 % slower than the stream, so no change in the tier reaches 10 % for
such rows. The difference is about 40 ns a row, which a loop body that transforms and writes the row hides.

The insert from a query was measured the same way (SC-002): 100,000 rows took 130.4 ms with the hand-written
statement and 130.3 ms with `InsertFromAsync` (medians of 50), and both run one plan, which a test compares. The copy of a
stream of 10,000 rows took 10.3 ms, the copy of a list 10.2 ms (medians of 100).

### Published pages

- `docs/capabilities/sql-mapping.mdx`: the paragraph after "Insert many rows" that says the API does not wrap the
  cursor is replaced by a section **Read in batches**: the call, the read, transform and write loop with the import
  table, what it holds (a snapshot for the whole transaction, which holds back vacuum in every table of the database;
  the session `idle in transaction` between fetches, so `idle_in_transaction_session_timeout` applies while the loop
  body works; `cursor_tuple_fraction`, 0.1 by default, which makes the planner prefer a plan that starts fast; one round
  trip per batch; the command timeout per `FETCH`, not for the read), and when to use it instead of
  `QueryKeysetPageAsync` (one snapshot across the batches, a query without a unique sort key, a costly sorted or joined
  query that should not run again per page) or `QueryUnbufferedAsync` (nothing else to do on the connection). A row in
  the "Reads and writes" table.
- `CHANGELOG.md`: an `Added` entry.
- The `elarion` skill: one line beside the unbuffered read.

## Outside the packages

- `GLOSSARY.md`: **Insert from a query**, added with ADR-0250, and **Read in batches**, added with ADR-0251.
- The `elarion` skill (`.agents/skills/elarion/`), which ships in the package (ADR-0242): one line under the SQL tier's
  writes pointing at the insert from a query and the import table pattern.
- A sample is not required; the import table test is the worked example. If one is wanted, the `EdgeTelemetry`
  sample, which already uses `CopyInAsync`, is the place.

## Order and checks

A, B, C and D in that order, each a commit with its tests and pages; B and D's own tests may go first, D's acceptance
test needs A and B. Before review: `make check`, the baseline build and tests of `AGENTS.md`, the three benchmarks above
in Release, and the end-to-end web benchmark is not needed (no request-path change).
