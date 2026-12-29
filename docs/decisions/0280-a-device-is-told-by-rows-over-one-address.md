---
type: Architecture Decision Record
title: "ADR-0280: A device is told by rows, one command at a time, over one address"
description: "Configuration versions and commands are rows in the application's store that the node with the link reads after a hint; the server sends notifications and the outcome comes as a report, so firmware keeps one number and one id; the device protocol has one address for a WebSocket and for single requests; a link number lets the newest link win across nodes."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: stable
---
# ADR-0280: A device is told by rows, one command at a time, over one address

- Status: Accepted
- Date: 2026-12-26
- Amended by: [ADR-0282](0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md)
  (the server also sends requests on the link, which are not kept),
  [ADR-0291](0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md) (commands are messages of a queue) and
  [ADR-0293](0293-client-commands-are-a-block-and-devices-keep-what-speaks-of-a-device.md) (their record is that of a client command)
- Related: [spec 0121](../../specs/0121-device-protocol.md), [Devices](../devices.md),
  [ADR-0269](0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md),
  [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md), [ADR-0053](0053-bidirectional-client-connections.md)

## Context

An application wants two things of a device: that it is configured in a certain way, and that it does something once. The device
may be connected to any node, asleep, or off. Firmware is written in C on a chip with little memory, is tested on a desk, and
then runs for years beside newer servers. Whatever the protocol asks of it is paid by every firmware author.

## Decision

1. **What the server wants is a row, and the link is the doorbell.** A change commits with the caller's data; a hint wakes the
   node that has the link, which reads what is open and sends it. A device that says hello or polls causes the same read. A
   lost hint is found by a read of all linked devices every 30 seconds.
2. **Elarion stores the version of a configuration, never its content.** The application answers the content when it is needed.
   The version is read before the content, so the content can be newer than its number and never older; the next version then
   brings it once more.
3. **One command at a time.** The next is sent when the one before has ended. The device then has to remember one id with one
   outcome to be safe against a repetition, instead of a list of unknown length in flash.
4. **The server sends notifications, and outcomes are reports.** JSON-RPC would let the server call the device and wait for the
   answer. But the answer to a command may come after a restart, over another link or over HTTP, so it has to be a message of its
   own anyway. With notifications only, firmware never writes a response, and both ways of being connected handle work alike.
5. **One address.** `GET` with an upgrade is the link, `POST` is one JSON-RPC request. The endpoint authenticates the device
   itself. The operation wire (`/rpc/{operation}`) was the other choice: it depends on where the host maps it and on its
   default scheme, puts the device's methods into the schema of the browser's client, and has another envelope than the link.
6. **The protocol's methods are operations on no transport.** `devices.pair`, `devices.hello`, `devices.report` and
   `devices.replaceToken` are reached through the endpoint only. They have the usual pipeline, so the unit of work, tracing and
   validation are those of every operation. The application's operations are found among those a connection may call.
7. **A link has a number.** The device's row counts its links. The newest wins: the older node ends its link when it hears of
   it, and a report that carries an older number is refused under the row's lock. It amends nothing of ADR-0053: the number says
   that a link is old, never where the new one is.
8. **Two expiries.** A command expires unless it began in time, and unless it ended in its own time after it began. The first
   protects from a valve that opens tomorrow, the second from a device that says "running" and dies.
9. **`Elarion.Devices.PostgreSql` is part of `Elarion.Devices`.** The package was split so that a device could reference the
   contracts without a database. `Elarion.Devices.Client` now is that package, and every server has a database.

## Consequences

- A command waits for a slow one before it. A device that must stop at once needs a command that ends quickly, so a long task
  says `running` and its device reports the end; until then nothing else is sent. A pump that has to be stoppable while it runs
  ends "start" at once and has "stop" as a command of its own.
- At least once is what a radio link allows. A device that does not keep the last id does things twice after a break.
- The arguments of commands are stored in the clear, as those of jobs. Secrets belong in the configuration, which is not stored.
- Two chips with one credential throw each other out once: the older gets `4001` and stays away.
- On a store per tenant the versions and commands are in the tenant's store, the device in the catalog. A report writes both,
  the catalog first, so a crash in between repeats at most a status.

## Rejected alternatives

- **Commands as jobs of `Elarion.Jobs`.** A job is claimed by whichever worker is free, with a lease and retries. A command waits
  for one device that may be off, and every rule of the claim would have to be switched off.
- **MQTT.** A second server with its own users whose messages do not commit with the application's data. JSON-RPC 2.0 over a
  WebSocket needs a library every platform has and passes every proxy.
- **CBOR or Protobuf.** Smaller, and unreadable in a log. The messages are a few hundred bytes, and a camera's bytes travel over
  HTTP.
- **Several commands at once with a window.** Faster for a device that does many things in parallel. It makes every firmware
  keep a list, for a gain nobody has asked for.
- **A response of the device to each message.** See point 4.
- **Pushing work in the answer of a report on a link too.** Then the same command could arrive twice within a millisecond.
- **A home node or an actor per device.** The row already decides who is right.
- **A generic "send command by name" operation for operators.** What a command does belongs to a permission of the application.
