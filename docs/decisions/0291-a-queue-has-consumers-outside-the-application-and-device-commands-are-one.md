---
type: Architecture Decision Record
title: "ADR-0291: A queue has consumers outside the application, and device commands are one"
description: "A message can expire, and a consumer outside the application takes it for a time, extends it and reports its end, in the caller's transaction. Device commands become messages beside a record, as jobs are, instead of a second queue in the device package."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T23:55:00Z }
status: stable
---
# ADR-0291: A queue has consumers outside the application, and device commands are one

- Status: Accepted
- Date: 2026-12-27
- Related: [spec 0142](../../specs/0142-queue-consumers-outside-the-application.md),
  [ADR-0282](0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md) (client calls)
- Amended by: [ADR-0293](0293-client-commands-are-a-block-and-devices-keep-what-speaks-of-a-device.md): the record of a command is kept by the
  block of client commands
- Amends: [ADR-0280](0280-a-device-is-told-by-rows-over-one-address.md): commands stand on the queue, and its rejection of jobs no longer
  speaks against that. And [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md): a message can
  expire, and its consumer can be outside the application

## Context

ADR-0280 gave device commands a table of their own and rejected jobs for them: a job is claimed by whichever worker is free, and every
rule of that claim would have had to be switched off. At that time the queue was inside the job store. ADR-0275 took it out and made it a
primitive that layers build on. Since then two parts of Elarion keep an order per key, let one message of a key run at a time, replace the
waiting one, find what was lost and tell somebody about the end. The rule "one building block per behavior" asks why.

Compared by what they do, two things are missing in the queue. A message waits for ever, while a command must not open a valve tomorrow.
And a message is claimed by a worker of the application, which proves with its lease that it is alive, while a command goes to a device
that is off most of the time. Neither is about devices: a print server, an agent at the edge and a build machine need the same.

## Decision

1. **A message can say until when it may begin.** Its expiry ends it if no attempt began. It is an outcome of its own, `Expired`, and not
   a dead message: there is nothing to send again.
2. **A consumer can be outside.** It takes messages for a time, extends that, and reports the end. All of these are calls in the
   application's transaction, made by an operation of the application on the consumer's behalf. The queue has no endpoint and
   authenticates nobody.
3. **The time replaces the lease.** A worker's lease is per process and renewed by it. A consumer outside is not watched, so each message
   has its own time. When it is over, the rules for a worker that died apply.
4. **Who took a message is a name the application gives**, from the identity of its caller. Every report names it, and one that does not
   hold the message changes nothing. There is no token per take: the same consumer that took a message again may report what it did the
   first time, since the id is the same.
5. **One kind of consumer per message type**, said on the type. A message is never open to handlers and to outside at once.
6. **Device commands are the first layer on it**: a record of the device package and a message with the same id, as a job is. The
   interface, the states and the device protocol do not change. ADR-0280's one at a time, two expiries and doorbell stay; the queue keeps
   the first two now.
7. **Upkeep never waits for a key.** It passes over a key that somebody is using and comes back. Ending many keys in one statement that
   waits deadlocks with transactions that send to several keys; that was measured, see the plan.

## Closest existing blocks

- **The queue** does everything but the two missing things. They are added to it; no new block is made.
- **Jobs** are a message with a record, and commands become the same. A command is still no job: it has no schedule, progress or handler,
  and operators see it at its device.
- **Client calls** ask somebody who is connected now and keep nothing. An outside consumer may be away.
- **Role leases** keep work for one process of the application. A consumer outside is none, and has no connection to the database.
- **Journals** are read by anybody and nothing is taken out. Here one consumer gets a message, and its report ends it.

## Consequences

- An application gives work to a machine elsewhere with a message type and two operations.
- `Elarion.Devices` depends on `Elarion.Queues`, and its commands appear in the list of queues, where an operator can pause all of them.
- **Two transactions that send to the same device wait for each other**, and two that send to the same devices in a different order can
  deadlock, of which one then fails and has to be repeated. Before, neither happened. In return the order is the order of the commits on
  every node, which the old table only had almost.
- **A report that ends a command waits for an open transaction that sends to the same device**, and a transaction that sends and then
  changes the device's row can deadlock with it. Applications send last.
- **Overdue commands end with the queue's upkeep.** Before, each node that held links ended them; now a node has to run the worker.
- **One transaction can reach about 10,000 devices** on PostgreSQL's default settings, because each key is a lock until the commit. An
  application with more sends in parts.
- A command costs one row more while it is open, and a send two round trips more when it commits on its own: 5,000 sends, 16 at a time,
  take 2.8 s instead of 1.3 s on the machine of the measurements.
- Whoever reports late, after another consumer took the message, did the work for nothing. Longer times or extensions avoid that.
- Commands that are open in a database of `main` when it is migrated end as cancelled.

## Alternatives considered

- **Leaving commands as they are.** They work. But the next consumer of this kind would copy the table a third time, and each fix of an
  order or an expiry would be made twice.
- **Only device commands on the queue, with an interface for layers.** Less surface. The typed side is small, and without it an
  application would build its remote worker on `IQueueStore`, which is not meant for it, or on a table.
- **A command as a job.** Still wrong for the reasons of ADR-0280: no worker of the application does the work.
- **A handler that waits for the device.** A normal consumer that sends the command and waits for the outcome. It holds a place of the
  worker for as long as a device is off, and a restart cuts it off.
- **A handler that postpones the message while the device is away.** No new part, but it asks for every device again and again, and the
  expiry and the report from outside are still missing.
- **An endpoint of the queue for workers**, with a protocol and a client. Who may take what and how a result looks belong to the
  application, and there is no second user yet to learn from.
- **A table of devices' commands without an order lock**, to keep sends to one device independent. Then a command that commits late is
  sent after a later one.
