---
type: Specification
title: "Spec 0109: WebSockets through the role-holder proxy"
description: "A WebSocket opened on any node below a prefix of the role-holder proxy reaches the node that holds the role, over HTTP/1.1 and HTTP/2, so a device or a browser need not know which node is home."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T09:00:00Z }
status: deprecated
---
# Spec 0109: WebSockets through the role-holder proxy

> Replaced by [spec 0157](0157-actors-in-one-process.md): the role-holder proxy is gone, because an actor has no home a socket must
> reach. A question to a client on another node is a client call, and what the nodes share about a client is in rows.

## Intent

The published page [Coordination](../docs/capabilities/coordination.mdx) is the baseline: a
request below a prefix of the role-holder proxy or the partition-holder proxy is served by the node that holds the
role, whichever node received it. [Client connections](../docs/capabilities/connections/index.mdx) tells an application
with several nodes to put its connection routes below those prefixes, so that a connection lives where the actor of its
device lives. A WebSocket did not get there: the proxy dropped what makes a request a WebSocket handshake, and the
client was refused. After this change the proxy forwards WebSockets too, and a device may connect to any node.

## User scenarios

### A device connects to any node (P1)

- Given two nodes and a socket route below a prefix of the proxy, when a client opens a WebSocket on the node that does
  not hold the role, then the socket is open with the holder, and messages of any size pass in both directions,
  complete and in order.
- Given a client that offers a subprotocol, a query and an `Authorization` header, then the holder sees them, and the
  client gets the subprotocol the holder chose.
- Given a client that connects over HTTP/2, then the same holds.
- Given an Elarion connection opened that way, then it is registered on the holder, which can send to it.

### Both sides learn how a socket ended (P1)

- Given a forwarded socket, when the client closes it, then the holder receives its close status and description.
- Given a forwarded socket, when the holder closes it, then the client receives its close status and description.
- Given a forwarded socket, when the client vanishes without closing, then the socket ends on the holder.
- Given a forwarded socket, when the connection to the holder is lost, then the socket ends for the client.

### A refused handshake says why (P2)

- Given a holder that refuses a handshake with a status, then the client gets that status.
- Given a holder that cannot be reached, then the client gets `503`, as for every forwarded request.
- Given a client over HTTP/2, when the holder answers its handshake with a success that opens no socket, then the
  client gets `502` and not an open socket.

## Requirements

- **FR-001**: The role-holder proxy and the partition-holder proxy MUST forward a WebSocket handshake below their
  prefixes to the holder, over HTTP/1.1 and over HTTP/2, without a setting of its own.
- **FR-002**: The proxy MUST relay the socket's bytes unchanged in both directions, so that the subprotocol, the
  extensions and the close handshake are agreed between the client and the holder.
- **FR-003**: When one side of a forwarded socket ends, the proxy MUST end the other side, after at most one second for
  the last bytes of a client.
- **FR-004**: An answer of the holder that opens no socket MUST reach the client with its status, except that a success
  answering an HTTP/2 handshake MUST become `502`.
- **FR-005**: The limits of a forwarded request (one hop, `503` with `Retry-After`, a bounded wait for the answer) MUST
  hold for a handshake, and MUST NOT end a socket that is open.

## Success criteria

- **SC-001**: A fleet of equal nodes behind a balancer that knows nothing of roles accepts a device on every node, and
  every device is connected to the node of its actor.

## Out of scope

- Moving an open socket when the role moves: it stays with the node that accepted it, forwarded or not.
- Other protocols that upgrade an HTTP request, and TCP endpoints.
- Retrying or reopening a socket; the client reconnects.
- What is spoken over the socket. The [research note on SocketCluster](../docs/research/2026-12-24-socketcluster-protocol.md),
  whose question led to this change, looks at one such protocol and advises against a package for it.

## Decisions

- [ADR-0050](../docs/decisions/0050-role-holder-proxy.md), with its addendum of 2026-12-24.
- [ADR-0053](../docs/decisions/0053-bidirectional-client-connections.md): why a connection belongs on the home node.
