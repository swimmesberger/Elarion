---
type: Plan
title: "Plan 0110: connections the server controls"
description: "The changes to the connection packages that build spec 0110: the close on the sink, one owner of the end of a WebSocket, replacement in the registry, the admission answer, the bounded sends, the test for each requirement, and the pages that change with the code."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T14:00:00Z }
status: draft
---
# Plan 0110: connections the server controls

The plan for [spec 0110](0110-controlled-connections.md). The decisions and the rejected alternatives are in
[ADR-0268](../docs/decisions/0268-the-server-ends-a-connection-with-a-reason-and-a-deadline.md). No new package and no new
package reference.

## What changes

**`Elarion.Abstractions/Connections`**

- `ClientConnectionCloseReason` (enum), `ClientConnectionEnd` (record: `CloseReason?`, `Failure?`),
  `ClientConnectionSendQueueFullException`.
- `IClientConnectionSink.CloseAsync(ClientConnectionCloseReason reason = Requested, CancellationToken ct = default)`, without a
  default implementation: a sink that cannot close would fail silently.
- `IClientConnectionObserver.OnDisconnectedAsync` and `IClientConnectionRegistry.UnregisterAsync` take the
  `ClientConnectionEnd`.

**`Elarion.Connections`**

- `IClientConnectionProtocol.OnClosedAsync(connection, end, ct)` in place of `Exception? reason`.
- The registry gains `RegisterAsync(connection, ClientConnectionRegistration registration, ct)`, where the registration
  carries an object that stands for the endpoint when the endpoint keeps one connection per principal. Under an async gate per endpoint and principal it
  closes the current holder as `Replaced`, waits for its unregistration for at most the close timeout, unregisters it itself
  when that passes (`UnregisterAsync` is idempotent), and then adds the new one. The gate is entered in the same way by
  `PromoteAsync`, whose registration kept the options.
- `connection.closed` gets the tag `elarion.connection.end`: `requested`, `replaced`, `revoked`, `server_stopping`, `client`,
  `failure`.

**`Elarion.Connections.AspNetCore`**

- `WebSocketConnectionLifetime`, internal, the counterpart of `TcpConnectionLifetime`: the one owner of
  `Open → Closing → Closed`. Every initiator (sink, replacement, host stop, codec failure, client close, send timeout) goes
  through it, so the first reason wins. It holds two tokens: one that stops the reading at once, and one for the message in
  progress, cancelled when the close timeout passes.
- The end, in order: refuse new sends; let the message in progress finish, and the admitted sends and then the close frame
  go out; tell the codec, then the registry; wait for the client's close frame, discarding what else arrives; `Abort()` when
  the timeout passes, wherever the end is by then. The codec and the registry do not wait for the client's answer: a device
  that lost its network never gives one, and its next connection would wait the whole timeout for the first to go.
- The pending receive is never cancelled while the close frame is still to be sent, because cancelling a receive aborts the
  socket. The read goes on as the discarding read.
- The send lock becomes a bounded admission count in front of the semaphore. Each physical send gets the send timeout; a
  timed-out send aborts the socket, since a partial frame may be on the wire.
- `WebSocketConnectionAdmission`: a struct made by an implicit conversion from a session or by
  `Refuse(int status, TimeSpan? retryAfter = null)`. The return type changes, so every handler is visited; a
  `null` or an empty answer that slips through lets nobody in and fails the request with `500`.
- Each connection registers its lifetime with `IHostApplicationLifetime.ApplicationStopping`, from before its handshake; the
  TCP endpoints link their tokens to it. `Subprotocols`, `CloseTimeout`, `MaxPendingSends`, `SendTimeout`, `KeepAliveTimeout` and
  `SingleConnectionPerPrincipal` join the options; all but the first and the last join `WebSocketConnectionSettings`.

**`Elarion.Connections.Tcp`**

- `TcpConnectionLifetime` records a close reason beside the exception and gets the second token of FR-004: today one token
  stops the read and cancels the message in progress. `TcpSendQueueFullException` goes. `SendTimeout` and
  `SingleConnectionPerPrincipal` join the options.

**`Elarion.Connections.Simulation`**: `SimulatedClientConnection.Close()` becomes `CloseAsync` with `CloseReason`.

`Elarion.Agents.Copilot`, the client-event bridge and the benchmarks change with the signatures only.

## Checked before writing

On .NET 11 with Kestrel and `ClientWebSocket`, in a throwaway program: the client receives `1000`, `1001`, `1008`, `1012`,
`1013` and `4001` with their texts; `Abort()` ends a pending read at the deadline; with a ping every 500 ms and a
`KeepAliveTimeout` of one second, a client that does not answer is dropped after 1.8 s. Not checked: HTTP/2, a browser,
other WebSocket libraries.

## Tests

In `tests/Elarion.Tests/Connections`, over Kestrel with a real client and over loopback TCP; the timeouts are set low.

| Requirement | Test |
| --- | --- |
| FR-001, FR-007, FR-008 | each reason on each adapter: what the client, the codec and the observer receive |
| FR-002, FR-003 | a client that never answers the close and sends every 10 ms: no message after the call, unregistered in time |
| FR-004, FR-006 | a codec blocked in a message, and one that closes from inside `OnTextAsync` and from `OnConnectedAsync` |
| FR-005 | ten queued sends arrive before the close frame; a send afterwards fails |
| FR-009 | a meter listener sees each tag value |
| FR-010, FR-011 | the order an observer hears; a blocked codec of the old connection does not hold the new one beyond the timeout |
| FR-012 | 50 connections of one principal at once, repeated: one remains |
| FR-013, FR-014 | promotion on such an endpoint; two anonymous connections stay |
| FR-015, FR-016, SC-002 | host stop with an answering and a silent client, measured; a request during the stop |
| FR-017 to FR-019 | `401` with `WWW-Authenticate`, `403`, `429` with `Retry-After`; an in-socket refusal |
| FR-020 to FR-022 | preference order, no match, no offer, an endpoint without the list |
| FR-023, FR-024, SC-004 | a client that does not read, with frames larger than the socket buffers, on both adapters |
| FR-025 | a raw socket that completes the handshake and answers no ping |
| FR-026 | one override of each setting |
| FR-027 | the simulated connection |

The existing connection tests stay as they are but for signatures. `TcpSendBenchmarks` runs before and after: the send
path of TCP gets a timeout, and must not allocate for it when the send completes at once.

## Order

1. The sink's close, the end record, the WebSocket lifetime, the stop (FR-001 to FR-009, FR-015, FR-016, FR-027).
2. One connection per principal (FR-010 to FR-014).
3. Refusals and subprotocols (FR-017 to FR-022).
4. Bounds (FR-023 to FR-026).

Each is a pull request; 3 and 4 need only the first.

## Pages that change with the code

- `capabilities/connections/index.mdx` (ending a connection, one per principal), `websocket.mdx`, `tcp.mdx`,
  `device-gateway.mdx`, `testing.mdx`; `capabilities/devices.mdx` where it explains how to end a revoked device's
  connections; `reference/configuration.mdx`.
- The `elarion` skill's section on connections, which shows `null` as the refusal.
- `CHANGELOG.md`, as breaking: `CreateSessionAsync`, `OnClosedAsync`, `OnDisconnectedAsync`, `UnregisterAsync`, a sink of
  one's own, `TcpSendQueueFullException`.

## Validation

`make check`, the baseline of `CONTRIBUTING.md`, the website's build and link check, `TcpSendBenchmarks`.
