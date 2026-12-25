---
type: Specification
title: "Spec 0110: Connections the server controls"
description: "The server ends a connection with a reason and within a deadline, on every adapter; an endpoint may keep one connection per principal; a stopping host says goodbye; a refused WebSocket gets a status that says why; subprotocols are negotiated; sends and dead clients are bounded."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T14:00:00Z }
status: stable
---
# Spec 0110: Connections the server controls

## Intent

The baseline is the published pages on [client connections](../docs/capabilities/connections/index.mdx), their
[WebSocket adapter](../docs/capabilities/connections/websocket.mdx) and their
[TCP adapter](../docs/capabilities/connections/tcp.mdx). A connection starts well and ends badly: closing a WebSocket only
asks the client to go, its messages are still handled meanwhile, and a client that never answers stays registered. Code
that holds a connection through the neutral contract cannot close it at all. A device that reconnects has two
connections, a deployment waits for its clients until the shutdown timeout and then drops them without a word, and a
refused client always hears `403`. After this change the server decides when a connection ends, says why, and is done
within a deadline. It is the first slice of [Devices](../docs/devices.md) and serves browsers as much.

## User scenarios

### An administrator ends a connection (P1)

- Given an open connection on any adapter, when the application calls `CloseAsync(ClientConnectionCloseReason.Revoked)`
  on its sink, then no further message of the client reaches the codec, and the codec and the observers learn that it
  ended as `Revoked`.
- Given a WebSocket client that ignores the close frame and goes on sending, when it is closed, then the connection is
  unregistered and its socket is gone within the close timeout.
- Given a message that is being handled when the connection is closed, then its handling may finish, and its cancellation
  token is cancelled when the close timeout has passed.
- Given a codec that closes its own connection while it handles a message, then the call returns and the connection ends.

### A device that comes back has one connection (P1)

- Given an endpoint with `SingleConnectionPerPrincipal` and a connected device, when the device connects again, then the
  old connection ends as `Replaced`, its client receives the status `4001`, and `GetForPrincipal` returns the new one only.
- Given an observer that tracks presence, when that happens, then it hears that the old connection ended before it hears
  of the new one.
- Given the same device on two endpoints, then both connections stay.
- Given an endpoint without the option and a person with two tabs, then both connections stay.

### A deployment (P1)

- Given a host with connected WebSocket clients, one of which never answers, when the host stops, then every client
  receives a close frame with the status `1012` at the beginning of the shutdown, and the host does not wait for them
  longer than the close timeout.
- Given a host that is stopping, when a client asks for a WebSocket, then it is refused with `503`.

### A client that is not let in learns why (P1)

- Given a handler that refuses with `401`, `403` or `429` and a waiting time, when a client connects, then the answer to
  the handshake has that status and `Retry-After`, no socket is accepted, and nothing is registered.

### The protocol is agreed on (P2)

- Given an endpoint that speaks `scale.v2` and `scale.v1` and a client that offers `scale.v1`, then the connection opens
  with `scale.v1`, and the session and the codec can read it.
- Given a client that offers another protocol or none, then it is refused with `400`.

### A client that stops reading or is gone (P2)

- Given a WebSocket client that no longer reads, when the application sends more than the endpoint admits, then the send
  that is one too many fails at once and nothing of it is queued.
- Given a client that takes no byte of a send for the send timeout, then the connection ends.
- Given an endpoint with a keep-alive timeout and a client whose power was cut, then the connection ends when that time has
  passed after a ping without an answer.

## Requirements

Ending a connection:

- FR-001: `IClientConnectionSink.CloseAsync` MUST end the connection on every adapter Elarion ships, with a
  `ClientConnectionCloseReason`: `Requested` (the default), `Replaced`, `Revoked` or `ServerStopping`.
- FR-002: After the call, the adapter MUST NOT hand the codec any further message.
- FR-003: The connection MUST be unregistered and its transport closed within the close timeout of the call, whatever the
  client does; the timeout is `CloseTimeout` on a WebSocket endpoint, 3 seconds by default, and `ShutdownGracePeriod` on a
  TCP endpoint.
- FR-004: A message being handled at the call MUST keep its cancellation token uncancelled until it finishes or the close
  timeout passes.
- FR-005: Sends admitted before the call MUST go out before the close when the client takes them within the timeout; a send
  after the call MUST fail with `ClientConnectionClosedException`.
- FR-006: The call MUST return without waiting for the end, so that a codec and an observer can make it; a second call MUST
  change nothing, and the first reason stays.
- FR-007: A WebSocket client MUST receive the status and text `1000` `closing` for `Requested`, `4001` `replaced` for
  `Replaced`, `1008` `revoked` for `Revoked`, and `1012` `server-stopping` for `ServerStopping`.
- FR-008: The codec's `OnClosedAsync` and an observer's `OnDisconnectedAsync` MUST receive a `ClientConnectionEnd` with the
  close reason when this server ended the connection, the failure when one did, and neither when the client closed it.
- FR-009: The metric `connection.closed` MUST carry how the connection ended as a tag with a fixed set of values.

One connection per principal:

- FR-010: `SingleConnectionPerPrincipal` on a WebSocket or TCP endpoint, off by default, MUST end every other connection of
  the same principal on the same endpoint of this node as `Replaced` when a new one is let in.
- FR-011: The replaced connection MUST be unregistered, and its observers told, before the new one is registered; a codec
  that still handles a message MUST NOT delay the new connection longer than the close timeout.
- FR-012: Of several connections of one principal that arrive at once, exactly one MUST remain.
- FR-013: On such an endpoint the promotion of an anonymous connection MUST replace as a new connection does.
- FR-014: An anonymous connection MUST NOT replace or be replaced.

Stopping:

- FR-015: When the host begins to stop, every WebSocket and TCP connection MUST be ended as `ServerStopping`.
- FR-016: From then on a WebSocket request MUST be refused with `503` and `Retry-After`.

Refusing a WebSocket before it is accepted:

- FR-017: `WebSocketConnectionHandler.CreateSessionAsync` MUST answer either a session or a refusal with a status from 400
  to 599 and an optional waiting time, which is sent as `Retry-After`; `null` is no answer any more.
- FR-018: Headers the handler set on the response, such as `WWW-Authenticate`, MUST be sent with the refusal.
- FR-019: A handshake refused inside an accepted socket MUST end with `1008`, as today.

Subprotocols:

- FR-020: An endpoint with `Subprotocols` MUST select the first one of its own list that the client offers, and refuse a
  client that offers none of them with `400` before `CreateSessionAsync` runs.
- FR-021: The selected subprotocol MUST be readable from the handshake context and from the connection.
- FR-022: An endpoint without `Subprotocols` MUST select none, as today.

Bounds:

- FR-023: A WebSocket endpoint MUST admit at most `MaxPendingSends` sends per connection at once, 256 by default, the one
  in progress included; a further send MUST fail at once with `ClientConnectionSendQueueFullException`, which TCP throws
  in place of `TcpSendQueueFullException`.
- FR-024: A send that is not taken within `SendTimeout`, 30 seconds by default on both adapters, MUST end the connection
  with a failure.
- FR-025: `KeepAliveTimeout` on a WebSocket endpoint, unset by default, MUST end the connection with a failure when a ping
  stays unanswered that long.
- FR-026: The settings of FR-023 to FR-025 and the close timeout MUST be overridable per connection where the other settings of the adapter are.

Testing:

- FR-027: `SimulatedClientConnection` MUST follow FR-001, FR-005 and FR-006 and show the reason it was closed with.

## Success criteria

- SC-001: An application ends any connection it holds with one call and never needs to know which transport carries it.
- SC-002: A host with connected clients stops within the close timeout and one second more, instead of its whole shutdown
  timeout.
- SC-003: A client can tell from the answer alone whether to sign in again, to wait, or to give up.
- SC-004: A client that does not read costs the server a bounded number of waiting sends.

## Out of scope

- One connection per principal across several nodes. The registry stays node-local
  ([ADR-0053](../docs/decisions/0053-bidirectional-client-connections.md)); slice 4 of [Devices](../docs/devices.md) adds it
  for devices.
- Telling a TCP client the reason: a byte stream has no place for it, and a codec may send its own farewell first.
- A close reason of the application's own.
- Limiting how many messages a client may send, or how many connections an endpoint may hold.
- Reconnecting, which is the client's.

## Decisions

- [ADR-0268](../docs/decisions/0268-the-server-ends-a-connection-with-a-reason-and-a-deadline.md): the close on the neutral
  sink, its deadline, who waits, and the replacement of a principal's connection.
