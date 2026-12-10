---
type: Plan
title: "Plan 0029: exclusive commands"
description: "How spec 0029 is built: the attribute, the unit of work's lock member and its three implementations, the exclusive stage and its place in the pipeline, the key function the generator writes, the diagnostics and the lock-call check, the tests and the samples."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Plan 0029: exclusive commands

How [spec 0029](0029-exclusive-commands.md) is built. The decision and its rejected alternatives are in
[ADR-0156](../docs/decisions/0156-a-command-may-name-what-excludes-it.md). Built on 2026-12-07 as one change.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Pipeline/ExclusiveAttribute.cs`; `IUnitOfWork.AdvisoryLockAsync(keys, lockTimeout, ct)`, a default member that throws `NotSupportedException` |
| `src/Elarion` | `Pipeline/ExclusiveDecorator.cs` (the stage) and `ExclusiveLocks` (key text and order, for generated code); `InMemoryUnitOfWork` keeps a lock table, `InMemoryAdvisoryLocks` (a singleton registered by `AddElarionIdempotency`), `InMemoryLockNotAvailableException` (a `DbException` with SQLSTATE `55P03`) |
| `src/Elarion.Sql` | `SqlSession` implements `IUnitOfWork.AdvisoryLockAsync` over `SqlSessionLocking.EnsureLockable` and the advisory statement of `SqlSessionLockExtensions` |
| `src/Elarion.Generators` | `HandlerRegistrationGenerator.Exclusive.cs`: parsing, `ELTX004`–`ELTX009`, the key function, the stage's emission; `HandlerInfo.Exclusive`; `ParseTransaction` keeps a declared lock timeout under idempotency when the command is exclusive |
| `tests/Elarion.Tests` | `ExclusiveGeneratorTests`, `ExclusiveDecoratorTests` (in-memory and refusals), `ExclusiveCommandTests` with a PostgreSQL and a SQLite class on `ConcurrentCalls` |
| `samples` | EdgeTelemetry's `RegisterDevice` excludes per device id, and its end-to-end test sends eight registrations of one device at once; Billing's `CreateInvoice` excludes on `invoices.numbering` |

## The stage

`ExclusiveDecorator<TRequest, TResponse>(inner, IUnitOfWork?, Func<TRequest, IReadOnlyList<string>> keys, TimeSpan?
lockTimeout)` calls `unitOfWork.AdvisoryLockAsync(keys(request), lockTimeout, ct)` and then the inner handler. A null
unit of work throws in the constructor, so a host without a database fails when the handler is resolved, with a message
that names the attribute.

The generator emits it right after the `Inner` slot and before the transaction stage, in `AppendBuildPipelineMethods`.
Since the stages are emitted innermost first, it runs directly inside whichever stage owns the unit of work: the
transaction stage, the preview stage (which a transaction stage joins with a savepoint), or the idempotency stage. It
is an unconditional pipeline step.

The lock timeout passed is `null` under the transaction stage, whose transaction already carries the declared or the
host's `lock_timeout`. Under idempotency it is the declared `LockTimeout` as a constant, or
`(sp.GetService<TransactionOptions>() ?? TransactionOptions.Default).LockTimeout`.

## The key function

`ParseExclusive` reads every `[Exclusive]` of the handler class. Constant scopes become texts (`scope:`) in a sorted set;
each member becomes an expression `string.Concat("scope:", ExclusiveLocks.Key(…))`:

| Member type | Expression |
|---|---|
| `string` (not annotated nullable) | `Key(request.@M, "M")`, which throws on null |
| `Guid` | `Key(request.@M)`, the `D` format |
| `sbyte` … `uint`, `long`, and an enum over them | `Key((long)request.@M)` |
| `ulong`, and an enum over it | `Key((ulong)request.@M)` |

A member is a non-static property with a getter or a field of the request or a base type, public or internal (the
generated class is in the same assembly). With constant keys only, the emitted `__ExclusiveKeys` returns one static
array ordered at build time; otherwise it builds an array and calls `ExclusiveLocks.Order`, which sorts ordinally and
drops duplicates in place. The model is `ExclusiveInfo(EquatableArray<string> ConstantKeys, EquatableArray<string>
KeyExpressions)`, value-equatable, so the handler output stays cached on an unrelated edit.

## The unit of work

- **SQL session**: `EnsureLockable` (no transaction: `InvalidOperationException`; SQLite: return; unknown provider:
  `NotSupportedException`); on PostgreSQL, with a lock timeout, `SELECT current_setting('lock_timeout')`, `SET LOCAL
  lock_timeout`, the locks, `set_config('lock_timeout', previous, true)`; the locks are
  `SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))` per key. A failed wait aborts the transaction, so nothing is
  set back.
- **In-memory**: `BeginAsync` makes the first scope of the instance its outermost scope and remembers the begin's lock
  timeout; nested begins get the no-op scope. A lock goes to the outermost scope, which skips keys it holds and
  otherwise waits on the key's `SemaphoreSlim` in the shared table, up to the lock timeout (zero or none: no limit);
  commit, rollback and dispose release its keys. A gate is dropped when no scope holds or waits for it.

## The lock-call check

`CheckLocksWithoutUnitOfWork` runs for a handler without the transaction stage, without idempotency and not an event
consumer. It walks the invocations of every declaration of the handler class: a name in `BeginAsync`,
`BeginTransactionAsync`, `BeginTransaction` ends the check without a diagnostic; a name in the lock API set is a lock;
any other invocation with an argument of type `RowLockMode` (bound through the semantic model, built lazily per tree)
is a lock, because the SQL generator's find by key is not visible to this generator. Each lock is an `ELTX009` at the
invocation.

## Tests

- Generator: the stage's emission and position under the transaction and the idempotency stage, the key expressions of
  every key type, the build-time order of constant keys, every diagnostic, the lock-call check's positive and negative
  cases, and the cache test.
- `ExclusiveDecoratorTests`: `Order` and `Key`, the refusals (no unit of work, a unit of work without locks), the
  in-memory lock table (held until the outermost scope ends, re-entrant, other keys free, a timeout answered
  `concurrency.locked`, refused outside a scope).
- `ExclusiveCommandTests` (PostgreSQL, SQLite), all on `ConcurrentCalls.SendAsync` through the transaction stage and the
  exclusive stage as the generator composes them: same key one after another with no lost increment; a lock timeout
  answers `concurrency.locked`; the unit of work refuses outside a transaction. PostgreSQL adds different keys at the
  same time (every handler waits inside until all are), several keys in either member order without a deadlock, the
  documented hash shared with `AdvisoryLockAsync`, and the lock timeout given to the lock that leaves the transaction's
  own; SQLite adds different keys one after another.
- The EdgeTelemetry sample's end-to-end test: eight registrations of one device at once answer one success and seven
  conflicts, through the generated pipeline on PostgreSQL.
