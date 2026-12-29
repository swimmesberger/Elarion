---
type: Architecture Decision Record
title: "ADR-0270: A silent device is marked offline once, by whichever node notices"
description: "Contacts are collected in memory and written in batches; a device silent for longer than its kind allows gets a mark in its row, in the transaction that publishes the event; a node judges silence only after it could listen that long itself; a device kind is declared as a class; the module's operations refuse devices."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T11:00:00Z }
status: stable
---
# ADR-0270: A silent device is marked offline once, by whichever node notices

- Status: Accepted
- Date: 2026-12-26
- Related: [spec 0120](../../specs/0120-device-registry.md), [Devices](../devices.md),
  [ADR-0269](0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md),
  [ADR-0053](0053-bidirectional-client-connections.md)
- Amended by: [ADR-0322](0322-what-only-several-nodes-need-rests-on-one.md) (how often the only node of a host writes the contacts, and that it answers them from memory)

## Context

People ask one question of a fleet first: which devices are dead. The direction page answered it with "presence is computed,
not stored": compare the last contact with the kind's limit whenever somebody looks. Writing the spec showed two problems.

- **After an outage of the application every device is silent.** A comparison at each read then calls the whole fleet dead in
  the first minutes, although the server was the one that was away.
- **The event needs a mark anyway**, or it would be published each minute. With a mark for the event and a comparison for the
  page, the two can disagree.

## Decision

1. **Offline is a mark in the device's row**, set once and cleared by the next contact. The page, the list's filter, the
   history and the event all read or write this one mark. Several nodes may notice the same silence; the row's lock lets one
   of them set it, and the event is published in that transaction.
2. **A node judges silence only after it could listen that long itself.** It waits the kind's `OfflineAfter` after its start
   and after each time it did not reach the database. Another node that ran all along goes on judging, so replacing one node
   delays nothing.
3. **A contact is noted in memory and written in batches**, about every 30 seconds per device, so a request costs nothing
   more. A device this node has not written about recently is written within seconds, so a return shows at once.
4. **An open connection proves nothing by itself.** A device without power leaves a TCP connection open for a long time. Only
   a message counts, or an open connection whose endpoint demands an answer to its pings. The connection says when it was
   last heard, because only the adapter knows.
5. **Without `OfflineAfter` no device is ever offline.** A battery sensor that wakes twice a day and a valve on a cable have
   no common default, and a wrong one raises false alarms or hides dead devices. The presence is `Unknown`, which a page can
   show.
6. **A device kind is a class with an interface per ability**: `IDeviceKind<TStatus>` now, one more interface when slice 4
   brings configuration. A kind stays an open string; declaring it adds the type and the limit.
7. **The module's operations refuse a caller that is a device**, whatever it is granted. `GrantAllToAuthenticated()` is a
   supported posture and gives devices every permission, and one stolen valve must not be able to block the others.

ADR-0053 keeps its rule that there is no directory of connections: a row says when a device was heard, never by which node.

## Consequences

- The status and the contacts are in a table of their own beside the device's row, so writing them does not wait for a
  handler that pairs or blocks the device.
- "Offline" can come up to 90 seconds late: the batch, the interval of the check, and a margin so that it is never early.
- An application that restarts more often than `OfflineAfter`, on its only node, never finds a dead device. An application in
  that state has another problem first.
- Raising `OfflineAfter` does not clear a mark. The next contact does.
- `IClientConnectionSink` gains a member, so an adapter outside Elarion has to say when it heard from its client.
- Under a store per tenant the mark and the event cannot commit together. The event goes first, so a crash between them
  publishes it twice rather than never.

## Rejected alternatives

- **Computing presence at each read.** See the context.
- **Offline when the connection closes.** A WLAN drops for a second all day, and a device that polls has no connection.
- **A scheduled job of `Elarion.Jobs` for the check.** It would make the job store a requirement of having devices, for one
  statement every 30 seconds that several nodes may run at once without harm.
- **One leader that judges.** It needs a lease, and the row's lock already decides who is first.
- **A default `OfflineAfter`.** See point 5.
- **`IDeviceKind<TConfig, TStatus>`** as the direction page sketched it: a kind without a configuration would have to name an
  empty one, and each later ability would break every declaration.
- **History in the audit trail.** The trail is for what people did, can be sealed and is kept for years. A sensor that fails
  each minute does not belong there.
- **An operation `devices.report` now.** Firmware lives for years, so the message is decided together with the rest of the
  protocol in slice 4.
