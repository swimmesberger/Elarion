---
type: Architecture Decision Record
title: "ADR-0250: A SQL record inserts the rows of a query by column name"
description: "Every SQL record gets an insert from a query, InsertFromAsync<T> and InsertFromReturningAsync<T>, and a keyed one InsertMissingFromAsync<T> and UpsertFromAsync<T> where its key statements allow them: the generator wraps the caller's query as SELECT src.c… FROM (query) AS src, so columns match by name, writes the conflict clause from the key and stamps the current tenant, refusing the system scope; CopyInAsync takes an IAsyncEnumerable as well; the module write check reads the call's type argument. Amends ADR-0137 and ADR-0174."
status: stable
---
# ADR-0250: A SQL record inserts the rows of a query by column name

- Status: Accepted
- Date: 2026-12-21
- Amends: [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (decision 9: one more set-based statement
  with the caller's SQL), [ADR-0174](0174-binary-copy-on-the-sql-session.md) (the copy takes a stream)
- Related: [ADR-0155](0155-a-deleted-row-moves-to-an-archive-table.md) (the caller's SQL between the generator's
  column lists), [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (rows per tenant),
  [ADR-0191](0191-the-current-tenants-rows-are-generated-statements.md) (statements that refuse the system scope),
  [ADR-0107](0107-a-shared-entity-names-the-module-that-writes-it.md) (the module write check),
  [ADR-0185](0185-sql-names-are-their-real-spelling-and-quoted-where-needed.md) (quoted names),
  [spec 0091](../../specs/0091-insert-from-a-query-and-a-streamed-copy-in.md), the research note
  [Streaming rows to and from PostgreSQL](https://github.com/swimmesberger/Elarion/blob/feat/bulk-upsert-read-back/docs/research/2026-12-21-streaming-rows-to-and-from-postgresql.md)

## Context

An application that moves rows from one table into another on the SQL tier writes `ExecuteAsync($"INSERT INTO
{Archived.Table} (id, customer, total) SELECT id, customer, total FROM {Order.Table} WHERE …")`. That statement has the
weaknesses the tier exists to remove. PostgreSQL associates the query's columns with the column list "left-to-right"
and attempts "automatic type conversion" ([INSERT](https://www.postgresql.org/docs/17/sql-insert.html)): two swapped
columns of one type are stored swapped, and an integer selected into a text column is converted without a word. The
column list is written by hand and drifts from the record. A tenant-scoped target gets the tenant the query selects,
not the session's. `ON CONFLICT` and `RETURNING` are written by hand, and the returned rows are mapped by hand. The
module write check does not see SQL text, so the insert into another module's table builds clean.

The research note on streaming found where such a statement earns a generated form: a restartable upload. Its chunks
are copied into a table of the import's own and committed one by one, so a failure keeps what was stored; then one
`INSERT … SELECT` publishes the import into the real table, all or nothing, in a short transaction at the end, which
keeps the upload's long wait out of the real table's transaction. The same note found that `CopyInAsync` takes an
`IEnumerable<T>` only, so the upload cannot stream into it without blocking a thread on each row, while the EF tier's
`ExecuteInsertAsync` already takes an `IAsyncEnumerable<T>`.

Other libraries map by target member, not by position: linq2db's `Insert(source, target, setter)` takes a typed member
initializer, jOOQ's `insertInto(…).select(…)` checks the degree and the types up to 22 columns, and the EF Core design
for `ExecuteInsert` leaves a query source to dotnet/efcore#27320, which asks for an explicit column list because a
table's column order is unreliable. The tier has no LINQ translation and keeps statements in SQL text, so it needs a
form that keeps the query in SQL and still matches by name.

## Decision

1. **Four generated calls, the insert from a query.** On the SQL session, with the record as the type argument and the
   query as an interpolated statement or a `SqlStatement`:

   | Call | For | Answers |
   | --- | --- | --- |
   | `InsertFromAsync<T>(query)` | every SQL record | the rows inserted |
   | `InsertMissingFromAsync<T>(query)` | a keyed record whose key is not `[SqlGenerated]` (where `InsertOrGetAsync` exists) | the rows inserted; a key the table holds is skipped (`ON CONFLICT (key) DO NOTHING`) |
   | `UpsertFromAsync<T>(query)` | a record that has `UpsertAsync` (keyed, no version, key not `[SqlGenerated]`) | the rows inserted or updated (`ON CONFLICT (key) DO UPDATE` with `UpsertAsync`'s assignments) |
   | `InsertFromReturningAsync<T>(query)` | every SQL record | the inserted rows as stored, read through the mapper |

   The type argument picks the record, as `ArchiveWhereAsync<T>` does. The conflict calls are constrained by two
   contracts the generator implements only where the record qualifies, so a call the record cannot make does not
   build, as with the key statements.
2. **Columns match by name.** The generated text is `INSERT INTO t (c1, …, cn) SELECT src.c1, …, src.cn FROM (<query>)
   AS src WHERE true`, with the columns an insert of one row writes (every mapped column that is not
   `[SqlGenerated]`). The query answers its columns in any order; one it lacks fails with the database's error
   (`42703 column src.c does not exist` on PostgreSQL), one the record does not write is ignored. PostgreSQL flattens
   the subquery, so the plan is the plan of the query. Types still convert as an assignment does: the tier adds no
   cast, and a value with no assignment cast fails (`42804`). `WHERE true` is what SQLite's parser needs before
   `ON CONFLICT` after a `SELECT`; PostgreSQL ignores it, so one text serves both.
3. **The key is the only conflict target**, the call's name says what happens on it, and the tier writes no predicate
   into the query. A query that answers one key twice is inserted once under `DO NOTHING` and fails under `DO UPDATE`
   ("cannot affect row a second time"), which the published page says, not the tier hides.
4. **The tenant is the session's.** For a tenant-scoped record the tenant column stays in the column list and its place
   in the select list is the current tenant, bound as `@elarion_tenant`; the query's own tenant column, if it has one,
   is not read, so no row lands in another tenant. The conflict calls reuse the upsert's tenant-guarded action (`DO
   UPDATE … WHERE t.tenant_id = EXCLUDED.tenant_id`) and `DO NOTHING`, so a key another tenant holds is skipped and not
   counted, where `UpsertAsync` of one row throws. In the system scope, or without a tenant, the calls throw
   `TenantScopeViolationException` before anything is sent, as the statements of the current tenant's rows do
   (ADR-0191); background work enters `ITenantContext.Scope(id)` per tenant. Under `EnforceTenantRows()` the forced
   policy checks every inserted row and filters the rows the query reads from a tenant-scoped table, since the
   statement is an ordinary `INSERT`.
5. **The query may only read.** The wrapping refuses a data-modifying query by construction: PostgreSQL rejects a
   `DELETE … RETURNING` as a subquery and a data-modifying `WITH` inside one (`0A000`), and SQLite allows neither. An
   empty query is refused before the connection is obtained, as an empty archive predicate is.
6. **`CopyInAsync` takes an `IAsyncEnumerable<T>`.** The same copy as for an `IEnumerable<T>`, the staged copy under
   row-level security and the insert of many rows elsewhere, reading the stream as it writes: it awaits the first row
   before it touches the connection (an empty stream sends nothing), holds one row on PostgreSQL and one statement's
   rows in the fallback, passes the token to the stream, and on a failure of the stream throws it with no row
   committed. A stream is one copy; chunking it is the application's (`AsyncEnumerable.Chunk`), because only it knows
   whether a chunk may be committed on its own.
7. **The write check reads the type argument.** `ELMOD032` and `ELMOD033` find the written record of a SQL session write
   by its arguments today; when none carries it, the check takes the call's type argument, as it does for EF Core's set
   methods, and it unwraps an `IAsyncEnumerable<T>` as it unwraps an `IEnumerable<T>`. The tables the query reads are
   never reported: reading another module's table is allowed.

ADR-0137 kept set-based statements hand-written and ADR-0155 admitted the archive's moves, with a predicate that is the
caller's SQL. This is the second such family: the query is the caller's SQL, the generator writes only the column
lists, the conflict clause from the key and the tenant.

## Consequences

- An import through an import table is written without a column list, a tenant value or a conflict clause, and a column
  added to the record is published by every caller without a change.
- Swapped columns, the bug class of a positional `INSERT … SELECT`, cannot occur through these calls. A wrong type
  still converts as an assignment does where a cast exists (`integer` into `text`); the schema snapshot could check a
  fixed-text query's output types later.
- Each record shape is one more statement family to test: keys, generated columns, tenant, quoted names, flattened
  value objects, both databases.
- The output names of the query must be the columns' spelling: a quoted column (`"PriceCents"`) needs `AS
  "PriceCents"`, and an expression needs an alias. The error names the missing column.
- An upsert from a query that meets another tenant's key skips it silently, where the upsert of one row throws.
- Cross-tenant work in the system scope stays hand-written.
- A copied stream holds the session's connection, a snapshot and `ROW EXCLUSIVE` on the table for as long as the
  stream takes, and the role's `statement_timeout` counts the whole copy: the published page says so and points at the
  import table for large or slow uploads.

## Rejected alternatives

- **A plain `INSERT INTO t (cols) <query>`.** The positional binding is the weakness this decision removes.
- **A conflict argument, `InsertFromAsync<T>(query, SqlOnConflict.DoNothing | Update)`**, as the research note
  sketched. An `Update` of a versioned record or a `DoNothing` of a record without a key would be a run-time error,
  where the key statements make the wrong call fail to build; and an argument invites a third value the tier cannot
  write for every record. Named calls follow `UpsertAsync` and `InsertOrGetAsync`.
- **Describing the query at run time** (a prepare, or a `SchemaOnly` read, to match columns and check types before the
  insert). A round trip per call, a second parse, and the database already reports a missing column by name.
- **A typed setter**, as linq2db and the EF Core sketch have (`source.InsertInto(target, s => new T { … })`). The tier
  has no expression translation and keeps SQL as SQL; an expression tree is also what NativeAOT makes costly.
- **A column list of the caller's**, or a subset of the record's columns. It brings back the drift; a partial insert
  stays hand-written.
- **Named methods per record** (`db.InsertStockLevelsFromAsync(…)`) or a static member of the record
  (`StockLevel.InsertFromAsync(db, …)`). The type argument is how the tier already names a record in a call without a
  row (`QueryAsync<T>`, `ArchiveWhereAsync<T>`).
- **Reading the tenant from the query in the system scope**, as a row of one carries its own. A row without a tenant
  is refused in the system scope, and a query's `Guid.Empty` or empty string cannot be refused without describing it
  or adding a predicate. Revisable when an application needs cross-tenant publishing.
- **Throwing on another tenant's key under the conflict calls**, as `UpsertAsync` does. A set-based statement would
  need a second statement to tell a skipped key from a stored one, and it still could not say which; skipping changes
  nothing of the other tenant and is counted out.
- **Returning for the conflict calls.** `RETURNING` under `DO NOTHING` answers only the inserted rows, which is useful
  but a second meaning to document; left out until an application needs it.
- **A chunking helper with a count and a time limit over a stream.** `AsyncEnumerable.Chunk` covers the count; whether
  a time limit is worth an API stays open in the research note.
- **Replacing the `IEnumerable<T>` overload of `CopyInAsync`** with the stream. A list is the common case and needs no
  enumerator allocation per row; both stay.
