---
type: Architecture Decision Record
title: "ADR-0260: The job store is the queue, and its claim stops waiting for the whole store"
description: "Elarion builds no queue core below its job store: most of what jobs need sits inside the claim, so the core would be the job store under another name, and a leaner table is only a little faster. Instead a claim takes the store's lock shared unless a job with a key is due first or a queue has a limit across nodes, and goes to the database in one round trip; integration events then move onto jobs as ADR-0232 decided, and strict order per key is an option that frees the next job when the one before it ends."
status: stable
---
# ADR-0260: The job store is the queue, and its claim stops waiting for the whole store

- Status: Accepted (2026-12-23) and built, all seven steps of the [Migration](#migration); points 3 and 8 were changed
  while building
- Date: 2026-12-23
- Related: [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md) (delivery bound to a role),
  [ADR-0073](0073-leased-work-rows.md) (leased work rows),
  [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md) (the job row is the one durable wake-up),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0232](0232-an-integration-event-is-delivered-as-one-job-per-consumer.md) (events as jobs),
  [ADR-0253](0253-queues-of-one-priority-share-a-node-s-starts-by-their-weights.md) (queue weights)
- Amended by: [ADR-0268](0268-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (points 1, 2, 5, 9 and 10: a public queue below the job store)
- Amends: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md), point 12 ("one claim runs
  at a time per database"), and ADR-0232, open question 2 (a claim without the store-wide lock)

## Context

Three mechanisms in Elarion hand rows of a table to one worker each: the outbox, the job store, and the leased work
package for an application's own EF Core tables. The question was whether one queue core on PostgreSQL should stand below
jobs, events and an application's own queues: enqueue in the caller's transaction, claim with a lease, end, retry,
delay, wake-up, and strict order per key as an option. The model is a broker for tasks, as RabbitMQ is one, and not a
log, as Kafka is one. Breaking changes were allowed.

ADR-0232 already decided that an integration event becomes one job per consumer and the outbox goes. It waited for a
cheaper claim. Since 2026-12-22 the claim is cheaper and the bar of its point 10 is met by a small margin, but one
ceiling is left: one claim runs at a time per database, so 2,700 to 3,200 jobs start per second however many nodes there
are, and the application's jobs and all deliveries share that. The measurements for this record found a second one, a
plain defect: with more than about 12,000 jobs waiting, the read a poll makes before its claim gets so expensive that the
rate falls by more than half (see [Evidence](#evidence)).

So there are two candidates: a new core below jobs, or the job store as it is with a claim that no longer waits for the
whole store. Both were built as a throwaway prototype and measured.

## Decision

1. **No queue core, no new package and no new table.** The job store is the queue. Point 2 says why.

2. **Most of what jobs need sits inside the claim, so a core would be the job store under another name.** Each need was
   placed:

   | What jobs need | Where it acts | So it belongs |
   |---|---|---|
   | Enqueue in the caller's transaction, due time, delay, retry, postponement | the row and its due time | in the core |
   | Lease per worker, fence, takeover, an end in the handler's transaction | the claim and the end | in the core |
   | Names this build knows (rolling deployment) | a condition of the claim | in the core |
   | Tenant label, trace | the row | in the core |
   | Wake-up | after the commit | in the core |
   | `[JobKey]` | a condition of the claim, across queues | in the core |
   | Limit across nodes | a count under the claim's lock | in the core |
   | Pause and hold of a queue | a condition of the claim, exact against its lock | in the core |
   | A role the worker holds (events, alarms of actors) | a condition of the claim | in the core |
   | Cancelling | the row's state; a running job is told at the renewal | in the core |
   | Limit per node, priority, weight | the worker's memory; the claim gets a number per queue | above |
   | `WhenWaiting` | a unique index over waiting rows, at the enqueue and whenever a job waits again | above, but its column and index are in the core's table |
   | Once-key | a table that refers to the job for as long as the job is kept | above, but it needs the ended row |
   | History, progress, saved state, the operator's view | the row after its end, or beside it | above |
   | Schedules, wake-ups of workflows and durable objects | they enqueue jobs | above |

   Ten of fifteen are in the core, and two more reach into it. What stays above needs the same row by its id after it
   ended. The split would add a seam with one real user, since events also want the failed deliveries kept, found and
   retried. Nothing goes away.

3. **A claim takes the store's lock shared, unless it has to be alone.** On PostgreSQL the claim's advisory transaction
   lock gets two modes:
   - **Shared**, when the claim only starts due jobs, none of their queues has a limit across nodes, and in each of them
     the job due first has no key. Such claims run side by side; `FOR UPDATE SKIP LOCKED` gives them different jobs. This
     form takes only rows without a key and passes over the others.
   - **Exclusive**, as before, when a job with a key is due first or a queue has a limit across nodes, for the sweep, for
     moving lost runs and for the schedules. A pause and a hold already take the lock exclusive, so they stay exact: no
     claim that began before starts a job after they commit.

   The poll's read decides it from the rows: it reports for each queue with a due job whether the first one has a key. A
   job with a key that a shared claim passed over is then the first one of its queue, so the next claim takes the lock
   alone and starts it. A rule by the declarations of the build, the first wording of this point, would have made a queue
   exclusive for one `[JobKey]` in it, and would never have started a keyed row that another version of the application
   wrote into a queue without keys.

   PostgreSQL serves a waiting exclusive request before later shared ones, so claims that share the lock cannot starve
   one that needs it alone.

4. **A claim for one queue is one round trip.** Lock, renewal, claim and commit go to the server as one batch, as
   `InsertManyAsync` already sends its rows. Each statement of the batch has a snapshot of its own under read committed,
   which the batch asks for by name, so the claim sees everything that committed before it got the lock. The poll's read
   says which queues have due jobs. When several have, the claim keeps today's form and reads each queue at its turn, so
   the weights of ADR-0253 hold as they are; under the shared lock its round trips hold nobody back.

5. **Storage stays: one table for all queues, ended jobs marked in place, the payload in each job's row.** The partial
   index over waiting rows keeps a claim independent of the history and of the length of the backlog (measured below). A
   table per queue would turn a name in the configuration into DDL.

6. **A shared claim starts where the last one of its queue found work.** An open transaction keeps the index entries of
   every job that was started since, and each claim walks over them again. A worker therefore remembers the oldest due
   time its last claim of a queue took and looks from there. Once a second, and whenever it found less than it had room
   for, it looks from the beginning, which finds a job that committed late with an older due time. When nothing is due from
   there on, it looks from the beginning at once, so a queue that ran empty delays nothing. A queue with keys, declared by
   a job of this build or seen in a row, does not do this: a job skipped because its key runs has an older due time than
   the jobs taken after it.

7. **Lease, fence and end stay as ADR-0221 decided them.** The lease is on the worker's row, every later write names
   worker and attempt, and a transactional handler ends its job in its own commit. A delivery is such a job, so its
   consumer needs no inbox.

8. **Strict order per key is an option of the job key** (`InOrder`, [spec 0104](../../specs/0104-events-roles-and-order-in-the-job-store.md)):
   - The enqueue takes a transaction lock on the queue and the key, then writes the row with the next number of a
     sequence. The lock is held until the commit, so the numbers of one key follow the order of its commits. Without it
     they do not (measured below), and neither does a time or a UUIDv7 taken before the commit. Two commands that enqueue
     for the same key then wait for each other until the first commits, and two that take several keys in different orders
     can deadlock; PostgreSQL ends one, and it runs again as after any deadlock (ADR-0147).
   - A job behind another one of its key is stored as **blocked**: not due, so no claim sees it. The end of a job frees
     the next one in the same transaction, under the same key lock. The claim does not know about order at all.
   - **A job that fails and waits for its retry blocks those behind it.** One that failed for good keeps them blocked
     until an operator retries or skips it, or the declaration says that the next one goes on.
   - Order needs one attempt at a time and so includes exclusion. `[JobKey]` without it keeps today's meaning.
   - **The database keeps the order, in triggers.** One gives a new job its place and blocks it when another job of its key
     holds one; the other gives the place up and frees the next job in the statement that ends a job. The store ends a job
     in several statements, some of them in the handler's transaction and some for many jobs at once, and each would have had
     to repeat the rule. As the wake-up of a parent, it holds whichever path ends the job.
   - **A place is a number on the row**, not the state of the job: a failed job that keeps its place holds a positive one,
     and one that gave it up the negative, so an operator's view can tell which failed job stands in the way.
   - **Above read committed a transaction works on an older view**, so an enqueue can block behind a job that has ended, and
     an end can miss a job enqueued meanwhile. The place is still right, only nobody frees the job. The worker does: at
     once after such a commit on its own node, and every 15 seconds for the rest.

9. **Events go onto jobs as ADR-0232 decided**, one row per consumer with its own copy of the payload and an optional
   role. The queue `events` has neither keys nor a limit across nodes, so its deliveries use the shared claim, and they
   no longer compete with keyed jobs except while an exclusive claim runs.

10. **No public queue API.** `IJobs` is the queue for an instruction and `IIntegrationEventBus` for a fact. What an
    application might want a raw queue for is in the table below; none of it needs a third concept today. The leased work
    package stays as it is: it claims an application's own rows, which no queue of the framework replaces.

11. **A store per tenant and SQLite.** The lock, the worker's row and the memory of point 6 are per store, as today.
    SQLite has one writer, so its claim stays as it is and gains nothing; keys, limits and later order hold there as well.

### What RabbitMQ has, and what it is here

| RabbitMQ | Elarion |
|---|---|
| Queue, competing consumers | a queue of jobs, the nodes' workers |
| Publisher confirm | the caller's commit; the job exists exactly when its data does |
| Prefetch | `MaxConcurrentJobs`, and `PerNode` per queue |
| Acknowledge | the end of the job, in the handler's own transaction |
| Reject and requeue, dead letter exchange | retry with a delay; a failed job, kept 90 days, found and retried by id |
| Delayed message, priority | `Delay` and `DueAt`; priority and weight of a queue |
| Fan-out exchange with bindings | an integration event with its consumers, one job each |
| Topic patterns | none: the type of the event is the topic, and the compiler checks it |
| Single active consumer | `[JobKey]`; in order, point 8 |
| Expiry of a message | none; a handler checks whether its work still matters |
| Consumers in other languages or other databases | none. This is where an application takes a broker, behind the bus |

What a job does not give is one handler run for many messages at once, for example 500 index updates in one transaction.
If an application needs that, it is a job whose command names the work and whose handler reads the application's own
rows. A raw queue would not make it shorter.

## Evidence

The prototype ran on 2026-12-23 against PostgreSQL 17.12 in a container (7 CPUs, 8 GiB, `fsync`, `full_page_writes` and
`synchronous_commit` on) on an Apple M4 Pro with 14 cores, with the nodes in one .NET 11 process on the same machine, ten
places per node and a transactional consumer. The nodes and the database share the machine's CPU, so the rates at ten
nodes say more about each other than about a server. The prototype sends the statements only: no dependency injection,
no pipeline, no JSON. Other work ran on the machine at times; a run counted only when the machine was mostly idle and a
commit took at most 1.5 ms before and after it. Each cell is the lowest and the highest of three counted runs.

**Messages finished per second**, 5,000 messages at one node, 10,000 at three and 20,000 at ten:

| | 1 node | 3 nodes | 10 nodes | 1 node, 5 ms | 3 nodes, 5 ms | 10 nodes, 5 ms |
|---|---|---|---|---|---|---|
| Job table, today's statements | 2,016–2,999 | 4,054–4,287 | 2,680–3,099 | 913–1,130 | 2,503–2,820 | 1,237–3,199 |
| Job table, exclusive lock, one round trip | 3,533–3,646 | 4,356–4,714 | 3,512–4,357 | 1,197–1,361 | 2,196–3,006 | 4,363–4,508 |
| **Job table, shared lock, one round trip** | 3,510–4,177 | 5,457–5,604 | 7,919–8,207 | 980–1,059 | 2,741–2,887 | 5,892–6,739 |
| Lean table, row deleted at the end | 4,228–4,437 | 5,718–6,302 | 8,104–8,889 | 945–1,032 | 2,849–3,002 | 6,176–6,446 |
| Lean table, row moved to a history | 3,982–4,396 | 6,037–6,169 | 6,098–8,960 | 770–1,025 | 2,937–3,095 | 6,158–6,813 |

The last three rows claim only when half the room is free. Without that rule the shared lock on the job table ran 6,148
to 7,566 a second at ten nodes in a second series, and 6,368 to 7,240 with it. The lock gives the gain, not the table: the
lean table is at most a fifth faster at one node and up to a tenth at ten. The median claim at ten nodes took 30 to 35 ms
with today's statements, 11 to 12 ms in one round trip and 4.4 ms with the shared lock.

**The shipped job store and outbox** on the same machine and day, by the load mode of the benchmarks (10,000 messages;
the outbox with 5 ms of work 1,000 per node). Two counted runs where a range is given, one where not, since the machine
did not stay quiet for more:

| | 1 node | 3 nodes | 10 nodes | 1 node, 5 ms | 3 nodes, 5 ms | 10 nodes, 5 ms |
|---|---|---|---|---|---|---|
| Job, transactional | 2,424–2,497 | 3,527–3,900 | 1,523–2,934 | 877–984 | 2,629 | 3,109 |
| Outbox, one consumer, can run twice | 2,673–2,842 | 5,673–6,066 | 10,806–11,271 | 120 | 371 | 1,467 |
| Outbox with inbox, takes effect once | 669 | 1,382–1,512 | 2,384–2,553 | 90 | 349 | 1,289 |

A job and an outbox message with the inbox promise the same. Today's jobs are ahead there in every column but one: at ten
nodes with no work the claim holds them back, and the ranges overlap. The plain outbox is much faster at ten nodes when
a consumer does nothing, because it claims a hundred messages at a time and gives a weaker promise; as soon as the
consumer works 5 ms, it is behind at every number of nodes, because a worker runs its messages one after the other.

**A long backlog.** The read a poll makes first (`JobStoreWorker.HasWorkAsync`) costs PostgreSQL's planner about 8 units
per waiting job, so from about 12,000 waiting jobs it passes `jit_above_cost` and is compiled anew at each poll. With
1,000,000 waiting it took 100 to 130 ms, nearly all of it compiling, against 0.2 ms with `jit` off. The earlier figures
used 10,000 jobs and could not show it. The shipped worker at ten nodes:

| Jobs waiting at the start | As shipped | With `jit` off |
|---|---|---|
| 10,000 | 2,895/s (one run) | |
| 40,000 | 1,001, 1,266 and 1,266/s | 2,391 and 3,275/s |

In the prototype, 1,000,000 waiting jobs left today's statements at 141 to 187 a second, the shared claim at 6,729 to
7,278 and the lean table at 7,095 to 8,260 (two runs each). The figures of today's statements at ten nodes in the first
table start with 20,000 jobs and so contain some of this cost. 1,000,000 ended jobs in the table changed nothing: 6,879 to
7,601.

**Keys, limits and order**, on the lean table at ten nodes with handlers that do nothing, three runs each. No run started
a key twice at once, passed its limit or broke the order:

| | per second |
|---|---|
| Limit across nodes, exclusive lock of the queue | 2,588–3,059 |
| 1,000 keys, exclusive lock of the queue | 3,194–4,660 |
| 1,000 keys, no lock, unique index as the judge | 5,491–7,698 |
| 1,000 keys in order, by looking for an earlier job | 6,391–8,327 |
| 1,000 keys in order, blocked jobs freed at the end | 6,842–8,360 |

With 100,000 jobs waiting under one key, looking for an earlier job took 1,064 ms and 401,776 pages for one claim; with
blocked jobs the claim took 0.024 ms and freeing the next one 0.026 ms. Today's claim skips 99,999 jobs of a running key
in 13.8 ms.

**Order of commits.** 16 producers wrote 4,000 messages for 8 keys and waited up to 3 ms before their commit. Without a
lock at the enqueue 4 and 3 messages had a lower number than one of their key that was already committed; with the lock
none, at about half the rate or less (1,593 and 1,584 a second against 4,554 and 3,163), because producers of a key then wait
for each other.

**An open transaction.** With one open transaction in the database, a claim on the job table took 0.34 ms on average
after 10,000 finished jobs and 0.97 ms after 20,000, against 0.16 ms without. The memory of point 6 kept it at 0.10 to
0.13 ms (measured on the lean table).

**Log written per event**, 180 bytes of payload, from the enqueue to the purge:

| | 1 consumer | 3 consumers |
|---|---|---|
| Job table | 1,590 bytes | 4,677 bytes |
| Lean table, row deleted | 1,127 bytes | 3,297 bytes |
| Lean table, row moved to a history | 1,685 bytes | 4,973 bytes |
| Lean table, payload stored once | 1,360 bytes | 3,237 bytes |

**The real worker with steps 2 and 3**, by the load mode, former and new code in turns on the same machine, three quiet
runs each, on 2026-12-23 after step 1 ([plan 0068](../../specs/0068-durable-jobs.plan.md), "With claims that share the
lock"):

| Transactional job | Former claim | New claim |
|---|---|---|
| 1 node, no work | 2,435–2,662 | 2,705–2,901 |
| 10 nodes, no work | 3,643–3,741 | 5,444–5,609 |
| 10 nodes, 5 ms | 2,857–3,538 | 4,375–4,546 |
| 10 nodes, no work, beside an open transaction | 2,777–2,893 | 4,373–4,523 |
| the same without the memory of point 6 | | 3,859–3,882 |

The gain at ten nodes is 1.5 times, not the prototype's two and a half. The lock is no longer what limits: a former claim
waited 34 ms for it, and with the new one hardly a session waits for it. Sessions now wait for the log to be written
at the commit of each job's own transaction.

**The real worker with steps 4 to 7**, by the load mode on the same machine and database, 10,000 messages per run, on
2026-12-23. The events have one transactional consumer and 20 places per node, two runs; the ordered jobs are
transactional over 100 keys, one run:

| Per second | 1 node | 10 nodes |
|---|---|---|
| Event as a job, takes effect once | 3,628–3,675 | 6,541–6,691 |
| Outbox with inbox, takes effect once | 700–723 | 1,939–2,261 |
| Outbox, can run twice | 2,753–2,854 | 9,764–10,549 |
| Job in order, 100 keys | 2,424 | 3,398 |
| The same job without a key | 2,751 | 5,554 |

With the ten places a node has by default, one run of 5,000 gave 2,667 events a second at one node and 5,086 at ten. An
event started 3 ms after its commit in the median and an outbox message 530 ms. No ordered job started before the one
before it had ended, and an enqueue with an order was as fast as one without (about 8,900 a second).

**Not measured:** nodes on machines of their own, a managed database with a slower commit, and large payloads.

## Migration

Each step ships on its own and is useful without the next:

1. **The poll's read stays cheap with a long backlog.** A fix of today's code that needs none of the decisions above: the
   read is written so that PostgreSQL neither compiles it nor scans the table, for example by asking for the oldest due
   job in the order of the index, or it runs with `jit` off. Bar: 40,000 waiting jobs drain at the rate of 10,000.
2. **The shared lock**, for queues without keys and limits, with the condition on the key, and **the claim in one round
   trip** (points 3 and 4). Bar: at ten nodes with handlers that do nothing, at least twice the rate of today in the load
   mode, and no lower rate at one node. *Built; the first half of the bar is missed:* 1.5 times the rate at ten nodes,
   about a tenth more at one.
3. **The memory of the last claim** (point 6). Bar: the load mode keeps its rate beside an open transaction. *Built; the
   bar is missed:* the rate falls by a fifth, as the former claim's did, and would fall by three tenths without the
   memory.
4. **A role on a job** (ADR-0232, point 7), which the alarms of actors with a home need as well. *Built.*
5. **Deliveries as jobs**: the generator emits a job per consumer, the bus on the job store writes them, and the
   queue `events` gets room of its own. *Built.* This record first planned to keep the outbox's worker for one release so
   that it drains what waits. That was dropped: steps 5 and 6 ship together, and the old build drains its own table
   before the upgrade (ADR-0232, open question 4).
6. **The outbox package goes**, with its table, options and pages. *Built.*
7. **Strict order per key.** *Built*, with the steps before it, so that the whole design arrives in one release.

Step 1 was a bug fix with a test of the statement's plan. Steps 2 and 3 changed the plan of spec 0068. Steps 4 to 7 are
[spec 0104](../../specs/0104-events-roles-and-order-in-the-job-store.md) and its plan.

## Consequences

Good:

- The ceiling of one claim at a time goes for every queue that needs no check across nodes. Such queues now gain with
  each node.
- Nothing an application sees changes with steps 1 to 3: no table, no option, no API.
- One mechanism is left when ADR-0232 is built. Its retries, history, metrics and operations serve events as well.
- The hardest rules, exclusion and limits across nodes, stay under one lock and stay exact.

Bad:

- **The claim has two modes.** A test has to run each pair of them side by side, and the choice of the mode is a rule a
  reader must know. A wrong choice would break a limit across nodes silently; for a key the unique index over running
  keys is the second line.
- **Jobs with keys keep the ceiling of one claim at a time**, and their claims stop the others while they run. In a queue
  that mixes both, a claim is exclusive whenever a job with a key is due first. An application that needs many starts per
  second gives its keyed jobs a queue of their own, which helps the memory of point 6 as well.
- A shared claim passes over a due job with a key for the jobs behind it, so such a job can start one claim later than its
  due time says.
- The database does more work at once. At ten nodes the limit is then its commits, not its lock.
- A job that commits more than a claim's distance late, with an older due time, starts up to a second later than today
  (point 6).
- Each consumer of an event keeps its own copy of the payload, and a claim and an end write the row again, copy included.
- The job's row stays wide, with members that a delivery never uses.

## Rejected alternatives

- **A queue core below jobs**, the direction this record was asked to test. It would pay off with a second user that needs
  the claim and none of the rest. Events are not that user. It gains little speed, and costs a migration of every job, a
  union of two tables in every operator's view and a second place for the rules of point 2.
- **A lean table of unfinished work with ended jobs moved to a history.** It is the good part of the core and could be had
  without one. The move costs more log than marking the row, and the rate gained does not pay for finding a job in two
  tables.
- **Only make the exclusive claim shorter**, by a batch under the lock as it is. It helps, and point 4 takes it, but it
  leaves the ceiling: more nodes still add nothing.
- **A lock per queue instead of one with two modes.** Keys hold across queues, and a sweep, a pause and a schedule would
  have to take the lock of every queue.
- **No lock at all for plain queues.** Slightly simpler, but a pause would not be exact any more and a sweep would run
  beside claims, for no gain that could be measured: a shared lock costs one entry in the lock table.
- **Keys without the exclusive lock**, with the unique index as the only judge and a retry of the claim when it refuses.
  It ran 5,491 to 7,698 jobs a second over 1,000 keys, against 3,194 to 4,660 with a lock per queue, and never ran a key
  twice at once. But without the lock the claim has to leave out every job that has an earlier one of its key due, or two
  jobs of one key in a claim make the index refuse the whole claim. That is the search of the next point, with the same
  cost when many jobs wait under one key. It is the first thing to look at again if keyed jobs need the rate.
- **Strict order by looking for an earlier job in the claim.** It needs no blocked state and is correct, but with
  100,000 jobs waiting under one key a claim read 400,000 pages and took a second.
- **Strict order by the oldest open transaction**, delivering only what is older than every transaction in progress. It
  needs no lock at the enqueue. But a transactional job holds its transaction as long as it runs, so one long job would
  stop every ordered queue of the database.
- **Claim only when half the room is free**, so that claims take more jobs each. It gained 10 to 20 % at one node with
  handlers that do nothing and nothing elsewhere. More room for a queue does the same and is a setting that exists: a
  claim that could take ten jobs more than were running reached 9,516 to 10,137 a second at ten nodes.
- **A log with a cursor per consumer**, as PgQue and DataHub's pgQueue are
  ([note](../research/2026-12-23-queues-inside-postgresql.md)). It has no dead rows and stores the payload once. But
  workers do not compete for single messages, one message that fails or waits needs a second mechanism, and a light queue
  waits for the next tick. It is the right shape for a stream of facts at a rate this framework is not built for.
- **pgmq.** The closest to the model: a visibility timeout per message, delete or archive, one copy per subscribed queue.
  It has no fence, so a consumer whose time ran out can still delete the message; attempts, dead letters, keys, limits,
  tenants and wake-up would have to be built beside it, and its tables are its own. Elarion's store has all of that.
- **A claim committed without waiting for the disk** (`synchronous_commit` off for the claim alone). It ran 7,701 to
  8,313 jobs a second at ten nodes, where the same claim that waits ran 8,104 to 8,889 in the other series: no gain.
  After a crash of the database a job whose claim was lost could start twice, which `OnInterrupted.Fail` promises not to
  do.
- **The payload of an event stored once.** At 180 bytes and three consumers it saves nothing worth a second table. With
  large payloads it would; an event of that size belongs in blob storage with a reference in the event.
- **Rename jobs to `MessageQueue`**, so that the name says what the building block is. An application enqueues a command
  that runs later, with retries, a history and an operator's view, and "job" says that. `MessageQueue` promises to send,
  receive and acknowledge raw messages, and topics, which point 10 does not offer. What is unclear is the role of the
  block, and that is a matter of words: the pages say "durable jobs: Elarion's task queue on PostgreSQL; integration
  events are delivered through it" (open question 4).
- **Keep ADR-0232 with the claim as it is.** Its bar is met, and this is a real option: 2,700 starts per second serve the
  tier. It is rejected because all of an application's jobs and deliveries share that number, a backlog after an outage
  drains no faster with more nodes, and removing it needs no new table, option or API.

- **Strict order by statements in the worker**, each path that ends a job freeing the next one. It keeps the rule in C#,
  but every statement that ends a job would have to carry it, and the next one written would forget it.

## Terms

New in the glossary with this record: **shared claim** and **exclusive claim** for the two modes; **blocked job** for
a job that waits behind another one of its key under strict order. The glossary tells readers to avoid *message queue* for
a queue, and that stays.

## Open questions

1. Does the real worker reach the prototype's rates? No, answered on 2026-12-23: 5,444 to 5,609 jobs a second at ten
   nodes against 7,919 to 8,207. What is left is the commit of each job, not the claim.
2. The default room of the queue `events` and the other open questions of ADR-0232 are answered there.
3. Should a blocked job behind one that failed for good stay blocked by default? Yes, as point 8 says; a key that wants the
   other declares `ContinueAfterFailure`. The first application that uses the option should confirm it.
4. Do the names stay? Yes, answered with the acceptance on 2026-12-23. This record keeps `Elarion.Jobs`, `IJobs` and *job*, and changes how the pages describe them. If a
   rename is wanted after all, it belongs before 1.0 and before step 5, which gives the store its second user.

## References

- [Queues inside PostgreSQL](../research/2026-12-23-queues-inside-postgresql.md), and the notes of 2026-12-16 on
  [River](../research/2026-12-16-river-durable-work.md), [Oban](../research/2026-12-16-oban-durable-work.md) and
  [DBOS](../research/2026-12-16-dbos-durable-work.md). DBOS takes a lock per queue only when a limit is shared, and
  claims with `SKIP LOCKED` otherwise; River and Oban claim without a lock.
- [Plan 0068](../../specs/0068-durable-jobs.plan.md), "Load, measured".
- [Issue 320](https://github.com/swimmesberger/Elarion/issues/320).
