---
type: Specification
title: "Spec 0142: Queue messages that expire, and consumers outside the application"
description: "A message can say until when it may begin, and a program or a device outside the application can take messages, keep them for a time and report how they ended. Device commands become messages of such a queue and look the same as before."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T23:55:00Z }
status: stable
---
# Spec 0142: Queue messages that expire, and consumers outside the application

## Intent

The baseline is [Queues](../docs/capabilities/queues.mdx) and [Device commands](../docs/capabilities/devices.mdx). A message of a queue is
handled by a handler of the application. Work for a print server in a shop, an agent at the edge or a build machine has its consumer
somewhere else: it asks for work, is busy for minutes, may be off for a day, and reports at the end. A queue cannot do that today, and
neither can it drop a message that is too old to be any use. Device commands need both, so `Elarion.Devices` has a second queue of its
own: a table with an order per device, one at a time, an expiry and a search for what is overdue. After this change the queue has the two
missing parts, any application can use them, and device commands are messages of a queue. What an application and a device see of commands
stays as it is.

```csharp
// The message: one label after another per printer, and none that is older than an hour.
[Queue("labels.print", Key = nameof(PrinterId), InOrder = true, Expires = "1h")]
[ConsumedOutside(MaxAttempts = 3)]
public sealed record PrintLabel(string PrinterId, Guid LabelId);

// Sent like every other message.
await queue.EnqueueAsync(new PrintLabel(printer, label.Id), ct);                       // IQueue<PrintLabel>

// In the operation the print server calls for work.
var taken = await labels.TakeAsync(printer, new TakeOptions { Key = printer, For = TimeSpan.FromMinutes(5) }, ct);

// In the operation it reports to; the application's row and the end of the message commit together.
await db.ExecuteAsync($"UPDATE labels SET printed_at = now() WHERE id = {labelId}", ct);
return await labels.CompleteAsync(messageId, printer, ct);                             // IOutsideConsumer<PrintLabel>
```

## User scenarios

### A message that is too old is not handled (P1)

- Given a message that expires in an hour and a queue that is paused for two, when the queue goes on, then the message is not handled.
- Given three messages of one key in order of which the first expires, when it has expired, then the second is next without anybody
  asking for the first.
- Given a message that began in time, when its expiry passes while it is handled, then it is handled to the end.
- Given a handler of `DeadMessage<T>`, when a message of the queue expires, then the handler gets it with the error `queue.expired`.

### A program outside takes work and reports (P1)

- Given a print server that asks for work, when a label waits for its printer, then it gets the label, and nobody else gets it meanwhile.
- Given a label it reported as printed, when the operation commits, then the message is gone and the next label can be taken. When the
  operation rolls back, then the message is still taken by it.
- Given a print server that loses its power with a label taken, when the time it took the label for is over, then the label can be taken
  again, under the same id.
- Given a print server that starts again, when it asks what it has taken, then it gets the messages it has not reported.
- Given two print servers for one queue, when both ask at the same moment, then no label is given to both.
- Given a label that was taken over by another server, when the first one reports late, then its report changes nothing and says so.
- Given a job that takes longer than expected, when the program extends its time, then nobody else gets the message.

### Device commands work as before (P1)

- Given an application and firmware written for the commands of today, when the application is updated, then neither changes.
- Given a command to a device that is off, when it expires, then `DeviceCommandEnded` says `Expired`, and the device never gets it.
- Given a device that said `running` and died, when the time it may run is over, then the command is `Expired` and the next one is sent.
- Given a link that breaks after a command was sent, when the device is back, then it gets the same command with the same id.

### An operator works with it (P2)

- Given a queue whose consumer is outside, when an operator pauses it, then nobody can take a message until it is resumed. This also holds
  for the commands of all devices, whose queue is `devices.command`.
- Given a message whose attempts are used up, when an operator lists the dead messages, then it is there with the last error reported.
- Given a message that is taken, when the application cancels it, then the program learns that at its next extension.

## Requirements

### A message that expires

- **FR-001**: `Expires` of `[Queue]` MUST say how long after it was sent a message may still begin, in the form the other attributes take
  a duration. `EnqueueOptions.ExpiresAt` and `StoredMessage.ExpiresAt` MUST say it for one message. Without either a message never
  expires.
- **FR-002**: No attempt of an expired message MUST begin, whether its consumer is a handler or outside, and also when it waits for a
  retry. An attempt that began in time MUST NOT be ended by the expiry.
- **FR-003**: An expired message MUST be taken out of the queue with the outcome `Expired` within 30 seconds, and at once when somebody
  takes a message of its key. It MUST NOT become a dead message, and in order it MUST NOT hold its key back, whatever
  `ContinueAfterFailure` says.
- **FR-004**: `QueueHandlerDescriptor.EndedAsync` and a handler of `DeadMessage<T>` MUST get the end of an expired message, the latter
  with the error `queue.expired`. The ends MUST be counted in the queue's metrics with their outcome.
- **FR-005**: With `OneWaiting.Keep` the waiting message MUST take the later of the two expiries, and none if one of them has none. With
  `Replace` and in a merge it MUST take the new one's.
- **FR-006**: A dead message that is sent again MUST NOT expire any more. An expiry that is not later than the due time MUST be refused
  with an `ArgumentException`.
- **FR-007**: Ending expired messages MUST NOT make a send or an end of the application fail with a deadlock, on any number of nodes.

### A consumer outside

- **FR-008**: `[ConsumedOutside]` on a message of a queue MUST say that its consumer is outside the application, with `MaxAttempts` and
  `RunsAgainWhenLost`. The build MUST report `ELQUE006` when the type is no message of a queue, when a value is out of range, or when a
  handler of the message is in the same compilation. A handler of its `DeadMessage<T>` is allowed.
- **FR-009**: `IOutsideConsumer<T>` MUST let a module take messages of the queue, extend, complete and fail them, and list what is taken.
  It is what the application's own operations call on behalf of the consumer.
- **FR-010**: `TakeAsync(takenBy, options)` MUST answer due messages in the order in which the queue would give them to a handler, at most
  `Max` (one unless set), of one key if `Key` is set, each with its id, content, attempt, trace parent and the time until which it is
  taken. That time is `For` from now, five minutes unless set.
- **FR-011**: A message that is taken MUST NOT be given to anybody else until its time is over. The rules of a key and of an order MUST
  hold as they do for handlers.
- **FR-012**: `ListTakenAsync(takenBy)` MUST answer the messages the consumer has taken and not reported, with a filter by key. It counts
  no attempt.
- **FR-013**: `ExtendAsync(id, takenBy, for)` MUST make the message taken until `for` from now. `CompleteAsync(id, takenBy)` MUST end it
  as done. `FailAsync(id, takenBy, error)` MUST do with it what the queue does when a handler answers that error: try again after the
  delay, postpone, or make it dead.
- **FR-014**: Each of the three MUST answer the error `queue.not_taken`, and change nothing, when the message is not taken by this
  consumer. A report that comes after the time is over MUST still count while nobody else has the message and the queue has not taken it
  back.
- **FR-015**: All calls MUST run in the caller's unit of work, so what the application writes with an outcome commits with the end of the
  message.
- **FR-016**: When the time is over without a report, the message MUST be treated as one whose worker died: it waits again under the same
  id, or ends with the outcome `WorkerLost` when `RunsAgainWhenLost` is off or it was lost three times. This MUST happen within 30
  seconds, and at once when somebody takes a message of its key.
- **FR-017**: Cancelling a taken message MUST answer `Requested`, as for one a handler runs. From then on `ExtendAsync` MUST answer the
  error `queue.cancelled`. A message completed all the same MUST be done; after anything else it MUST be cancelled.
- **FR-018**: A pause of the queue MUST hold for `TakeAsync` and for nothing else of this interface. The limits of calls, priority and
  weight do not apply to such a queue. A message sent to it for a role MUST be refused.
- **FR-019**: In a tenant every call MUST reach that tenant's messages only, and under a store per tenant the tenant's store.
- **FR-020**: Every other rule and tool of a queue MUST hold for such a queue: `IQueue<T>`, `Key`, `InOrder`, `OneWaiting`,
  `BringForwardAsync`, dead messages, `IQueueControl`, the metrics of what was started, retried and ended, and `host.Queues` in tests.
- **FR-021**: A package that builds a layer MUST be able to do the same without a message type, by name, key and id, and MUST learn of
  each end through `EndedAsync`.
- **FR-022**: It MUST work on PostgreSQL and SQLite, with and without EF Core, and with Native AOT.

### Device commands on the queue

- **FR-023**: A command MUST be a message of the queue `devices.command` with the command's id and the device as its key. Order, one at a
  time, expiry and the end of a command that was not reported MUST come from the queue. `Elarion.Devices` MUST keep the record of a
  command, which says its state, arguments, outcome and times, and MUST write it in the transaction in which the message changes.
- **FR-024**: `IDeviceCommands`, `Expires`, `RunsFor` and `Replace` of a command, the states, the limits, the errors,
  `DeviceCommandEnded`, the operations of the Devices module and the device protocol MUST stay as they are
  ([spec 0121](0121-device-protocol.md)), except for FR-026. The names of [spec 0144](0144-client-commands.md) came after. A command may cost two statements more than before (SC-002 of
  spec 0121).
- **FR-025**: `AddElarionPostgreSqlDevices()` MUST bring what it needs of the queue. A host that has queues already MUST NOT have to
  change anything.
- **FR-026**: Two units of work that send a command to the same device wait for each other's commit, as every two that send to one key in
  order do. One unit of work MUST be able to send to 5,000 devices on a PostgreSQL with its default settings. The documentation MUST say
  that more need several units of work.

## Success criteria

- **SC-001**: The existing tests of the behavior of device commands and of the device protocol pass without a changed expectation.
- **SC-002**: `Elarion.Devices` has no statement left that decides which command is next or that one is overdue.
- **SC-003**: 5,000 commands sent within 1.3 seconds to 5,000 linked devices of one node arrive within half a second, half of them within
  0.3 seconds, measured as the [published numbers](../docs/capabilities/devices.mdx) are.
- **SC-004**: While twelve clients send to 5,000 keys messages that expire after a second and four nodes end them, no transaction ends in
  a deadlock, and 30 seconds after the last send no expired message is left.
- **SC-005**: An application connects a worker in another place with a message type and two operations of its own, and no table.

## Out of scope

- **A ready protocol or client for workers outside.** The application writes the two operations, because who may take which work and what
  a result looks like is its own. When several applications have written the same ones, a package can hold them.
- **Waiting inside `TakeAsync` until work arrives.** The consumer asks again, or the application rings it over what it has: a connection,
  a client event, Web Push. Devices have their link for that.
- **Batches of a handler outside.** `Max` takes several, and each ends by itself.
- **Configurations of devices.** One is a state the device should have, not work: only the newest counts, and it never ends.
- **Client calls** ([ADR-0282](../docs/decisions/0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md)). They are
  never stored.
- **An expiry for jobs and integration events.** A job is asked for by somebody who follows it, and an event has happened. The queue can
  carry it when one of them needs it.
- **Device commands in memory.** `AddElarionInMemoryDevices()` stays a stand-in for tests with the same visible rules, without a queue.

## Decisions

- [ADR-0291](../docs/decisions/0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md): a queue has consumers
  outside the application, and device commands are one.
- **A send waits for another send to the same device** (FR-026). It is the price of an order that is right on several nodes: commands go
  out in the order in which they were committed.
- **Taking and listing what is taken are two calls** (FR-010, FR-012). If `TakeAsync` gave out again what the consumer already has, a
  program with two threads under one name would do everything twice.
