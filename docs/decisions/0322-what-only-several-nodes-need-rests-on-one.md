---
type: Architecture Decision Record
title: "ADR-0322: What only several nodes need rests on a host of one"
description: "A worker of queues or journals that is alone on a host of one node rests: it asks PostgreSQL when something is due and when a commit of its process tells it to, and otherwise twice a minute. The last contact of a device is answered from memory and written every five minutes, and the rounds that make up for lost hints run every five minutes. Claims, leases and their checks stay, because a deployment overlaps. An idle host sends a tenth of the statements it did."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T11:00:00Z }
status: stable
---
# ADR-0322: What only several nodes need rests on a host of one

- Status: Accepted
- Date: 2026-12-29
- Related: [ADR-0300](0300-the-nodes-of-a-host-share-one-channel.md) (a host is one node until `Elarion:SeveralNodes` says that it has several; its point 11 says what never asks
  the setting), [ADR-0025](0025-distributed-scheduler-coordination.md) (one to ten nodes on one PostgreSQL),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (SQLite must not shape what PostgreSQL gets)
- Amends: [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md) (its point 4: how often a worker polls), [ADR-0270](0270-a-silent-device-is-marked-offline-once.md) (how often a contact is
  written), [spec 0120](../../specs/0120-device-registry.md) (FR-008 and FR-011)

## Context

A host with queues and a journal sends 200 statements a minute to PostgreSQL while nothing happens. Most hosts are one node, and nearly all of these statements are there for others: each
second the workers look for messages and entries that another node may have written, and every six seconds they renew a lease that others read, look for workers that died and compare who owns
which slice of a journal. Every connected device is written every 25 seconds, because another node may be asked for it.

A command of the same process already wakes the worker when it commits. So on one node a poll finds only what comes due later, and the worker can know that time.

## Decision

1. **A worker rests** when three things hold: the host is not set up for several nodes, its store is on PostgreSQL, and no other worker is registered in the store, not even one that died. Whether that is so it learns with each renewal
   of its lease, in the same statement. Until the first renewal, and as long as another worker is registered, it does what a worker of several nodes does, whatever the setting says.

2. **A worker of a queue that rests looks when there is a reason.** With each look it asks when the next message comes due: later, after a failed attempt, or at the end of a hold, of its queue or of a key ([ADR-0314](0314-a-queue-can-hold-one-key.md)). It looks at that time, when a commit of its process or the end of a run signals it, when
   the node gets a role, and after 30 seconds in any case. It still wakes every `PollingInterval`, compares two times in memory and sends nothing, so a due message starts as late as before at most.
   What is over (expired, or taken by a program that did not report) is known the same way, and is looked for every minute in any case.

3. **A worker of a journal that rests**, and the feed that serves the streams of a node, look when they are signalled and after 30 seconds in any case.

4. **The lease stays, and is renewed every 18 seconds instead of 6 while nothing runs.** Before a run has too little of it left, it is renewed as often as before. Looking for lost workers, returning messages without a run and
   comparing slices rest, because there is nobody to find. The search for old transactions and for messages without a consumer, which only warns, runs every five minutes, and so does the search for holds of keys that are over, which only deletes rows nobody reads.

5. **A commit that may have reached the database counts as one that did.** When a commit throws, nobody knows. The worker is signalled and looks. It is signalled again when an ambient `TransactionScope` ends, because the first signal comes before its commit.
   A single statement without a transaction that throws is not signalled: its caller sends again, and the look after 30 seconds finds what the database has.

6. **A limit `AcrossNodes` is counted in memory while a worker rests**, without the lock that orders the claims of several nodes. The claim itself checks that no other worker is registered and that no more messages run than the worker knows. When either is not so, it takes nothing, and
   the next claim uses the lock.

7. **The only node answers from memory when a device was last heard**, and writes it every five minutes, when it stops, and at once when others wait for it: with the first contact after a minute of silence and before the device is marked offline. A device the node has not heard
   since it started is marked five minutes later than one it has, because the process before it may know better.
   Before it marks any device it asks `pg_stat_activity` whether another process is connected, and waits the same five minutes longer when one is: that one may have heard the device and not written it yet.

8. **The rounds that make up for a lost hint run every five minutes instead of every 30 seconds**: that of the links of devices and that of clients that watch for commands. A link or client whose next command waits behind a paused queue looks every 30 seconds by itself. The
   round was the only thing that noticed when such a queue was resumed.

9. **The only node handles a schedule that is due without reading the rows once more first.** Several nodes read them, so that nine of ten see without a transaction that the time is handled.

10. **What protects stored data never asks the setting.** Claims and their fence, leases, takeover by a new process, the order per key, the numbering of a journal, the locks on workflows, schedules and objects, idempotency keys and the lock
    of the migrations are as before. A deployment that starts the new process before it stops the old one has two nodes for a moment.

With `Elarion:SeveralNodes` nothing changes. On SQLite no worker rests: another process can write to the file, and there is no server to spare. Only point 9 holds there too.

| Asks how many nodes there are | Never does |
|---|---|
| How often a worker looks, renews, and looks for others | Whether a claim is exclusive |
| How often a contact of a device is written | That a contact is written before a mark, and that a process beside this one is asked for |
| How often a round looks for lost hints | That there is a round |
| Whether a limit across nodes takes a lock | Whether the limit holds |
| Whether the schedules are read twice | Whether a time is handled once |

## Evidence

Statements in five minutes on 2026-12-29, PostgreSQL 18.7, a host of one node with the workers of queues and journals and nothing to do. `BEGIN` and `COMMIT` are not counted:

| | Before | After |
|---|---|---|
| All | 989 (198 a minute) | 87 (17 a minute) |
| Looks for messages and entries | 591 | 20 |
| Renewals | 100 | 34 |
| Looks for other workers, lost messages and slices | 198 | 10 |

The search for holds of keys, which came later, adds one.

What work costs is as before, counted over ten of each while only signals wake the workers. The seven statements that create the first part of a journal are left out:

| | Before | After |
|---|---|---|
| A command that writes a row | 1 | 1 |
| A message, from its enqueue to its end | 5 | 5 |
| An entry of a journal with two consumers, from its append to its end | 8 | 8 |

## Closest existing blocks

- **`Elarion:SeveralNodes`** is the one switch. This decision adds none.
- **`OtherNodesCheck`** (ADR-0300, point 12) finds other nodes by their connections and warns. It asks again only while it finds one, and then never, so a worker cannot rest on its answer. The registered workers are read at each renewal, and a worker that is not registered
  claims nothing.
- **The wake-up after the commit** is what a resting worker relies on. It existed; point 5 closes its gaps.

## Consequences

- An idle host sends a tenth of the statements, and a tenant store of its own too: with a hundred tenants on one node that was 330 statements a second and is 29.
- `PollingInterval` now says, on one node, how late a message that was due later may start, and no longer how often the database is asked.
- **A second process that sends without a worker, on a host without the setting, is noticed late.** An example is a web application with `RunWorker = false` beside a worker. Its messages and entries started within a second and now start within 30; its commands to devices and clients took
  up to 30 seconds and now take up to five minutes. Such a host has several nodes and needs the setting. `OtherNodesCheck` warns and names it.
- **When a second worker comes**, both notice at their next renewal, 18 seconds at most, and then work as two. What one of them sends before that and cannot start itself may wait for up to 30 seconds. During that time a limit `AcrossNodes` can be exceeded only by a claim that began
  before the second worker was registered and ends after that one counted.
- **After a crash a new process does not rest** until the lease of the old one has ended and its messages are taken over.
- A crash may lose up to five minutes of a device's last contact time. A device that went silent in those minutes is marked offline later, not wrongly. Only when the
  process that crashes runs beside another one can a device be marked that it heard shortly before; its next contact takes that back.
- Somebody who inserts a waiting message by hand waits up to 30 seconds.

## Rejected alternatives

- **No round at all on one node.** Nothing would find what a signal missed, and nobody would notice. Two statements a minute are the price of not having to be right about every signal.
- **An exact timer instead of a wake each `PollingInterval`.** It saves no statement. It needs a cancellation for each message that comes earlier, and it goes wrong when the system clock is set.
- **Letting the lease lapse while nothing runs**, and taking it with the claim. Two processes that overlap would each believe to be alone.
- **Trusting the setting alone for the workers.** During a deployment the messages of the old process that crashed would wait for a node that never looks for them.
- **An option for the 30 seconds.** Nobody can say what value they need, and `Elarion:SeveralNodes` is the answer for every host that asks.
- **A hook from the queue to its layers when a queue is resumed**, in place of the look every 30 seconds in point 8. It would tell only the layers of the process that resumed it.
- **Fewer renewals for a role lease** (`Elarion.Coordination.PostgreSql`). A role is asked for by hosts of several nodes. Its interval follows from its lease, and one statement for all roles would need one service for them: more than it saves.
- **The same on SQLite.** A statement there is a call into the process, and the workers of other processes write to the file without a word.
