---
type: Research note
title: "Cloudflare Durable Objects and Workflows: a name, one turn at a time, storage and an alarm"
description: "How Cloudflare combines a name, single-threaded execution, private storage and one alarm in a Durable Object, how it builds Workflows on them, which parts of both APIs are good as they are, and what changes when the storage is the application's own PostgreSQL or SQLite."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T16:00:00Z }
status: draft
---

# Cloudflare Durable Objects and Workflows: a name, one turn at a time, storage and an alarm

Scope: input for [ADR-0225](../decisions/0225-the-job-row-is-the-one-durable-wake-up.md) and
[ADR-0228](../decisions/0228-a-durable-object-is-a-class-whose-calls-are-transactions.md). Two questions: is the Durable
Object a core primitive that durable jobs could be built on, and which parts of the two APIs are worth taking. The
service itself is out of reach, because it runs only on Cloudflare's platform. The companion notes on
[Restate](2026-12-16-restate-durable-work.md), [DBOS](2026-12-16-dbos-durable-work.md) and
[Temporal](2026-12-16-temporal-durable-work.md) cover the same ground for other systems.

Method: Cloudflare's documentation and two posts of its blog, all read on 2026-12-17. Each claim carries the key of its
source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note.
Nothing was run on Cloudflare. Section 5 names what was tried on PostgreSQL.

## 1. What a Durable Object is

- A class whose instances have a globally unique name, storage of their own and one thread. An object is created by its
  first use and leaves memory when it is idle [do-what].
- **Calls** go through a typed stub: `env.ROOM.getByName("lobby").sendMessage(…)`. Creating a stub wakes nothing; the
  first call does. Exceptions reach the caller [do-invoke].
- **Storage** is private to the object: a SQLite database of up to 10 GB, or keys and values [do-what] [do-limits].
- **One alarm** per object. `setAlarm(time)` replaces the one that is set, `getAlarm()` answers `null` while the alarm
  runs, `deleteAlarm()` removes it. The handler runs at least once and is retried up to six times, starting at two
  seconds. After that it is not run again until somebody sets a new one; the documentation advises to catch everything
  and set the next alarm by hand [do-alarm].
- **Gates** replace locks. While a storage operation runs, no other event reaches the object (input gate). While a
  write is not yet stored, no message leaves it, so nobody sees an answer that could still be lost (output gate)
  [do-gates].
- The documented use is an "atom of coordination": a chat room, a document, a game, an account. One object for
  everything is named as the mistake, and an object has a soft limit of 1,000 requests per second [do-rules].

## 2. Where its users have to take care

| What | Source |
|---|---|
| Memory between calls is lost when the object leaves memory, so a field is only a cache | [do-rules] [do-life] |
| A call to another system opens the gate: other calls run meanwhile and can change the state. The advice is to check a version again afterwards | [do-rules] |
| Two objects cannot commit together; each has a database of its own | (inferred) from [do-what] |
| A run may already have been replaced by a newer instance; it notices when it touches storage | [do-known] |
| After an exception the stub is broken and has to be created again | [do-error] |
| Every object migrates its own tables when it starts | [do-rules] |
| Callers and objects can run different versions of the code for a while | [do-known] |

## 3. How Workflows are built on them

Every workflow instance runs beside an *Engine*, one Durable Object per instance. The Engine runs the workflow's
method, records each step with its attempts in the object's SQLite database, and sets an alarm for a sleep or a retry.
After it was removed from memory it runs the method again and answers the steps it has recorded [wf-blog]. A state
machine was tried first and given up, because it needs to know the code ahead of time [wf-blog].

So the durable core is small: **a row for the run, its recorded steps, one worker at a time, and a time at which it
wakes** (inferred).

| Part of the API | How it works | Source |
|---|---|---|
| `step.do(name, …)` | the name is the key of the recorded answer; the same name again counts up | [wf-api] [wf-rules] |
| `rollback` of a step | registered with the step, gets the step's answer; when the instance fails, the registered ones run in reverse order. `terminate({ rollback: true })` runs them too | [wf-api] |
| `step.sleep`, `step.sleepUntil` | up to 365 days; not counted as a step. `sleepUntil` throws when the time has already passed | [wf-sleep] [wf-limits] |
| `step.waitForEvent(name, { type, timeout })` | an event that comes early is kept. 24 hours unless told otherwise; a timeout **throws**, and the instance fails if nobody catches it | [wf-events] |
| waiting instances | do not count towards the limit of running ones | [wf-limits] |
| `restart({ from: { name } })` | keeps the answers before the step and runs the rest again | [wf-api] |
| instance ids | unique per workflow for as long as the instance is kept; `createBatch` skips the ones that exist instead of failing | [wf-rules] |
| size of an answer | 1 MiB; larger results belong in object storage, with a reference | [wf-rules] |
| number of steps | 10,000 by default, 25,000 at most | [wf-limits] |
| retention | separate times for success and failure | [wf-api] |

Determinism is a page of rules for the developer: no side effect, clock or random number outside a step, no date in a
step's name, care with `Promise.race`, always `await` [wf-rules]. The pages read describe nothing that enforces them.

## 4. What fits Elarion

**Good as it is:**

- An object exists by being named; nothing creates or registers it.
- Methods through a typed stub, and not messages with a discriminator.
- One alarm per object, replaced by setting it again. Several times are a list in the object's state.
- The answer leaves only once the state is stored.
- The undo of a step is registered where the step is, and gets its answer.
- An early event is kept, a waiting run costs no slot, and sleeping is no step.

**Better on one shared database** (inferred):

- **A turn can be a transaction.** Whoever holds the object's lock in the database runs the turn, on any node. No
  object has to live anywhere, so nothing is placed, forwarded or failed over.
- **It commits together with the caller's data,** with other objects, with enqueued jobs and with events. Cloudflare
  cannot offer this, because each object has a database of its own.
- **Both gates come for free.** The lock keeps others out, also while the turn waits for something else, and the answer
  is sent after the commit.
- **The alarm runs once as far as the database is concerned,** because the change it makes and its end commit
  together. One that failed for good stays visible and can be run again.
- **There is no memory between turns,** so nobody can rely on it by mistake. The price is that every turn reads and
  writes the state.

**Not worth copying:**

- A database per object. The application has tables, migrations and queries for data that others read.
- Sockets that survive an object leaving memory, and placement by region. Elarion has connections and client events.
- The timeout of a wait that throws, the hidden default of 24 hours, and the sleep that throws for a time in the past.
- Rules for determinism that only a page enforces.

**Jobs on top of objects?** No. An object's storage is its own, so an enqueue from a command would be a second commit,
and the job could exist without the data or the data without the job. A queue as an object would also run in one place,
while any free node should take a job. It is the other way round: the alarm of an object is a job with the object's key.

## 5. Tried on PostgreSQL

With plain SQL against PostgreSQL 16 on 2026-12-17, one session per turn and an advisory lock on the key:

| Question | Result |
|---|---|
| Is a lock taken inside a savepoint released when only the savepoint is rolled back? | yes, so a turn that failed inside a larger transaction lets go of the object at once |
| Does a turn that waited see the state of the one before, under *read committed*? | yes |
| The same under *repeatable read*, when the transaction had read something before? | no: it sees the old state, and its write is refused with a serialization error. The state is safe, the turn has to run again |
| Do first turns on a key without a row lose one of them? | no: 16 at once left one row that had counted 16 |

The last test started 20 sessions; four could not connect to the container and did nothing. SQLite was not tried here:
its write transaction already excludes every other.

## Sources

- [do-what] <https://developers.cloudflare.com/durable-objects/concepts/what-are-durable-objects/>
- [do-life] <https://developers.cloudflare.com/durable-objects/concepts/durable-object-lifecycle/>
- [do-invoke] <https://developers.cloudflare.com/durable-objects/best-practices/create-durable-object-stubs-and-send-requests/>
- [do-rules] <https://developers.cloudflare.com/durable-objects/best-practices/rules-of-durable-objects/>
- [do-error] <https://developers.cloudflare.com/durable-objects/best-practices/error-handling/>
- [do-alarm] <https://developers.cloudflare.com/durable-objects/api/alarms/>
- [do-limits] <https://developers.cloudflare.com/durable-objects/platform/limits/>
- [do-known] <https://developers.cloudflare.com/durable-objects/platform/known-issues/>
- [do-gates] <https://blog.cloudflare.com/durable-objects-easy-fast-correct-choose-three/>
- [wf-api] <https://developers.cloudflare.com/workflows/build/workers-api/>
- [wf-rules] <https://developers.cloudflare.com/workflows/build/rules-of-workflows/>
- [wf-events] <https://developers.cloudflare.com/workflows/build/events-and-parameters/>
- [wf-sleep] <https://developers.cloudflare.com/workflows/build/sleeping-and-retrying/>
- [wf-limits] <https://developers.cloudflare.com/workflows/reference/limits/>
- [wf-blog] <https://blog.cloudflare.com/building-workflows-durable-execution-on-workers/>
