---
type: Specification
title: "Spec 0104: events, roles and order in the job store"
description: "An integration event is delivered as one durable job per consumer, which takes effect once in the consumer's own transaction and fails, waits and is run again alone; a job can be bound to a role, so that only the process that holds the role runs it; the jobs of a key can run strictly in the order they were enqueued; and the transactional outbox goes."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T08:00:00Z }
status: stable
---
# Spec 0104: events, roles and order in the job store

## Intent

[Spec 0068](0068-durable-jobs.md) and the page [Durable jobs](../docs/capabilities/jobs.mdx) are the baseline for jobs,
the page [Backends and delivery](../docs/capabilities/events/backends.mdx) for integration events.
[ADR-0232](../docs/decisions/0232-an-integration-event-is-delivered-as-one-job-per-consumer.md) and
[ADR-0260](../docs/decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md) decided that Elarion keeps one durable queue, the job
store. Today there are two: an application that publishes an event and enqueues a job runs two workers with two sets of
rules, options, tables and pages, and a consumer that fails takes the consumers after it along, because an event's
consumers share one delivery. After this change every consumer of an integration event gets a durable job of its own.
Publishing and consuming look as they do today. What the outbox could do and jobs could not, bind a delivery to the
process that holds a role, any job can do. And what people ask a queue for next, the messages of one order handled one
after the other in the order they were sent, a job's key can promise.

```csharp
public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
    // …
    await integrationEvents.PublishAsync(new InvoiceCreated(invoice.Id), ct);   // one job per consumer, with the commit
    return Result.Success();
}

[ConsumeEvent(Name = "invoices.project")]
public sealed class ProjectInvoice(ISqlSession sql) : IHandler<InvoiceCreated> { … }   // runs once, in its transaction

[Job("orders.sync"), JobKey("order", nameof(Command.OrderId), InOrder = true)]
public sealed class SyncOrder : IHandler<SyncOrder.Command> { … }           // the runs of one order: in enqueue order
```

## User scenarios

### An event reaches each consumer as a job of its own (P1)

- Given an event with three consumers, when a command publishes it and commits, then three jobs wait in the queue
  `events`, one per consumer, and each consumer runs.
- Given a command that publishes an event and then fails, then no job was written.
- Given an event nobody in the application consumes, when it is published, then nothing is written.
- Given an event with two consumers of which the first fails, then the second runs and is done, and only the first
  waits for its retry.
- Given a consumer whose handler runs in a transaction, when the process dies after the consumer's commit, then the
  consumer does not run again: its writes and the end of its job were one commit.
- Given a consumer that is a method of a service, then it runs at least once, and again when the process dies before
  its end was written.
- Given two consumers in one delivery each asking for the event's context, then both see the same message id and the
  same correlation id, and a retry of either sees the same ones.
- Given a consumer that answers a failure that a retry cannot heal, then its job fails for good at once and is shown
  among the failed jobs, where an operator reads the error and runs it again.
- Given an application on SQLite, then its events are delivered the same way.

### Event deliveries and jobs do not take each other's places (P1)

- Given a node whose every place for jobs is taken by long jobs, when an event is published, then its consumers run
  without waiting for one of them to end.
- Given a thousand waiting deliveries, when a job is enqueued, then it starts in the next free place for jobs.
- Given the setting for the queue `events` says two on a node, then the node runs at most two deliveries at once.
- Given a node that runs no jobs, then it delivers no events, and what it publishes is delivered by the others.

### A consumer keeps its deliveries when it is renamed (P2)

- Given a consumer with a name, when its class is renamed or moved, then the deliveries that wait run in it.
- Given a consumer without a name whose class is renamed, when the new declaration lists the former name, then the
  deliveries that wait run in it; without it they wait, and `jobs status` names them.

### A job runs where a role is held (P1)

- Given a job enqueued for a role, when no process holds the role, then the job waits; when one takes it, then that one
  runs the job.
- Given two nodes of which one holds the role, then only that one runs the role's jobs.
- Given a job of a role that was claimed, when the process loses the role before the job starts, then the job waits
  again, and no attempt was used up.
- Given a consumer that is an actor with one home or in virtual shards, when an event is published for it, then its
  delivery runs in the process that holds the actor's role.
- Given jobs of a role nobody holds, then the jobs without a role behind them start as if those were not there.

### The jobs of a key run in the order they were enqueued (P1)

- Given a job with a key in order, when five are enqueued for one key and five for another, then the five of each key
  run one after the other in the order of their enqueues, while the two keys run side by side.
- Given two commands that enqueue for the same key at the same time, then the jobs run in the order the commands
  committed.
- Given the first job of a key failed and waits for its retry, then the jobs behind it wait too.
- Given the first job failed for good, then the jobs behind it wait until an operator runs it again or skips it.
- Given an operator cancels that failed job, then it is skipped, and the next one runs.
- Given a job whose key declares that the next one goes on after a failure, when the first failed for good, then the next
  one runs.
- Given a job in the middle is cancelled, then the others run in their order.
- Given a job waits behind another of its key, then the operator's list shows it as blocked, with the time it was
  enqueued for.
- Given a command that runs under repeatable read or serializable enqueues while the job before it ends, then the job
  is not left behind.
- Given a job that was skipped is run again, then it goes behind the jobs of its key that wait.
- Given an application on SQLite, then the order holds there too.

### An application leaves the outbox (P1)

- Given an application that referenced the outbox package, when it removes the reference and references the job store,
  then its events are delivered without a change to a publisher or a consumer.
- Given events still waited in the outbox at the upgrade, then the changelog says how to let them drain before it and
  how to remove the table after it.
- Given an application that registered the in-memory bus, then its events stay in memory.

## Requirements

### Events

[Spec 0114](0114-integration-events-on-the-journal.md) replaces FR-001 to FR-009 and FR-013: an event is kept in a journal
and delivered through a queue, no longer as jobs.

- **FR-001**: Publishing an integration event MUST write one job per consumer of the event in the caller's unit of work,
  and nothing when the event has no consumer.
- **FR-002**: The delivery of an event to a consumer MUST follow the rules of jobs for its attempts, its end, its
  retention, its takeover and its operation, alone, whatever the event's other deliveries do.
- **FR-003**: A consumer that is a handler with a unit of work of its own MUST commit the end of its delivery with it, for
  an event that is a class and for one that is a struct. Any other consumer MUST run at least once.
- **FR-004**: Every delivery of one published event MUST carry the same message id and the same correlation id, in every
  attempt.
- **FR-005**: The deliveries MUST wait in the queue `events`, which has places of its own on each node: they take none of
  the places for other jobs, and other jobs none of theirs. A node has ten unless the queue's limit per node says
  otherwise.
- **FR-006**: A consumer MUST be known by a name: the one it declares, or one made of its identity. It MAY list former
  names. A name the build can see to be unusable or shared MUST fail the build, and one that two jobs or consumers of a
  host share MUST refuse the start.
- **FR-007**: The build MUST warn about an order declared on a consumer of integration events, and about a name declared
  on a consumer of domain events: neither has an effect.
- **FR-008**: Where the host runs the job store, it MUST be the bus of integration events unless the host registered
  another one, and a consumer MUST NOT need an idempotency store there.
- **FR-009**: The package of the outbox, its options, its worker and its table MUST go. The changelog MUST name the
  replacement of each and how to leave no event behind.

### Roles

- **FR-010**: An enqueue MUST be able to name the role a job belongs to. A process MUST start such a job only while it
  holds that role, and MUST look at the role again right before the job runs.
- **FR-011**: A job whose process lost the role before it ran MUST wait again, due at once, with no attempt used up.
- **FR-012**: A job of a role nobody holds MUST NOT keep another job from starting.
- **FR-013**: The delivery to a consumer that names a role MUST be bound to the role resolved when the event is
  published.
- **FR-014**: Reading a job MUST tell its role, and the operator page MUST show it.

### Order

- **FR-020**: A job's key MUST be able to declare that the jobs of one key run in order: one at a time, each only after
  the one before it gave its place up, in the order in which their enqueues committed.
- **FR-021**: A job MUST keep its place while it waits, runs, waits for a retry, or failed or was interrupted for good. It
  MUST give its place up when it succeeds or is cancelled, and, where the key declares it, when it failed for good.
- **FR-022**: Cancelling a job that failed or was interrupted and keeps its place MUST skip it.
- **FR-023**: Running a job again that gave its place up MUST put it behind the jobs of its key that wait.
- **FR-024**: The end of a job MUST free the next one of its key in the same transaction. A job that no job holds back
  any more MUST be freed at the latest a minute later, whatever the isolation levels of the transactions involved.
- **FR-025**: A job behind another of its key MUST be told apart from one that waits for its time, with the time it was
  enqueued for, and MUST NOT count as overdue. The failed or interrupted job that blocks its key MUST be told apart from
  one that does not.
- **FR-026**: A job that keeps its place MUST NOT be purged.
- **FR-027**: The build MUST refuse an ordered key on a job that keeps, replaces or merges a waiting job.
- **FR-028**: Keys without a declared order MUST behave and cost as before.

## Success criteria

- **SC-001**: On ten nodes with twenty consumers each on one PostgreSQL, publishing and delivering an event to one
  transactional consumer reaches at least the deliveries per second the outbox reached with an inbox in the same
  measurement.
- **SC-002**: A run of ten thousand ordered jobs over a hundred keys on ten nodes shows no job started before the one
  before it ended.
- **SC-003**: The samples publish and consume events without a line changed in a publisher or a consumer.

## Out of scope

- An order across keys, for a whole queue, or for the deliveries of events.
- Reading the job store as a queue by other programs.
- Turning rows that wait in the outbox into jobs.

## Decisions

- Everything ships together: the outbox leaves in the change that replaces it, so no release has two durable queues.
- After a final failure the jobs behind stay blocked unless the key declares otherwise: who asks for an order rarely
  wants a gap in it that nobody saw.
