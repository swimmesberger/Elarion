---
type: Plan
title: "Plan 0074: durable objects"
description: "How spec 0074 is built: a generated interface whose methods queue per key in memory, lock and load one row, run the method in a unit of work or a savepoint and save what changed, and an alarm stored in that row with a job that only wakes it."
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

The generator registers one job per class with `IDurableAlarm`, named `<object>.alarm`. Its `[JobKey]` contains the tenant,
because the index of running keys does not.

- **Setting** writes `alarm_on_utc` and makes sure that a job waits that is due no later: insert, or on a conflict lower the
  due time when the new one is earlier, and write nothing otherwise. When the waiting job is one that waits for a retry, its
  failures are set to zero, or a new alarm would start with used-up attempts.
- **Clearing** empties the column. The job wakes, finds nothing and ends. One empty run is cheaper than a cancel each time.
- **When the job runs**, it takes the lock and compares: no alarm, then it ends; an alarm in the future, then it enqueues
  itself for that time and ends; otherwise it empties the column, calls the method and is marked done in the same
  transaction.
- **`AlarmAt`** (FR-023) answers the column only when a job waits or runs for it. That is one read over an index, made when
  the property is first asked for an object with a stored alarm. The property is therefore filled in step 3, in the same
  round trip, and not read lazily.

A removed class leaves its alarms waiting; the worker names them as it does for any unknown job.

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
- **The test support needed nothing new:** alarms are jobs, so `RunDueAsync` runs them with the test's clock.
- **A host with descriptors but without the package** is not caught yet; the generator's pull request adds the check.

## Not checked yet

The review's model ran on raw SQL and raw Npgsql, with an advisory lock in most of its runs. The row lock with its
placeholder was tried with pgbench only, and not with deletion. Nothing ran in Elarion's unit of work or worker. First,
before the generator: a turn written by hand with its alarm, under the same model.
