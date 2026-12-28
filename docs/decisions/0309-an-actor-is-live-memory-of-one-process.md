---
type: Architecture Decision Record
title: "ADR-0309: An actor is live memory of one process"
description: "Elarion.Actors keeps what only an actor can do: a mailbox over live memory or a live resource in one process. Single-home placement, virtual shards, durable snapshots and the consumption of events and journals go, and Elarion.Actors.PostgreSql with them, because durable objects, journals, queues with a role and client calls do each of these jobs without a home. A stream's position names its hub, so a reader that arrives at another node gets a reset it can see."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T16:00:00Z }
status: stable
---
# ADR-0309: An actor is live memory of one process

- Status: Accepted (2026-12-28)
- Date: 2026-12-28
- Supersedes: [ADR-0046](0046-actor-event-consumers.md) (events into actors),
  [ADR-0047](0047-actor-state-snapshotting.md) (snapshots), [ADR-0048](0048-single-homed-actors.md) (the home) and
  [ADR-0061](0061-virtual-sharded-actors.md) (shards)
- Amends: [ADR-0042](0042-in-memory-actors.md) (its third use, the coordinator, is a durable object's),
  [ADR-0052](0052-ordered-streams.md) ("Reach: home-served by design", and what a position is),
  [ADR-0053](0053-bidirectional-client-connections.md) ("node-local port, home-routed composition"),
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (actor snapshots in the catalog),
  [ADR-0231](0231-a-durable-object-is-a-class-whose-calls-are-transactions.md) ("Direction for actors with durable state"),
  [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (actors as consumers) and
  [ADR-0282](0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md) (its last sentence on the home)
- Related: [ADR-0310](0310-a-role-lease-elects-a-holder-and-routes-nothing.md) (the proxy, the partitions and the roles of
  deliveries, which existed for the home), [spec 0157](../../specs/0157-actors-in-one-process.md)

## Context

The actor of ADR-0042 is small: a class whose calls run one at a time in the memory of a process. Four decisions then gave it
what a cluster has. ADR-0047 added snapshots because its memory is lost. ADR-0048 added a home because several nodes each had
an actor of the same key. ADR-0050 added a proxy because nobody reached the home. ADR-0061 added shards because everything
lived on one node. Each followed from the one before.

Since then other blocks do these jobs, and do them better:

- A **durable object** (ADR-0231) decides once, with state and an alarm, in the caller's transaction and on any node.
- A **journal** (ADR-0275) brings facts in order, per key, and any node streams it to a browser.
- A message of a **queue** and a **job** can name a role, so that only its holder runs it.
- A **client call** (ADR-0282) asks a connection on any node.

No package of the framework uses actors. One sample does, and it uses the home without a lease, where the setting does
nothing. The actor pages tell most applications to use none, and still teach three placements, two proxies and a snapshot
store.

The home was never complete either. A call from another node throws `ActorNotHomedException`, a TCP device must know which node
is home, an open socket does not follow when the role moves, and all actors of the application share one node.

## Decision

1. **An actor lives in one process.** Each process has its own actor for a key, and `Get` answers the one of the process that
   asks. There is no setting for it. `ActorPlacementMode`, the home lease, the shards and `ActorNotHomedException` go.

2. **An actor keeps nothing.** `IActorState`, `IActorStateReader`, the snapshot store and the repetition of a turn after a
   conflict go, and the package `Elarion.Actors.PostgreSql` with its table. An actor that wants a warm start reads a row of the
   application in `OnActivateAsync` and writes it when it likes.

3. **An actor consumes neither events nor a journal.** A delivery reaches one node, whichever is free, and the actor of the key
   exists on each. So on more than one node a delivery changes the memory of one and leaves the others wrong. `[ConsumeJournal]`
   is for classes only, so the compiler refuses it on a method, and the build refuses `[ConsumeEvent]` on an actor's method with a message of
   its own (`ELACT014`): the general one asks for `[Service]`, which would be the wrong repair. What belongs to a fact is a
   handler, which writes a row or calls a durable object in the transaction of the delivery.

4. **Two uses remain**: an actor owns a live resource that each process has for itself (the session a device opened to this node,
   the socket of a browser), or it holds hot values that may be lost (readings, presence, a write buffer, the last price). For both,
   one actor per process is right. A resource the application opens itself and may open once, such as a session with a mail server
   that pushes, is no actor's: a role lease decides who opens it.

5. **One question decides how live values reach every node: can each node read the source?**

   | The source | Who reads it | How the other nodes see it |
   |---|---|---|
   | gives every node the same (a multicast feed, a broker's fan-out, a table) | each node | they read it themselves. Actors and `StreamHub` stay inside the process; client events do only in an application without `Elarion.ClientEvents.PostgreSql`, which sends every topic to all nodes |
   | allows one reader (a licence for one connection, a serial line, one account) | the holder of a role lease | through the database |

   With one reader, the kind of value decides what crosses the database:

   - **Only the newest counts**: a client event with its value, and a row per key that the reader writes about once a second for
     the first look.
   - **Every value counts**: a journal, one entry per key for what happened in the last 250 ms or so. Any node streams it, and
     a browser goes on at another node or after a restart.

6. **A position in a stream names its hub.** `StreamHub` numbers from 1, and the hub of another node or of a restarted one does
   too. Today a browser that arrives there with the number 5000 gets no greeting and later the number 17, and cannot tell. The
   position becomes a value of the hub and the number, written as one text in the `id:` of an event. A hub that is asked for a
   position of another one answers as for a new reader. Without a home that is the normal case and no longer the exception.

7. **What stays of the runtime stays as it is**: the generated facade, the mailbox with its limits, `[Reentrant]`, activation
   and passivation, streams out of an actor, telemetry.

## What replaces each use

The uses the pages, the ADRs and specs 0109 and 0125 give for a home, a shard, a partition or a snapshot:

| Use | Block now | Where it is weaker |
|---|---|---|
| Decide once after a series of events (escalation, a saga with its own state) | durable object with its alarm; a workflow for several steps | a round trip per call and hundreds of calls a second per key. A local actor can filter hot input and call the object when a limit is crossed, but only where all input of a key reaches one node, as from a device's connection. Behind a load balancer each node sees a part, so a limit on a sum is counted in the database |
| Events into an actor, one by one or in order | a handler with `[ConsumeEvent]` or `[ConsumeJournal]` that writes a row or calls a durable object | a round trip per event. The effect and the end of the delivery are one transaction now |
| State that several nodes write, with a retry after a conflict (an actor with `IActorState` and no placement) | a durable object, or a handler that writes a row | nowhere: the lock comes before the work, and no turn runs twice |
| State read from any node (`IActorStateReader`) | a table, or a `[ReadsOnly]` method of a durable object | nowhere |
| Warm start from a checkpoint | a row, written through `WriteBehindBuffer`, read in `OnActivateAsync` | a few lines of the application; on several nodes it decides who writes |
| One connection to a vendor for the whole application | a role lease; the worker checks `IsHeld` in every cycle and stops with `HoldEnded` | as with the home, nobody has the connection while the role moves: up to 10 s after an ordinary stop, up to 40 s after a crash. With clocks that differ by more than the safety margin, or a process that stands still, two connections are open for a moment |
| One owner per device or account that the application connects to (a fixed partition of roles) | a handful of roles in a loop and a hash of the application ([ADR-0310](0310-a-role-lease-elects-a-holder-and-routes-nothing.md)) | about ten lines of the application. No balance, as before |
| A command for the node with that connection | a queue message or a job with `Role` | the caller gets no answer at once; it reads a row or hears a client event |
| A device or a browser meets its state at the home | rows, and a client call from any node | live memory shared by two connections of one device exists only when both are on one node |
| One live sequencer per key, followed on every node | point 5 | up to the batch later; rows on disk for a day or more |
| Calls of another system in series per key, across nodes | a queue with an ordered key | the caller does not wait for the answer |
| One authoritative memory that people on every node change interactively (a game zone, an auction in memory) | the module runs in a deployment with one replica, and the ingress sends its paths there | no node of the application takes over; the platform starts the replica again. It has to stop the old one first (`Recreate` on Kubernetes, whose default runs two for a while), so each deployment interrupts it and empties the memory. The rule for the ingress is the operator's |
| A request answered by the holder of a role, over any node | the ingress asks each node whether it holds the role ([ADR-0310](0310-a-role-lease-elects-a-holder-and-routes-nothing.md)) | needs an ingress that can ask the nodes per path, which a readiness probe of Kubernetes does not. Tried with Caddy |
| Actors spread over nodes by key | work per key spreads over the nodes by itself in queues and journals | memory larger than one node has no replacement: that is Orleans, Akka.NET or Proto.Actor |

**No use has to keep the home.** The two that come closest are the interactive memory and the request to a holder. For both the
home did what one replica and an ingress rule do, with the same limit: everything on one node.

## Is a batched journal enough for live values?

A spike of 2026-12-28 ran three nodes in one process on PostgreSQL 17. The holder of a lease read a feed of 20 values a second per
symbol and appended one entry per symbol every 250 ms; each node streamed the journal, and three readers changed the node every
1.5 s. Every reader got every entry once and in order.

| | 5 symbols, 63 readers | 500 symbols, 303 readers |
|---|---|---|
| Entries a second | 20 | 1,930 |
| Append to reader, median and 95th percentile | 35 ms, 96 ms | 167 ms, 520 ms |
| Value to reader, median and 95th percentile | 153 ms, 270 ms | 308 ms, 650 ms |
| Disk for one day, the shortest a journal keeps | about 0.5 GB | about 46 GB |

One run each of 15 s, on a laptop with a load average of 60 to 110 from other work, so the times are upper bounds and not a
benchmark. The disk is computed from 277 bytes a row. A page that follows some keys is well served. The full course of a wide feed
is not: there each node reads the source, or the application takes a system for market data.

## Consequences

- The actor guide becomes two pages, and no page has to explain a home. `Elarion.Actors` loses 16 files with about 540
  of its 2,550 lines, and parts of its three largest runtime files; the package beside it goes.
- An actor needs no database at all, so it works the same in a host on SQLite or without one.
- An application with snapshots copies them into a table of its own at the upgrade, when no process of the former version writes
  them any more, and from there into its durable objects where it has some. `CHANGELOG.md` has the statements and the order.
- Deliveries that were bound to the home run nowhere after the upgrade. The former version has to end them, or a statement frees
  them; `CHANGELOG.md` has both.
- A class that must exist once in the cluster looks different now: a hosted service with a role lease. Nothing warns an author
  who gives an exclusive resource to an actor on three nodes. The page says so first.
- **Durable objects need one thing before coordinators move there**: the type of a key checked by the compiler. A facade has it
  (`Get<TFacade>(Guid key) where TFacade : IActorFacade<Guid>`), and `IDurableObjects.Get<TInterface>(Guid key)` throws at run
  time. This is point 3 of the [review of durable work](../durable-work-review-2026-12.md), a requirement here and no design. The
  actors were built without it, so until it is there the changelog and this record are what tells an author.
- **A client event that every node publishes for itself must stay in its node.** With `Elarion.ClientEvents.PostgreSql` three nodes
  that read one feed would send each value three times to every browser, and the package is chosen for a host, not for a topic.
  Until a topic can say that its publisher is on every node, which spec 0150 (hints between nodes) brings, such an application gives
  the values out as a `StreamHub` behind `MapElarionStream`, which never leaves the process.

## Rejected alternatives

- **Keep the home alone and drop shards and snapshots.** The home is what needs the proxy, the address on the lease, the role of a
  delivery and the exception. It would keep most of the cost for the two uses above, which one replica serves.
- **Build the durable actor on a durable object** (the direction in ADR-0231). Its live memory is right on one node only, so it
  brings the home back. No application has asked for it.
- **Keep snapshots for warm starts.** A snapshot from several nodes needs the version check, the repetition of the turn and a
  reader, to save the application one row and two statements.
- **Keep `[ConsumeEvent]` on actors for hosts with one node.** It is right until the second node starts, and then it is wrong
  without an error.
- **Deliver an event to every node.** That is a cache told of a change, not a consumer: no attempts, no order, no end. Hints
  and client events do that.
- **Remove `Elarion.Actors` altogether.** What stays (the mailbox, reentrancy, passivation while streams are read, cancellation)
  is code that applications get wrong, and nothing else serializes calls to live memory.
- **Positions given by the source**, so that a reader goes on at another node's hub. It works only when each node reads the
  same numbers from the source and has them in its ring. A journal does it for every case.
- **`pg_notify` for every value.** It has no memory for a reader that was away, and 8 kB a message (ADR-0052). Hints beside a
  journal do the waking already.
