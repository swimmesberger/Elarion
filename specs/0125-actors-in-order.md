---
type: Specification
title: "Spec 0125: actors get their events in order"
description: "A method of an actor consumes a journal, so the entries of its key reach it one after another in the order of their commits, on the node where the actor lives."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:40:00Z }
status: deprecated
---
# Spec 0125: actors get their events in order

> Replaced by [spec 0157](0157-actors-in-one-process.md): an actor consumes neither events nor a journal, because a delivery
> reaches one node and each node has an actor of its own for the key. A `[ConsumeJournal]` handler that calls a durable object
> takes the place of the method.

## Intent

A method of an [actor](../docs/concepts/actors/index.mdx) with `[ConsumeEvent]` gets each event as a delivery of its
own. Deliveries run beside each other and are retried alone, so an order can hear that it was paid before it hears that it
was placed. A [journal](0113-journals.md) gives its consumers the entries of a key in order, but only handlers can consume
one. After this change a method of an actor consumes a journal with the attribute a handler uses. The actor's key is the
journal's key, so each actor gets its entries one after another in the order of their commits, also after a failure and
also when the actor lives on another node.

```csharp
[Journal("orders", Key = nameof(OrderId))]
public abstract record OrderEvent(Guid OrderId) : IIntegrationEvent;

[Actor(Placement = ActorPlacementMode.SingleHome)]
public sealed class OrderFulfillmentActor(IActorContext<Guid> context) {
    [ConsumeJournal("order-fulfillment")]
    public Task<Result> OnEvent(OrderEvent entry) { … }
}
```

## User scenarios

### An actor hears of its events in order (P1)

- **Given** an actor that consumes a journal, **when** several entries of its key are appended, **then** its method runs once
  for each, one after another, in the order of the commits.
- **Given** a turn that fails, **when** later entries of the same key are there, **then** they wait until it succeeds, and the
  entries of other keys go on.
- **Given** a turn that answers an error, **when** the error says that a retry does not help, **then** the entry is dead, an
  operator sees it with its reason, and the later ones of its key wait behind it.

### An actor that lives on one node (P1)

- **Given** an actor with a home or a shard on another node, **when** an entry of its key is appended, **then** its method
  runs on that node.
- **Given** a home that moves to another node, **when** entries are appended meanwhile, **then** the actor gets each of them,
  in order, on the node that has it then.
- **Given** a home that no node holds, **when** entries are appended, **then** they wait, and other consumers go on.

## Requirements

- **FR-001**: `[ConsumeJournal]` MUST be possible on a public method of an `[Actor]` that takes one entry, or the journal's
  type, and optionally a `CancellationToken`. Its values mean what they mean on a handler.
- **FR-002**: The entries MUST go to the actor whose key is the journal's `Key`, one after another in the order of their
  commits. An actor without a key gets every entry, those of one key in order.
- **FR-003**: When the method returns a result with an error, the error MUST be the answer for the entry, as a handler's is.
  The same MUST hold for the event of a method with `[ConsumeEvent]`.
- **FR-004**: The build MUST refuse with `ELJRN003` a method that no entry can reach in order: the actor has a key and the
  journal none, the journal's key is of another type, `[ActorKey]` names another member, the method takes a batch, is not
  public, has `[ConsumeEvent]` too, or belongs to a class that is no actor.
- **FR-005**: The entries of an actor with a placement MUST be handled on the node that holds its role, in order, also when
  the role changes hands, and without using up attempts while no node holds it.
- **FR-006**: A layer on the journals MUST be able to say the role of an entry for a consumer of its own.

## Success criteria

- **SC-001**: While the home of the actors moves from one node to another, every actor gets every entry of its key exactly
  once and in order, when no process dies.

## Out of scope

- An order among the deliveries of `[ConsumeEvent]`, on an actor or not.
- One transaction for the actor's turn and the position. An actor has a scope of its own, so a crash between them runs the
  turn again.
- Batches for actors.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), "What the
  other packages gain".
- [ADR-0046](../docs/decisions/0046-actor-event-consumers.md), amended.
