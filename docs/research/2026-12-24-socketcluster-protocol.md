---
type: Research note
title: "SocketCluster: its wire protocol, and whether Elarion should speak it"
description: "What SocketCluster 21 offers, how its WebSocket protocol works message by message, where its server differs from its protocol document, how each part maps onto Elarion's connections, operations and client events, what does not fit, and a recommendation; input for ADR-0053."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T19:30:00Z }
status: draft
stale_after: 2027-06-30
---
# SocketCluster: its wire protocol, and whether Elarion should speak it

- Date: 2026-12-24
- Status: Research input for [ADR-0053](../decisions/0053-bidirectional-client-connections.md). This is not a decision.
- Question: does Elarion cover what SocketCluster does, and could Elarion implement its protocol on its own mechanisms?
- Method: SocketCluster's protocol document, its scaling guide and the source of its server and client, each pinned to a
  commit, read against Elarion's code. Nothing was built or measured. The mapping and the opinion are mine and marked
  **Assessment**; everything else links its source.

## Summary

1. SocketCluster is publish/subscribe and remote calls over one WebSocket, for Node.js, with a JavaScript client. No
   actor or other stateful entity appears in the sources read, so ASP.NET Core SignalR is its counterpart, not Orleans.
2. **Elarion covers most of it already**, split over client events (server to client), operations (client to server)
   and connections (both ways, for devices and interactive clients).
3. **Its protocol could run on Elarion's mechanisms** as a codec on the existing WebSocket adapter. It is small: JSON
   objects, eight reserved events, and call ids.
4. Three parts do not fit: clients that publish to channels, a login that changes on an open socket, and channel names
   invented at run time.
5. **Recommendation:** do not ship it as an Elarion package. Without SocketCluster clients that must stay, the same
   result is JSON-RPC and client events over one WebSocket, which keeps Elarion's schema and generated types.

## What it is

- The repositories of the server, the client and the sample application are MIT-licensed and maintained: the newest
  commits are from December 2026, and the sample depends on version 21 of server and client ([sample]).
- The project lists clients for other languages by level, from plain events (L1) to authentication (L4). That list was
  last changed in January 2023 ([drivers]).
- **Scaling.** Three services: any number of workers (the servers clients connect to), any number of brokers, and one
  state server. The channels are sharded over the brokers. The state server tells workers and brokers who is there, and
  the cluster keeps running while it is down ([scc-guide]).
- **Delivery.** The guide speaks of seconds of partly missed messages when a back-end service fails, and leaves
  guaranteed delivery to the application, by ids and resending ([scc-guide]). The protocol has no message for replay or
  history ([protocol]).

## The protocol

Version 2, the default of server and client ([server-options], [client]). Every message is a JSON object in a text
frame; the client connects to the path `/socketcluster/` by default ([server-options]).

### Calls and events

| Purpose | Message |
| --- | --- |
| Event without an answer (`transmit`) | `{"event": "name", "data": …}` |
| Call (`invoke`), in either direction | `{"event": "name", "data": …, "cid": 1}` |
| Answer | `{"rid": 1, "data": …}` |
| Refusal | `{"rid": 1, "error": {"name": …, "message": …}}` |

`rid` repeats the `cid` of the call. Each side counts its own ids. An event without `cid` is never answered, not even
when it was refused ([protocol]).

### Reserved events

| Event | From | Meaning |
| --- | --- | --- |
| `#handshake` | client | First message. May carry `authToken`. Answered with the socket's `id`, `pingTimeout`, `isAuthenticated` and, for a bad token, `authError`. |
| `#authenticate` | client | A token on an open socket. |
| `#setAuthToken` | server | A new token; the client stores it. |
| `#removeAuthToken` | either | Signs the socket out. |
| `#subscribe`, `#unsubscribe` | client | One channel by name. |
| `#publish` | client | Publishes to a channel, with or without an answer. |
| `#publish` | server | A message of a subscribed channel: `{"channel": …, "data": …}`. |
| `#kickOut` | server | Ends a subscription, with a reason. |

All from [protocol], except the shape of the server's `#publish`, which is what the client reads ([client]).

### Liveness, batching and limits

- The server sends an empty text message as ping, every 8 seconds by default, and the client answers with an empty one.
  The client is told the timeout in the handshake; without a ping within it, it treats the connection as lost
  ([protocol], [server-options], [client-transport]).
- A message may also be an array of messages. Both sides accept that; sending batches is off by default
  ([server], [client-transport], [server-options], [client]).
- The server's defaults: 4 MiB per message, 1,000 messages per batch, 1,000 unprocessed messages per socket, 16 MiB
  waiting for a slow client, 1,000 channels per socket, 10 seconds for the handshake ([server-options]).
- A socket that exceeds the batch limit is closed ([server]).

### Authentication

- The token is a JWT, signed by the server and stored by the client in `localStorage` where there is one ([protocol],
  [client-auth]).
- The client reads the token's payload itself, by splitting it at the dots, to offer its claims to the application. A
  token that is no JWT yields no claims ([client]).
- An expired token signs the socket out at its next message or pong. The socket stays open ([server]).

### Where the server differs from the document

Whoever implements the protocol has to follow the code, not only the document:

- **A handshake needs a `cid`.** The document says that servers since version 15 answer a handshake without one. The
  current server closes the socket ([protocol], [server]).
- **A `cid` has to be a number.** The document allows UUID strings. The current server takes a message for a call only
  when its `cid` is a number, so a call with a string is processed as an event and never answered ([protocol],
  [server]).
- **Anything before the handshake closes the socket**, under the default `strictHandshake` ([server],
  [server-options]).

## Mapping onto Elarion

**Assessment.** The codec would be an `IClientConnectionProtocol` on the
[WebSocket endpoint](../capabilities/connections/websocket.mdx).

| SocketCluster | Elarion | Fit |
| --- | --- | --- |
| Socket, `id` | `ClientConnection`, `ConnectionId` | Direct |
| `invoke` from the client | An operation by its name through `JsonRpcDispatcher`, which needs no HTTP; `cid` and `rid` take the place of the JSON-RPC `id`. The codec builds the scope with the connection's principal. | Direct |
| `transmit` from the client | The same, with the answer dropped | Direct |
| `invoke` from the server | `IClientConnectionSink.InvokeAsync` over `ConnectionPendingRequests`; reaches clients of this node only | Direct |
| `#subscribe` | `ClientConnectionEventBridge.SubscribeAsync`, with a rule from channel name to topic and resource, for example `billing.invoiceChanged/customer:42`. Unknown and forbidden topics are answered alike. | Needs a naming rule |
| `#publish` to the client | The bridge's delivery callback; the payload is JSON text already | Direct |
| `#kickOut` | Disposing the subscription | Direct |
| `#publish` from the client | None | Does not fit |
| `#handshake` with a token | The first frame, then `PromoteAsync` once | Partly |
| Middleware | The operation's pipeline and the topic's requirements | Direct |
| Ping | A timer in the codec. The adapter's idle hook is not enough: it fires only when the client is silent, while the client expects pings regardless. | Codec's work |
| Brokers and state server | `LISTEN/NOTIFY` through `Elarion.ClientEvents.PostgreSql`, for about ten nodes and payloads below 8 KB | Direct at that size |
| Reconnect and subscribe again | Already in their client | Nothing to do |

Both sides may lose messages, so nothing is weakened. Elarion's client events add a rule that SocketCluster's clients
do not know: after every reconnect the client asks for the current state again. An application would have to do that on
the client's `connect` event.

### What does not fit

- **Clients that publish.** SocketCluster lets a client publish to a channel by default, and middleware refuses what it
  must not ([server-options], [server]). In Elarion a fact from a client is a command: it is validated, authorized and
  traced, and its handler publishes. A codec would refuse `#publish`, as SocketCluster itself does with
  `allowClientPublish: false`, or map single channels to commands.
- **A login that changes.** SocketCluster can sign an open socket in, out and in again. An Elarion connection goes from
  anonymous to one user once, and never back. The codec would have to close the socket on every other change and rely on
  the client to reconnect.
- **Channels invented at run time.** Elarion's topics are declared types with a schema, known when the application is
  built. An application whose channel names are data has no counterpart beyond the resource part of a scope.
- **The generated client.** The names and payloads of a SocketCluster client are untyped, so Elarion's schema would
  describe them without anything checking the client against it.

## What this taught us about Elarion

- **WebSockets did not reach the home node.** Our pages told applications to put connection routes behind the
  role-holder proxy, which refused every WebSocket. Fixed with
  [spec 0109](../../specs/0109-websockets-through-the-role-holder-proxy.md).
- **There is no ready-made browser socket.** Calls and events over one WebSocket need a codec and a browser client that
  every application writes for itself. ADR-0053 left this open until an application needs it.
- **Limits per socket are worth comparing** when that codec is built: SocketCluster bounds unprocessed messages, bytes
  waiting for a slow client, and subscriptions per socket. Client events bound the waiting events of a subscriber and
  drop the oldest; Elarion's WebSocket adapter bounds the size of a message, but not the number of waiting sends.

## Recommendation

**Assessment.**

1. **Do not ship a SocketCluster package.** It would tie Elarion to the protocol of one project, whose document and
   server already disagree, for clients that no known application has. ADR-0053 keeps such protocols in adapters that
   earn their place by demand.
2. **An application with SocketCluster clients in the field** can write the codec itself, on the seams above, and
   replace the clients later. As a sample it would also show that the codec seam carries a foreign protocol.
3. **For a new application that needs one socket** (low-latency traffic both ways, such as shared editing), build
   JSON-RPC and client events over the WebSocket adapter, with the TypeScript client generated from the schema. That is
   the better investment, and it should wait for such an application.
4. **Everything else** (notifications, dashboards, progress) stays on operations and client events over server-sent
   events.
5. Beyond about ten nodes, replace the broadcaster behind client events, as SocketCluster does with its brokers, rather
   than growing the PostgreSQL default.

## Open questions

- The clients for other languages were not read; which of them still work with version 21 is unknown.
- No codec was built, so the mapping is untested. The first test would be the official client against it: handshake,
  a call, a subscription, a reconnect, and an expired token.

## Sources

Read on 2026-12-24.

[protocol]: https://github.com/SocketCluster/socketcluster/blob/9413106c16dd63a6bac3f5266e8012656c11e1a2/socketcluster-protocol.md
[scc-guide]: https://github.com/SocketCluster/socketcluster/blob/9413106c16dd63a6bac3f5266e8012656c11e1a2/scc-guide.md
[sample]: https://github.com/SocketCluster/socketcluster/blob/9413106c16dd63a6bac3f5266e8012656c11e1a2/app/package.json
[server-options]: https://github.com/SocketCluster/socketcluster-server/blob/c561d8c2672f5d83fd0c41f17b4dae0406518559/server.js
[server]: https://github.com/SocketCluster/socketcluster-server/blob/c561d8c2672f5d83fd0c41f17b4dae0406518559/serversocket.js
[client]: https://github.com/SocketCluster/socketcluster-client/blob/d29debc72badfd9a2262cf874d8dfcab0d9622f1/lib/clientsocket.js
[client-transport]: https://github.com/SocketCluster/socketcluster-client/blob/d29debc72badfd9a2262cf874d8dfcab0d9622f1/lib/transport.js
[client-auth]: https://github.com/SocketCluster/socketcluster-client/blob/d29debc72badfd9a2262cf874d8dfcab0d9622f1/lib/auth.js
[drivers]: https://github.com/SocketCluster/client-drivers/blob/be13ea4e55650d272f68ef8b8189fdaf5435dc37/README.md

- [SocketCluster protocol overview][protocol]
- [SCC guide][scc-guide], on running it on several machines
- [Sample application's dependencies][sample]
- [Server options][server-options] and [server socket][server], `socketcluster-server`
- [Client socket][client], [transport][client-transport] and [token storage][client-auth], `socketcluster-client`
- [Client drivers][drivers], the list of clients
