---
type: Plan
title: "Plan 0133: client calls"
description: "How spec 0133 is built: contracts beside the connection seam, a generated descriptor per call, delivery on the own node through the sink and to another node through an unlogged row and hints, the device link as the first JSON-RPC codec with calls, and the tests for each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T14:00:00Z }
status: draft
---
# Plan 0133: client calls

The plan for [spec 0133](0133-client-calls.md). The decision and the rejected alternatives are in
[ADR-0282](../docs/decisions/0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md).

## Pull requests

1. Client calls for connections: contracts, generator, delivery on the own node (FR-001 to FR-013, FR-016, FR-018, FR-019). It needs nothing of the devices.
2. `Elarion.Connections.PostgreSql`: every node, with the measurement (FR-014, FR-015, FR-017).
3. Devices: the link, `IDeviceCalls`, the client, the protocol page and its vectors (FR-020 to FR-028).
4. The sample and its firmware (FR-029).

All go on top of the stack of the slices, because 3 and 4 need it.

## Contracts, in `Elarion.Abstractions.Connections`

- `ClientCallAttribute`, `IClientCall<TResult>`, `ClientCallTarget`, `ClientCallOptions` (`Timeout`), `ClientCallErrorCodes`, `IClientCalls`.
  `CallAsync<TResult>(ClientCallTarget, IClientCall<TResult>, …)` infers the result. The errors are conflicts; Elarion has no kind of error for "not
  available now", and this change adds none.
- `ClientCallException` with a reason (`NotReady`, `Busy`, `Unknown`, `Failed`), which a codec throws from `InvokeAsync`. The exceptions of today keep
  their meaning: `NotSupportedException` is `client.call_unsupported`, `TimeoutException` and `ClientConnectionClosedException` are `client.no_answer`.
- `ClientCallGenerator` writes a descriptor per call: its name, its time, its JSON types, and a typed `InvokeAsync` on a sink. The node with the
  connection reads the arguments into their type and invokes the sink with it, so a codec that writes protobuf works as well as one that writes JSON.
- Who calls a user's connection has read a `ClientConnection` in the scope of the request that came over it; its `ConnectionId` is the target.

## Delivery

- **On this node**, in `Elarion.Connections`: the registry has the connection, by id or the newest of the principal, and the descriptor invokes its sink. A
  connection that is not ready is passed over.
- **On another node**, through `IClientCallRelay`, whose one implementation is in `Elarion.Connections.PostgreSql`: a row in an unlogged table in a
  migration stream of its own on the catalog, on a connection of its own.

  ```sql
  CREATE UNLOGGED TABLE elarion_client_calls (
      id uuid PRIMARY KEY,
      connection_id text, principal_id text,
      name varchar(64) NOT NULL, arguments json NOT NULL,
      created_at timestamptz NOT NULL, expires_at timestamptz NOT NULL,
      taken_at timestamptz,
      outcome smallint, result json, error varchar(500)
  );
  ```

  1. The caller inserts the row and sends the hint `c:{id}`, with the target, on the channel `elarion_client_calls`.
  2. A node that has the connection takes the row with `UPDATE … SET taken_at WHERE taken_at IS NULL RETURNING`, so one node asks one connection.
  3. A codec that let the call wait for its turn asks right before it sends whether the row is still there, through the callback
     `ClientInvokeOptions.BeforeSend`. No row any more means that the caller has gone, and nothing is sent (FR-013). For a codec that sends at once the
     take is that question.
  4. The node writes the outcome and sends `a:{id}`. The caller reads the row and deletes it.

  A caller that heard nothing reads the row after 0.5, 1 and 2 seconds and then each second, because a hint can be lost. A row nobody took after two
  seconds is deleted if it is still not taken, and the answer is `client.not_connected`; until then the caller repeats the hint when it reads. The node
  with the connection gets a little less time than the caller has, so it says itself whether the call was sent, which only the codec knows. A taken row
  without an outcome at the caller's time means that this node has gone, and is `client.no_answer`.
- **The clock** of `expires_at` is the database's, and the node with the connection works with the time that is left.
- **Presence decides nothing.** The mark `Offline` of a device goes a few seconds after it returned, with the next write of contacts, so a refusal by it
  would turn away a device that is connected. A test has a device that just returned (FR-009).
- **Left-overs**: a round every five minutes deletes rows a minute after their time (FR-017, SC-003).

## Devices

- `DeviceProtocolLink` implements `InvokeAsync`: `ConnectionPendingRequests` by a number that counts up, one call out at a time, ten that wait, `NotReady` before
  the hello. A message without `method` that has an `id` and a `result` or an `error` is an answer and never reaches the dispatcher, which
  answered it as an invalid request before; a message with an `id` alone still is one.
- The names of the protocol begin with `device.` and `devices.`, which FR-002 keeps free, so the call's name can be the method itself.
- `IDeviceCalls` reads the device as every operation on it does and calls `IClientCalls` with the device id as the principal id. The principal id of a
  connection is the device id already, also where an application has a protocol of its own; those are reached without `IDeviceLinks`.
- A response behind a slow operation of the same device waits for it, because the link reads one message after the other. The page tells authors; a call
  from inside an operation of the same device would wait for itself and ends with `client.no_answer`.
- `DeviceClient` answers calls on a task of its own beside the command that runs. The firmware's component reads any request and writes the two answers.
- The codec of the link stays internal. What a JSON-RPC protocol for browsers can share with it is that spec's to decide.

## Tests

- `SimulatedClientConnection` for FR-003 to FR-013 and FR-016, with `FakeTimeProvider`; the same on the WebSocket and the TCP adapter with a small codec.
- Several hosts on one database: FR-009, FR-014, a hint that is lost, a node killed between taking and answering, a caller that gives up while another node
  takes the row, two nodes with a connection of one principal, a store per tenant.
- FR-006 on SQL and on EF Core, with and without `[NoTransaction]`.
- Generator: snapshot, `ELCALL001` for each reason, caching.
- The device endpoint and the client: the new vectors, played by the server, the client and the firmware's host test; a client that ignores requests: FR-025.
- FR-018: a log and trace capture that must not contain a marker put into arguments and answer.
- The Native AOT host makes a call; the emulator run of the sample does too.

## Measurement

`tests/Elarion.Benchmarks -- device-links` gets a second node and measures 1,000 calls one after the other to devices on the same and on the other node, and 100
at a time: SC-002, SC-003.

## Pages

`docs/capabilities/connections/index.mdx` ("Talking back to one client" gets the call, with the table that says what to use when),
`docs/capabilities/connections/testing.mdx`, `docs/capabilities/devices.mdx`, `docs/reference/device-protocol.mdx`, `docs/reference/attributes.mdx`,
`docs/reference/diagnostics.mdx`, `docs/reference/packages.mdx`, `docs/devices.md`, the out-of-scope line of spec 0121, the skill and `CHANGELOG.md`.
