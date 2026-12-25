---
type: Plan
title: "Plan 0074: durable objects"
description: "How spec 0074 is built: a generated interface whose methods queue per key in memory, lock and load one row, run the method in a unit of work or a savepoint and save what changed, and an alarm stored in that row with a message that only wakes it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T20:00:00Z }
status: stable
---
# Plan 0074: durable objects

How [spec 0074](0074-durable-objects.md) is built, on
[ADR-0231](../docs/decisions/0231-a-durable-object-is-a-class-whose-calls-are-transactions.md). It comes after the jobs are
complete and needs neither schedules nor tenancy.

## Parts

| Part | Where |
|---|---|
| attributes, `IDurableObjects`, `IDurableObjectContext`, `IDurableAlarm` | `Elarion.Abstractions/DurableObjects` |
| interface, handle and registration per class; `ELDUR001` to `ELDUR005` | generator, beside the one for actors |
| the turn, the alarm, the table | `Elarion.DurableObjects`, with the migration stream of the same name |

```
elarion_durable_objects
  tenant_id text not null default ''     name text      key text      -- primary key
  state                                  -- json; null while only an alarm is set
  version bigint                         alarm_on_utc                  updated_on_utc
```

`json` keeps the order of members, which a type with a discriminator needs, and it allows to compare texts.

The first version is for PostgreSQL only (FR-028; PostgreSQL first, ADR-0226). The stream has no step for
SQLite, and the registration refuses a host on SQLite that has a durable object, naming the object and the database, as
the stores that exist for PostgreSQL alone do. On SQLite the lock would be the transaction's write lock (ADR-0151) and
the state a `text` column; that is added when an application needs it.

## A turn

1. Refuse when the key is already on the scope's stack of running turns (FR-014).
2. **Without an open transaction**: wait in memory for the key on this node (FR-012), then begin a unit of work at *read
   committed*. The wait counts against the lock timeout. **Inside one**: a savepoint, and no waiting in memory, because the
   caller already holds locks and would add a second kind of deadlock.
3. Lock and load with `SELECT … FOR UPDATE`. Without a row, insert a placeholder (`ON CONFLICT DO NOTHING`) and select
   again, a few times, because the row can be deleted by the turn before. A timeout is passed each time, as ADR-0156 does
   for `[Exclusive]`: after its claim an `[Idempotent]` command has none.
4. Create the instance, enter its module (`ModuleCode.EnterIfTracked`), call the method.
5. On success, serialize the state, add the unknown top-level members of the loaded one, and write only when the text
   differs or the alarm changed. Delete the row when both are empty. On failure, roll back and discard the after-commit
   work since step 2 (`AfterCommitWork.Mark` and `DiscardTo`).

The setting, the lock and the read go in one round trip, the save and the alarm in a second. They stay separate statements.
A conflict of a root turn runs again, as ADR-0147 has it for a command.

`[ReadsOnly]` is one plain select.

## The alarm

Since [ADR-0268](../docs/decisions/0268-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) an
alarm is a message of a queue and not a job; the sections below that speak of its job tell how it was built first.

`DurableObjectCatalog` hands the queue one consumer per class with `IDurableAlarm`, named `<object>.alarm`; all of them take
the queue `durable-objects.alarms`. The key of a message is the object's name, tenant and key, because the keys of a queue
are the store's. Everything goes through `IQueueStore` and `IMessageContext`, never through the queue's tables.

- **Setting** writes `alarm_on_utc` and makes sure that a message waits that is due no later: it asks the queue by name and
  key, writes nothing when one waits early enough, and otherwise sends one with `OneWaiting.Replace`. One that waits for a
  retry is replaced as well, or a new alarm would start with used-up attempts. Reading first and writing then is safe,
  because the call holds the object's row.
- **Clearing** empties the column. The message wakes, finds nothing and ends. One empty run is cheaper than a cancel each
  time.
- **When the message runs**, it takes the lock and compares: no alarm, then it ends; an alarm in the future, then it sends
  itself for that time and ends; otherwise it empties the column, calls the method and ends in the same transaction, with
  `IMessageContext.CompleteAsync`, since the turn opens the transaction and not the pipeline.
- **`AlarmAt`** (FR-023) answers the column only when a message waits or runs for it. That is one read over an index, made
  after the row for an object with a stored alarm.

A removed class leaves its alarms waiting; the worker names them as it does for any unknown message.

## Kept open for actors

Loading takes the version the caller already has, and skips the state when it is current. Nothing else is prepared: a role
on a job, a scope per turn and the store of an actor's state belong to the spec that needs them.

## Tests

- `DurableObjects/DurableObjectTests` on PostgreSQL: each scenario, a host on SQLite that is refused, two hosts on one database, nesting, two objects in
  one command in opposite order, a failed turn whose caller goes on and its after-commit work, a call inside `[Idempotent]`
  that has to wait, a caller under *repeatable read*, a row deleted while others wait.
- `DurableObjects/DurableAlarmTests`: set, move and clear at each point between claim and lock, a crash before and after the
  commit, a final failure and a cancel by an operator and then a new alarm, an alarm that sets the next one, equal keys in
  two tenants.
- `DurableObjects/DurableStateTests`: a discriminator, unknown members, size, a state that cannot be read.
- `Generators/DurableObjectGeneratorTests`: shape of the interface, every diagnostic with its valid neighbour.
- The AOT smoke test gets one object with an alarm.
- `DurableObjectBenchmarks`: a turn alone and inside a command against the same change written by hand; one busy object with
  200 callers; states of 1, 50 and 500 kB; the claim while many alarms move.

## Decided while building pull request 1: the runtime

- **The descriptor is generic** (`DurableObjectDescriptor<TKey, TState>`, with a visitor for the runtime): the
  generator fills a factory from the caller's scope, the state's JSON metadata and a handle factory, and each handle
  method calls `IDurableObjectCalls.CallAsync` with a static lambda that invokes the method; arguments go as a tuple.
  `IDurableObjects.Get` has overloads for a string, a `Guid` and a `long` key, an integral key narrowed with
  `checked`. *Rejected:* object-typed delegates (boxing, casts), dispatch by method index, `Get<TInterface, TKey>`.
- **The round trips are more than the plan hoped.** The session runs one statement per command, and whether the
  alarm's job still lives is read after the lock, not in the locking statement: when `FOR UPDATE` waits, PostgreSQL
  reads the locked row again but not the subqueries of the statement. Inside a caller's transaction the savepoint,
  reading and setting `lock_timeout` and restoring it add about four round trips. The benchmarks of pull request 2
  measure the cost.
- **The alarm's job key holds the object's name as well as the tenant and key,** because the index of running keys
  spans every job name.
- **A lock timeout inside the caller's transaction answers `concurrency.locked`** after rolling back the savepoint, so
  the caller goes on; a serialization failure or deadlock is thrown to the transaction's owner, which runs again
  (ADR-0147). The alarm's run takes no in-memory gate; a lock timeout there is a failed attempt.
- **The row goes only when the state and the alarm column are both empty.** A stored alarm whose job failed for good
  keeps the row, so an operator's retry runs it; `AlarmAt` answers nothing for it.
- **"Unknown top-level members" (FR-019)** are those that are not members of the state type or of a derived type its
  metadata names, nor its discriminator. A type with `[JsonExtensionData]` keeps them itself.
- **An unreadable or too large state throws** and the turn rolls back; `SetAlarm` in a class without `IDurableAlarm`
  throws at run time until the build refuses it (ELDUR005). `[ReadsOnly]` calls obey the rule against calling an
  object again further up the chain, and catch a change at the setters, not inside a mutable state.
- **The test support needed nothing new:** `RunDueAsync` runs alarms with the test's clock.
- **A host with descriptors but without the package** is not caught yet; the generator's pull request adds the check.

## Decided while building pull request 2: the generator

- **Names:** the interface is `I{Class}` with the class's accessibility; the handle is the internal
  `{Class}DurableObjectHandle`. A method without a token gets `CancellationToken cancellationToken = default` in the
  interface, passed only to the runtime. *Rejected:* `{Class}Handle`, which may collide with the application's types.
- **Overloads are refused** (ELDUR002): the method's name is its identity in the descriptor, the span and the metric.
- **"Values that can cross a module's contract" (FR-004)** had no check to reuse, so the generator defines one: a
  parameter or answer may not be a delegate, a task, a stream or async sequence, `object`, `dynamic`, a pointer, a
  type parameter, a ref struct, a service provider or an object's context, nor hold a `CancellationToken`; type
  arguments and arrays are checked inside.
- **Shape in the generator, bodies in an analyzer:** ELDUR001 to ELDUR003 in the generator, ELDUR004 and ELDUR005 in
  `DurableObjectMethodAnalyzer`, as the workflows split them. ELDUR004 follows helper methods of the same class, lambdas
  and method groups, not a context handed to another type. A key of another type is ELDUR001. Two classes with one
  name are both refused. A name is at most 122 characters even without an alarm, so that one can be added later.
- **ELDUR003** flags fields that are not `readonly` and properties with a setter that is not `init`, statics too; not a
  `readonly` field of a mutable type, which would flag every injected service. It is a warning, and the object is
  registered.
- **The host references the package, a module does not.** Every contract a module needs is in `Elarion.Abstractions`.
- **The start check** uses the capability `ElarionCapability.DurableObjects`: a host whose modules declare objects but
  that has no `IDurableObjects` is refused, naming the class and the package; off PostgreSQL the message names the
  database instead, because the package alone would not help.
- **Generated test objects live in `tests/Elarion.Tests.Fixtures`,** a project the generators build as an
  application's assembly. Running them on `Elarion.Tests` reports its hand-written registrations. A test's code runs
  in a call as a registered body under a `Guid`, because a method cannot take a delegate.
- **The AOT smoke test is the EdgeTelemetry sample** (a device that falls silent), because the in-memory Notebook
  sample that CI runs refuses objects. CI publishes it under NativeAOT without trim or AOT warnings; it does not run
  the binary, so no call runs under AOT.
- **A set alarm writes the job only when it changes it:** the update of a waiting job has a condition (an earlier time,
  or attempts to give back), so a countdown moved on every call writes nothing in the job store (ADR-0231, point 4).

## Not checked yet

The review's model ran on raw SQL and raw Npgsql, with an advisory lock in most of its runs. The row lock with its
placeholder was tried with pgbench only, and not with deletion. Nothing ran in Elarion's unit of work or worker. First,
before the generator: a turn written by hand with its alarm, under the same model.
