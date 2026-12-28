---
type: Architecture Decision Record
title: "ADR-0293: Client commands are a block, and devices keep what speaks of a device"
description: "The record of a command, its order, its two expiries and its end move out of the device package into a block for any principal. Devices use it for their own commands and keep their checks, link, event, queue and page; the block delivers nothing by itself."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T15:00:00Z }
status: stable
---
# ADR-0293: Client commands are a block, and devices keep what speaks of a device

- Status: Accepted
- Date: 2026-12-28
- Related: [spec 0144](../../specs/0144-client-commands.md),
  [ADR-0282](0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md) (client calls)
- Amends: [ADR-0280](0280-a-device-is-told-by-rows-over-one-address.md) and
  [ADR-0291](0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md): the record of a command and its rules are no
  longer the device package's

## Context

A device command has three parts. The queue has the first since ADR-0291: the order, one at a time, the expiry, and taking and reporting
by a consumer outside. The second is a record with its rules: the states, the time a running command has, the limit, replacing, the end that
is published, the retention. The third speaks of devices: the registry that says whether a device exists, is active, of which kind and in which
tenant, the link that brings configurations and commands, the page of an operator.

ADR-0291 moved the first part and did not ask about the second. Nothing in it is about devices, and an application whose client is a kiosk
or an agent writes it again. For the question that waits for an answer this was decided already: ADR-0282 rejected a device call and made one
call for every connection, with devices as its only user.

## Decision

1. **The second part becomes a building block, the client command**, beside the client call. It is addressed to a principal, stored in the sender's
   unit of work, given out at least once, and ends with an outcome that can be read.
2. **What speaks of a device stays, what does not moves.** The attribute, the states, the limits, the report and what a client is given get
   general names. `IDeviceCommands` with its checks and errors, the kinds, the event with its device and kind, the queue and the page stay.
   Both sides use one implementation and one table.
3. **The commands of devices and all others do not see each other.** Each has its queue and its interface, and a device command is no
   `IClientCommand`, so the compiler refuses to send one past the checks of the registry. A permission to cancel commands of devices says
   nothing about others.
4. **A command belongs to a principal in a tenant.** A device's tenant is known to the registry. The block has none, so it takes the caller's, and
   lets a caller without one name it, which is the rule of the queue's messages. The tenant is part of the key that orders the commands.
5. **The block delivers nothing by itself.** It says what is next and wakes every node when that changes. How a command gets to a client is
   for whoever serves the client, because only they know what else it is to be told. The device link stays. For a codec that has nothing
   else to say there is a stream on the same parts.
6. **How devices are wired to the block is internal** to the two packages. It would be a contract with one user, shaped after that user.
7. **It is a package of its own, `Elarion.ClientCommands`.** Client calls need neither the queue nor a record, so a host that only calls does
   not get them.
8. **No package names the tables of the other.** The link reads the version of a configuration and the next command in one
   [batch](0263-statements-share-a-round-trip-through-a-batch-with-typed-results.md) of two statements, each written by the package whose
   table it reads.
9. **Nothing is carried over.** Device commands were in no release, so their table goes from the migration that creates it, and no step moves or
   ends what a database of `main` holds.

## Closest existing blocks

- **The outside consumer** of the queue gives work to whoever asks, and tries again what fails. It has no record of the outcome, no
  second expiry for what has begun, and an order per type of message. A command names its receiver, and all its commands stand in one
  order. It is built on the outside consumer.
- **Client calls** reach a client that is there now, at most once, and keep nothing.
- **Jobs** have the same pair of record and message, with a schedule, attempts, progress and a handler in the application. A command has none
  of them, and its receiver is outside.
- **Client events** and **Web Push** say that something changed or is worth a look. Nobody reports what became of it.

## Consequences

- An application with its own protocol gets commands with a loop over a stream and one call to report.
- An application with devices that follows `main` renames an attribute and up to five types and creates its database again. For everybody
  else the new names are the first ones.
- `Elarion.Devices` has two thin parts left of commands: the service with the checks, and the wiring.
- Two declarations look alike and are sent through two interfaces. That is the price of a check that cannot be forgotten.
- Two clients of one principal that both watch both get a command. That one of them stays is the endpoint's rule.
- Devices are the first and for now the only user of the rules in the repository, and nobody uses the stream yet. If it does not fit the first
  codec that does, it changes without touching anything else.

## Alternatives considered

- **Leaving it in the device package.** Nothing is broken there, and it is the right choice if no other client ever comes. But the names and
  the table can move without a price only until the first release that has them.
- **Renaming only, inside `Elarion.Devices`.** An application with kiosks would then reference the package of devices and get their tables.
- **More for the outside consumer**: a stream of what waits, and an outcome that is kept on request. It is the smallest step that helps an
  application with one type of work for its client. Commands of several types would have no order among them, and devices would keep their
  own rules, so it would be two ways to the same thing.
- **Everything under general names**, with a `IDeviceCommands` that only sends, one event and one queue. This was the first draft. Two reviews
  found that it let a command pass the registry's checks, let the permission for devices cancel any command, took the kind from the
  event, and forbade two kinds one name. All of it came from giving up what speaks of a device.
- **One delivery in the block for everybody**, with a new member of the codec and a rule for the newest connection. It took the link's work away
  from devices and cost a statement more per command, for rules the endpoints have already.
- **A tenant in the address of a principal**, for every call. Right in the system scope and noise everywhere else.
- **A command to a connection.** A page that was closed never returns, so it would be a client call with a table.
- **In `Elarion.Connections.PostgreSql`, beside client calls.** One package less, and the queue with its worker and tables for every host that
  only wants calls between its nodes.
