---
type: Architecture Decision Record
title: "ADR-0263: Statements share a round trip through a batch with typed results"
description: "The SQL tier gets a public statement batch: db.CreateBatch() collects hand-written statements and declared queries, each answers a SqlBatchResult<T>, and RunAsync sends them in one round trip in the session's transaction or as one of its own; the provider's exception is thrown unchanged and batch.Failed names the statement; results are matched to statements through ADO.NET alone, with a marker statement where it cannot tell; SQLite runs the statements one by one. A reader over several results, a tuple of queries, a public DbBatch, an isolation level, a declared query that runs both ways and a wrapping exception rejected."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T22:00:00Z }
status: stable
---
# ADR-0263: Statements share a round trip through a batch with typed results

- Status: Accepted (2026-12-23)
- Date: 2026-12-23
- Amends: [ADR-0194](0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), whose method took the session as
  its first parameter only
- Related: [ADR-0058](0058-aot-sql-row-mapping.md) (the SQL tier),
  [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) (concurrency failures),
  [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md) (related rows),
  [ADR-0179](0179-many-rows-are-inserted-in-one-statement-per-chunk.md) (many rows),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (rows per tenant),
  [ADR-0193](0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md) (the form a statement runs in),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  ADR-0260 (the job claim in one round trip), [spec 0103](../../specs/0103-several-statements-in-one-round-trip.md)

## Context

Every statement on the SQL session is a round trip of its own. Only rows of one kind are sent together today
(`InsertManyAsync`). [The SQL tier page](../sql-tier.md) looked at several results in one round trip and left it until
somebody asks. Now the job claim needs it (ADR-0260), an internal helper was written for it, and the question is whether
applications need the same.

### Is the need real?

The samples and the packages were read for places that send several statements which do not need each other's answers.

| Case | Samples | Packages | Verdict |
| --- | --- | --- | --- |
| A page with its count | two lists | `QueryOffsetPageAsync` itself | Real, and needs no new API: the paging call can send both |
| Unrelated reads for one screen | one handler (`SendPaymentReminder`, two finds by key) | three: the queue overview (three reads), a workflow run (three), a workflow's advance (two) | Real, modest |
| Several writes in one transaction | none: a write follows a check of what was read | five: the job claim, the WebDAV change journal, moving a blob, a pairing code, a durable object's lock | Real where locks are held |

So the samples do not show the need; most of their pairs are "find, check, write", which no batch can shorten. The
framework's own stores do, and they are ordinary code on the public session. An application that has the case today must
leave the tier: take the connection, build an `NpgsqlBatch`, set the transaction, and bind and map by hand. It then loses
the build checks, the listeners and the rule that no statement runs outside the session's transaction. That gap, more
than the time saved, is the reason to offer something small.

What it saves was measured on the same machine without a container (PostgreSQL 18.7, Npgsql 10.0.3, .NET 11, Apple
silicon, other work running, medians): three short reads took 147 µs one by one and 60 µs in one batch; three updates
took 230 µs in a transaction and 95 µs in one batch. That is 40 to 45 µs for each round trip saved. Across a network each
one also saves the network's delay, often 0.2 to 1 ms.

### What the drivers do

Run against PostgreSQL 18.7 with Npgsql 10.0.3, and Microsoft.Data.Sqlite 11.0.0.

| Question | Answer |
| --- | --- |
| Is a batch outside a transaction all or nothing? | Yes. The first write was gone after the second statement failed. |
| Which snapshot do its statements see? | At read committed each its own; with a default of repeatable read, one for all. |
| Does a cancelled batch leave a part behind? | No, and the connection stays usable. |
| What if the client fails while it reads? | The database has committed already: a write after the failing read stayed. |
| Does the exception name the statement? | No. `DbException.BatchCommand` is empty unless the connection string asks for it. |
| How are results matched to statements? | The reader passes over statements without rows. `RecordsAffected` tells whether an `INSERT`, `UPDATE` or `DELETE` is done; for others, such as `SET`, ADO.NET cannot tell. |
| What does tracing show? | One span with all the texts. |
| Does SQLite have batches? | No. `CanCreateBatch` is `false`. |

## Decision

1. **A public statement batch on the session.** `db.CreateBatch()` answers a `SqlBatch`. Its methods are the session's
   without `Async`: `Query`, `QueryValue`, `Execute` and so on. Each answers a `SqlBatchResult<T>`, and
   `await batch.RunAsync(ct)` runs all of them. The statement and the type it is read as stand in one place, so results
   cannot be read in the wrong order or as the wrong type. Reading is a generic call to the record's generated mapper,
   as on the session: no reflection.

2. **Hand-written statements and declared queries.** Interpolated statements and `SqlStatement` cover every place found.
   But the tier tells applications to declare a query whose text is fixed (ADR-0194), and a batch must not force them off
   that form. A declared query says in its signature how it runs: its method takes the `SqlBatch` first and answers a
   `SqlBatchResult<T>`, where the method on the session takes the session and answers a `Task<T>`. The parameters, the
   optional filters and the checks at build time are the same. The values are read at the call, not at the run, as an
   interpolated statement reads them; only an array may be bound without a copy, as `SqlArray.Of` binds one.

   The generated statements by key stay out. An update or delete by key can need a second statement to explain a miss,
   and an insert under a unique constraint needs a savepoint around it; they join later if an application asks.

3. **The session's transaction, or one of its own.** A batch joins an open transaction and never ends it. Without one it
   relies on what PostgreSQL does with a batch: one implicit transaction at the database's default isolation level. No
   `BEGIN` is sent, so it stays one round trip. This is the rule a single statement follows already.

4. **The exception is not changed.** The classification of concurrency failures and the declared errors of unique
   constraints read the provider's exception. `batch.Failed` is the result object of the statement that failed, which
   code can compare and a log can print, with placeholders and never with values.

5. **Results are matched through ADO.NET alone.** `Elarion.Sql` does not reference Npgsql. A statement that begins with
   `INSERT`, `UPDATE`, `DELETE` or `MERGE` without `RETURNING` tells by its count that it is done, and a read of a query
   tells by its rows.
   After any other statement the tier sends a marker statement, `SHOW server_version_num`, which returns one known column
   and takes no snapshot. The last statement gets one too: without it, a constraint checked at the commit would be blamed
   on it. A prototype matched every result and every
   failure this way, a constraint checked at the commit included. The marker cost 1 to 4 µs.

6. **On SQLite the statements run one by one**, in the open transaction or in one of the batch's own. There is no network
   to save there, so nothing is lost, and all or nothing holds.

7. **The offset page uses it.** On PostgreSQL `QueryOffsetPageAsync` sends the count and the page together. It gives up
   leaving out the page's statement when the count is 0.

8. **The internal helper goes.** The job claim moves to the public form once both are on `main`: its `BEGIN ISOLATION
   LEVEL READ COMMITTED` and `COMMIT` become `Execute` statements of a batch on a session of its own. If a benchmark shows
   that the claim loses its gain, the helper stays and the plan says why.

## Consequences

Good:

- Unrelated statements wait for the network once, and a transaction holds its locks for a shorter time.
- An application keeps the tier's guarantees where it had to leave the tier before.
- Every offset page gets faster without a change.
- One mechanism serves applications and the framework.

Bad:

- **A batch that is never run does nothing**, silently when it only writes. The build warns about the simple case.
- **Another way to send statements to learn.** The page has to say when it is the wrong tool.
- A marker statement shows in the provider's span and in `pg_stat_statements` where `Execute` runs something other than a
  write of rows.
- A batch waits for its slowest statement before any result can be read, and holds all of them in memory.
- An empty list costs the page's statement as well.
- A query needed on the session and in a batch is declared twice, with its SQL in a constant.
- The generator's list of method names grows, and it now looks at calls named `Query` and `Execute` in application code.

## Rejected alternatives

- **Do nothing.** The samples would support it. But the framework needs it in several places, and one of them is being
  built now with a helper only the framework can use.
- **Only make the internal helper public**, `CreateBatchToRun` answering a `DbBatch`. The caller then advances the reader
  by hand, has to know that statements without rows are passed over, and sets the transaction itself. It is the
  raw-connection twin the session was designed to remove.
- **A reader over several results**, `QueryMultipleAsync` with `ReadAsync<T>()` as in Dapper. The well-known shape, but
  the order of the reads has to repeat the order of the statements in another place, and two results of the same type can
  be swapped without an error.
- **A tuple**, `var (orders, total) = await db.QueryBatchAsync(Rows<Order>($"…"), Value<long>($"…"), ct)`. It has no state
  to misuse and cannot be forgotten, and is the closest alternative. But it needs an overload per number of statements,
  and neither a statement under a condition nor a loop fits it; the writes found need both.
- **Results as tasks.** Awaiting one before the batch runs would wait for ever.
- **Batching behind the scenes**, sending what was collected when the first result is read. A statement would run at a
  place that does not show it, which this tier avoids everywhere.
- **A batch form of every declared query**, written by the generator beside the method on the session. One declaration
  would serve both, but every query gets a second method that most never use, and no signature in the source shows it.
- **Handing the batch a declared query**, `batch.Add(OpenOrders, id)`. A method group of a partial method runs its
  statement when it is called, so the batch would need a second form of the method anyway.
- **An isolation level on `RunAsync`.** It would save one round trip against opening a transaction, and needs a rollback
  after each failure and a rule for a batch inside a transaction of another level. It can be added without a break.
- **An exception of our own around the provider's.** Every `catch (DbException)` and the framework's own classification
  would miss it.
- **A commit after each statement**, which Npgsql offers as error barriers. Half a batch written is the case the default
  must not produce.
- **Npgsql's own state to match results**, by a package reference, reflection or an unsafe accessor. The first breaks the
  package's boundary, the others break trimming or rest on names the driver may change.
- **Several sessions at once.** It helps when the reads are slow, because they run side by side. It takes a connection for
  each and leaves the transaction, so it is an application's decision and not a default.
- **Refuse SQLite.** Its closest form keeps every guarantee and is cheap.

## Terms

New in the glossary with this record: **statement batch**.
