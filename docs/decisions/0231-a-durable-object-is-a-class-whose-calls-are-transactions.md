---
type: Architecture Decision Record
title: "ADR-0231: A durable object is a class whose calls are transactions"
description: "[DurableObject] on a class gives each key a state, typed methods and one alarm; a call is a database transaction under a row lock and runs on any node; the state's row is the only truth about the alarm and a job is merely its wake-up; nothing is kept in memory between calls; an actor with durable state may later be built on it."
status: stable
---
# ADR-0231: A durable object is a class whose calls are transactions

- Status: Accepted (2026-12-19)
- Date: 2026-12-17
- Amended by: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) ("Direction for actors with durable state" is closed:
  an actor gets no durable state)
- Related: [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md) (the wake-up),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md), [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md) and
  [ADR-0156](0156-a-command-may-name-what-excludes-it.md) (transactions and locks),
  [ADR-0047](0047-actor-state-snapshotting.md) and [ADR-0048](0048-single-homed-actors.md) (the state and the home of an
  actor)

## Context

Cloudflare's Durable Object puts four things under one name: an address, one call at a time, storage and an alarm.
Elarion has most of them, in two places that do not meet:

| | `[Actor]` | `[Job]` |
|---|---|---|
| Address | name and key | name and `[JobKey]` |
| One at a time | in one process; across nodes only with a home node | across nodes |
| Storage | a snapshot, written in a commit of its own | the application's tables, in the same commit |
| Wake-up | **none**; a timer dies with the process | the due time |

An actor that must do something in three days has no means to do so. A job has no state of its own and no methods. A
pairing code, a countdown or a quota is therefore spread over handlers that share a table, a lock and a job.

The survey of nine applications does not show this as a common need. Objects rest on the maintainers' judgement that the
shape is worth having, and come last in the order of work for that reason.

## Decision

1. **A durable object is a class; each key is an instance; each call is a turn**, and a turn that may change something is
   a database transaction. It locks the object, loads the state, runs the method, and saves the state and the alarm
   together with everything else the method wrote. **Any node can run any turn.** An object has no home, so nothing is
   placed, forwarded or failed over. Called inside a command, the turn is a part of that command and commits with it.

2. **Taken from Cloudflare as it is**: an object exists by being named; typed methods through a generated interface; one
   alarm per object, which setting again replaces; the answer leaves after the state is stored; an object without state
   and alarm uses no storage.

3. **Changed, because the database is shared**:
   - The state is **saved by a turn that succeeds** and dropped by one that fails. There is no write call to forget.
   - There is **no memory between turns**. A field that looks like it would keep something is a build warning.
   - A method that only looks, marked `[ReadsOnly]`, takes no lock and no transaction.
   - A call to another system belongs in a job that the turn enqueues, so no other call waits for a network.

4. **The state's row is the only truth about the alarm; the job only wakes.** Setting an alarm writes the time into the
   row and makes sure that a job waits that is due *no later*. A job that comes too early enqueues itself for the stored
   time. Moving a countdown on every event therefore does not rewrite an index entry each time, and an alarm that was
   moved while its job was starting cannot run for the old time. The clock and the state decide what is still allowed,
   never the alarm: it may be late.

5. **The lock is the state's row**, taken with `SELECT … FOR UPDATE`, with a placeholder for an object that has none yet.
   A turn that nobody called inside a transaction always runs at *read committed*. **Callers on one node queue in memory**
   before they take a connection, so one busy object cannot use up the pool.

6. **The stored name never changes.** It is part of the lock and the key, so two versions of the code with two names would
   both hold the object. The class can be renamed freely; a new stored name is a data migration.

7. **The state is stored as `json`**, not `jsonb`, which reorders members and so breaks types with a discriminator. A turn
   keeps the top-level members it does not know, so an older version of the code does not delete what a newer one wrote.

8. **One package, `Elarion.DurableObjects`**, with one table, on top of `Elarion.Jobs`. The lock and the state are not
   offered on their own.

9. **PostgreSQL only at first.** The row lock, `json` and the queue per object are designed for it. A host on SQLite
   with a durable object refuses to start and says so by name; SQLite follows when an application needs it, with the
   transaction's write lock as the lock.

### Direction for actors with durable state

Such an actor can be built on a durable object, as on Cloudflare, where both are one class: the object gives the state, the alarm
and the commit, the actor adds live memory. This is a direction and no decision. The actor runtime needs answers first,
and they belong in a spec of their own, once an application has a case that needs both:

- **Reads from memory can be old on a node that is not the home**, so a home node stays a matter of correctness for them.
  Only turns that save are correct everywhere.
- The runtime has to know *before* a turn that it will save, so each method has to say so.
- An actor's services live as long as its activation, and a SQL session holds one connection for that time. One commit
  per turn needs a scope per turn.
- `[Reentrant]` turns interleave and cannot share one transaction.
- Under a store per tenant an actor's state lies in the catalog and jobs lie in the tenants' stores, so they cannot
  commit together.
- The alarm of an actor with a home has to run there, which needs a role on the job.

Until then `IActorState` and its snapshots stay as they are. Only one thing is kept open: loading a state can name the
version that is already known.

## When to use what

| The thing | Use |
|---|---|
| others read, list, join or report on it | a **table**, and commands; also when it has a status |
| a thing with a key, rules between its operations, and perhaps a time at which it acts by itself | a **durable object** |
| live memory, a socket, values that may be lost | an **actor** |
| work to do once, soon or later | a **job** |
| a process of several steps that waits in between | a **workflow** (proposed) |

The first row wins. An order is a table even though it has a deadline: pages list it and other modules join it, and its
deadline is a job. An auction is one too, because pages list auctions by price and end. A pairing code, a quota per
customer and a countdown that each new event moves are objects.

## Evidence

An independent review tried the design on 2026-12-17 with raw SQL and raw Npgsql on PostgreSQL 18, not with Elarion's own
worker, on a machine under heavy load. Counts and large differences carry, absolute times do not.

- **Twelve seconds of concurrent turns, alarms, crashes and failed runs** on the tables of the job store lost and doubled
  nothing, for either way to move an alarm.
- **One busy object without the queue in memory** (pool of 20, 200 callers): unrelated queries waited 1.1 to 1.5 seconds.
  When the turn needed a second connection, 8 turns finished in six seconds. With the queue, unrelated queries took about a
  millisecond, and 801 turns or more finished.
- **Moving an alarm by rewriting the job's due time** doubled the log volume per turn and grew the index of due jobs from
  8 kB to 3.3 MB in seven seconds. With the rule of point 4 it stayed at 64 kB.
- **Advisory locks ran out** at about 14,900 in one transaction, and other sessions could then take none. Row locks have no
  such limit. 1,200 concurrent turns on one new key with a placeholder and a row lock counted 1,200.
- **Under *repeatable read*** every turn that had to wait failed and had to run again: half of them at four callers, nine of
  ten at 32.

## Consequences

- Every turn reads the state, and a turn that changes it writes it. Calls of one object wait for each other, across all
  nodes; several round trips happen under the lock, so one object does hundreds of turns a second and not thousands. More
  than that is an actor.
- A caller waits at most the lock timeout and then gets `concurrency.locked`, also inside an `[Idempotent]` command, whose
  own setting is no limit.
- An object called inside a command with a stricter isolation level works, and fails often when it is busy.
- Two commands that call the same two objects in opposite order can block each other. PostgreSQL ends one, which then
  runs again as a transaction conflict does.
- A turn that fails keeps nothing. A counter of wrong attempts must therefore answer with success and say "wrong" in its
  value.
- An operator may see an alarm's job due earlier than the alarm, because it goes back to sleep.
- The state is JSON and belongs to the object alone. PostgreSQL can query it for an operator, but a report of the
  application must not depend on it. That is the line to the table.
- Using objects brings the tables of the job store as well.

## Rejected alternatives

- **Objects that live on one node and keep their memory**, as on Cloudflare. Faster for many calls in a row, and it needs
  a home for each object, calls between nodes and a failover.
- **An alarm and transactional state for `[Actor]` alone, without objects.** An actor runs in a scope of its own and
  cannot join its caller's transaction, so a command could not change its data and the thing together.
- **Durable state as a primitive of its own** (`IDurableState<T>` with open and save). It is an object with one method and
  a save that gets forgotten, and one more thing to choose from.
- **No objects at all**, only the primitives of ADR-0225. Everything can be built with them, and the handlers of one thing
  would each repeat the lock, the state and the rules.
- **An advisory lock** on the key, as `[Exclusive]` takes. It needs no placeholder, one more statement per turn, and it has
  the limit named under Evidence.
- **The alarm as a job with `WhenWaiting.Replace`.** Simple, and it writes more than everything else in the turn together.
- **A SQL database or tables per object.** Migrations per object, and data no query reaches.
- **Several alarms per object.** A list in the state and one alarm for the earliest does the same.
- **Keeping the state of a failed turn.** It would differ from every command, where a failed result rolls back.

## Links

- [Spec 0074](../../specs/0074-durable-objects.md) and its [plan](../../specs/0074-durable-objects.plan.md).
