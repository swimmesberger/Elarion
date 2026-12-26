---
type: Concept
title: "Concurrency control: what a write has to say"
description: "Proposed direction: how a command behaves when another one runs at the same time becomes something the command declares and the framework answers, across the pipeline and both persistence tiers: versions, row and advisory locks, isolation levels, lock timeouts, and the retry of a transaction the database aborted."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T23:59:00Z }
status: draft
stale_after: 2027-03-31
---

# Concurrency control: what a write has to say

Most data errors an application ships are not wrong statements. They are right statements that ran at the same
time as another one. The author asked that the framework treat this as a core concern of every write: optimistic
and pessimistic concurrency and the isolation levels, so that a developer has to think about concurrent execution
and is helped when they do not.

This page is the proposal. Two parts are decided and built: the default answers of 4.1
([ADR-0138](decisions/0138-a-concurrency-failure-has-a-default-answer.md)), and the repeated run, the lock timeout
and `[Transaction]` of 4.2, 4.3 and 4.8 ([ADR-0147](decisions/0147-transaction-declaration-and-repeated-runs.md)).
Section 1 describes what existed before them. It is not a page about the SQL tier alone: the
transaction, the retry and the answer to a failure belong to the pipeline, the lock and the version belong to the
persistence tier, and the version a client saw belongs to the wire. [The SQL tier as the main path](sql-tier.md)
and [spec 0010](../specs/0010-sql-key-statements.md) carry the tier's part.

## 1. What exists

| Tool | Pipeline | EF tier | SQL tier |
|---|---|---|---|
| One transaction per command | `TransactionDecorator` | yes | yes |
| Isolation level | `[TransactionIsolation]` on the outermost handler | yes | yes |
| Lock timeout | `UnitOfWorkOptions.LockTimeout`; only the idempotency decorator sets it | PostgreSQL | PostgreSQL |
| Version (optimistic) | none | EF's concurrency tokens; a conflict is an exception | none ([spec 0010](../specs/0010-sql-key-statements.md) proposes `[SqlVersion]`) |
| Row locks | none | `LockRowAsync`, `LockRowsAsync` on the context, PostgreSQL and SQLite (built in step 4) | a find by key with a `RowLockMode` (built in step 4) |
| Advisory locks | none | `AdvisoryLockAsync`, `TryAdvisoryLockAsync`, `AdvisoryLockAllAsync`, PostgreSQL and SQLite (built in step 4) | the same three on the session (built in step 4) |
| Answer to a serialization failure, a deadlock, a lock timeout, a stale row | `IUnitOfWorkFailureTranslator`, written by each application | | |
| Run again | `[Resilient]`, outside the transaction; on a command it wants `[Idempotent]` (`ELPIPE004`) | | |
| The same request twice | `[Idempotent]` | yes | yes |
| A version that travels to the client and back | none | | |

The parts are sound. Three things are missing between them.

- **Nothing is answered by default.** A stale row, a serialization failure, a deadlock and a lock timeout are
  outcomes a correct program produces under load. Each reaches the caller as an unexpected error unless the
  application wrote a translator for it.
- **The tools are in one tier.** Row and advisory locks exist on the EF context. On the SQL tier, which is meant
  to become the main path, a developer writes `FOR UPDATE` and `pg_advisory_xact_lock` by hand.
- **Nothing asks.** A command that reads a row, decides and writes it back builds and passes its tests with no
  version, no lock and no isolation level. The tests run one request at a time.

### What nine applications do

Counted in the nine applications of the survey in [The SQL tier as the main path](sql-tier.md), section 5:

- **None** declares `[TransactionIsolation]`, registers an `IUnitOfWorkFailureTranslator` or uses `[Resilient]`.
  One uses `[Idempotent]`, once.
- **Two** have a version on any entity. One of them has it on most of what it writes (`xmin`), the other on one
  entity. Seven have none.
- **Two** catch EF's concurrency exception in handlers by hand, and one classifies a deadlock by hand.
- **Four** take advisory locks in handlers. **Three** take row locks: two through the EF helpers, and the one
  application on the SQL tier with `FOR UPDATE` written into its statements. That application also opens its
  transactions at `Serializable` and `RepeatableRead` by hand; no code in it names the serialization failure.
- The three largest hold 255, 88 and 63 existence checks (`AnyAsync`) in handlers. Not each is a
  check-then-write, but each is a candidate. Five name the unique violation anywhere.
- **Five** have a test that runs work in parallel. Four have none.

So the tools the framework ships for the failures are unused, and the applications that care wrote their own
answers. The ones that do not care are not safe; they are untested.

### What other frameworks do

From [Concurrency control in other frameworks](research/2026-12-05-concurrency-control-in-other-frameworks.md), which read Rails, Laravel, Django, Ecto, Spring, Hibernate,
jOOQ, EF Core and the manuals of PostgreSQL and SQLite:

- **The unchecked update is the default everywhere.** In every SQL framework read, an update by key checks
  nothing unless a version was added, and `Read Committed` is PostgreSQL's default level. Together they permit
  mistake 1 of the next section. A write that must name its expected state exists only outside SQL frameworks: an
  event store whose append takes the expected revision and spells "no check" as a named value, and HTTP's
  `428 Precondition Required`.
- **The retry is the whole transaction, at the outermost level, on fresh state.** PostgreSQL, EF Core, Spring,
  Hibernate and Laravel's source say so in their own words. PostgreSQL's manual declines to retry in the server and
  says a framework that retries a serialization failure by itself takes that burden off the application. Laravel
  has the retry as a parameter of its transaction call, off by default. Spring has it as a separate annotation
  around the transaction. Rails, Django, Ecto and jOOQ have none.
- **A commit with an unknown outcome is not retried.** Spring and EF Core both warn that a transaction may have
  committed while the reply was lost.
- **A row lock is asked for on a read**, and `FOR UPDATE` is the default strength in every framework, although a
  plain `UPDATE` in PostgreSQL takes the weaker `FOR NO KEY UPDATE` and `FOR UPDATE` also makes inserts that
  reference the row wait.
- **Three defaults are documented traps.** Django's row lock does nothing on SQLite and says nothing. Spring
  ignores an isolation level declared inside a running transaction. Django and Ecto begin SQLite transactions
  deferred, which fails when a read turns into a write; Rails 8.0 and Microsoft.Data.Sqlite begin them as write
  transactions.
- **A version in the body answers `409`.** HTTP gives `412` for a failed `If-Match` header; Google's API
  guidelines and Kubernetes carry the version in the body and answer `409`.

Where the proposal follows these, the section says so. Where it goes further than any of them (4.5), it says
that too.

## 2. Where the errors happen

| | The mistake | What happens | What stops it today |
|---|---|---|---|
| 1 | Read a row, decide, write it back, with no version and no lock | A lost update. With a whole-row update, the columns the other writer changed are lost too | nothing |
| 2 | Compare the version of a fresh read, not the one the client saw | The check always passes; an edit overwrites what the user never saw | nothing |
| 3 | Check that a value is free, then insert | Two rows, or a unique violation as an unexpected error | a translator, if written |
| 4 | Keep a rule over several rows (a sum, an overlap, a limit) by reading them | Write skew: both transactions see the rule kept, both write | nothing below `Serializable` |
| 5 | Raise the isolation level and not answer the serialization failure | Unexpected errors under load only | a translator, if written |
| 6 | Lock several rows in the order of the request | A deadlock, as an unexpected error | `LockRowsAsync` on the EF tier |
| 7 | Wait for a lock without a limit | Requests pile up until the pool is empty | nothing; no timeout is set by default |
| 8 | Call another system inside the transaction | Locks are held for the length of the call; a retry repeats the call | nothing |
| 9 | Take a lock outside a transaction | The lock is gone when the statement ends | the EF helpers refuse |
| 10 | Assign a value computed from a row read earlier, through an update that checks nothing | A lost update of that column | nothing |
| 11 | Test one request at a time | All of the above pass | nothing |

## 3. The rule

**A write says how it behaves when another write runs at the same time, and the framework answers what follows
from that.** Three consequences:

1. Every tool exists in both tiers, under the same names.
2. Every failure the tools produce is classified by the framework and has a default answer. An expected outcome
   is never an unexpected error.
3. The unchecked write is the one that has to be spelled out. A write that checks nothing is allowed, and its
   name says so.

Which tool fits which write is the first thing the documentation has to say:

| The write | The tool |
|---|---|
| Changes one row from the state the caller saw | A version. A row lock where conflicts are frequent or a repeat is costly |
| Must be unique | A unique constraint, and its violation as a result |
| Adds to or subtracts from a column | One statement (`SET stock = stock - @n`), hand-written |
| Keeps a rule over several rows | A lock on what the rows share (their parent row, or a key), or `Serializable` |
| Takes one item from a queue | A [queue](capabilities/queues.mdx), which exists |
| Must not run twice | `[Idempotent]`, which exists |

## 4. The proposal

### 4.1 The failures belong to the framework

The unit of work of each provider says what an exception means. `TransactionDecorator` answers it. An
application's `IUnitOfWorkFailureTranslator` is still asked first and may answer otherwise.

| Failure | PostgreSQL | SQLite | EF Core | Default answer |
|---|---|---|---|---|
| Stale row | a value on the SQL tier | the same | `DbUpdateConcurrencyException` | `Conflict`, code `concurrency.conflict` |
| Serialization failure | SQLSTATE `40001` | none | the same code, see below | run again (4.2), then `Conflict`, code `concurrency.contended` |
| Deadlock | SQLSTATE `40P01` | none | the same code, see below | run again (4.2), then `concurrency.contended` |
| Lock not available | SQLSTATE `55P03` | `SQLITE_BUSY` | | `Conflict`, code `concurrency.locked` |

The classification reads the database's code before the exception's type. Since version 11.0 the Npgsql provider
of EF Core reports a serialization failure and a deadlock from `SaveChanges` as `DbUpdateConcurrencyException`,
the type of a stale row. The two need different answers: a stale row is the caller's to resolve, an aborted
transaction is run again.

The three codes are the framework's and are in its error catalog, so that a generated client can tell "reload and
decide again" (`concurrency.conflict`) from "send it again" (`concurrency.contended`, `concurrency.locked`).

This step is specified: [spec 0011](../specs/0011-concurrency-failure-answers.md) says what a developer and a
caller get, and [ADR-0138](decisions/0138-a-concurrency-failure-has-a-default-answer.md) records the
decision, which the author accepted on 2026-12-06. It is built (2026-12-06); the published page is
[Persistence and transactions](concepts/persistence-and-transactions.mdx#concurrency-failures). Both left the
repeated run out, which 4.2 added later.

### 4.2 A transaction the database aborted is run again

A serialization failure and a deadlock both mean: the database rolled this transaction back so that another could
finish, and nothing of it was committed. PostgreSQL's documentation requires an application that uses
`Repeatable Read` or `Serializable` to be ready to run the transaction again, from its first read. The framework
owns the transaction, so it does this:

- The outermost owner of a unit of work runs handler and commit again, up to three runs in all, with a short
  random delay. A nested handler joins the outer transaction and is repeated with it.
- A run starts clean: the change tracker of the EF tier, the audit scope, the collected events and the
  after-commit queue of the failed run are discarded. The SQL tier holds no such state.
- `[Idempotent]` commands and inbox consumers own their unit of work themselves; they get the same rule.
- What is repeated is everything the handler did. A handler that calls another system inside its transaction
  repeats the call; it sets `Retries = 0` (4.8), and should not make the call there at all (mistake 8).

Only these two failures are repeated. A connection lost during the commit has an unknown outcome and is not
run again; that is the case Spring and EF Core warn about, and `[Idempotent]` is its answer.

This is not what `[Resilient]` does, and the two stay apart. `[Resilient]` runs outside the transaction and
repeats on any exception, a timeout included, where the first attempt may still commit. That is why it wants
`[Idempotent]` on a command. Here the database has said that nothing was committed.

[ADR-0123](decisions/0123-after-commit-work.md) rejected a retry inside the transaction decorator, because a
second run would meet a stale change tracker and `[Resilient]` existed. This proposal reverses that for these
two failures only, and pays for it with the clean start above.

Decided in [ADR-0147](decisions/0147-transaction-declaration-and-repeated-runs.md) and specified in
[spec 0020](../specs/0020-transaction-declaration-and-retry.md); built (2026-12-07). The published page is
[Persistence and transactions](concepts/persistence-and-transactions.mdx#an-aborted-transaction-runs-again). The
EF tier's change trackers, the audit scope's changes and the after-commit queue are discarded; the domain events a
handler dispatched ran inside the transaction and rolled back with it. A preview is not run again.

### 4.3 A wait has an end

Every unit of work gets a lock timeout by default, set once on the host and overridden per command (4.8). A
statement that waits longer fails as `concurrency.locked`; it does not hold a connection until the HTTP timeout.
On PostgreSQL this is the `SET LOCAL lock_timeout` that exists. On SQLite the driver waits for a busy database
up to its command timeout, thirty seconds by default, and the unit of work ignores the lock timeout today; it
would bound that wait.

The timeout ends a wait. It cures nothing: Django's and SQLite's documentation both say a longer timeout does not
solve lock errors.

Built (2026-12-07, [ADR-0147](decisions/0147-transaction-declaration-and-repeated-runs.md)) for PostgreSQL, at five
seconds. The SQLite busy wait is not bounded yet: the unit of work cannot shorten the driver's command timeout per
transaction without changing it for every command of the connection, and it belongs with SQLite's lock semantics in
step 4.

### 4.4 A version travels from the client to the statement

The version check of a key statement protects the time between a handler's read and its write. An edit by a
person spans two requests, and the version to compare is the one their screen showed.

- A response carries the version as an ordinary member. The command that saves the edit carries it back.
- The SQL tier gains a find that states it: `FindAsync(Order.ByKey(id), expectedVersion, ct)` returns a result,
  not found or `concurrency.conflict`. The update that follows compares the same version again.
- On the EF tier the conflict is EF's exception, answered by 4.1.
- The version is a member of the request and not an HTTP header. The wire of
  [Next generation](next-gen.md) is one URL per operation with the arguments in the body, and JSON-RPC and MCP
  have no conditional headers. Google's API guidelines and Kubernetes carry the version in the body too, and
  answer a stale one with `409`, which is what `Conflict` maps to.

Nothing can force a handler to use the member it received. The documentation and the template show an edit
command with its version.

### 4.5 A whole-row update needs a version

A whole-row update writes every column. Without a version it also overwrites columns the handler never meant to
touch, with the values of its earlier read. EF Core does not have this problem in the same form, because its
change tracker writes the changed columns only; the SQL tier has no change tracker and will not get one.

- `UpdateAsync(row)` exists for a record with `[SqlVersion]`, and only for it.
- A record without a version has the partial update, which assigns the columns the handler names, and
  `OverwriteAsync(row)`. The second writes the whole row whatever happened in between; a handler that holds a
  row lock uses it, and so does one that means it.
- The records the tier generates from the schema treat a column named `version` as the version, as Rails treats
  `lock_version`. A new table gets one from the migration command unless told otherwise.

No SQL framework read goes this far. In all of them the unchecked update by key is the default, and a version
switches the check on. The rule here is that of an event store's append: the expected state is part of the call,
and "no check" is a name the developer writes. It is proposed because the tier writes whole rows without a
change tracker, which none of the frameworks with a default unchecked update does to the same extent.

Mistake 10 stays possible: a partial update by key checks nothing, so a value computed from an earlier read can
be stale. The form that takes the row (`UpdateAsync(row, assignments)`) checks its version.

### 4.6 Locks, in both tiers and under the same names

- **A row lock on a find by key.** `FindAsync(Order.ByKey(id), RowLockMode.NoKeyUpdate, ct)` reads the row and
  holds it until the transaction ends. The modes are the four that exist (`Update`, `NoKeyUpdate`, `Share`,
  `KeyShare`); the enum moves to `Elarion.Abstractions`, beside `AdvisoryLockKey`.
- **The mode is always written.** `NoKeyUpdate` is what an update of the row takes by itself, and is the one to
  hold before changing a row. `Update` also makes every insert that references the row wait, and is for a delete
  or a change of the key. Every framework read defaults to `Update`; the EF helper does too.
- **Several rows** are locked in the order of their keys, as `LockRowsAsync` does, when the tier gains rows by
  keys (gap 2.5 of the SQL tier page).
- **Advisory locks on the session**: `AdvisoryLockAsync`, `TryAdvisoryLockAsync`, `AdvisoryLockAllAsync`, with
  the contract of the EF helpers.
- **Refused outside a transaction**, in both tiers, as the EF helpers refuse today.
- **SQLite** has one writer and no row locks. A command's unit of work begins as a write transaction there
  (Microsoft.Data.Sqlite issues `BEGIN IMMEDIATE` unless told to defer), so two commands never interleave. A lock
  is then held by the transaction itself: the call checks that a transaction is open and does nothing more. This
  is not Django's trap, where the lock does nothing and the transaction is deferred; here the exclusion holds, and
  a lock outside a transaction is still refused. The same handler runs on both providers, with less throughput on
  SQLite, which is the nature of that database.
- `NOWAIT` and `SKIP LOCKED` are not offered on a find by key. The lock timeout bounds a wait, the try-form of
  the advisory lock answers at once, and taking items from a queue is what a queue is for.

This step is built (2026-12-07): [spec 0024](../specs/0024-session-locks.md) and
[ADR-0151](decisions/0151-locks-on-the-sql-session-and-on-sqlite.md); the published page is
[Coordination](capabilities/coordination.mdx#row-and-advisory-locks). Built as proposed, with three details: a
SQLite transaction the session began deferred (`ReadUncommitted`) refuses a lock, the database is recognised by its
connection type and any other one is refused, and the several rows of the SQL tier waited for rows by keys, which
[ADR-0157](decisions/0157-rows-and-children-are-loaded-by-keys.md) built: `FindManyAsync(keys, mode)` locks them in
one statement in key order.

### 4.7 A command may name what excludes it

Mistakes 3 and 4 have one cure that needs no isolation level: commands that touch the same thing run one after
another. Four of the nine applications do this by hand with an advisory lock as the handler's first statement.

`[Exclusive("settlement", nameof(Command.SettlementId))]` on a command takes that lock before the handler runs:
a scope, and the member of the request that holds the key. Commands that name the same scope and carry the same
key value wait for each other; the wait is bounded by the lock timeout. Several members are locked in one stable
order. On PostgreSQL it is a transaction-scoped advisory lock, on SQLite the write transaction, and the in-memory
unit of work keeps a lock per key so that a handler test still excludes.

The lock is the first statement of the transaction, which is where PostgreSQL's manual wants it. It fits
`Read Committed`. At a higher level the transaction's snapshot can be older than the end of the wait, and the
write that follows fails as a serialization failure; the repeated run of 4.2 then covers it.

Built (2026-12-07): [spec 0029](../specs/0029-exclusive-commands.md) and
[ADR-0156](decisions/0156-a-command-may-name-what-excludes-it.md); the published page is
[Coordination](capabilities/coordination.mdx#a-command-that-names-what-excludes-it). Built as proposed, with four
details: several members are several keys of the scope, each locked, and a scope without members is one constant key;
the lock is taken by a stage directly inside the owner of the unit of work, so an `[Idempotent]` command excludes too,
after its claim, bounded by its declared or the host's lock timeout; the keys share the advisory key space with
hand-written locks; a key is a string, a `Guid`, an integral type or an enum.

### 4.8 One declaration for the unit of work

`[TransactionIsolation]` becomes `[Transaction]`, which carries what a command says about its unit of work:

```csharp
[Handler("settlements.close")]
[Transaction(IsolationLevel.Serializable, LockTimeout = "2s", Retries = 5)]
[Exclusive("settlement", nameof(Command.SettlementId))]
public sealed class CloseSettlement(ISqlSession sql) : IHandler<CloseSettlement.Command, Result<Unit>> { … }
```

The default stays the provider's (`Read Committed` on PostgreSQL), with the host's lock timeout and three runs.
The rule for nesting stays: the outermost handler declares, and a nested one that asks for another level throws.
`[NoTransaction]` stays.

Built (2026-12-07, [ADR-0147](decisions/0147-transaction-declaration-and-repeated-runs.md)) without `[Exclusive]`,
which is step 5 and is built too ([ADR-0156](decisions/0156-a-command-may-name-what-excludes-it.md)). The build reports `[Transaction]` on a handler without a unit of work of its own (`ELTX001`), a
lock timeout it cannot read (`ELTX002`), and a lock timeout on an `[Idempotent]` command, whose claim sets its own
(`ELTX003`).

### 4.9 What the build and the tests check

- **By construction**: there is no whole-row update without a version to call (4.5).
- **At build time**: a lock or `[Exclusive]` on a handler that has no transaction (a query, a `[NoTransaction]`
  command); `Retries` on a handler that joins another's transaction (a domain-event handler).
- **At run time**: a lock outside a transaction is refused.
- **In tests**: the test package gains one call that sends a command many times at once, each in its own scope
  and released together, and returns the results. "One succeeds, the others conflict" becomes one assertion. The
  in-memory unit of work cannot prove such a test and says so; it runs against a database.
- **In operation**: per handler, counters for conflicts, repeated runs and lock timeouts, and the duration of the
  transaction. Contention is visible before it is an incident.

The test call is built (2026-12-07): `ConcurrentCalls` in the new `Elarion.Testing` package
([spec 0024](../specs/0024-session-locks.md),
[Persistence and transactions](concepts/persistence-and-transactions.mdx#concurrent-commands)). The build-time
checks are built: `[Exclusive]` on a handler without a transaction is `ELTX004`, `Retries` on one that joins another's
transaction is `ELTX001` (ADR-0147), and a lock taken in the class of a query or of a `[NoTransaction]` command that
opens no transaction is the warning `ELTX009` ([ADR-0156](decisions/0156-a-command-may-name-what-excludes-it.md)). The
check sees the handler's own class, not the services it calls, so the refusal at run time stays.

## 5. What it does not do

- It does not find write skew. No tool sees that a handler read rows to keep a rule. The table in section 3 and
  `[Exclusive]` are the help.
- It does not lock across databases or nodes beyond what PostgreSQL's locks do. Roles and leases exist for that.
- It does not add a change tracker to make whole-row updates safe.
- It does not change how EF Core's concurrency tokens are configured. Those stay EF's.

## 6. Order

| | Step | Why here |
|---|---|---|
| 1 | The classification and the default answers (4.1), with the counters: [spec 0011](../specs/0011-concurrency-failure-answers.md) | Small, in the pipeline, for both tiers; removes four kinds of unexpected error |
| 2 | Versions in the key statements, and the whole-row rule (4.4, 4.5) | Part of [spec 0010](../specs/0010-sql-key-statements.md), the first step of the SQL tier |
| 3 | The default lock timeout, `[Transaction]`, and the repeated run (4.2, 4.3, 4.8): [spec 0020](../specs/0020-transaction-declaration-and-retry.md), built | Needs step 1's classification |
| 4 | Locks on the SQL session and the SQLite semantics (4.6): built, [spec 0024](../specs/0024-session-locks.md) | Needs the key statements |
| 5 | `[Exclusive]` (4.7), and the build-time check of 4.9: built, [spec 0029](../specs/0029-exclusive-commands.md) | Needs the advisory lock on both tiers |
| 6 | The concurrent test call (4.9): built, [spec 0024](../specs/0024-session-locks.md) | Can come at any point; best with step 2, whose acceptance tests need it |

Each step changes a framework invariant or the public surface and gets its ADR and spec before code.

## 7. Open questions

- **Run again by default, or only when declared?** Answered by
  [ADR-0147](decisions/0147-transaction-declaration-and-repeated-runs.md): by default, three runs, which is what
  PostgreSQL's manual asks of a framework; `Retries = 0` opts a command out.
- **The default lock timeout.** Answered by ADR-0147: five seconds, longer than a legitimate wait behind another
  command at this scale and shorter than the timeouts of proxies and HTTP clients, so the caller gets
  `concurrency.locked` instead of a gateway timeout.
- **The name `OverwriteAsync`**, and whether a record should instead declare once that it has no version.
- **A transaction held across a call to another system.** The framework could notice an outgoing HTTP request
  while a unit of work is open and say so in development. Whether that is help or noise is not known.
- **A coherent read for a query.** A query runs without a transaction, so each of its statements sees its own
  snapshot. A read-only `Repeatable Read` transaction for a query that needs one snapshot is cheap on PostgreSQL;
  no surveyed application asked for it.
- ~~**The EF helpers on SQLite.**~~ Decided in [ADR-0151](decisions/0151-locks-on-the-sql-session-and-on-sqlite.md):
  they accept SQLite inside an EF Core transaction, on the terms of 4.6, and refuse every other provider.

## Sources

- [Concurrency control in other frameworks](research/2026-12-05-concurrency-control-in-other-frameworks.md)
- [The SQL tier as the main path](sql-tier.md), [Next generation](next-gen.md)
- [ADR-0123](decisions/0123-after-commit-work.md),
  [ADR-0137](decisions/0137-the-sql-tier-generates-the-statements-by-key.md) (accepted, built),
  [ADR-0138](decisions/0138-a-concurrency-failure-has-a-default-answer.md),
  [ADR-0151](decisions/0151-locks-on-the-sql-session-and-on-sqlite.md),
  [ADR-0156](decisions/0156-a-command-may-name-what-excludes-it.md),
  [spec 0010](../specs/0010-sql-key-statements.md), [spec 0011](../specs/0011-concurrency-failure-answers.md),
  [spec 0024](../specs/0024-session-locks.md), [spec 0029](../specs/0029-exclusive-commands.md)
- `docs/concepts/persistence-and-transactions.mdx`, `docs/capabilities/coordination.mdx`,
  `docs/capabilities/resilience.mdx`, `docs/concepts/idempotency.mdx`
- `src/Elarion/Pipeline/TransactionDecorator.cs`, `src/Elarion.Sql/SqlSession.cs`,
  `src/Elarion.EntityFrameworkCore.UnitOfWork/DbContextLockExtensions.cs`
