---
type: Architecture Decision Record
title: "ADR-0268: The server ends a connection with a reason and a deadline"
description: "Closing a connection is part of the neutral sink: the call says why, returns at once, stops the dispatch of further messages and forces the transport down after a deadline; the codec and the observers learn how the connection ended; an endpoint may keep one connection per principal, where the newest replaces the others before it is registered."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T14:00:00Z }
status: stable
---
# ADR-0268: The server ends a connection with a reason and a deadline

- Status: Accepted
- Date: 2026-12-25
- Related: [spec 0110](../../specs/0110-controlled-connections.md), [Devices](../devices.md)
- Amends: [ADR-0053](0053-bidirectional-client-connections.md), which gave the neutral sink sending and invoking only

## Context

ADR-0053 left closing to each adapter's own type. A WebSocket's `CloseAsync` sends a close frame and trusts the client to
answer. A test against `main` showed what follows: five of five messages sent after the call were still handled, the
connection stayed registered, a device connected twice had two connections, and a host with one connected device used its
whole shutdown timeout and then dropped the device without a close frame. The TCP adapter has one owner of its close and a
grace period, and none of these faults.

Whoever revokes a credential, replaces a device's connection or stops a host needs an end that is certain, and does not
know which transport it holds.

## Decision

1. **Closing is on `IClientConnectionSink`**, with a reason from a closed list: `Requested`, `Replaced`, `Revoked`,
   `ServerStopping`. An adapter maps it to what its wire can say.
2. **The call ends the connection; it does not ask for it.** No message is dispatched afterwards, and the transport is forced
   down when the close timeout passes, answer or not.
3. **The call does not wait for the end.** A codec and an observer may close their own connection, and waiting there would
   wait for themselves.
4. **How a connection ended is told** to the codec and the observers: the close reason, the failure, or neither when the
   client left. They hear it as soon as the close frame is out, not after the client's answer, which a client that lost its
   network never gives.
5. **A message being handled may finish** until the close timeout. A deployment should not cancel a write that needs
   20 ms more.
6. **One connection per principal is a setting of the endpoint, and the newest wins.** The older one is almost always dead:
   the device lost its network and the server has not noticed. It is unregistered before the new one is registered, so an
   observer never sees a device go offline after it came back.
7. **A client learns `4001` when it was replaced**, a status of the private range. It must not reconnect at once: two devices
   with one identity would throw each other out for ever. `ServerStopping` is `1012`, on which a client should.

## Consequences

- Every sink, codec and observer an application wrote changes its signatures. The interface member has no default
  implementation, because a sink that cannot close would do nothing exactly when a credential was revoked.
- The WebSocket adapter gets one owner of its close, as TCP has.
- The registry stays node-local (ADR-0053). "One per principal" holds per node; across nodes the feature that needs it
  brings its own agreement.

## Rejected alternatives

- **Only fixing the WebSocket adapter's own `CloseAsync`.** Whoever holds a connection from the registry would still need a
  type test per adapter, and would miss the next one.
- **A `CloseAsync` that completes when the connection is gone.** Natural to call, and a deadlock from inside a codec.
- **A text or number of the caller's own as the reason.** Observers and metrics need a fixed set, and an application can
  send a message of its protocol before it closes.
- **The oldest connection wins**, which refuses the new one. A device whose network dropped would be locked out until the
  server notices, minutes later.
- **One per principal as the default.** A person has several tabs.
- **`1001` for a stopping host.** Correct too, but it does not say that coming back soon is right.
