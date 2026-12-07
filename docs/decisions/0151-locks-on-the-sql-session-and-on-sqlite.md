---
type: Architecture Decision Record
title: "ADR-0151: Locks on the SQL session, and what a lock is on SQLite"
description: "The SQL session takes row locks as a mode of the find by key and advisory locks under the names of the EF Core helpers; the mode is always written, on both tiers; on SQLite a lock is the command's write transaction, so the call checks for one and runs nothing, and the EF Core helpers accept SQLite on the same terms; the concurrent test call ships in a new Elarion.Testing package."
status: stable
---
# ADR-0151: Locks on the SQL session, and what a lock is on SQLite

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amends: [ADR-0087](0087-transaction-scoped-locks-and-one-advisory-key-scheme.md) (the helpers now accept SQLite,
  and the row lock's mode has no default)
- Related: [Concurrency control](../concurrency.md) (sections 4.6, 4.9 and 7; steps 4 and 6 of its order),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the find by key this extends),
  [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) (the answer to a lock that was not available),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the session whose transaction holds the lock),
  [Concurrency control in other frameworks](../research/2026-12-05-concurrency-control-in-other-frameworks.md),
  [spec 0024](../../specs/0024-session-locks.md)

## Context

Row and advisory locks existed on the EF Core context only (`LockRowAsync`, `AdvisoryLockAsync` and their forms for
several rows or keys, ADR-0087), and only on PostgreSQL: every other provider was refused. The SQL tier, meant to
become the main path, had none; a handler wrote `FOR UPDATE` and `pg_advisory_xact_lock` into its statements. Section
4.6 of [Concurrency control](../concurrency.md) asks for every tool in both tiers under the same names, with the row
lock on a find by key, the mode always written, and a meaning on SQLite. Section 7 leaves open whether the EF Core
helpers can accept SQLite.

SQLite has one writer per database and no row or advisory locks. Microsoft.Data.Sqlite begins a transaction with
`BEGIN IMMEDIATE`, which takes the database's write lock at once, at every isolation level but `ReadUncommitted`,
where it begins `BEGIN` (deferred) and reports the level as `Serializable`. Django's row lock on SQLite does nothing
and says nothing, and Django begins SQLite transactions deferred: that is the trap to avoid.

Section 4.9 asks for one test call that sends a command many times at once, so that "one succeeds, the others
conflict" is one assertion. The framework had no test package.

## Decision

**A row lock is a mode of the find by key.** A record with `[SqlKey]` gets
`FindAsync(Order.ByKey(id), RowLockMode.NoKeyUpdate, ct)`, which reads the row and holds it until the session's
transaction ends, and, for a record with a version, `FindAsync(Order.ByKey(id), expectedVersion, mode, ct)`. They
answer as the finds without a mode do. On PostgreSQL the find by key gets the mode's clause (`FOR NO KEY UPDATE`,
…). `NOWAIT` and `SKIP LOCKED` are not offered: the lock timeout bounds a wait, the try-form of the advisory lock
answers at once, and leased work rows take items from a queue. Several rows in key order come with rows by keys
(built by [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md): `FindManyAsync(keys, mode)`, one statement in
key order).

**The mode is always written, on both tiers.** `RowLockMode` moves from `Elarion.EntityFrameworkCore.UnitOfWork` to
`Elarion.Abstractions.Coordination`, beside `AdvisoryLockKey`. The EF Core helper loses its default of `Update`:
`LockRowAsync<T>(id, mode)` takes the mode, `RowLockOptions.Mode` is `required`, and `LockRowsAsync` takes a mode or
the options. `NoKeyUpdate` is what an update takes by itself; `Update` is for a delete or a change of the key.

**Advisory locks on the session** under the names and contract of the EF Core helpers: `AdvisoryLockAsync`,
`TryAdvisoryLockAsync` and `AdvisoryLockAllAsync`, on the one key scheme of `AdvisoryLockKey`
(`hashtextextended('scope:key', 0)`, `elarion.` scopes reserved).

**Refused where it would protect nothing.** Every lock throws `InvalidOperationException` when the session has no
transaction, and `NotSupportedException` on a database other than PostgreSQL and SQLite, recognised by the type of
the transaction's connection (an allow-list), before any statement is sent. A wait past the lock timeout fails with
SQLSTATE `55P03` and is answered `concurrency.locked` (ADR-0138).

**On SQLite a lock is the write transaction.** A command's unit of work holds the database's write lock from its
first statement, so two commands never interleave and every row and key is held at least as strongly as asked. The
call checks that the session has a transaction and runs nothing more; the try-form answers `true`, since no other
writer can hold anything. The session refuses a lock in a transaction it began deferred (at `ReadUncommitted`),
because that one holds no write lock. Another writer waits for the driver's busy timeout and is answered
`concurrency.locked` by the SQLite classifier. The same handler runs on both databases, with less throughput on
SQLite.

**The EF Core helpers accept SQLite on the same terms** (section 7's question): an EF Core transaction is required,
the row is still looked up through the entity's set and answered, and nothing more runs. Every other provider is
refused as before, and `UseUnenforcedElarionLocks` stays the explicit opt-out for test contexts.

**The concurrent test call is `ConcurrentCalls` in a new package, `Elarion.Testing`**, which depends on
`Elarion.Abstractions` only and which a test project references. `SendAsync` sends a command `count` times, each in
its own seeded dispatch scope through the handler's full pipeline; `RunAsync` runs any call, with or without a scope
per copy. Every copy prepares (its scope, its handler) and waits at a barrier until all have, then runs; the results
come back in the order of the copies. `SendAsync` refuses a host whose unit of work does not roll back (the in-memory
one), which serializes nothing and cannot prove such a test.

## Consequences

- A handler on the SQL tier locks without writing SQL, with the same words as one on EF Core, and the same handler
  runs on PostgreSQL and SQLite.
- Breaking: code that names `RowLockMode` imports `Elarion.Abstractions.Coordination`; a call of `LockRowAsync`
  without a mode, a `RowLockOptions` without `Mode`, and `LockRowsAsync` without options or a mode no longer build.
- An EF Core context on SQLite that locked inside a transaction and expected `NotSupportedException` now locks.
- A SQLite transaction a caller began deferred and bridged with `AsSqlSession`, or one an EF Core context began at
  `ReadUncommitted`, cannot be told from a write transaction; a lock in one holds nothing until the first write. It
  is documented, not detected.
- The provider is recognised by connection type, so a wrapped connection (a profiler's) is refused as an unknown
  provider: fail closed.
- The build-time check of section 4.9 (a lock in a handler without a transaction) is not part of this decision; it
  comes with `[Transaction]` and `[Exclusive]`. At run time the refusal holds.

## Rejected alternatives

- **A separate `LockAsync(Order.ByKey(id), mode)` that answers whether the row exists**, the EF Core helper's shape.
  A handler that locks a row reads it next; the find returns the row in the same statement, and section 4.6 names
  the find.
- **Default the mode to `Update`**, as every framework read does. It hides the choice, and `Update` makes inserts that
  reference the row wait for no reason in most handlers. Defaulting to `NoKeyUpdate` instead hides the case of a
  delete.
- **A lock dialect service registered by each provider package.** The session's extension methods have no service
  provider (a session bridged with `AsSqlSession` has none), and the tier already recognises Npgsql by connection type
  for the lock timeout. An allow-list fails closed for an unknown provider.
- **Refuse locks on SQLite**, as the EF Core helpers did. A handler would need a provider branch to run on both
  databases, and SQLite's write transaction already gives the exclusion the lock asks for.
- **An in-process lock per key on SQLite.** It excludes within one process only, while several processes may open one
  database file, and it adds nothing to the write lock the transaction already holds.
- **Turn a deferred transaction into a write transaction with a statement that writes nothing.** It needs a table for
  an advisory lock, where there is none, and writing the database header is a write.
- **The test call in `Elarion` core, or as an extension of `IServiceProvider`.** Test-only code would ship in every
  application; a package of its own keeps it to test projects.
