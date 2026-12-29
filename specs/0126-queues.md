---
type: Specification
title: "Spec 0126: queues"
description: "A type marked [Queue] is a message that is sent in the caller's transaction and handled by an ordinary handler, one by one or in batches; keys, order, limits, retries, dead messages and an untyped API for layers make it the primitive durable jobs, events, workflows and durable objects are built on."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T18:00:00Z }
status: stable
---
# Spec 0126: queues

## Intent

[Durable jobs](../docs/capabilities/jobs.mdx) are the baseline: the only durable queue of Elarion is the job store, and
an application that has many small messages and needs no history pays for a record per message, one handler call per
message and one transaction per message. After this change a developer marks a type with `[Queue]`, sends it with
`IQueue<T>` and writes an `IHandler<T>` or an `IHandler<Batch<T>>`. Jobs keep their API and become a layer on the
queue's public API, as any other package can be
([ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md)).

```csharp
[Queue("media.make-thumbnail", Key = nameof(ImageId), InOrder = true)]
public sealed record MakeThumbnail(Guid ImageId, int Width);

await thumbnails.EnqueueAsync(new MakeThumbnail(image.Id, 320), ct);        // IQueue<MakeThumbnail>

public sealed class ThumbnailMaker(ISqlSession db) : IHandler<MakeThumbnail> { … }
```

## User scenarios

### A message is handled once for what it writes (P1)

- Given a command that sends a message, when it commits, then the message is handled; when it rolls back, then there is
  no message.
- Given a handler with a transaction, when its process dies at any moment, then its writes exist once after the next run.
- Given a batch handler, when one of its messages fails, then the writes of the call roll back, and the other messages
  are handled without it.
- Given a handler that makes a long call first and then opens a transaction of its own, when it ends its message in that
  transaction, then what it saves and the end are there together or not at all.
- Given a message that kills its process each time, then it is dead after three processes, and the messages beside it are
  handled.
- Given a handler that says a system is busy, then the message waits that long and has used no attempt.

### Messages of one key do not run beside each other (P1)

- Given two messages with one key on two nodes, then the second starts after the first ended.
- Given a key in order, when messages are sent by transactions that commit one after the other, then they are handled in
  the order of the commits.
- Given a key in order whose first message waits for its retry or is dead, then the later ones wait, until it is done,
  sent again or skipped.
- Given a key in order that goes on after a failure, when a message is dead, then the next one runs.
- Given a queue that keeps one waiting message per key, when a second is sent, then one waits: the old one or the new
  one, as the queue says. When the first one already runs, then the second waits for it.
- Given a waiting message due tomorrow, when a change brings its key forward, then it runs now; when a change asks for
  later, then its time stays.

### An operator keeps a queue under control (P1)

- Given a limit per node and one across nodes, then no more calls of the queue run than either says.
- Given a paused queue, then no message of it starts on any node until it is resumed.
- Given queues with priorities and weights, then free places go to the higher priority first, and by weight within one.
- Given dead messages, then their error can be read, and they can be sent again or taken out.
- Given a database transaction that is open for long, then the log says that it keeps the queue's table from being
  cleaned.

### An application reacts to a dead message (P2)

- Given a handler of the dead messages of a queue, when a message is dead, then that handler gets it with its id and its
  error, also when a worker died in the last attempt.

### A package builds its own layer (P1)

- Given a package that registers a handler by name, when it sends a message under an id of its own, then it finds, moves,
  cancels and sends it again by that id.
- Given such a package, then it learns of every end of a message in the transaction of that end.

### A message runs where it belongs (P2)

- Given a message for a role, then only the process that holds the role handles it.
- Given a message sent in a tenant, then it is handled in that tenant, and in the tenant's own store where the host keeps
  stores apart. One sent in no tenant is handled in the application's own store.

## Requirements

### Declaring

- **FR-001**: `[Queue("name")]` on a class or record MUST make it sendable with `IQueue<T>`, without a registration by hand.
- **FR-002**: `IHandler<T>` MUST get one message and `IHandler<Batch<T>>` up to `BatchSize` messages, through the pipeline
  every handler has, in a transaction of their own unless the handler says `[NoTransaction]`.
- **FR-003**: The build MUST reject an unusable or shared queue name, a key that names no usable member, an order without a
  key, two handlers of one queue, a tuning attribute on a handler of no queue, and a handler of a batch or of dead messages
  of a type that is no queue's. A host MUST refuse to start when two consumers take one name.
- **FR-004**: Former names MUST be readable. Overdue messages of a name the application has no handler of MUST be logged.

### Sending

- **FR-005**: A message MUST exist exactly when the caller's transaction commits, and at once outside one.
- **FR-006**: Many messages MUST be sendable in one call.
- **FR-007**: A message MAY have a due time and MUST NOT start before it.
- **FR-008**: A queue that keeps one waiting message per key MUST hold at most one per tenant, name and key, under
  concurrent sends too, and the sender MUST learn whether its message was added, or a waiting one was kept or replaced.
- **FR-009**: Bringing a key forward MUST only ever make its waiting message due earlier.

### Running

- **FR-010**: `IMessageContext` MUST answer the message's id, the same in every attempt, and the attempt. Where there is
  no single message, `Id` MUST throw and say why.
- **FR-011**: The end of a message MUST commit with its handler's transaction. A `[NoTransaction]` handler MUST be able to
  end its message in a transaction it opens itself; when that one rolls back, the call's result decides as usual. A run
  whose messages were taken over MUST change nothing.
- **FR-012**: Success MUST end a message. An exception, an internal error and a `concurrency.*` conflict MUST be tried
  again after a growing delay, up to `MaxAttempts` failures. `RetryAfter` MUST wait without using an attempt. Any other
  error MUST make the message dead at once.
- **FR-013**: A failed batch MUST be rolled back and halved until the failing message stands alone. After three failures
  of single messages in a row the rest SHOULD wait without being tried.
- **FR-014**: `batch.Fail(index, error)` MUST end that message alone by the rules above.
- **FR-015**: A message whose worker died MUST run again, alone in its call, and MUST be dead after the third death.
  A death MUST NOT count as a failed attempt. A consumer MAY say that a message whose call was cut off, by a death or by
  the end of the host, does not run again; it then ends as lost.
  An open transaction that holds one lost message MUST NOT hold back the others, nor cost a healthy node its lease. A message
  a node claimed without learning of it MUST run again, without counting a death.
- **FR-016**: A message whose process lives but could not write its end MUST run again once the database answers.
- **FR-017**: Two messages of one key MUST NOT run at the same time, on any node, and one batch MUST NOT hold two of them.
- **FR-018**: Messages of a key in order MUST be handled in the order in which their transactions committed. One keeps its
  place while it waits, runs or is dead, unless the queue goes on after a failure.
- **FR-019**: A message MUST NOT start in a queue that is paused, held or at a limit, nor for a role the process does not
  hold. None of these MUST keep other queues from being served. A limit counts calls, so a batch is one.
- **FR-020**: A message MUST run in the tenant and under the trace it was sent in.
- **FR-030**: Cancelling a running message MUST ask its handler to stop, on whatever node it runs. A success still ends the
  message as done; after anything else, the loss of its worker included, it MUST end as cancelled and not be tried again.
- **FR-021**: A due message SHOULD start without waiting for a poll when a place is free, on the node that sent it and on
  the others.
- **FR-031**: A run MUST be able to make sure that its message is still its own, and keep it so for its transaction.

### Dead messages

- **FR-022**: A dead message MUST be kept with its error until someone sends it again or takes it out.
- **FR-023**: A handler of `DeadMessage<T>` MUST get each message that dies, once per death, with the guarantees of any
  message. A message sent again that dies again is another death. One that is taken out is none.

### Layers

- **FR-024**: A package MUST be able to register a handler by name, send under an id of its own, and find, move, cancel
  and send again by id, and find by name and key, with public API only. Several handlers of single messages MAY share one
  queue, and with it its limits, priority, weight and pause. A layer that keeps a record of its own MAY have no dead
  message kept.
- **FR-025**: It MUST be told of every end in the transaction of that end, whoever caused it.
- **FR-032**: It MUST be able to set, for a consumer, the retry delay and how long a message may be postponed in all, past
  which the message is dead, and MUST be told in the same transaction when a message waits again.
- **FR-033**: It MUST be able to merge a message into the waiting one of its key, so that no concurrent merge is lost.
- **FR-034**: It MUST be able to list messages by name, queue, key and state, the newest first and page by page, to count
  them, and to learn of each its attempts, when it began, its last error with kind and code, and how it was postponed.
- **FR-035**: It MUST be able to send a message it tried itself with the error and the number of attempts that took. By the
  rules an error of a handler has, the message waits for its next attempt or is dead at once, and holds its key either way.
- **FR-036**: It MUST be able to ask which of many keys have a message of a name, in any state, and to remove every message
  of a name at once. The transaction of one that runs meanwhile MUST NOT commit.
- **FR-037**: It MUST be able to find the messages of a key and keep what it found true until its transaction ends: none of
  them starts or is taken over before. A cancel MUST NOT wait for the transaction that holds a running message (FR-031).

### Composition

- **FR-026**: A finished message MUST leave nothing behind in the database.
- **FR-027**: Queues MUST work on PostgreSQL and on SQLite, with and without Entity Framework Core, and with Native AOT.
- **FR-028**: Attempts MUST be recorded as trace spans, and started, ended and waiting messages as metrics by queue.
- **FR-029**: The test support MUST list what waits and run what is due on request, with the test's clock.

## Success criteria

- **SC-001**: A run that kills its processes at random ends with every message handled once or dead, none lost and no
  write twice.
- **SC-002**: Jobs built on the queue lose no more than a tenth of the rate the job store has today.
- **SC-003**: No package outside the queue names one of its tables or sees its internals.

## Out of scope

- A history of finished messages: that is a job.
- Several consumers of one message, and reading again: that is a journal.
- The protocol of a broker, and access for other languages.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md).
