---
type: Architecture Decision Record
title: "ADR-0282: A client call reaches a connection on any node and is never kept"
description: "One declared, typed call for every connection, sent at most once; for a connection on another node the nodes are asked through an unlogged row and hints instead of a directory; devices add a thin layer and carry it as a plain JSON-RPC request."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T14:00:00Z }
status: stable
---
# ADR-0282: A client call reaches a connection on any node and is never kept

- Status: Accepted (2026-12-27)
- Date: 2026-12-27
- Amended by: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) (no home "stays right for a client with state of its
  own": that state is rows, or the memory of the node with the connection)
- Amends: [ADR-0053](0053-bidirectional-client-connections.md), "node-local port, home-routed composition";
  [ADR-0280](0280-a-device-is-told-by-rows-over-one-address.md), points 1 and 4
- Amended by: [ADR-0300](0300-the-nodes-of-a-host-share-one-channel.md) (other nodes are asked only on a host that is set up for several)
- Related: [spec 0133](../../specs/0133-client-calls.md), [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md)

## Context

A person in front of a page wants an answer from a device now, or the news that there is none. A device command is not that: it is stored, sent again
after a break, waits behind a running one, and its caller has to watch for the end.

The question is not special to devices. ADR-0053 has it for every connection, as `IClientConnectionSink.InvokeAsync`, and names "the server must address
one specific client and await a result" as a reason to have a connection at all. It left two things out. The call works only on the node with the connection;
another node was to be reached through a single-homed actor with the connection routed to its home, because the alternative seen then was a replicated
directory of connections. And ADR-0280 lets the device protocol send notifications only.

Routing to a home is much for one question. It wants an actor per client, every connection on one node, and on TCP a client that knows which.

## Decision

1. **One call for every connection.** `[ClientCall]` and `IClientCalls` belong to connections, beside the seam that carries them. A device, a page and a
   machine on TCP are asked the same way, and a codec with `InvokeAsync` needs no change.
2. **It is a building block, and devices are its first user.** It knows connections and principals, not what they stand for. What a client is, who may ask it and
   whether it may be asked now belongs to the layer above. For devices that is `IDeviceCalls`: it reads the registry of devices, checks that the caller sees
   the device and that it is active, and makes a client call to its principal. A connection for browsers would be another user, with rules of its own.
3. **The nodes are asked who has the connection.** The caller writes a row into an unlogged table and sends a hint; the node with the connection takes the
   row, asks, and writes the answer. If nobody takes it within two seconds, the client is not connected. That is no directory: nothing says where a
   connection is, so nothing can be wrong after a crash. The registry and the sink stay node-local as ADR-0053 has them.
4. **The other nodes are a package.** `Elarion.Connections` has no database. `Elarion.Connections.PostgreSql` brings the table, and devices bring the package.
5. **At most once.** A call that was sent is not repeated. An error says whether the client can have acted, which is what an application needs before it
   offers "try again" for a machine that moves.
6. **On the device link a call is a JSON-RPC request** whose method is the call's name. The protocol keeps the names that begin with `device.` and `devices.`.
   Commands and configurations stay notifications. Any JSON-RPC peer understands it, so a protocol for browsers needs no second form.
7. **One at a time is the device link's rule**, not that of client calls. Firmware then needs no list; a browser has no such trouble.
8. **Not inside an open transaction.** It would hold a connection and row locks for as long as a client thinks, and a rollback would suggest that the client
   did nothing.

## Consequences

- An application can ask any client from any handler on any node. The home of ADR-0053 stays right for a client with state of its own on the server.
- A client that is away costs its caller two seconds, also a device that is marked offline: the mark goes some seconds after a device returned.
- Arguments and answers between nodes pass through the database in the clear. An unlogged table is not in the write-ahead log or on a replica, but a backup of
  the running database can contain a row.
- A command handler that makes a call needs `[NoTransaction]`, and opens a short unit of work of its own for what it writes.
- A scope that has used its session keeps the database connection while it waits. `IDeviceCalls` therefore reads the device on a session of its own. Closing the
  caller's connection during the wait was rejected: it would silently lose what belongs to it, such as a temporary table or a session lock.
- A principal with several connections has one of them asked. For a device that is its only link; for a person it is any page, so a handler that means the
  page in front of them uses the connection id.
- A connection for browsers, when Elarion ships one, finds the server side of calls there and adds only its protocol and its rules.

## Rejected alternatives

- **A device call.** The first draft had `[DeviceCall]` with a kind, an envelope `device.call` and a table of its own. It would have been a second way beside
  `InvokeAsync`, unusable for a page or a codec of an application. What it had more, the kind of device a call is for, is known only when the device was read, so
  it was a check at run time and none of the build; the layer for devices can add it when firmware that says "unknown" is not enough.
- **`InvokeAsync` across nodes, by a sink that stands for a far connection.** A sink has a snapshot of the connection, closes it and sends facts; a far one could keep
  few of these promises.
- **A replicated directory of connections**, rejected by ADR-0053 and still.
- **A command one can wait for.** At least once and at most once are opposite promises, and one declaration would have to say which one holds.
- **The arguments in the hint.** `NOTIFY` carries less than 8,000 bytes, and ADR-0225 says that a hint holds nothing the database does not.
- **HTTP from node to node.** It needs the addresses of the nodes and a credential between them. The database is there already.
- **The JSON-RPC connection for browsers in the same change.** It needs an endpoint, a sign-in that ends with the session, client events on the socket and a
  generated client, and no application asked for it.
