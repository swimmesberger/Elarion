---
type: Specification
title: "Spec 0124: streams from a journal"
description: "A stream handler reads a journal from a position and goes on with what is appended, so any node serves the stream and a browser continues where it was after a lost connection or a restart."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T22:40:00Z }
status: stable
---
# Spec 0124: streams from a journal

## Intent

[Ordered streams](../docs/capabilities/events/streams.mdx) are the baseline: a `StreamHub` keeps the last elements in the
memory of one node. Browsers must reach that node, and a restart begins a new sequence. A [journal](0113-journals.md) keeps
its entries in order in the database, but only consumers read it. After this change a stream handler reads a journal from a
position and goes on with what is appended. Every node can serve it, and a browser that comes back continues behind the last
entry it saw, on whatever node, as long as the journal keeps the entries.

```csharp
[Operation]
public sealed class WatchOrder(IJournalReader<OrderEntry> orders) : IStreamHandler<WatchOrder.Query, JournalItem<OrderUpdate>> {
    public sealed record Query(Guid OrderId, long? After) : IQuery;

    public ValueTask<Result<IAsyncEnumerable<JournalItem<OrderUpdate>>>> HandleAsync(Query query, CancellationToken ct) {
        return orders.ReadAsync(new JournalReadOptions { Key = query.OrderId.ToString(), After = query.After }, ToUpdate, ct);
    }
}

endpoints.MapGet("orders/{orderId}/stream", static (Guid orderId) =>
    ElarionHttpResults.ToJournalStreamResult<WatchOrder.Query, OrderUpdate>(after => new(orderId, after)));
```

## User scenarios

### A browser continues where it was (P1)

- **Given** a browser that shows an order, **when** entries of the order are appended on any node, **then** it gets each one
  once and in the order of the commits, and none of another order.
- **Given** a browser that lost its connection, **when** it reconnects to another node, or to one that restarted, **then** it
  gets the entries appended meanwhile and none again.
- **Given** a browser that lost its connection before the first entry came, **when** it reconnects, **then** it gets the
  entries appended meanwhile.
- **Given** a browser whose order was quiet for longer than entries are kept, while other orders were not, **when** it
  reconnects, **then** it continues.
- **Given** a browser that was away for longer than entries are kept, **when** it reconnects, **then** it is refused, so it
  loads the state and starts anew instead of missing entries silently.

### The application decides what leaves the server (P1)

- **Given** a caller who may not see an order, **when** it opens the stream, **then** it is refused as by any operation.
- **Given** an entry the browser has no use for, **when** it is appended, **then** the browser does not see it.
- **Given** a caller in a tenant, **when** an entry of another tenant with the same key is appended, **then** it does not
  get it.

## Requirements

- **FR-001**: `IJournalReader<T>.ReadAsync` MUST answer the entries after a position in the order of their numbers, and go on
  with those that are appended, until the caller stops.
- **FR-002**: Without a position it MUST start with what is appended after the call, or with the oldest entry that is kept
  when the options say so.
- **FR-003**: With a key it MUST answer only the entries of that key.
- **FR-004**: It MUST answer only entries of the caller's tenant; in no tenant those of none, and in the system scope all.
- **FR-005**: A position whose following entries are gone, or that the journal never reached, MUST be answered with a conflict
  and the code `journal.position_lost`. When entries go before an open stream read them, its enumeration MUST fail.
- **FR-006**: The caller MUST be able to turn an entry into what the stream answers, or into nothing.
- **FR-007**: The stream MUST say where it stands when it begins, and from time to time while entries pass that are not for
  it.
- **FR-008**: `ElarionHttpResults.ToJournalStreamResult` MUST run a stream handler and write each item as a Server-Sent Event
  whose id is its number. What says only where the stream stands is a keep-alive event with an id. The position of a
  request is its `Last-Event-ID` header or its query value `after`; one that is no number MUST be refused.
- **FR-009**: An entry MUST reach an open stream without waiting for the next poll, on whatever node it was appended, on
  PostgreSQL. A node without consumers MUST be able to serve streams.
- **FR-010**: Open streams of one journal on one node MUST share the look for new entries. An idle one MUST NOT hold a database
  connection.
- **FR-011**: The streams of a node that stops MUST end, so browsers connect to another one.
- **FR-012**: A journal without consumers MUST keep its entries for `KeepDays` and no longer.
- **FR-013**: It MUST work on PostgreSQL and SQLite, with a store per tenant, and in a native binary.

## Success criteria

- **SC-001**: While a node is stopped and another one started, a browser that reconnects has got every entry of its key
  exactly once.

## Out of scope

- Streams of prices, tokens and other values that come too often for a write each: a `StreamHub` stays right for them.
- An end of a stream: a journal has none. An entry can say that nothing follows, and the browser closes.
- A client library for browsers: `EventSource` does what is needed.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), "What the
  other packages gain".
- [ADR-0052](../docs/decisions/0052-ordered-streams.md), amended: the sequencer of a stream may be a journal.
