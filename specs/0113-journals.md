---
type: Specification
title: "Spec 0113: journals"
description: "A type marked [Journal] is a journal whose entries are appended in the caller's transaction, numbered after the commit and read in the order of their key by consumers with a position of their own; a failure holds up its key, a new consumer reads the past, and old entries go by their age."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T03:30:00Z }
status: stable
---
# Spec 0113: journals

## Intent

[Queues](../docs/capabilities/queues.mdx) are the baseline: a message has one consumer and is gone once it is handled.
Nothing keeps facts in order for several consumers, lets one read them again, or lets a consumer that is added later read
the past. After this change a developer marks a type with `[Journal]`, appends entries with `IJournal<T>` in the
transaction of the data they belong to, and writes an `IHandler<T>` or an `IHandler<Batch<T>>` with `[ConsumeJournal]`
that reads them from a position of its own
([ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md)).

```csharp
[Journal("orders", Key = nameof(OrderId), KeepDays = 90)]
public abstract record OrderEntry(Guid OrderId);

[JournalEntry("placed")] public sealed record OrderPlaced(Guid OrderId, decimal Total) : OrderEntry(OrderId);
[JournalEntry("paid")]   public sealed record OrderPaid(Guid OrderId) : OrderEntry(OrderId);

await orders.AppendAsync(new OrderPlaced(order.Id, order.Total), ct);       // IJournal<OrderEntry>

[ConsumeJournal("order-state", Start = JournalStart.Beginning)]
public sealed class OrderState(ISqlSession db) : IHandler<Batch<OrderEntry>> { … }
```

## User scenarios

### Every consumer gets every entry once and in order (P1)

- Given a command that appends an entry, when it commits, then every consumer of the journal gets the entry; when it rolls
  back, then nobody does.
- Given entries of one key that are appended by transactions that commit one after the other, then each consumer gets them
  in the order of the commits.
- Given a transaction that appended an entry and stays open, then the entries others commit meanwhile are consumed, and its
  own is consumed after its commit.
- Given a consumer with a transaction, when its process dies at any moment, then its writes exist once after another node
  goes on.
- Given two nodes, then they share the work of a consumer, and no key is handled on both at once.

### A failure holds up its key, not the consumer (P1)

- Given a consumer that fails for an entry, then the entry is tried again with a growing delay, the later entries of its
  key wait behind it, and the entries of other keys go on.
- Given a batch with one entry that fails, then the writes of the call roll back, and the others are handled without it.
- Given an entry whose error allows no retry, then it is dead: its key waits until an operator sends it again or takes it
  out.
- Given an entry that kills its process each time, then it is dead after a few processes, and the consumer goes on.
- Given a consumer that fails for every entry, then it slows down and says so, and does not move the whole journal into
  its dead messages.
- Given a consumer that says a system is busy, then it waits that long and goes on with the same entry.

### A consumer reads the past (P1)

- Given a journal with entries, when a consumer is added that starts at the beginning, then it gets all entries that are
  kept, in order; one that starts at the end gets those appended after its first start.
- Given a rolling deployment, when an old node appends after a new node with a new consumer started, then the new consumer
  gets the entry.
- Given a consumer that was wrong, when an operator lets it read again, then it gets every kept entry again, and nothing of
  what failed before is left.

### Old entries go (P1)

- Given a journal that keeps entries for some days, then older entries go when every consumer has read them.
- Given a consumer that is behind by more than twice that time, then the entries go too, the consumer stops and names the
  range it lost, and an operator lets it go on.

### An operator sees and steers the consumers (P2)

- Given a consumer, then its distance to the end, the entries that wait for a retry or are dead, and why it waits can be
  read.
- Given a paused consumer, then it gets no entry on any node until it is resumed, and goes on where it stopped.

### Tests run it without waiting (P2)

- Given a test that appended entries, when it runs the journals' consumers, then every consumer has handled all entries
  when the call returns.

## Requirements

### Declaring

- **FR-001**: `[Journal("name")]` on a class or record MUST make its entries appendable with `IJournal<T>`, without a
  registration by hand. Its entries are the types that derive from it and carry `[JournalEntry("name")]`, and the type
  itself when it is not abstract.
- **FR-002**: A handler with `[ConsumeJournal("name")]` that takes a journal's type or one of its entry types, alone or as a
  `Batch<T>`, MUST get the entries of that type through the pipeline every handler has, in a transaction of its own unless
  it says `[NoTransaction]`.
- **FR-003**: The build MUST reject an unusable name, two entry types of one journal or two consumers of one compilation with
  one name, a key that names no usable member, a type that derives from a journal and has no `[JournalEntry]`, and
  `[ConsumeJournal]` on a handler of no journal's entries. A host MUST refuse to start when two consumers or two journals
  take one name.
- **FR-004**: Former names of an entry type MUST be readable. A stored entry whose name no build knows MUST NOT be passed over
  in silence.

### Appending

- **FR-005**: An entry MUST exist exactly when the caller's transaction commits, and at once outside one.
- **FR-006**: Many entries MUST be appendable in one call, whatever their number of keys.
- **FR-007**: An entry MUST get its number after its commit: numbers have no holes, and a later number is never visible before
  an earlier one.
- **FR-008**: Entries of one key MUST get their numbers in the order of the commits. Appends of different keys MUST NOT wait
  for each other, except beside an append of very many keys.
- **FR-009**: An open transaction MUST NOT delay the entries of others.

### Consuming

- **FR-010**: Each consumer MUST have a position of its own, which moves in the transaction of its handler. A run whose
  position was moved by another MUST change nothing.
- **FR-011**: A consumer MUST get the entries of one key in the order of their numbers, one after the other, on whatever node.
- **FR-012**: The nodes that know a consumer MUST share its work, and take over that of a node that stopped or died.
- **FR-013**: `IMessageContext` MUST answer an id made from the consumer and the entry, the same in every attempt and
  different for each consumer. In a batch, `IdOf` answers it.
- **FR-014**: A new consumer MUST start at the beginning or, by default, at the end; where the end was MUST be stored when the
  first node that knows it starts or appends.
- **FR-032**: A consumer with a new name MUST go on where it was under a former one it lists, and behind what failed there. A
  node that knows only the former name MUST stop reading for it.
- **FR-015**: An entry MUST be handled in the tenant and under the trace it was appended in. A batch holds one tenant's.
- **FR-016**: An appended entry SHOULD be consumed without waiting for a poll, on whatever node its consumer runs.

### Failing

- **FR-017**: The `Result` MUST end an entry by the rules of a queue: success moves the position. An exception, an internal
  error or a `concurrency.*` conflict is tried again after a growing delay, up to `MaxAttempts`. Any other error makes the
  entry dead at once.
- **FR-018**: A failing entry MUST move to the consumer's private queue in the transaction that moves the position, and the
  later entries of its key MUST follow it in order, as long as one of the key is there, dead ones included.
- **FR-019**: A failed batch MUST be rolled back and halved until the failing entry stands alone. `batch.Fail(index, error)`
  MUST fail that entry alone; the handler answers for the later ones of its key in the same batch.
- **FR-020**: `AppError.RetryAfter` MUST make the consumer wait before the same entry, without using an attempt.
- **FR-021**: After three entries that failed alone one after the other, the consumer MUST wait with a growing delay before
  each next one, and log it, until one succeeds.
- **FR-022**: An entry whose process died three times while it ran alone MUST be dead.

### Reading again and forgetting

- **FR-023**: An operator MUST be able to let a consumer read from the beginning or go on from the end. What it has in its
  private queue goes in the same transaction.
- **FR-024**: Entries MUST go once they are older than `KeepDays` and every consumer has read them, and no more than about a
  tenth of that time later. The configuration MAY give a journal another number of days.
- **FR-025**: A consumer that is behind MUST keep entries for no longer than twice `KeepDays`. When entries go that it has not
  read, it MUST stop, name the range it lost, log it, and go on behind that range once an operator says so.

### Operating and composing

- **FR-026**: `IJournalControl` MUST list the consumers with their journal, position, distance to the end, what waits or is
  dead in their private queue, pause, hold and loss, and MUST pause, resume and reset one.
- **FR-027**: A package MUST be able to register a journal and a consumer by name, with public API only.
- **FR-028**: Journals MUST work on PostgreSQL and on SQLite, with and without Entity Framework Core, with a store per tenant,
  and with Native AOT.
- **FR-029**: Calls of consumers MUST be recorded as trace spans, and appended and handled entries and the distance of each
  consumer as metrics.
- **FR-030**: The test support MUST list the entries of a journal and run its consumers on request, with the test's clock.
- **FR-031**: An idle node MUST NOT ask the database more often because a journal has more consumers.

## Success criteria

- **SC-001**: A run that kills its processes at random, with rollbacks and savepoints among the appends, ends with every
  committed entry handled once by every consumer, in the order of its key.
- **SC-002**: No package outside the journal names one of its tables or sees its internals, and the journal does neither with
  the queue.

## Out of scope

- One order across all keys of a journal.
- Reading a journal without a consumer.
- Aggregates, expected versions and projections of event sourcing.
- A handler of the dead entries of a consumer.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md).
