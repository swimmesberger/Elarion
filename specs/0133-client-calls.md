---
type: Specification
title: "Spec 0133: Ask a connected client and get its answer now"
description: "An application asks one connected client, a device, a browser page or a machine on TCP, and gets the typed answer within seconds, or hears that it is not connected; a call is never kept for later, never repeated, and reaches a connection on any node."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T14:00:00Z }
status: stable
---
# Spec 0133: Ask a connected client and get its answer now

## Intent

The baseline is the published page [Connections](../docs/capabilities/connections/index.mdx). A connection can carry a question from the
server to its client, `IClientConnectionSink.InvokeAsync`, but only on the node that holds the connection, by a name written at each
call, and with exceptions that do not say whether the client can have acted. And the one protocol Elarion ships for a connection, the
[device protocol](../docs/reference/device-protocol.mdx), has no such question at all. After this change an application declares a **client
call** and asks one connected client, whatever it is and on whichever node, and gets the typed answer or an error that says what is known.
Nothing is kept for later and nothing is sent twice. The client call is a building block: it knows connections and principals, and what a client
is, who may ask it and when belongs to the layer above. Devices are its first user: the device link carries client calls as plain JSON-RPC requests,
and `Elarion.Devices` adds what the registry of devices knows, that somebody may not see a device and that it can be blocked.

```csharp
[ClientCall("mower.scan", Timeout = "15s")]
public sealed record ScanForMowers(int Seconds) : IClientCall<FoundMowers>;

// Any connected client: the one a connection id names, or one of a principal.
Result<FoundMowers> found = await calls.CallAsync(ClientCallTarget.Connection(id), new ScanForMowers(10), cancellationToken: ct);

// A device the caller sees, by its device id.
Result<FoundMowers> found = await deviceCalls.CallAsync(gateway.Id, new ScanForMowers(10), cancellationToken: ct);
```

What to use when the server has something to say:

| | Client event | Device command | Client call |
|---|---|---|---|
| Says | Something changed | Do this once, also later | Answer me now |
| To | Everybody who subscribed | One device | One connected client |
| A client that is away | Reads again when it returns | Gets it when it returns, unless it expired | Is not asked |
| Arrives | At most once | At least once | At most once |
| The caller | Does not wait | Does not wait | Waits for the answer |

## User scenarios

### Somebody looks at a page and asks the device (P1)

- Given a connected gateway, when a handler calls `ScanForMowers`, then it gets the mowers the gateway answered.
- Given a gateway without power, whose link has ended, when a handler calls it, then it hears `client.not_connected` within two seconds,
  and the gateway hears nothing of it when it returns.
- Given a gateway connected to another node than the one that serves the page, then the call works the same.
- Given a gateway that cannot do it, when it answers with an error, then the handler gets `client.call_failed` with the gateway's words.

### Any connection can be asked (P1)

- Given an application with a codec of its own that implements `InvokeAsync`, on a WebSocket or on TCP, when a handler makes a client call, then
  the codec encodes it and its answer reaches the handler, also from another node, without a change of the codec.
- Given a person with two browser pages, each with a connection, when a handler asks the connection a request came from, then that page
  answers and not the other.
- Given a connection whose protocol has no questions, then the handler hears `client.call_unsupported`.

### Something goes wrong on the way (P1)

- Given a connection that breaks after the call went out, then the handler hears `client.no_answer` as soon as the server knows of the break,
  and the call is not sent again over the next connection.
- Given a client that answers after the time is over, then the handler has got `client.no_answer`, and the late answer changes nothing.
- Given a caller that goes away before the call was sent, then the client never gets it.

### Firmware is a small client (P1)

- Given a device that is answering a call, when a second one is made, then the device gets it after the first ended, if there is time left,
  and otherwise its caller hears `client.busy`.
- Given a device that runs a long command, when a call is made, then the device gets the call at once.
- Given firmware that answers calls and does not know this one, then the handler hears `client.call_unsupported` at once.
- Given firmware written before client calls existed, then everything it did works on, and a call to it ends with `client.no_answer`.

### An application tests without hardware (P2)

- Given a simulated connection, or a simulated device of `Elarion.Devices.Client` with a callback for the call, when the handler under test
  makes the call, then it gets what the test answers, without a network.

## Requirements

Declare and call, for every connection. FR-001 to FR-019 MUST hold without `Elarion.Devices`:

- FR-001: `[ClientCall(name)]` on a record that implements `IClientCall<TResult>` MUST declare a call; one that answers nothing has `Unit` as its
  result. The registration MUST be generated.
- FR-002: The build MUST refuse, as `ELCALL001`, a name that is not 1 to 64 lowercase letters, digits, `-` and `.` starting with a letter, one
  that begins with `device.` or `devices.`, a time it cannot use, a type that does not implement the interface once, and a name
  the assembly has twice. Two assemblies with one name MUST stop the host at its start.
- FR-003: `IClientCalls.CallAsync` MUST answer the result in its declared type, without the caller naming that type.
- FR-004: The target MUST be a connection id or a principal id. For a principal with several connections exactly one of them MUST be asked; which one
  is not promised, and the documentation MUST say to use the connection id where it matters.
- FR-005: A call MUST end within its time, ten seconds unless its declaration or the caller says otherwise, from one to 60 seconds. The time MUST
  include every wait: for another node, for a turn and for the client.
- FR-006: `CallAsync` MUST throw while the caller's unit of work has an open transaction, and the message MUST name `[NoTransaction]`: a transaction is
  not to stay open for as long as a client thinks, and a rollback does not undo what the client did.
- FR-007: The arguments of a call MUST be at most 16 KB as JSON, or `CallAsync` throws.

What the caller hears:

- FR-008: A call that fails MUST fail with one of these codes, and the ones in the first group MUST mean that the client did nothing of it:

  | Code | Meaning |
  |---|---|
  | `client.not_connected` | No node has such a connection that is ready for calls |
  | `client.busy` | Other calls took the whole time, or too many wait already |
  | `client.call_unsupported` | The connection's protocol has no calls, or the client answered that it does not know this one |
  | | |
  | `client.call_failed` | The client answered with an error, which the message holds |
  | `client.no_answer` | It was sent, and no usable answer came: the client may have done it |

- FR-009: `client.not_connected` MUST be answered within two seconds on any number of nodes, and MUST NOT be answered for a client whose
  connection is ready, whatever its presence says.
- FR-010: When the connection ends while a call is out, the call MUST end with `client.no_answer` as soon as its node knows of the end, without
  waiting for the rest of its time.
- FR-011: An answer that is larger than 16 KB or not of the declared type MUST end the call with `client.no_answer`, and MUST be logged with the
  call's name and without its content. The error of a client MUST be cut to 500 characters.
- FR-012: The documentation MUST say that an answer is input from outside, as a request is, and is to be checked like one.

Delivery:

- FR-013: A call MUST be sent at most once, and MUST NOT be sent after it ended for its caller, be it by its time or by cancellation. Cancelling a
  call that was sent MUST end only the wait.
- FR-014: Without a further package a call MUST reach the connections of its own node. With `Elarion.Connections.PostgreSql` it MUST reach those of
  every node, under a store per tenant as well. No setting names the nodes.
- FR-015: A host that serves connections, runs on several nodes and lacks that package MUST be told so in the documentation of
  `client.not_connected`. `Elarion.Devices` MUST bring the package along.
- FR-016: A codec that implements `IClientConnectionProtocol.InvokeAsync` today MUST be reachable without a change. It MUST be able to say "not
  ready", "busy", "unknown" and "failed", so that the caller hears the code of FR-008.
- FR-017: Whatever Elarion writes down to bring a call to another node MUST be gone ten minutes after the call at the latest, also when a node was
  killed.
- FR-018: Neither arguments nor answers MUST be written to a log or a trace; the call's name, how it ended and how long it took MUST be in a
  trace span and a metric. The documentation MUST say that both pass through the database in the clear when two nodes are involved.
- FR-019: `IClientConnectionSink.InvokeAsync` MUST stay as it is, for code that holds a connection.

Devices:

- FR-020: `IDeviceCalls.CallAsync` MUST take a device id, answer `device.not_found` for a device the caller does not see and `device.state` for one that
  is not `Active`, and otherwise behave as a client call to that device's connection.
- FR-021: A device that only polls MUST be answered as `client.not_connected`, also while its presence is `Online`.
- FR-022: On a device link the server MUST send a call as a JSON-RPC 2.0 request with the call's name as `method`, its arguments as `params`, and an
  `id` of its own, and only after it answered the device's hello.
- FR-023: A device MUST answer with a JSON-RPC response of that `id`: a `result`, or an `error` with a message. The code `-32601` MUST mean that it
  does not know the call. A response with an `id` nobody waits for MUST be ignored, and MUST NOT end the link.
- FR-024: A device MUST have at most one unanswered call at a time, unless the one before ran out of time. Up to ten others MUST wait in the order in
  which they reached the node with the link. A call MUST NOT wait for an open command, nor a command or a configuration for a call.
- FR-025: The subprotocol MUST stay `elarion.device.v1`. Firmware that makes no use of calls MUST work without a change; the protocol's page MUST have a
  section on calls and tell authors to answer any request they do not know with `-32601`. The test vectors MUST cover an answer, an error,
  an unknown call and a late answer.
- FR-026: An answer MUST count as contact of the device. Calls MUST NOT add to the device history or publish an event.
- FR-027: `Elarion.Devices.Client` MUST answer calls by callbacks, `OnCall`, also while a command runs. It MUST answer `-32601` for a call without a
  callback, and what a callback throws as an error.
- FR-028: No operation of the module `Devices` MUST make a call by name: what a call does is the application's to permit.
- FR-029: The EdgeTelemetry sample MUST have a call that answers what a device measures now, in its API, in its firmware for the ESP32 and in the
  run in the emulator.

## Success criteria

- SC-001: An application asks a client with one declaration and one line, and has no code for ids, waiting, or finding the node.
- SC-002: With an idle database, half of the calls to a client on another node cost at most 50 ms more than to one on the same node, and 99 of 100
  at most 250 ms, in the measurement of the plan.
- SC-003: A call to a client on the same node needs no statement for its delivery, and connections nobody calls cost at most one statement per
  node in five minutes.
- SC-004: The firmware side needs no memory that survives a restart, and to refuse every call one fixed answer.

## Out of scope

- A connection for browsers that Elarion ships: calls, operations and client events as JSON-RPC over one WebSocket, with a client generated from the
  schema. Browsers use HTTP and server-sent events today, and no npm package of Elarion opens a WebSocket. The client call is made so that this
  protocol needs nothing new on the server when an application wants it; it gets a spec of its own.
- Calls to several clients at once, to all connections of a principal, and to whichever client is free.
- Answers in parts, progress, and streams. A task longer than a minute is a device command that says `running`, or a job.
- Bytes: audio, pictures and raw frames. An application with such a protocol sends them through its own codec.
- A list of the calls a client understands, sent when it connects.
- Waiting for a client to return.

## Decisions

- [ADR-0282](../docs/decisions/0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md): one call for every connection, brought to
  another node by a row that does not last. It amends ADR-0053 and ADR-0280.
- [ADR-0053](../docs/decisions/0053-bidirectional-client-connections.md), [ADR-0280](../docs/decisions/0280-a-device-is-told-by-rows-over-one-address.md),
  [ADR-0225](../docs/decisions/0225-the-job-row-is-the-one-durable-wake-up.md): what this builds on.
- [Spec 0121](0121-device-protocol.md) left the live call out until somebody needs it. This spec adds it and changes none of its requirements.
