---
type: Specification
title: "Spec 0121: What a device should be like, what it should do, and how it is told"
description: "A device gets the newest version of a configuration the application keeps, commands that expire and end with one event, and one documented protocol, JSON-RPC 2.0 over a WebSocket or over HTTP for a device that sleeps, with a .NET client that is also the simulator."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: stable
---
# Spec 0121: What a device should be like, what it should do, and how it is told

## Intent

The baseline is the published page [Devices](../docs/capabilities/devices.mdx). An application knows its devices, who they
are and whether they are there, but it still invents how to talk to them: a message format, a table for wishes a device has
not heard yet, a rule for the valve that was told to open while it was off, and firmware code for all of it. After this
change the application says two things, in the unit of work of its handler: **this device's configuration changed**, and **do
this once**. Elarion brings both to the device over the **device protocol**, whether it holds a connection, comes back
tomorrow or only wakes up twice a day, and says what became of them. The protocol is a document a firmware author can
implement without knowing Elarion, and `Elarion.Devices.Client` speaks it for devices written in .NET and for tests. It is
the fourth slice of [Devices](../docs/devices.md).

```csharp
[DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
public sealed class Valve : IDeviceKind<ValveStatus>, IConfiguredBy<ValveConfigurationSource>;

// The application keeps the content and answers it when a device needs it.
public sealed class ValveConfigurationSource(ISqlSession db) : IDeviceConfigurationSource<ValveConfiguration> {
    public ValueTask<Result<ValveConfiguration>> GetAsync(DeviceIdentity device, CancellationToken ct) { … }
}

[ClientCommand("valve.open", Expires = "2m")]
public sealed record OpenValve(int Seconds) : IDeviceCommand<Valve, ValveOpened>;

// A handler, in its unit of work.
await configurations.ChangedAsync(valve.Id, ct);
var sent = await commands.SendAsync(valve.Id, new OpenValve(30), cancellationToken: ct);

// The host: one address for every device.
app.MapElarionDeviceProtocol("/device");
```

## User scenarios

### An operator opens a valve (P1)

- Given a connected valve, when a handler sends `OpenValve` and commits, then the valve gets it within a second on any number
  of nodes, and `DeviceCommandEnded` is published once with its result.
- Given the handler rolls back, then the valve never hears of it.
- Given the valve is off and returns after ten minutes, then the command has expired, the valve does not open, and
  `DeviceCommandEnded` says `Expired`.
- Given the link breaks after the valve opened and before it said so, when it returns within the two minutes, then it gets the
  command again under the same id, answers from memory without opening twice, and the command ends as `Succeeded`.
- Given three commands in a row, then the valve gets the second when the first has ended.

### The configuration of a device changes (P1)

- Given a connected device, when the application changes three values in three handlers, then the device ends with the newest
  content, and an earlier version never arrives after a later one.
- Given a device that was off for a month, when it says hello, then it gets the newest configuration and none in between.
- Given a device that cannot apply a version, then the operator sees the error beside the version, and the device keeps the one
  it had.
- Given a device whose memory was erased, when it says hello without a version, then it gets the configuration.

### A sensor that sleeps (P1)

- Given a sensor that wakes every six hours, when it sends one hello over HTTP with its status, then the answer has the time,
  the configuration if it is newer, and the oldest open command; a second request with the outcome gets the next one.

### A firmware author implements the protocol (P1)

- Given the published page and the test vectors alone, when an author writes a device in C, then it pairs, connects, applies a
  configuration, runs a command and reports, against a host with one line of code for devices.
- Given firmware that is three years older than the server, when the server sends fields it does not know, then it works on.

### A whole fleet returns (P2)

- Given 500 devices on a node that restarts, then their links end with a status that says come back, and the devices of
  `Elarion.Devices.Client` spread their return over the time the server named.

### An application tests without hardware (P2)

- Given a test host, when a simulated device of `Elarion.Devices.Client` pairs, connects and answers commands, then the test
  sees what a real device would cause, without a network.

## Requirements

Configuration:

- FR-001: A device kind that implements `IConfiguredBy<TSource>` MUST have a configuration, whose content `TSource`, an
  `IDeviceConfigurationSource<TConfiguration>`, answers in a scope of the device's tenant; the registration MUST be generated,
  and `ELDEV001` MUST refuse a source that does not implement the interface once.
- FR-002: `IDeviceConfigurations.ChangedAsync` MUST raise the version wanted of one or of many devices in the caller's unit of
  work. It MUST fail with `device.not_found` for a device the caller does not see and with `device.not_configured` for one
  whose kind has no configuration, and then change none.
- FR-003: A device of a kind with a configuration MUST have version 1 wanted before the first change, so that it gets the
  content without anybody asking.
- FR-004: The content sent MUST NOT be older than the version it is sent with, and one link MUST NOT send a lower version
  after a higher one.
- FR-005: A device that applied a version lower than the one wanted, or none, MUST get the newest one: on a link after its
  hello and after each change, over HTTP in the answer.
- FR-006: When a device says it applied a version higher than the one wanted, as after a restored backup, the version wanted
  MUST become higher than it. A version above 2^53 - 1 MUST be refused.
- FR-007: The state of a configuration MUST be readable: the version wanted, the version applied and when, and the version that
  failed with its error. A failed version MUST add an entry to the device history, and MUST NOT be sent again on the same link.
- FR-008: A source that fails, or answers more than 48 KB of JSON or no JSON object, MUST NOT end the link or fail the
  device's call; it MUST be logged and asked again within a minute.
- FR-009: The content of a configuration MUST NOT be stored by Elarion, nor written to a log.

Commands:

- FR-010: `[ClientCommand(name)]` ([spec 0144](0144-client-commands.md)) on a record that implements `IDeviceCommand<TKind>` or `IDeviceCommand<TKind, TResult>` MUST
  declare a command; the build MUST refuse a name that is not of the form of a kind, a duration it cannot use, and two
  declarations of one name for one kind in one assembly (`ELCMD001`).
- FR-011: `IDeviceCommands.SendAsync` MUST store the command in the caller's unit of work and answer its id. It MUST fail with
  `device.not_found`, with `device.state` for a device that is not `Active`, with `device.command_unsupported` for a device of
  another kind, and with `device.commands_full` when 100 commands of the device are open.
- FR-012: Every command MUST expire: after two minutes unless its declaration or the call says otherwise, from five seconds to 30
  days. An expired command MUST NOT be sent, nor one with less than a second left, which expires then.
- FR-013: A command MUST be in one of the states `Waiting`, `Sent`, `Running`, `Succeeded`, `Failed`, `Expired` and
  `Cancelled`, and MUST NOT leave one of the last four.
- FR-014: A device MUST get its commands one at a time in the order they were sent: the next one after the one before ended.
- FR-015: A command that was sent and has not ended MUST be sent again, with the same id, when the device says hello, on
  whichever node and way.
- FR-016: Once a device says a command is running, the command MUST expire after the time its declaration gives for running
  (`RunsFor`, ten minutes unless set) instead.
- FR-017: A result MUST be accepted over any link and over HTTP. It MUST be a JSON value of at most 16 KB, and an error a text
  of at most 500 characters. What a device says about a command that has ended, or that is not its own, MUST change nothing
  and MUST NOT fail its report.
- FR-018: The end of a command MUST publish `DeviceCommandEnded` once, as an integration event in the transaction that notes
  the end, in the tenant of the device.
- FR-019: The expiry of a command MUST be noted at most 60 seconds late, also when its device never returns.
- FR-020: With `Replace` on the declaration, sending a command MUST cancel the device's waiting commands of the same name.
- FR-021: A command that is `Waiting` MUST be cancellable; one that was sent MUST be refused with `device.command_sent`.
- FR-022: A command MUST be readable by its id with its result in the declared type, and the commands of a device in pages, the
  newest first. Ended commands MUST be deleted with the device history's retention.
- FR-023: The arguments of a command MUST be at most 16 KB, or `SendAsync` throws; they are stored in the clear, which the
  documentation MUST say.

The protocol:

- FR-024: `MapElarionDeviceProtocol(pattern)` MUST serve the device protocol at one address: a WebSocket with the subprotocol
  `elarion.device.v1`, the **device link**, and single JSON-RPC 2.0 requests by `POST`. It MUST authenticate a device by its
  token itself, whatever the host's default scheme and fallback policy are.
- FR-025: A request without a valid credential MUST be answered `401` and one of a blocked device `403`, before any message,
  except the method `devices.pair` by `POST`, which needs none.
- FR-026: `devices.pair` MUST pair a device as `IDevices.PairAsync` does, and MUST be available on no other way.
- FR-027: `devices.hello` MUST take what a report takes and the applied configuration version, and MUST answer the server's
  time, the interval to report at, the largest message, and the time to spread a return over.
- FR-028: `devices.report` MUST take the fields of spec 0120 FR-018, a failed or applied configuration version, and the state of
  a command, all in one unit of work.
- FR-029: Over HTTP the answers of `devices.hello` and `devices.report` MUST hold the configuration, if it is newer, and the
  command that is next. On a link the server MUST send them as the notifications `device.configure` and `device.command`, with
  the same fields, once the device said hello.
- FR-030: `devices.replaceToken` MUST replace the token of the calling device as `IDevices.ReplaceTokenAsync` does.
- FR-031: Every other method MUST be an operation of the application that is available over connections, run as the device, with
  the permissions of its kind's role; a method that is not available MUST be answered `-32601`.
- FR-032: A device MUST have one link in the whole application. A newer one MUST end the older on whichever node within 60
  seconds, normally at once, with status `4001`, and a report that arrives over the older one afterwards MUST change nothing.
- FR-033: A link MUST answer requests in the order they arrived, MUST NOT answer notifications, and MUST refuse batches.
- FR-034: Both sides MUST ignore fields they do not know. A server MUST NOT remove or change the meaning of a field within
  `v1`.
- FR-035: Times in the protocol MUST be Unix milliseconds and durations whole seconds.
- FR-036: A message MUST be at most 64 KB unless the host says otherwise; a larger one MUST end the link with `1009`, and get
  `413` over HTTP.
- FR-037: A server that stops MUST end its links with `1012`. The hello MUST tell a device the time within which to return at a
  random moment, 30 seconds unless the host sets it.
- FR-038: While the store of a device's tenant is not available, the protocol MUST answer `503` with `Retry-After`, and a link
  MUST NOT be opened.
- FR-039: The protocol MUST be published as a page with each message and an example, and as a file of test vectors that the
  tests of the server and of the client run.

The module:

- FR-040: `devices.get` MUST also answer the state of the configuration, and the module MUST have `devices.commands.list` and
  `devices.commands.cancel`; `devices:read` MUST hold the first and `devices:operate` both.
- FR-041: `devices.changed` MUST also be sent when a configuration was applied or failed and when a command was sent or changed
  its state, naming the device only.
- FR-042: No operation of the module MUST send a command by name: what a command does is the application's to permit.

The client:

- FR-043: `Elarion.Devices.Client` MUST pair, hold a link, poll, report, call operations, apply configurations and run commands
  by callbacks, without a database, a host or reflection.
- FR-044: The client MUST return after a lost link at a random moment within the server's spread, wait longer after each failure
  up to five minutes, and MUST NOT return by itself after `4001`, `401` or `403`.
- FR-045: The client MUST answer a repeated command from memory, and MUST let the device keep that memory across a restart.
- FR-046: The client MUST accept another way to open its connections, so that a test needs no network.

Existing hosts:

- FR-047: `Elarion.Devices` MUST hold the PostgreSQL store; the package `Elarion.Devices.PostgreSql` MUST be gone and
  `AddElarionPostgreSqlDevices()` MUST stay.
- FR-048: Under a store per tenant, configuration versions and commands MUST be in the tenant's store, and commit with the
  tenant's data.
- FR-049: An application that keeps its own protocol MUST be able to use configurations and commands from C#: hold a
  link, be given what is open for the device, and report what became of it.
- FR-050: `AddElarionInMemoryDevices()` MUST follow this spec except where it speaks of several nodes, units of work, the
  database or integration events.

## Success criteria

- SC-001: An application with devices has no message format, no connection code and no table of pending wishes.
- SC-002: A command to a connected device costs at most six statements beyond the caller's own, and an idle fleet of 1,000
  links at most three statements per node and 30 seconds, for each store, besides those of spec 0120 and of the queue's worker: the
  numbers of its links, what is open for them, and the commands whose time is over. It was four statements before
  [spec 0142](0142-queue-consumers-outside-the-application.md), which takes and ends the command's message beside its record.
- SC-003: One node holds 5,000 links in the measurement of the plan, and answers all of them after a restart within two
  minutes.
- SC-004: The firmware side of the protocol needs one stored number, one stored id with its outcome, and no response of its own
  to any message of the server.

## Out of scope

- A live call that waits for the device's answer while a person watches. It exists for an application's own protocol
  (`IClientConnectionSink.InvokeAsync`) and comes to the device protocol when somebody needs it: [spec 0133](0133-client-calls.md).
- Commands without a declaration, and commands to a group of devices.
- Bytes on the link: photos and firmware use HTTP with the same token.
- A device key (HMAC) on the device protocol. The protocol asks for TLS.
- Firmware updates: slice 6 of [Devices](../docs/devices.md). The page for operators: slice 5.
- MQTT, CoAP and binary encodings.
- A C library.

## Decisions

- [ADR-0280](../docs/decisions/0280-a-device-is-told-by-rows-over-one-address.md): the rows, one command at a time, notifications
  instead of calls, one address, the link number.
- [ADR-0270](../docs/decisions/0270-a-silent-device-is-marked-offline-once.md),
  [ADR-0269](../docs/decisions/0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md),
  [ADR-0225](../docs/decisions/0225-the-job-row-is-the-one-durable-wake-up.md): what this builds on.
