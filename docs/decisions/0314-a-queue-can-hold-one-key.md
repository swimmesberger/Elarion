---
type: Architecture Decision Record
title: "ADR-0314: A queue can hold one key"
description: "Elarion.Queues holds a key until a time, as it holds a queue: no message of the key begins before, on any node, and all others go on. A receiver or an account that is away then costs one call per rest and not a claim for each message that waits for it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T22:00:00Z }
status: stable
---
# ADR-0314: A queue can hold one key

- Status: Accepted (2026-12-28)
- Date: 2026-12-28
- Related: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (the queue),
  [ADR-0311](0311-a-mail-is-a-record-and-a-message-and-its-id-is-the-key.md) and
  [ADR-0312](0312-an-outgoing-webhook-is-a-declared-event-and-a-message-per-endpoint.md) (its first users), [spec
  0159](../../specs/0159-outgoing-webhooks.md)

## Context

Two layers call systems of which each can be away by itself: a webhook endpoint, and a mail account, of which an instance that serves
several tenants has more than one. The key of a message says which one it is for. When it is away, all its messages have to wait, and all
others go on.

The queue has two ways to wait today. A message can be postponed, alone. A queue can be held, with everything in it. With the first, an
endpoint that is down for a day with 10,000 deliveries has each of them claimed, read and postponed again and again, one after the other.
With the second, it stops everybody.

## Decision

1. **`IQueueControl.HoldKeyAsync(queue, key, until, reason)`** stands beside `HoldAsync`. It writes on the caller's SQL session, so a
   handler, or a layer in `WaitsAgainAsync`, holds its key in the transaction that stores what it learned. A longer hold stays, as with a
   queue. `FindHeldKeysAsync` answers which of some keys are held, until when and why.
2. **No message of a held key begins,** on any node, whether it waited already or is sent later. It is not claimed, uses up no attempt and
   is not counted as postponed. It still expires when its time is over.
3. **Holding and failing are two things.** A handler can hold its key and answer an error that uses up an attempt, or ask for a later run.
   The queue does not guess one from the other.
4. **Holds are rows,** `elarion_queue_keys`, with the queue, the key, the time and the reason. The claim of a queue with keys looks there; a
   queue without keys pays nothing. The upkeep deletes what is over. PostgreSQL and SQLite have it alike.
5. **An operator sees and ends it:** `QueueInfo` counts the held keys, and `ResumeKeyAsync` ends one.

## Closest existing blocks

- **`RetryAfter`** is for one message. It says nothing of the next one with the same key.
- **`HoldAsync`** and `RetryAfter(…, holdQueue: true)` are for a system that all messages of a queue share.
- **A dead message in order** stops its key until a person decides. A hold ends by itself, and these messages have no order.
- **A queue per endpoint** could be held today. Queues are declared in the build and have places and limits of their own; endpoints are
  rows.

## Consequences

- An endpoint that is away costs one call per rest, whatever waits for it.
- The claim reads past the messages of a held key at the front of its index. Measured with 50,000 of them in front of 50,000 others on
  PostgreSQL 17, the poll takes 10 to 25 ms. The held keys are read once, into a hash; a condition that looks up the hold of each message
  takes 27 to 65 ms for the same poll. A queue without keys has neither.
- A handler of an application can use it as well, for a customer's API that is away.

## Rejected alternatives

- **Postponing each message,** with the time of the rest on the endpoint's row. No change to the queue, and the cost above.
- **Moving the due time of all messages of the key** in one statement. It writes every waiting row for each rest, and a message sent
  meanwhile is due at once.
- **A third value of `holdQueue`.** `RetryAfter` never uses up an attempt, while a failed delivery must.
- **An actor or a table of rests in each layer.** Two layers would write the same claim.
