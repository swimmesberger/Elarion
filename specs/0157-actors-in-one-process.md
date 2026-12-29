---
type: Specification
title: "Spec 0157: actors in one process"
description: "An actor is live memory of one process: placement, snapshots and the consumption of events and journals go, with the proxies and partitions that served them. Role leases stay for elections, a stream's position names its hub, and LiveQuotes is right on any number of nodes without a home."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T16:10:00Z }
status: stable
---
# Spec 0157: actors in one process

## Intent

The published pages on [actors](../docs/concepts/actors/index.mdx), [coordination](../docs/capabilities/coordination.mdx) and
[ordered streams](../docs/capabilities/events/streams.mdx) are the baseline. An author who reads them today chooses between three
placements, a snapshot store, two proxies and two ways to feed events into an actor, for jobs that durable objects, journals,
queues and client calls do. After this change an actor is one thing: calls to live memory or to a live resource, one at a time, in
the process that asks. A role lease elects one process and does nothing else. An application that follows live values from
several nodes has two documented ways, and a stream that continues at another node says so. Everything that existed for a home is
removed, without a stub.

## User scenarios

### An author writes an actor without choosing where it lives (P1)

- **Given** a class with `[Actor]` and a key, **when** two processes call the actor of the same key, **then** each has its own, and
  no call fails or waits because of the other process.
- **Given** a host without a database, or one on SQLite, **when** it has actors, **then** it starts and they work.
- **Given** an actor that wants to begin warm, **when** it is activated, **then** it reads what the application stored before its
  first call.
- **Given** an actor whose method sends a message or calls a durable object, **when** more actors are active than the pool has
  connections, **then** each of them works, because none keeps a connection between its calls.
- **Given** an actor that takes a scoped service in its constructor, **when** the application is built, **then** the build fails and
  says how a method gets the service.
- **Given** a method that takes a service as a parameter, **when** a caller calls it, **then** the caller sees no such parameter, and
  each call works with a service of its own, also while another call of the actor waits.
- **Given** a stream or a lifecycle method that takes a service as a parameter, **when** the application is built, **then** the build
  fails and says why.

### A page follows live values from any node (P1)

- **Given** three nodes that each read the same source, **when** a page opens on any of them, **then** it gets the current value and
  every newer one, and nothing had to be routed.
- **Given** a source that allows one reader and three nodes, **when** a page follows a key on any node through a journal, **then** it
  gets every value once and in order, also after it changed the node.
- **Given** the process that reads the source stops, **when** another one takes the role, **then** the pages on every node get the
  values that follow without connecting again.

### A reader that arrives at another hub can tell (P1)

- **Given** a reader of a `StreamHub` with a position, **when** it asks the same hub again, **then** it gets what it missed, as far
  as the hub keeps it.
- **Given** the same reader, **when** it asks the hub of another node or of a restarted one, **then** it is answered as a new reader
  is, and the positions it gets differ from its own in a way it can see.
- **Given** a reader with a text that is no position, **when** it asks a hub, **then** it is answered as a new reader is.
- **Given** an item of a stream that a handler answers as JSON, **when** a browser reads it and hands the position back, **then** the hub
  recognizes it.

### An author who used what goes is told what to write (P1)

- **Given** an actor with `[ConsumeEvent]` on a method, **when** the application is built, **then** the build fails and says that a
  delivery reaches one node, and that a handler with a row or a durable object takes its place.
- **Given** a method with `[ConsumeJournal]`, **when** the application is built, **then** the build fails.
- **Given** a database with role leases of the former version, **when** the migrations run, **then** the holder's address is gone and
  every role has the holder and the end it had.
- **Given** a node of the former version that holds a role, **when** the migrations run, **then** it cannot renew the role any more, and
  a node of the new version takes it when the lease has ended and not before.
- **Given** an application with snapshots, a home, shards or a proxy, **when** its author reads the changelog, **then** each removed
  member has its replacement there, and the snapshots a statement that keeps them.

### Work reaches the process that holds a role (P2)

- **Given** two nodes that run the same consumer, **when** an event is published or an entry appended, **then** either of them handles it,
  whatever roles they hold.
- **Given** an endpoint of the application that answers for a role, **when** the ingress asks each node, **then** only the holder passes, and
  `/healthz` answers for all nodes as before.
- **Given** the holder of a role stops, **when** another process tries next, **then** that one holds the role, and until then nobody does.
- **Given** a worker of the holder that waits for a call which never answers, **when** its hold ends, **then** the worker is told while it
  waits, and before another process can hold the role.
- **Given** a job or a message with a role, **when** a process holds the role, **then** only that one runs it, as today.
- **Given** an event that must be handled where a resource is, **when** its consumer enqueues a message with the role, **then** the
  message commits with the end of the delivery, and waits while nobody holds the role.

## Requirements

### Actors

- **FR-001**: `IActorSystem.Get` MUST answer the actor of the calling process, and no setting, attribute or registration MUST change
  where an actor lives.
- **FR-002**: `[Actor]` MUST have `Name`, `KeyType`, `MailboxCapacity`, `MailboxFullMode`, `IdleTimeoutSeconds` and
  `CallTimeoutSeconds`, and nothing else.
- **FR-003**: These MUST be gone: `ActorPlacementMode`, `IActorHomeLease`, `IActorPlacementResolver`, `ActorVirtualShard`,
  `ActorNotHomedException`, `AddElarionActorHome`, `IActorState<T>`, `IActorStateReader`, `IActorSnapshotStore` with its types,
  `[ActorKey]`, the metric `actor.snapshot.conflicts`, and the package `Elarion.Actors.PostgreSql`.
- **FR-004**: The generated facade, the order of calls, mailbox limits, timeouts, `[Reentrant]`, activation, passivation, streams
  out of an actor and the telemetry that stays MUST behave as before.
- **FR-005**: The build MUST refuse `[ConsumeEvent]` on a method of an actor with `ELACT014`. The message MUST name the reason and the
  two replacements, and MUST NOT suggest `[Service]`.
- **FR-006**: `[ConsumeJournal]` MUST be possible on a class only.
- **FR-007**: `ELACT008`, `ELACT009`, `ELACT010` and `ELACT013` MUST be gone and MUST NOT be used for something else. `ELACT012` MUST
  refuse a stream method with a `CancellationToken` and nothing else.
- **FR-008**: `Elarion.Actors` MUST NOT need a database, a role lease or a package that has one.
- **FR-009**: An actor MUST be able to use the durable blocks from its methods, and an idle actor MUST NOT hold a database connection.
  The build MUST refuse a service in the constructor that it knows to live shorter than the actor, with `ELACT015`, and the message
  MUST name what to do instead. A service that is registered with a key, such as a role lease, MUST be resolved by it.
- **FR-015**: A method of an actor MUST be able to take services as parameters, marked with `[FromServices]` or `[FromKeyedServices]`.
  The facade MUST NOT show them. All of one call MUST come from one scope, which no other call shares and which MUST end before the
  caller has the answer, also when the method fails. A method without such a parameter MUST NOT pay for a scope. Where a call
  has no such scope, in a stream method and in the methods of `IActorLifecycle`, the build MUST refuse the parameter with `ELACT016`.

### Roles

- **FR-010**: These MUST be gone: `UseElarionRoleHolderProxy`, `UseElarionPartitionHolderProxy`, `AddElarionInstanceAddress`,
  `IInstanceAddressProvider`, `RoleLeaseOptions.AdvertisedAddress`, `IRoleLease.CurrentHolderAddress`, `IRolePartition` with its
  types, `AddElarionPostgreSqlRolePartition`, `GetPartitionRole`, `EventSubscriptionDescriptor.ResolveDeliveryRole` with its
  delegate, and `JournalConsumerDescriptor.RoleOf`.
- **FR-011**: A role lease, a job's `Role` and a message's `Role` MUST behave as before.
- **FR-012**: The migration plan MUST remove the holder's address from the table of the role leases, and MUST keep its rows.
- **FR-013**: A delivery of an event and an entry of a journal MUST be handled by any node that runs the consumer.
- **FR-014**: A role lease MUST give a token that fires when the hold of the process ends, before another process can take the role, also
  while the database does not answer. A renewal MUST NOT fire it, and a later hold MUST have a token of its own.

### Streams

- **FR-020**: The position of an element of a `StreamHub` MUST name the hub as well as the number, and MUST have one text form that
  the `id:` of a server-sent event carries and `Last-Event-ID` and `?after=` take back, and that stands for it in JSON.
- **FR-021**: A hub that is given a position of its own MUST answer what follows it, and show a gap as a jump in the numbers.
- **FR-022**: A hub that is given a position of another hub MUST answer as it answers a reader without a position.
- **FR-023**: A position that cannot be read MUST count as none, as today.

### Pages and the sample

- **FR-030**: `samples/LiveQuotes` MUST show the same price, change and number of a quote on every node of any number of nodes,
  whenever each started, without a database, a role lease or a rule in the ingress, and MUST still run with one command.
- **FR-031**: The published pages MUST say how live values reach every node when each node can read the source and when one can, what
  the second costs in time and disk, and that `StreamHub` ends at its process.
- **FR-032**: The page on coordination MUST show how an ingress finds the holder of a role with an endpoint of the application, and
  that endpoint MUST NOT change what `/healthz` answers.
- **FR-033**: `CHANGELOG.md` MUST name every removed member with its replacement, a statement that copies snapshots into a table of the
  application, and the tables to drop.

## Success criteria

- **SC-001**: A page that changes the node every 1.5 seconds while one process reads a source of 20 values a second for each of 5
  keys gets every value once and in order.
- **SC-002**: In that setup a value reaches a page on any node within 500 ms in 95 of 100 cases, with values collected for 250 ms.
  Measured once, with the spike of the plan; no test holds it.
- **SC-003**: The guide to actors has two pages, and neither they nor the page on coordination mention a home, a shard, a snapshot or a
  proxy.
- **SC-004**: An author finds one answer to "where does this actor live".

## Out of scope

- The design of durable objects. What this change needs from them is in the plan.
- How a node tells the others that something changed, and a client event that stays in its node.
- The names of packages, and whether the role lease keeps a package of its own.
- Memory of one key spread over nodes, calls between nodes, and an actor that moves.
- A reader that continues at another node's `StreamHub` without a gap. A journal gives that.

## Decisions

- [ADR-0309](../docs/decisions/0309-an-actor-is-live-memory-of-one-process.md): what an actor is, and what replaces each use of a home,
  a shard and a snapshot.
- [ADR-0310](../docs/decisions/0310-a-role-lease-elects-a-holder-and-routes-nothing.md): what a role lease is.
- This spec replaces [spec 0109](0109-websockets-through-the-role-holder-proxy.md) and [spec 0125](0125-actors-in-order.md).
