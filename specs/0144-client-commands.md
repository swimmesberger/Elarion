---
type: Specification
title: "Spec 0144: Tell a client to do something once, also when it is away"
description: "An application sends a command to a principal, such as a kiosk or an edge agent; the client gets it over its connection or when it asks, and the application learns how it ended. Device commands use the same block and look the same as before."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T15:00:00Z }
status: stable
---
# Spec 0144: Tell a client to do something once, also when it is away

## Intent

The baseline is [Device commands](../docs/capabilities/devices.mdx), [Connections](../docs/capabilities/connections/index.mdx) and
[Queues](../docs/capabilities/queues.mdx). An application can tell a device to do something once: the command waits while the device is
off, expires, and ends with an outcome the application can read. Only a device can be told so, although nothing in that sentence is about
devices. An application with kiosks or edge agents of its own writes the table, the order and the expiry again. After this change
these are a building block, the **client command**, which is to a [client call](0133-client-calls.md) what a letter is to a phone call. The
block keeps the command, says which one is next and notes how it ended. How a command gets to its client is for whoever serves that
client. `Elarion.Devices` is the first to do so: it keeps its device link, its checks, its event and its page, and an application with
devices changes the name of an attribute and of a few types. Device commands are on `main` and in no release, so no database and no
application has to be carried over.

```csharp
[ClientCommand("kiosk.update", Expires = "12h", RunsFor = "30m")]
public sealed record UpdateKiosk(string Version) : IClientCommand<KioskUpdated>;

// In the unit of work of a handler. The kiosk gets it at once, or when it is switched on within twelve hours.
Result<Guid> sent = await commands.SendAsync(kiosk.PrincipalId, new UpdateKiosk("4.2"), cancellationToken: ct);    // IClientCommands

// In the codec of the kiosk's connection.
await foreach (var command in inbox.WatchAsync(principalId, ct)) await socket.SendTextAsync(Write(command), ct);   // IClientCommandInbox

// When it ended.
[ConsumeEvent]
public async ValueTask HandleAsync(ClientCommandEnded e, CancellationToken ct) {
    if (e is { Name: "kiosk.update", State: ClientCommandState.Expired }) { … }
}

// A device: only the attribute has another name.
[ClientCommand("valve.open", Expires = "2m")]
public sealed record OpenValve(int Seconds) : IDeviceCommand<Valve, ValveOpened>;
```

What to use when the server has something to say or to give:

| | Client event | Client call | Client command | Message for an outside consumer |
|---|---|---|---|---|
| Says | Something changed | Answer me now | Do this once, also later | Here is work, whoever takes it |
| To | Everybody who subscribed | One connected client | One principal, named by the sender | Any consumer that asks |
| A client that is away | Reads again when it returns | Is not asked | Gets it when it returns, unless it expired | Asks when it returns |
| Arrives | At most once | At most once | At least once, with the same id | At least once, with the same id |
| Is tried again when it failed | No | No | No: how it ended is the answer | Yes, up to its attempts |
| Afterwards | Nothing | The answer | A record with its outcome, for a time | Nothing |

## User scenarios

### An application tells a client to do something (P1)

- Given a kiosk that watches for commands, when a handler sends `UpdateKiosk` and commits, then the kiosk gets it on whichever node it is
  connected, and `ClientCommandEnded` is published once with its outcome.
- Given the handler rolls back, then the kiosk never hears of it.
- Given a kiosk that is off, when it is switched on within the twelve hours, then it gets the command, and after them it never does and the
  command ends as `Expired`.
- Given three commands in a row, then the kiosk gets the second when the first has ended.
- Given a connection that breaks after the kiosk did it and before it said so, when the kiosk is back, then it gets the command again under
  the same id.
- Given a kiosk that said `Running` and died, when the time it may run is over, then the command is `Expired` and the next one follows.

### A client that only asks (P1)

- Given an agent without a connection, when an operation of the application reports for it how the last command ended and takes the next,
  then it gets the same commands in the same order as over a connection.
- Given a report that arrives twice because the first answer was lost, then the operation can tell that the second changed nothing, and
  does not write its own data twice.

### Tenants do not meet (P1)

- Given two tenants that each send a command to a principal with the same id, then neither waits for the other, and each client gets the
  command of its own tenant only.
- Given work in the system scope that names a tenant, when it sends, then the client in that tenant gets the command.

### Commands to devices stay as they are (P1)

- Given firmware written for the device protocol of today, when the application is updated, then it needs no change.
- Given an operator with the page of the module `Devices`, then the page shows and cancels commands of devices, and of nothing else.
- Given a handler that passes a device command to `IClientCommands`, then it does not compile.

### An application tests without a client (P2)

- Given a test host without a database, when the handler under test sends a command, then the test takes it and reports an outcome.

## Requirements

### Declare and send

- **FR-001**: `[ClientCommand(name)]` on a record that implements `IClientCommand` or `IClientCommand<TResult>` MUST declare a command, with
  `Expires`, `RunsFor` and `Replace` as `[DeviceCommand]` has them today. The registration and the JSON metadata MUST be generated.
- **FR-002**: The build MUST refuse, as `ELCMD001`, what `ELDEV002` refuses today, for client commands and for device commands. Two client
  commands of one name MUST be refused in one assembly by the build and in one host at its start.
- **FR-003**: `IClientCommands.SendAsync(principalId, command)` MUST store the command in the caller's unit of work and answer its id. It
  MUST answer `client.commands_full` when 100 commands of the principal are open, and throw when the arguments are larger than 16 KB. It
  does not know whether such a principal exists, which the documentation MUST say.
- **FR-004**: Every command MUST expire: after two minutes unless its declaration or the call says otherwise, from five seconds to 30
  days. Once a client says it is running, it MUST expire after `RunsFor`, ten minutes unless set, instead.
- **FR-005**: A command MUST be in one of the states `Waiting`, `Sent`, `Running`, `Succeeded`, `Failed`, `Expired` and `Cancelled`, and
  MUST NOT leave one of the last four.
- **FR-006**: A principal MUST get its commands one at a time, in the order in which they were committed.
- **FR-007**: `Replace` MUST cancel the principal's waiting commands of the same name. `CancelAsync` MUST cancel a command that is
  `Waiting`, and answer `client.command_sent` for one that was sent or has ended.
- **FR-008**: `IClientCommands` MUST read a command by its id, its result in the declared type, and the commands of a principal in pages,
  the newest first. It MUST answer `client.command_not_found` for an unknown one, and for its result `client.command_open` before the end
  and `client.command_unsuccessful` after another end than `Succeeded`.
- **FR-009**: The end of a command MUST publish `ClientCommandEnded` once, as an integration event in the transaction that notes the end,
  with its id, principal, name, state, result, error and time.
- **FR-010**: The end of an expired command MUST be noted at most 60 seconds late, also when its client never returns. Ended commands MUST be
  deleted after `ClientCommandsOptions.Retention`, 90 days unless set.
- **FR-011**: Neither arguments nor results MUST be written to a log or a trace. How a command ended and how long that took MUST be in a
  metric with the command's name. The documentation MUST say that both are stored in the clear.

### Whose command it is

- **FR-012**: A command MUST belong to a principal in a tenant, or to one in no tenant. The order, the limit of FR-003,
  `Replace`, what a client is given and what it can report on MUST be those of that pair, so that commands to the same principal id in two
  tenants have nothing to do with each other.
- **FR-013**: The tenant MUST be the caller's. A caller in no tenant or in the system scope MUST be able to name one with
  `ClientCommandOptions.TenantId`; a caller in a tenant that names another MUST be refused. Under a store per tenant a command without a
  tenant MUST be refused. `IClientCommands` MUST show and cancel for a caller in a tenant only that tenant's commands, and for one in no tenant or
  in the system scope every command of the database, each with its tenant.
- **FR-014**: `ClientCommandEnded` MUST be consumed in the tenant of the command.

### Bring it to the client

- **FR-015**: `IClientCommandInbox.TakeAsync(principalId)` MUST answer the command that is next for a principal of the caller's tenant, with its
  id, name, arguments, expiry and `RunsFor`, or nothing. It MUST answer a command that was sent or is running again, under the same id,
  until it ends, and MUST NOT answer one whose time is over. The documentation MUST tell authors of a client to remember the last id and its
  outcome.
- **FR-016**: `IClientCommandInbox.WatchAsync(principalId)` MUST answer the same as an asynchronous stream: first the command that is next, then
  each one that follows, on whichever node it was sent. A command MUST be answered at most 60 seconds after it became the next one, also when
  a hint was lost.
- **FR-017**: `WatchAsync` MUST work outside the caller's unit of work, in the tenant the caller had when it began, and MUST hold no connection to
  the database while it waits. When the database fails it MUST be logged and tried again; the stream MUST end only with its cancellation
  token. A node on which nobody watches MUST send no statement for it.
- **FR-018**: The documentation MUST say that two connections of one principal that both watch both get the command, that a command therefore is
  for a principal that stands for one program, and that `SingleConnectionPerPrincipal` keeps one per node.
- **FR-019**: `IClientCommandInbox.ReportAsync(principalId, report)` MUST take `Running`, `Succeeded` with a result, or `Failed` with an error, over
  any connection and any operation of the principal, in the caller's unit of work. It MUST answer the command when the report changed it, and
  nothing when it did not: because the command has ended, was reported so before, or is another principal's. A result over 16 KB of JSON or
  an error over 500 characters MUST be refused with `client.report_invalid`.

### The package

- **FR-020**: The contracts MUST be in `Elarion.Abstractions`. The package `Elarion.ClientCommands` MUST bring the implementation for PostgreSQL, with
  and without EF Core, under a store per tenant and with Native AOT, and what it needs of the queue. A host composed with `AddElarion` that
  names PostgreSQL MUST have it by referencing it; another one calls `AddElarionPostgreSqlClientCommands()`.
- **FR-021**: A host that declares a client command and has no implementation, as on SQLite, MUST be refused at its start with a message that says
  what to register. Device commands MUST NOT count as such a declaration.
- **FR-022**: Client commands MUST be messages of the queue `clients.command`, which an operator can pause. At least one node has to run the
  queue's worker, which the documentation MUST say.
- **FR-023**: `AddElarionInMemoryClientCommands()` MUST follow this spec for tests, except where it speaks of several nodes, units of
  work, the database or integration events.

### Devices

- **FR-024**: `[DeviceCommand]` MUST be replaced by `[ClientCommand]`. `DeviceCommandState`, `DeviceCommandLimits`, `DeviceCommandQuery`,
  `DeviceCommandReport` and `DeviceCommandToRun` MUST be replaced by `ClientCommandState`, `ClientCommandLimits`, `ClientCommandQuery`,
  `ClientCommandReport` and `ClientCommandToRun`. They are in no
  release, so the changelog MUST describe only the new names.
- **FR-025**: Everything else an application sees of device commands MUST stay: `IDeviceCommands` with all its calls and errors, `IDeviceCommand<TKind>`
  and `IDeviceCommand<TKind, TResult>`, `DeviceCommandOptions`, `SentDeviceCommand`, `DeviceCommandPage`, `DeviceCommandEnded`, the names of commands per
  kind, the retention, the queue `devices.command`, the operations, the page and `devices.changed`.
- **FR-026**: `IClientCommands` and `IClientCommandInbox` MUST NOT show, take, cancel or end a command to a device, and `IDeviceCommands` MUST NOT do so
  with any other. `IDeviceCommand` MUST NOT be an `IClientCommand`.
- **FR-027**: The device protocol, its test vectors, `Elarion.Devices.Client`, the device link and `IDevices.TakeOpenWorkAsync` MUST behave as before.
  A device for which a newer configuration and a command are open MUST get the configuration first, also when both were committed while
  the server was looking.
- **FR-028**: `AddElarionPostgreSqlDevices()` and `AddElarionInMemoryDevices()` MUST need no further registration, whatever the host registers for
  client commands.

## Success criteria

- **SC-001**: An application with a client of its own tells it to do something and reads how it ended with one declaration, one line to send, one
  loop to deliver and one call to report, and without a table.
- **SC-002**: The rules of a command, which is next, when it expires, how it ends and how long it is kept, exist once.
- **SC-003**: The existing tests of what an application, a device, its firmware and an operator see of device commands pass with no other change
  than the names of FR-024.
- **SC-004**: 5,000 commands sent within 1.3 seconds to 5,000 linked devices of one node arrive within half a second, half of them within 0.3
  seconds, measured as the [published numbers](../docs/capabilities/devices.mdx) are.
- **SC-005**: A command to a device costs no round trip to the database more than today, except where FR-027 has to look twice, and an idle fleet of
  linked devices no statement more.

## Out of scope

- **Carrying over device commands from a database of `main`.** Such a database is one of a developer, who creates it again.
- **Commands to a person's browser.** Elarion ships no connection for browsers, and of several pages nobody can say which one is to act.
  Something a person is to see is a client event or a [Web Push](../docs/capabilities/web-push.mdx) message.
- **A ready protocol for clients that are not devices**: names of messages, a hello, a client library. The codec is the application's.
- **An interface for other packages** to put their own checks and data on the block, as devices do. Devices use what is internal; the second
  package that needs it will show what it has to look like.
- **Whether a principal exists, and who may command it.** That is the application's, as with client calls.
- **Trying a command again, several at once for one principal, commands to a group, progress and partial results.**
- **Operations and a page for operators** of client commands.
- **One queue for each kind of client.** All client commands are paused together, apart from those of devices.

## Decisions

- [ADR-0293](../docs/decisions/0293-client-commands-are-a-block-and-devices-keep-what-speaks-of-a-device.md): client commands are a block, and
  devices keep what speaks of a device.
- [ADR-0282](../docs/decisions/0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md),
  [ADR-0280](../docs/decisions/0280-a-device-is-told-by-rows-over-one-address.md) and
  [ADR-0291](../docs/decisions/0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md): what this builds on.
- **A principal alone does not say whose command it is** (FR-012, FR-013). For a device the registry knows the tenant. The block has no registry, so
  the sender's scope says it, by the rule the queue has for its messages.
