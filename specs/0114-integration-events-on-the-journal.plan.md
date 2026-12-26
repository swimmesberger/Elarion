---
type: Plan
title: "Plan for spec 0114: integration events on the journal"
description: "The package Elarion.Messaging.Journals: a bus that appends, a journal consumer per event consumer that enqueues, and the queue events that delivers."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T12:00:00Z }
status: draft
---
# Plan for spec 0114: integration events on the journal

- `Elarion.Messaging.Journals`, new, on `Elarion.Journals` and `Elarion.Queues`. Queue and journal know no events (ADR-0268,
  point 1), so it is a package of its own. `Elarion.Jobs` loses its bus, its descriptor source and the places it gave the
  queue `events`.
- The bus appends with `IJournalStore`. An event type of a registered `JournalDescriptor` goes to that journal under its key.
  Any other one goes to `events`, under a name read from its `[JournalEntry]` or its full name. The attribute is read at run
  time: the type may live in a contract assembly no generator runs in, publisher and consumer have to agree on the name
  without each other, and one attribute of a type that is at hand is no scan.
- Each consumer is a `JournalConsumerDescriptor` under its own name with 500 entries a call. It writes a message per entry and
  moves its position in one transaction. One reader for all consumers would be cheaper, but a node of the old build that
  runs it would not write messages for a consumer it does not know.
- A message is `event:<consumer>` in the queue `events` with the id the consumer has for the entry; its body is
  `{"id": <the entry's id>, "event": …}`. It repeats the event, so retention of the journal does not cut a retry off.
- `StoredMessage.TraceParent` is new: a layer sends on for the one that appended, and not under its own span.
- The role is resolved by the reader and no longer by the publisher: the publisher does not know the consumers.
- Journal consumers get `Aliases` (spec 0113, FR-032), since the default name of an event consumer is made of its class.
