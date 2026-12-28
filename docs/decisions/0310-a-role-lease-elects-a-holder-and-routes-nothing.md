---
type: Architecture Decision Record
title: "ADR-0310: A role lease elects a holder and routes nothing"
description: "A role lease answers one question, whether this process holds the role now. The proxies to the holder, the addresses of nodes, the fixed partitions and the roles of event and journal deliveries go, because the actor home was their only user. A message of a queue and a job keep their role. A request that must reach the holder is routed by the ingress, which asks each node whether it holds the role."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T16:05:00Z }
status: stable
---
# ADR-0310: A role lease elects a holder and routes nothing

- Status: Accepted (2026-12-28)
- Date: 2026-12-28
- Supersedes: [ADR-0050](0050-role-holder-proxy.md) (the proxy and the holder's address) and
  [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md) (partitions, roles of deliveries, the partition proxy)
- Amends: [ADR-0049](0049-role-leases.md) (the actor home as its view, the holder's address) and
  [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) ("What the actors answered":
  `RoleOf` of a journal's consumer)
- Related: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) (the actor home goes),
  [ADR-0272](0272-a-host-asks-its-database-before-it-starts-and-for-its-health.md) (`/healthz`),
  [ADR-0282](0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md) (how a node reaches a connection of another),
  [spec 0157](../../specs/0157-actors-in-one-process.md)

## Context

A role lease (ADR-0049) is a row that one process renews. It was made for the question "am I the one who does this now?", and
has since grown a second half that answers "where is the one who does?":

- `IRoleLease.CurrentHolderAddress`, the column `address`, `RoleLeaseOptions.AdvertisedAddress`, `IInstanceAddressProvider` and
  `AddElarionInstanceAddress`;
- `UseElarionRoleHolderProxy` and `UseElarionPartitionHolderProxy` with a tunnel for WebSockets, 630 lines with the address;
- `IRolePartition` with its hash and `AddElarionPostgreSqlRolePartition`;
- `ResolveDeliveryRole` of an event's consumer and `RoleOf` of a journal's consumer, which send a delivery to a holder.

A search of the repository finds one reason for all of it, the actor home, which ADR-0309 removes. Only the generator for actors
sets a role on an event's or a journal's consumer; an application has no attribute for it. Only the sharding of actors uses a
partition. The only sample with the proxy registers no lease, so the proxy installs nothing there. The published page did offer the
partitions to applications, to give each device one owner; that use has a recipe instead (below).

The first half has users: the worker of the queues asks which roles this process holds before it takes a message with a role, and
applications gate a worker of their own. The worker of the journals asks too, but only for `RoleOf`.

## Decision

1. **A role lease answers whether this process holds the role now, and says when that ends.** `IRoleLease` has `Role`, `IsHeld`,
   `HoldEnded` and `CurrentHolder`, a name for logs and an operator. It has no address.

   `HoldEnded` is a `CancellationToken` of the current hold (added on 2026-12-28, after the review of this design). A worker that asks
   `IsHeld` between two steps does not notice the end while it waits in one, so a call that hangs kept the one connection open beside
   the successor's. The token fires when `IsHeld` turns false, so `HeldSafetyMargin` before another process can take the role: when no
   renewal came in time, also while one hangs; when another process has the role; at the release, before the row is free. A
   renewal keeps it. A hold that ended does not come back: the next one has a token of its own. While the role is not held, the token is
   cancelled already, so work that is started by mistake ends at once.

2. **Work goes to the holder, requests do not.** `JobOptions.Role` and `EnqueueOptions.Role` stay: the message waits in the
   database until the process that holds the role takes it. That is the one way Elarion routes to a role.

3. **A consumer of events or of a journal runs on any node.** `ResolveDeliveryRole` and `RoleOf` go. A fact that must be acted on
   where the resource is becomes a message: the consumer enqueues it with the role, in the transaction of its delivery.

4. **The proxies, the addresses and the partitions go**, with the column `address` in a second step of the stream
   `Elarion.Coordination`, in the same release.

5. **A request that only the holder can answer is a rule of the ingress.** The application maps an endpoint that answers `200`
   while `IsHeld` is true and `503` otherwise, and the ingress sends the paths to the node that answers `200`. It needs a check of its
   own per path: a readiness probe of Kubernetes would take the other nodes out for every request. Patroni does the
   same for the leader of a PostgreSQL cluster behind HAProxy. The published page shows it; it is one line of an application and
   no API. It must not be a health check registered with `AddHealthChecks()`: `/healthz` answers for all of them together
   (ADR-0272), so every node but the holder would count as unhealthy.

6. **What stays public of `Elarion.Coordination.PostgreSql`**:

   | Member | Why |
   |---|---|
   | `AddElarionPostgreSqlRoleLease(…)`, `RoleLeaseOptions` (role, durations, `InstanceId`) | an application elects the one process that reads a feed, holds a connection or runs a loop |
   | `IRoleLease` (Abstractions, keyed by the role) | what that worker asks in every cycle |
   | `IRoleLeaseRegistry` (Abstractions) | what `Elarion.Queues` asks, which does not know the package with the lease. `Elarion.Journals` stops asking |
   | the stream `Elarion.Coordination` and `elarion_role_leases` | an operator sees who holds what |

   The locks of the page on coordination (`RowLockMode`, `[Exclusive]`, `AdvisoryLockKey`) are not part of the package and do not
   change.

## Consequences

- `Elarion.AspNetCore` loses its folder `Coordination`, `Elarion.Coordination.PostgreSql` becomes one registration, one options
  class and a heartbeat. Whether that is still a package of its own is for the map of the packages.
- A role that must be reached over HTTP costs configuration outside the application. A load balancer that can only spread requests
  cannot do it.
- `Elarion.Journals` gets simpler: an entry is handled where its slice is read, or it failed. The way through the private queue for
  an entry of another node goes, and with it the package's interest in roles.
- **Every node of the former version loses its roles for good at the version-2 step**, because its statement writes the column. They
  end within the lease, and the first new node that tries takes them, at most a lease and a renewal later (40 s by default). So the
  gap is as long as there is no new node that runs, as between a separate `db migrate` and the rollout. `CHANGELOG.md` says so.
  (Going back to the former version is refused after every new step of a stream, so it is no case of its own.)
- **A role moves when somebody tries, not at once.** The holder frees it at an ordinary stop, and the others try every `RenewInterval`.
  A hint at the release would wake them; it can come with the hints of spec 0150.
- **The queue worker does not use `HoldEnded`.** A message whose role moves while it runs goes on, as before, and the page on jobs says
  so. The lease of the worker and the lease of the role are in the same database, so an outage stops both. To cancel the message as
  well would need a way of its own to give it back without an attempt, for the rare case that only the role moved. A handler that has
  to stop with the role asks the lease itself, and that attempt counts.
- **A worker has to pass the token on.** The lease cannot stop code that ignores it, and a process that stands still as a whole learns of
  the end only when it goes on. Two holders for a moment stay possible, as ADR-0049 says.
- **An owner per key is written by the application**: a loop that registers a handful of roles, and a hash that is the same in every
  process, so not `string.GetHashCode`. The page has it.
- Nothing in the framework knows the address of a node afterwards. A design that needs one brings it with its reason.

## Rejected alternatives

- **Keep the proxy for applications without a configurable ingress.** It is the reason ADR-0050 gives, and it was for the actor
  home: every scaled application had endpoints that failed on all nodes but one. Without a home that is a choice of a few
  applications, and for them the proxy is one hop more, a second place for the same rule, and code between nodes that must keep up
  with HTTP/2, WebSockets, cross-origin rules and limits.
- **Keep the address on the lease for other uses.** There is none today. An address that nobody dials is wrong without anyone
  noticing, behind NAT first of all.
- **Keep the column for one release and drop it in a later one.** The new statements run with the column there, so nodes of both
  versions could renew side by side and the gap above would not exist. The maintainer decided against it on 2026-12-28: the gap
  happens once, it is short when the migration runs with the rollout, and the other way leaves a column that nothing writes and a
  second change that somebody must remember.
- **Keep `IRolePartition` for applications.** It spreads long-lived roles over nodes by a hash, without balance. Work per key
  spreads better in a queue or a journal, whose workers share it by themselves, and a client that connects to the application is held
  by the node it reached. What is left is a connection the application opens to each of many machines or accounts. For that the
  block would save about ten lines, with an interface, three types and options to explain; no package and no sample uses it.
- **Give the application an attribute for the role of an event's consumer.** It would give the kept member a user. A message with
  a role does it already, with attempts and an operator's view of its own, so it would be a second way to one thing.
- **Drop the lease too, and use an advisory lock of a session.** ADR-0049 names the reason against it: the lock goes with
  a connection, and the process that lost it does not learn it in time. `IsHeld` turns false before another process can hold the role.
- **An event for getting and losing the role, or a method that runs a loop while the role is held.** Both turn the lease into the owner of
  the application's loop: it would start it, wait for it, restart it after a failure and decide what an exception means. A worker is a
  hosted service already, and one token gives it the half that it cannot find out by asking.
- **`HoldEnded` as a method that answers `false` while the role is not held**, or a token that is never cancelled then. The first is a second
  `IsHeld`. The second lets work run on that began a moment after the role was lost.
- **A limit of the application on each cycle**, as the published example had it after the review. It has to be shorter than the margin
  whatever the work needs, it cancels work that is only slow, and it protects nobody who does not know why it is there.
- **Closest existing blocks**: worker leases of the queues and journals say which process a message belongs to, not which process a
  role; `[Exclusive]` lasts for one transaction; a schedule runs a job once and holds nothing. None of them replaces the lease.
