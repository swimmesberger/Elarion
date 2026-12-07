---
type: Plan
title: "Plan 0024: locks on the SQL session, and the concurrent test call"
description: "How spec 0024 is built: the locked find the generator emits and the shared helper behind it, the advisory locks on the session, the one check every lock makes, the SQLite path of both tiers, the Elarion.Testing package and its barrier, the tests and the benchmark."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Plan 0024: locks on the SQL session, and the concurrent test call

How [spec 0024](0024-session-locks.md) is built. The decision and its rejected alternatives are in
[ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md). Built on 2026-12-07 as one change.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Coordination/RowLockMode.cs`, moved from the EF Core package |
| `src/Elarion.Sql` | `SqlSessionLocking` (the check every lock makes, the clause per mode, the advisory statements); `SqlSessionLockExtensions` (the advisory locks); `SqlKeyStatements.FindLockedAsync`, `FindValueLockedAsync` and the versioned `FindLockedAsync`; `SqlProviderDetection.IsSqlite`; `SqlSession` remembers a SQLite transaction it began deferred |
| `src/Elarion.Sql.Generators` | two more extension methods per keyed record: the find by key with a mode, and for a versioned record with a version and a mode |
| `src/Elarion.EntityFrameworkCore.UnitOfWork` | `RowLockMode` removed; no default mode; `RowLockOptions.Mode` required; `LockRowsAsync` with a mode; the provider check accepts SQLite |
| `src/Elarion.Testing` | new package: `ConcurrentCalls` |
| `tests/Elarion.Tests` | `SqlSessionLockTests` with a PostgreSQL and a SQLite class, `SqlSessionLockProviderTests`, `DbContextLockSqliteTests`, `ConcurrentCallsTests`, generator tests, and the key statement concurrency test on `ConcurrentCalls` |
| `tests/Elarion.Benchmarks` | the locked find against the hand-written `FOR NO KEY UPDATE` |

## The locked find

The generated method is one line, like every key statement: `FindAsync(this ISqlSession, OrderSqlKey key,
RowLockMode mode, CancellationToken)` calls `SqlKeyStatements.FindLockedAsync<Order, OrderSqlKey>(session, key, mode,
OrderSqlMapper.FindByKey, ct)`. No statement text is generated for it. The helper checks the session
(`SqlSessionLocking.EnsureLockable`) and picks the text: on SQLite the find by key itself, on PostgreSQL the find by
key with the mode's clause, composed once per record and mode and kept in a static array of a nested generic class
(`LockedFind<T>`). The record's find by key is one constant, so the record type is the whole cache key, no lookup by
string, no reflection. The rest is the find by key's own code (`FindCoreAsync`).

The versioned form compares the version in code after the locked read, as the find with a version does. A row of
another version stays locked until the transaction ends; the handler answers the conflict and the transaction rolls
back.

The overloads stay apart by type: the mode is an enum, so `FindAsync(key, 3, ct)` still binds the version. The one
ambiguous call is a literal `0` as the version of a `long` or `uint` version, which converts to both; nobody passes a
literal version.

## The one check

`SqlSessionLocking.EnsureLockable(session)` runs before any statement:

1. no `CurrentTransaction`: `InvalidOperationException`;
2. the transaction's connection is Npgsql's (by type name, as the lock timeout already detects it): PostgreSQL;
3. it is Microsoft.Data.Sqlite's: SQLite, unless the transaction is at `ReadUncommitted` or is the one the session
   began deferred (`SqlSession.DeferredSqliteTransaction`, set in `BeginAsync` when the level is `ReadUncommitted` on
   SQLite, because Microsoft.Data.Sqlite then reports `Serializable`): `InvalidOperationException`;
4. anything else: `NotSupportedException`.

The connection is taken from the transaction, so no connection is opened to refuse a lock.

## The advisory locks

`SqlSessionLockExtensions` mirrors `DbContextLockExtensions`: `AdvisoryLockKey.Text` validates the scope first, then
the check; on PostgreSQL `SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))` per key, and
`pg_try_advisory_xact_lock` for the try; on SQLite nothing, and the try answers `true`. `AdvisoryLockAllAsync`
orders and deduplicates ordinally, as the EF Core helper does.

## The EF Core helpers on SQLite

`EnsureLockable(DbContext)` answers one of three: unenforced (the test opt-out), PostgreSQL, SQLite. On SQLite it
requires an EF Core transaction (an ambient `TransactionScope` does not count there) and refuses `ReadUncommitted` as
far as it is visible; `LockRowAsync` keeps its lookup through the entity's set and runs no lock statement; the
advisory locks return and the try answers `true`.

## The test call

`Elarion.Testing` depends on `Elarion.Abstractions` only: `IHandler`, `Result`, `IUnitOfWork` and
`CreateDispatchScope` are all there. Every form ends in one core: `count` copies on `Task.Run`, each prepares (creates
its scope, resolves its handler, makes its request), then passes a start line that opens when every copy has arrived.
A copy that ends before it arrives (its request could not be made) arrives in a `finally`, so the others are released.
`Task.WhenAll` collects the results in order and rethrows the first exception after every copy has ended.
`SendAsync` first opens one scope to see whether the unit of work rolls back.

## Tests

| Scenario group | Test class |
|---|---|
| Hold one row, serialize on a key, refuse, the test call against a database | `SqlSessionLockTests` (abstract), run by `PostgreSqlSessionLockTests` and `SqliteSessionLockTests` |
| PostgreSQL waits, the share mode, the documented key, every key of a set | `PostgreSqlSessionLockTests` |
| SQLite: another writer waits and is answered `concurrency.locked`; the deferred transaction | `SqliteSessionLockTests` |
| An unknown provider, an unknown mode | `SqlSessionLockProviderTests` (a fake connection, no database) |
| The EF Core helpers on SQLite, the mode always written | `DbContextLockSqliteTests` |
| The test call's barrier, scopes, order, failures, refusal | `ConcurrentCallsTests` |
| The generated methods, a struct record, the call that does not build | `SqlKeyStatementsGeneratorTests` |

The PostgreSQL acceptance tests use the key statements fixture, with one more table (`key_counters`); the host of the
test call gets a data source of its own, because the container disposes one it is given.

## Benchmark

`PostgreSqlSqlKeyStatementBenchmarks`, category `FindLocked`: the generated locked find against the same
`SELECT … FOR NO KEY UPDATE` written by hand, on a row held by no one, inside a transaction. Measured on 2026-12-07
(PostgreSQL in a local container): 183.7 µs against 183.6 µs, 1.73 KB allocated against 2.6 KB. The cached text and
the shared find code cost nothing measurable; the round trip is the whole cost.

## Decisions taken while building

- **The row lock is a find, not a `LockAsync`** (ADR-0151).
- **No generated text per mode.** Four more constants per record would grow every mapper for a call few records see;
  the composed text is cached per record and mode instead.
- **The provider is read from the transaction's connection**, not from a service, so a session bridged with
  `AsSqlSession` locks too.
- **`ReadUncommitted` on SQLite.** Microsoft.Data.Sqlite begins it deferred and reports it as `Serializable`, so the
  level cannot be read back. The session records the transactions it began that way; the EF Core helpers and a bridged
  transaction cannot know, which is documented.
- **The unenforced opt-out stays allowed on SQLite**: it skips the transaction check for a test context that never
  locks for real.
- **`Elarion.Testing` is a package of its own**, referenced by test projects, and needs nothing but the abstractions.

## What was built

All of the spec's functional requirements. FR-019 rests on the packages' AOT analyzers (`IsAotCompatible`, zero
warnings) and on the generated methods compiling into the NativeAOT sample; no reflection is added on any path.
