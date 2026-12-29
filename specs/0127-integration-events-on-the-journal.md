---
type: Specification
title: "Spec 0127: integration events on the journal"
description: "A publish appends one entry to a journal, whoever listens; each [ConsumeEvent] consumer reads it from a position of its own and gets every event as a message with its own retries, so a consumer an old node does not know misses nothing, and an event can be read again."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T12:00:00Z }
status: stable
---
# Spec 0127: integration events on the journal

## Intent

[Integration events](../docs/capabilities/events/backends.mdx) are the baseline: a publish writes one job for each consumer
the publishing node knows ([spec 0104](0104-events-roles-and-order-in-the-job-store.md), FR-001 to FR-009 and FR-013). During
a rolling deployment the events of old nodes have no job for a consumer only the new build has, and a publisher pays for
every consumer. After this change an event is an entry of a [journal](0113-journals.md), written once. Publishers and
consumers stay as they are.

```csharp
await integrationEvents.PublishAsync(new InvoiceCreated(invoice.Id), ct);   // one entry, with the commit

[ConsumeEvent(Name = "invoices.project")]
public sealed class ProjectInvoice(ISqlSession sql) : IHandler<InvoiceCreated> { … }   // a message of its own, once

[Journal("orders", Key = nameof(OrderId))]                                   // events in order, with a journal of their own
public abstract record OrderEvent(Guid OrderId) : IIntegrationEvent;

[ConsumeJournal("order-view", Start = JournalStart.Beginning)]
public sealed class OrderView : IHandler<Batch<OrderEvent>> { … }            // the same events, in order, from the first one on
```

## User scenarios

### An event reaches each consumer with retries of its own (P1)

- Given an event with three consumers, when a command publishes it and commits, then one entry is written and each consumer
  gets the event once.
- Given a command that publishes and then fails, then nothing was written.
- Given two consumers of which the first fails, then the second is done, and only the first waits for its retry.
- Given a consumer whose handler runs in a transaction, when the process dies after its commit, then it does not run again.
- Given a consumer that is a method of a service or runs without a transaction, then it runs at least once.
- Given a consumer that answers an error a retry cannot heal, then its message is dead with the error, and an operator can
  send it again.

### A deployment loses no event (P1)

- Given an old node and a new node with one more consumer, when the old node publishes after the new one started, then the
  new consumer gets the event.
- Given a consumer whose name changed and which lists the former one, then it goes on where it was, and no event is
  delivered under both names.
- Given an event whose type was renamed and which lists its former name, then stored events of the former name are read.

### Events in order (P2)

- Given events of a type with a journal of its own, then `[ConsumeEvent]` consumers get them as other events, and a
  `[ConsumeJournal]` consumer gets those of a key in the order of their commits, also the ones published before it existed.

## Requirements

- **FR-001**: Publishing an integration event MUST append one entry in the caller's transaction, whoever consumes it, to the
  journal of the event's type, or to the journal `events` when it has none.
- **FR-002**: An event MUST be stored under its type's full name, or the one its `[JournalEntry]` declares, whose former names
  are read too. Two consumed event types under one name MUST refuse the start.
- **FR-003**: Each `[ConsumeEvent]` consumer MUST have a position of its own in the journal and get each event as a message of
  its own in the queue `events`, written in the transaction that moves the position. A consumer the store does not know
  MUST get what is published after the first node that knows it started or published.
- **FR-004**: A delivery MUST follow the rules of a queue for its attempts, its end and its operation, whatever becomes of the
  event's other deliveries. A handler with a transaction MUST end it in there; any other consumer MUST run at least once.
- **FR-005**: `IEventContext.MessageId` MUST be the same for every consumer and attempt. `IMessageContext.Id` and the
  idempotency key a handler reads MUST be the consumer's own, the same in every attempt.
- **FR-006**: The queue `events` MUST have places of its own on each node: ten unless its limit says otherwise.
- **FR-007**: Removed by [spec 0157](0157-actors-in-one-process.md): a consumer names no role, and sends a message to one instead.
- **FR-008**: A delivery MUST run in the tenant of the publish and continue its trace.
- **FR-009**: A consumer with a new name MUST take over the position and the waiting messages of a former one it lists.
- **FR-010**: An event type MAY be an entry of a journal; `[ConsumeEvent]` and `[ConsumeJournal]` consumers MUST both get it.
  The build MUST refuse `[ConsumeJournal]` on an event without a journal, whose entries have no order.
- **FR-011**: The host's bus MUST be this one when it references the package and names a SQL database, unless it registered
  another one, and a consumer MUST NOT need an idempotency store there. Jobs MUST NOT know events.
- **FR-012**: The test support MUST list what was published and run the deliveries on request.
- **FR-013**: Events MUST work on PostgreSQL and SQLite, with and without Entity Framework Core, with a store per tenant and
  with Native AOT.
- **FR-014**: The build MUST write the JSON metadata of the events a module declares in its contract assembly, since an event
  nobody consumes is stored too.

## Success criteria

- **SC-001**: On one node an event reaches a `[ConsumeEvent]` consumer within 10 ms of its commit in the median.
- **SC-002**: The samples publish and consume events without a line changed in a publisher or a consumer.
- **SC-003**: The package uses the journal and the queue by their public API only.

## Out of scope

- An order among the deliveries of `[ConsumeEvent]` consumers.
- Events of other systems, and a relay to a broker.
- Moving waiting deliveries of the job store: no release had them.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 20.
