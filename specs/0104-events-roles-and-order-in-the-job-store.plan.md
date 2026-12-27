---
type: Plan
title: "Plan 0104: events, roles and order in the job store"
description: "How spec 0104 is built: a role column the claim compares with the held leases, a job descriptor per integration consumer with the event in an envelope and the completion stage in the consumer's pipeline, places of its own for the queue events, the removal of Elarion.Messaging.Outbox, and a place in the order of a key that a trigger gives up and hands on."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T08:00:00Z }
status: stable
---
# Plan 0104: events, roles and order in the job store

How [spec 0104](0104-events-roles-and-order-in-the-job-store.md) is built, on
[ADR-0232](../docs/decisions/0232-an-integration-event-is-delivered-as-one-job-per-consumer.md) and points 8 to 11 of
[ADR-0260](../docs/decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md).

## The table

Version 9 of the stream `Elarion.Jobs` (7 of `Elarion.Jobs.Catalog`) adds `role varchar(200)`. Version 10 (8) adds the
order: `order_no bigint`, the job's place among the jobs of its key (null: no order; 0: the row asks for a place; above
0: it holds that place; below 0: it gave that place up); `order_continues boolean`, whether a final failure gives the
place up; `blocked_due_on_utc`, the due time of a blocked job, whose `due_on_utc` is the store's "not due" (year 9999).
All nullable or with a constant default, so an old node's insert still works. A sequence for `order_no`, a unique partial
index on `(job_key, order_no) WHERE order_no > 0`, and the triggers.

## Roles (FR-010 to FR-014)

- `JobOptions.Role`, `JobInfo.Role`. The worker takes `IRoleLeaseRegistry?` and hands the held roles to the poll read and
  the claim, whose condition is `role IS NULL OR role IN (held)`.
- Right before the dispatch the worker asks the lease again; when it is gone, the job waits again through the end
  statement, due now, with its failures as they were.
- The hint after a commit goes to the other nodes when this one does not hold the job's role.

## Events (FR-001 to FR-008)

- `ConsumeEventAttribute.Name` and `Aliases`; `EventSubscriptionDescriptor.Name` and `Aliases`. The event generator
  checks them as `[Job]`'s (ELEVT008) and warns about settings without effect (ELEVT007).
- `EventJobs` in `Elarion.Jobs` is an `IJobDescriptorSource`: a `JobDescriptor` per integration consumer, queue `events`,
  whose command is `EventDelivery` (event, message id, correlation id). `JobDescriptor.EventType` marks it, and the
  catalog does not index it by command. A consumer without a name gets `events.` and its id with the characters a name
  cannot have replaced; one longer than 128 characters is cut and ends with a hash.
- `JobRun` recognises the event inside the envelope as the dispatched request, a struct event by its type.
- The pipeline of a handler-form consumer: in a scope that runs a job, the completion stage inside the transaction stage;
  in any other, the inbox as before. The actor relay has no unit of work and gets neither, and its delivery is stored
  under the name of the actor's method. The delivery seeds the message id as the scope's idempotency key.
- `ElarionCapability.EventConsumers` replaces `Idempotency` for a consumer: provided by the job store's bus or an idempotency store.
- Places: `events` is served from places of its own (`PerNode`, 10 unless set), before the turns of the other queues.
  Its runs do not count against `MaxConcurrentJobs`. `AcrossNodes` holds as for any queue; a priority or a weight orders
  nothing.
- The bus yields to one the host registered; the in-memory registration replaces what a package registered.

## The outbox goes (FR-009)

`Elarion.Messaging.Outbox`, `EventTelemetry.RecordDelivery` with its two instruments, and the outbox's sections of the
pages. No worker drains the old table: the changelog says how to let the old build drain it.

## Order (FR-020 to FR-028)

- `JobKeyAttribute.InOrder` and `ContinueAfterFailure`; `JobDescriptor.InOrder` and `ContinueAfterFailure`; ELJOB006 for
  the combinations that cannot work.
- The insert asks for a place with `order_no = 0`. A trigger takes `pg_advisory_xact_lock` of the key, held to the commit,
  then the next number of the sequence, and blocks the row when another job of the key holds a place. The order is that of
  the key, across the queues and the jobs that share its scope.
- A second trigger takes the same lock when a job with a place reaches a state that gives it up, turns the number
  negative, and makes the key's first job due if it is blocked. It is part of the end whichever path ends the job, as the
  wake-up of a parent is. On SQLite triggers do the same with no lock, since there is one writer.
- Under repeatable read or serializable a transaction reads an older snapshot: an enqueue may block behind a job that
  ended, an end may not see a job enqueued meanwhile (`JobOrder.MayMiss`). The commit of such a transaction then tells the
  worker of its process, which frees every blocked job without one before it, and each worker looks for such jobs every
  15 seconds (`JobTimings.OrderCheckInterval`), for a process that died in between or runs no worker.
- A cancel takes a failed or interrupted job with a place; a retry of one without a place asks for a new one.
- `JobInfo.Blocked` and `JobInfo.HoldsKey` carry both to the operations and the page, whose badge says "Blocked".

## Tests

Named after the scenarios: `Jobs/JobRoleTests`, `Jobs/JobOrderTests` (PostgreSQL and SQLite), `Jobs/EventDeliveryTests`,
generator tests for the pipeline and the diagnostics, `JobsLoadRunner` for SC-001 and SC-002.

## Measured

SC-001 and SC-002 are met; the figures and their conditions are in
[ADR-0260](../docs/decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md#evidence)
("The real worker with steps 4 to 7"). SC-003 is met: the samples changed their project references and registration, no
publisher and no consumer. The runs, with `jobs-load` of the benchmarks:

- Events: `--nodes 1,10 --work 0 --count 10000`, two runs, 20 places for events per node; against the outbox before it was
  removed.
- Order: `--arms Ordered,Transactional --nodes 1,10 --work 0 --count 10000 --keys 100`, one run. After each drain the
  runner compares the starts and ends of every key and fails when one overlaps or is out of place.
