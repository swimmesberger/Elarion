---
type: Plan
title: "Plan 0142: Queue messages that expire, and consumers outside the application"
description: "Three columns on the messages, statements that take by queue or key without a worker, an upkeep that never waits for a key, and device commands as a record beside a message of the same id."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T23:55:00Z }
status: stable
---
# Plan 0142: Queue messages that expire, and consumers outside the application

Builds [spec 0142](0142-queue-consumers-outside-the-application.md) on
[ADR-0291](../docs/decisions/0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md), in two pull requests: the
queue (FR-001 to FR-022), then the device commands (FR-023 to FR-026) on top of it.

## What was tried first

On PostgreSQL 18 with its default settings, with the queue's own tables and triggers, 5,000 keys of 20 messages in order each and 100,000
messages of another queue:

- **Taking the first message of a key** reads `ix_…_key` and the few messages of the key: 0.07 ms. No new index is needed for it.
- **Expiring many messages in one `DELETE` deadlocks.** Its trigger takes the lock of each message's key, while a transaction that sends
  to two keys holds one of them and waits for the other. Four clients that expire beside twelve that send had 13 deadlocks in ten seconds,
  sends fell from 3,250 to 490 per second, and 12,000 expired messages were left over. With `pg_try_advisory_xact_lock` on the key before
  the `DELETE`, passing over the keys that are busy, there was no deadlock and nothing left over. That is FR-007 and SC-004, and the test
  has to run both sides at once.
- **One transaction can send in order to 10,000 keys, not to 20,000.** Each key is an advisory lock until the commit, and PostgreSQL then
  answers `out of shared memory`. Device commands had no such limit. FR-026 names 5,000, which leaves room for others.

## The queue

- **Schema.** `expires_on_utc`, `taken_by` and `taken_until` on the messages, a partial index on `expires_on_utc` for what waits or is
  blocked, and one on `taken_until` for what is taken. The stream `Elarion.Queues` was never released, but databases of `main` exist, so
  this is version 2. "Held" already means the queue that waits (`held_until`), so a message is **taken**.
- **A taken message is `running` with `taken_by` and without `worker_id`.** Then the order, the exclusive keys, the counts, `CancelAsync`
  and `RemoveAllAsync` see it as running without a change. Every statement of the worker names its `worker_id`, so none touches it.
- **`QueueHandlerDescriptor.Outside`** instead of `OpenAsync` and `DispatchAsync`. `QueueCatalog` knows such a consumer for its ends, its
  attempts and its aliases, and leaves its names and queue out of what the worker claims. A queue shared by a handler and an
  outside consumer is refused at the start.
- **`IQueueStore`** gets `TakeAsync`, `ExtendAsync`, `EndTakenAsync` (done, or an `AppError`), `ListTakenAsync`, and `PeekAsync(name,
  keys)`, which answers the first message of each of many keys with its state, for a layer that looks after many consumers.
  `IOutsideConsumer<T>` is the typed side, as `IQueue<T>` is of the sends. The rules for a failure move out of
  `QueueStoreWorker.FailInAsync` into one place both use.
- **Take.** What is over for the key, or for the first messages of the queue, is ended first, in the same call; then the claim, with `FOR
  UPDATE SKIP LOCKED`, on the scope's session. For one key in order the claim comes first: if it finds the first message, nothing before
  it is over. A take of any key leaves lost messages with `OneWaiting` to the upkeep, because one that waits again may have to wait for a
  send at the unique index, and that send for a row the take has locked. Exclusive keys without an order go the way of `TakeByKeyAsync`.
  In a transaction above read committed the next message may stay blocked, as today; `QueueCommitted.OrderMissed` tells the worker.
- **Cancel.** `CancelAsync` takes the lock of the key before the row, in the order of a transaction that sends to the key and then cancels
  a message of it, as `Replace` of a device command does. The other order deadlocked.
- **Tenant.** `StoredMessage.TenantId`, for a layer that sends in the system scope what a tenant's consumer takes.
- **Expiry in the claim.** `DueAsync`, `ClaimAsync` and `FirstDueAsync` get `(expires_on_utc IS NULL OR expires_on_utc > now)`. Check the
  plans of the claim with the queue benchmark before and after; it must not get slower for queues without an expiry.
- **Upkeep.** Beside the takeover of lost workers, every ten seconds and in each store: expired messages and taken ones whose time is
  over, 200 at a time, by key with the try-lock, in a transaction of its own, until none is left or the round's time is up. On SQLite
  there is one writer and no lock.
- **Dead consumer.** The path that sends `DeadMessage<T>` also takes `Expired`, with `queue.expired`.
- **Generator.** `Expires` in `[Queue]`, `[ConsumedOutside]`, the registration without a handler, `ELQUE006`. The start check that a host
  with consumers has queues covers it.

## Device commands

- **`Elarion.Devices` references `Elarion.Queues`,** as `Elarion.Jobs` does, and calls `AddElarionQueues()`, which a second call leaves
  alone.
- **The pattern of jobs:** `elarion_device_commands` stays as the record, and a message with the same id carries it. The descriptor has
  `KeepDead = false`, `RunsAgainWhenLost = false` and one attempt. `EndedAsync` writes the record's end, publishes `DeviceCommandEnded`
  and wakes the link: `Expired` and `WorkerLost` are `Expired`, `Cancelled` is `Cancelled`, `Done` and `Dead` are what the device
  reported.
- **Sending** inserts the record, unless 100 are open, and enqueues the message: `Key = "device:" + id`, in order, `ExpiresAt` one second
  before the command's, because a command is not sent in its last second. `Replace` cancels the waiting ones of the name with
  `CancelWaitingAsync`.
- **What is next** (`TakeOpenAsync` of the store): one read of the versions and of the open command that is sent or the oldest. If none is
  open, that is all, and an idle device costs one statement. If one is sent already, that is the answer. Otherwise a take, and when it
  gives nothing, what the device has taken already, so a command that another request takes in between is not missed. The read says how
  long the command is taken for, which saves a second statement. Requests of one device take turns by an advisory lock, because a take
  passes over a key that is in use instead of waiting. A new one is `Sent`, taken until its expiry and the grace; `running` extends to
  `RunsFor` and the grace; the outcome ends it. The device is `takenBy`.
- **What goes:** the unique index on the one that is sent, the index on `expires_at`, `EndOverdueAsync`, `MarkSentAsync`, the ordering in
  `FindOpenAsync` and in the peek of `DeviceLinks`, which asks `PeekAsync`. The read of what is wanted of a configuration stays a
  statement of its own. What ended is still purged here.
- **Migration.** Version 2 of `Elarion.Devices.Work` drops the indexes. Commands that are open at that moment have no message; the
  migration ends them as `Cancelled` with a reason in `error`. Device commands were never released, so this meets only databases of
  `main`; the changelog says it.
- **The message first, then the record**, in every path, so that a report and the queue's upkeep lock in the same order.
- **A report of a command that is not `Sent` here** counts: the answer reached the device, and what noted it was rolled back. The command
  is taken for the device then, or taken out of the queue with the outcome.
- **A command sent above read committed** is blocked until the queue's worker finds that it is the first. Nothing tells the link of
  that, so a link that finds only a blocked command looks again after a second.
- **In memory** `InMemoryDeviceOpenWorkStore` stays, without a queue: it ends what is overdue at each call. The contract tests run against
  both.

The implementation of [spec 0141](0141-open-connections-end-with-the-sign-in.md) changes `DeviceConnectionGuard`, `DeviceChangeNotice` and
their registration at the same time. This plan touches neither class; both change `DevicesPostgreSqlServiceCollectionExtensions`, at
different lines.

## Tests

| Seam | What it shows |
| --- | --- |
| Queue contract on PostgreSQL and SQLite, with the test's clock | FR-001 to FR-006, FR-010 to FR-019 |
| Four upkeeps beside twelve senders to overlapping keys, on PostgreSQL | FR-007, SC-004 |
| Two takers at once; a late report after another took over; a report in a rolled-back unit of work | FR-011, FR-014, FR-015 |
| A layer of the test on `IQueueStore` | FR-021 |
| Generator snapshots and `ELQUE006` | FR-008 |
| `Elarion.AotHost`: take and complete over HTTP | FR-022 |
| `DeviceOpenWorkContractTests`, `DeviceProtocolTests`, `DeviceClientTests`, `DevicesModuleTests`, expectations unchanged | FR-023, FR-024, SC-001 |
| Two units of work that send to one device; one that sends to 5,000 | FR-026 |
| `DeviceLinkLoadRunner` before and after, and the queue benchmark | SC-003 |

**SC-003, measured on 2026-12-29** on one Apple M4 Pro, three runs of each: before this spec 5,000 commands were sent in 1.3 s, and half
arrived within 0.22 s, the last within 0.38 s. With it sending takes 2.6 to 3.3 s, and half arrive within 0.15 s, the last within 0.28 s.
Until then the criterion asked for 1.3 s, which this design does not reach. A send makes four round trips to the database instead of two,
because the record and the message are two statements in one transaction; the statements themselves are a small part of the time. One
statement for both would have to write the table of the queue from another package. The criterion now names how many are sent at a time.

## Documentation

Queues (expiry, a consumer outside with the print server as the example, the layer section), devices (limits and pause of the queue, the
measured numbers), diagnostics, configuration, packages, architecture, `CHANGELOG.md`, the `elarion` skill.
