---
type: Plan
title: "Plan 0157: Actors in one process"
description: "What leaves Elarion.Actors, the coordination package, the journals and the generators, how LiveQuotes and the published pages change, the slices in build order with their tests, what each removed member becomes, and what this needs from the neighbouring designs."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T16:20:00Z }
status: draft
---
# Plan 0157: Actors in one process

Creates [ADR-0309](../docs/decisions/0309-an-actor-is-live-memory-of-one-process.md) and
[ADR-0310](../docs/decisions/0310-a-role-lease-elects-a-holder-and-routes-nothing.md). Relies on ADR-0231 (durable objects),
ADR-0275 (queue and journal) and ADR-0282 (client calls).

## Slices

Each is green alone and carries its pages, its changelog entry and its tests. 1 and 3 can go in parallel; the others follow in order.

| # | Slice | Requirements | Needs |
|---|---|---|---|
| 1 | A position of a stream names its hub | FR-020 to FR-023 | |
| 2 | LiveQuotes without a home, and the page on live values from every node | FR-030, FR-031, SC-001, SC-002 | 1 |
| 3 | Actors consume neither events nor a journal; deliveries have no role | FR-005 to FR-007 (without `ELACT013`), FR-013, part of FR-010 | |
| 4 | Placement and snapshots go, and `Elarion.Actors.PostgreSql` with them | FR-001 to FR-004, FR-007 (`ELACT013`), FR-008, FR-033, SC-003, SC-004 | 2, 3 |
| 5 | Proxies, addresses and partitions go | rest of FR-010, FR-011, FR-012, FR-032 | 4 |

FR-014, the token `IRoleLease.HoldEnded`, came after the slices, from the review of the design. It is in `PostgreSqlRoleLease`, with its
tests in `PostgreSqlRoleLeaseIntegrationTests`.

FR-009 and FR-015, the durable blocks from an actor, came last (ADR-0323). `ServiceLifetimeKnowledge` is the one table of lifetimes, for the
singleton handler and for the actor, and `ServiceLifetimeKnowledgeTests` compares it with what the packages register.
`InjectedService` writes how a constructor parameter is resolved, for actors and durable objects. The runtime tests are in
`ActorBlocksTests`, with the actor in `tests/Elarion.Tests.Fixtures/Actors`, so the code under test is the generated one.
A service parameter of a method needs one member of the runtime, `ActorWorkItem.CreateScope`, which asks the cell for a scope beside
the activation's own; the rest is generated code. `ActorServiceParameterTests` has the scope of a call.

Slice 2 comes before 4 because the sample is the last user of the home and the proxy. Slice 4 comes before 5 because the shards are
the last user of the partitions.

**Status of the older records.** The ADRs were accepted on 2026-12-28, and ADR-0046, 0047, 0048, 0050, 0061 and 0062 are superseded
since. The packages behave as those say until the slice that removes the feature. Specs 0109 and 0125 become `deprecated` with that slice (5
and 3), not before, because they describe what runs.

## 1. A position of a stream names its hub

- `src/Elarion/Streams`: a value `StreamPosition` of a hub's id (63 random bits, made with the hub) and the number, with
  `TryParse` and a text of the form `<hub>-<number>`. `StreamItem<T>` has `Position` and keeps `Sequence` as its number.
  `StreamSubscribeOptions.ResumeAfterSequence` becomes `ResumeAfter`. With a foreign id the hub ignores it and applies `Replay`.
- `StreamPositionJsonConverter`: the text stands for the position in JSON too. JavaScript reads 5782904893498234234 as
  5782904893498234000, so the hub as a number would come back as another one.
- `MapElarionStream`: the delegate gets a `StreamPosition?`. The journal's endpoints keep their number: a journal has one numbering
  on every node. So `TryReadResumePoint` stays for them, and the hub's endpoint gets its own reader.
- Tests: `StreamHubTests` (own id, foreign id with each `Replay`, a gap), `StreamEndpointTests` (the id on the wire, `Last-Event-ID`
  and `?after=`, garbage), `ActorStreamTests` (a new activation is another hub).

## 2. LiveQuotes and live values from every node

**The sample** stays one project without a database, and becomes right on any number of nodes, because each reads the feed.

| File | Change |
|---|---|
| `Feed/MarketFeedService.cs` | The random walk becomes a feed every node sees the same: price and number of a tick are a function of the symbol and the time (the number is the count of 50 ms steps since a fixed day). It stands for a vendor who sends every subscriber the same. The remark on module gating goes |
| `Quotes.cs` | `QuoteTick` carries the session's opening price. Today each actor takes the first tick it saw, so two nodes would show two changes in percent |
| `Actors/StockQuoteActor.cs` | `[Actor]` without placement; `Watch(StreamPosition?)`. The mailbox, the guard on the number, the 250 ms window and the check for interest stay: the subscribers are on this node |
| `Program.cs` | `AddElarionInstanceAddress` and `UseElarionRoleHolderProxy` go, with the comments on the worker and the home |
| `MarketSubscriptionObserver.cs`, `GetQuote`, `ListQuotes` | Only the comments: the actor of this node answers |
| `README.md` | "Scaling the topology" becomes: start a second one on another port and compare; when the source allows one reader; when every value counts. A note that `Elarion.ClientEvents.PostgreSql` must not carry this topic |
| `LiveQuotes.Api.csproj` | The description without "single-homed" |
| `LiveQuotes.Tests` | The five tests stay. New: two hosts started at different times answer the same quote for a number |

**The way with one reader** is not in the sample, which would need a database for it. It is a section of
`docs/capabilities/events/streams.mdx` and a test over three hosts, made from the spike:

```csharp
[Journal("quotes", Key = nameof(Symbol), KeepDays = 1)]
public sealed record QuoteTicks(string Symbol, IReadOnlyList<QuoteTick> Ticks);

public sealed class MarketFeed([FromKeyedServices("market-feed")] IRoleLease lease, IServiceScopeFactory scopes, …) : BackgroundService {
    // every 250 ms: nothing unless lease.IsHeld; then one entry per symbol with AppendManyAsync,
    // and one statement that upserts the newest quote per symbol for the first look
}
```

What the page has to say about it:

- A holder that hangs longer than its safety margin and wakes up may append beside its successor for one cycle. The reader drops a
  tick whose number of the source is not above its last one, and the upsert keeps the higher number.
- After a crash the role is free when the lease ends, 30 s by default; after an ordinary stop at once. The others try every 10 s, so it
  has a holder again up to 40 s and up to 10 s later.
- A save that hangs would keep the connection open past the role, so each round is linked to `HoldEnded`, and the
  connection is closed in a `finally` when the host stops. The lease is registered before the feed: the host stops in reverse order.
- `IClientEventInterest` knows the subscribers of its node only, so a reader that publishes for all nodes must not ask it.
- `AppendManyAsync` over many keys holds back other appends to the journal until its transaction ends, so it gets a transaction
  of its own. A journal of its own for the feed is the simple way.
- Time and disk: the table of ADR-0309.

**Spike** (`.scratch/spike-0157`, ignored by git, 2026-12-28): three hosts in one process on PostgreSQL 17, a role lease, the journal,
readers on every node and three that change the node every 1.5 s. 3,654 of 3,654 deliveries with 5 symbols, 17,574 of 17,574 with 500, none
twice or out of order. With a window of 100 ms and 5 symbols the median from value to reader was 146 ms instead of 153 ms, for more than
twice the entries, so 250 ms stays the recommendation. A first run with 500 symbols failed on "too many clients": three pools of 100
connections against a server with 100. A page load that opens hundreds of streams at once reads a page of entries for each. The spike did
not kill the holder; the test has to.

## 3. Events and journals out of the actors

- `src/Elarion.Actors`: `ActorKeyAttribute.cs` goes.
- `src/Elarion.Generators`: the relays in `ActorRegistrationGenerator.cs` (about lines 412 to 678 and 1043 to 1120), `RoleExpression` in
  `HandlerRegistrationGenerator.Journals.cs`, the check for a method in `JournalEntryAnalyzer.cs`. `EventConsumerRegistrationGenerator`
  still steps aside for an actor, and the actor generator reports `ELACT014`. `AnalyzerReleases.Unshipped.md`.
- `src/Elarion.Abstractions`: `ConsumeJournalAttribute` for classes only; `JournalConsumerDescriptor.RoleOf`;
  `EventSubscriptionDescriptor.ResolveDeliveryRole` with `EventDeliveryRoleResolver`.
- `src/Elarion.Journals`: `JournalRunner.ElsewhereAsync` and the set it fills, `JournalPrivateQueues.RoleOf`. Nothing else in the package
  asks for a role, so `JournalWorker` and `JournalTestSupport` lose theirs, and `src/Shared/WorkerStores/WorkerRoles.cs` moves into
  `Elarion.Queues`, its only user then. `src/Elarion.Messaging.Journals/EventReaders.cs`: `RoleOf`.
- Messages with a role that wait in `events` or a consumer's private queue at the upgrade keep it, and only a holder of `actors` would run
  them, whom nobody registers any more. The changelog gives the order of the outbox upgrade: stop what publishes, let the former version
  deliver, wait for 0. A count while nodes of the former version still cut deliveries proves nothing, so there is also the statement that
  frees what is left once they have stopped. A handler that replaces a method with `[ConsumeEvent]` names the former consumer in
  `Aliases`, or it begins at its first start.
- Tests: `ActorJournalTests.cs`, `Fixtures/ActorJournals/` and the fixtures' reference to `Elarion.Actors` go; the cases for `RoleOf` in
  `JournalLayerTests` and `EventDeliveryTests` go; `ActorRegistrationGeneratorTests` and `JournalGeneratorTests` get the refusals. `JobRoleTests`
  and `QueueLimitTests` stay and prove FR-011.

## 4. Placement and snapshots

- `src/Elarion.Actors`, whole files: `ActorPlacementMode`, `ActorNotHomedException`, `IActorHomeLease`, `IActorPlacementResolver`,
  `ActorVirtualShard`, `Runtime/RoleLeaseActorHome`, `IActorState`, `IActorStateReader`, `IActorSnapshotStore`, `ActorSnapshot`,
  `ActorSnapshotKey`, `ActorSnapshotConcurrencyException`, `ActorStateFactory`, `Runtime/ActorState`, `Runtime/ActorStateTracker`.
- Parts: `Placement` of `ActorAttribute` and `ActorOptions`; `AddElarionActorHome`; the check in `ActorHost.EnqueueAsync`; warnings and
  constructor parameters of `ActorSystem` and `ActorRuntime`; in `ActorCell` the repetition after a conflict (`_retryItems`,
  `_snapshotConflicted`, `_reEnqueue`, `ReEnqueueConflictedItemsAsync`, `ActorTurnOutcome`).
- `src/Elarion.Actors.PostgreSql`: the whole package, and its line in `Elarion.slnx`.
- `src/Elarion.Generators`: placement and state in the actor generator, the actor's state as a JSON root in `JsonMetadataPlanner.cs`,
  `ELACT013`.
- Tests that go: `ActorHomeTests`, `ActorStateTests`, `ActorVirtualShardTests`, `ActorSnapshotMigrationStreamTests`, `PostgreSqlActor*`.
  Mailbox, reentrancy, activation, stream and system tests stay unchanged and prove FR-004. New: two hosts have an actor each for one key; a host
  without a database. `ActorCallBenchmarks` before and after: a call must not get slower.

**Moving snapshots**, for `CHANGELOG.md`: stop the former version, then copy, once per actor, then drop. In a migration the copy asks
first whether the old table is there (`to_regclass`), because a new database never had it; tried on PostgreSQL 17. Under a store per
tenant the snapshots are in the catalog, which a migration of a tenant does not see, so there a command of the application copies them. A durable
object gets its state and its alarm by a call, in its tenant:

```sql
INSERT INTO escalations (order_id, state)
SELECT actor_key::uuid, state FROM elarion_actor_snapshots WHERE actor_name = 'OrderEscalation';
-- when no older version runs any more:
DROP TABLE elarion_actor_snapshots;
DROP TABLE elarion_actor_schema_history;
```

A migration history whose stream nobody registers is no problem for a run (`IMigrationRunner`), as after the outbox went. A test has to
confirm it for this one.

## 5. Coordination

- `src/Elarion.AspNetCore/Coordination/`: all five files. `src/Elarion.Abstractions/Coordination`: `IInstanceAddressProvider`, `IRolePartition` with
  its types, `CurrentHolderAddress`.
- `src/Elarion.Coordination.PostgreSql`: `PostgreSqlRolePartition`, `RolePartitionOptions`, the partition's registration and role name,
  `AdvertisedAddress`, the address in the lease's statements and row. Version 2 of the stream: `ALTER TABLE elarion_role_leases DROP COLUMN
  address`.
- Tests: `RoleHolderProxyTests` and `RoleHolderProxyWebSocketTests` go; `RoleLeaseMigrationStreamTests` gets version 2 over a table with rows,
  and the statement of the former version against it;
  `PostgreSqlRoleLeaseIntegrationTests` stays.
- The page shows the endpoint for the ingress and says why it is no health check:

```csharp
app.MapGet("/roles/market-feed", ([FromKeyedServices("market-feed")] IRoleLease lease) =>
    lease.IsHeld ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();
```

## Published pages

| Page | Change |
|---|---|
| `docs/concepts/actors/index.mdx` | Shrinks: two uses instead of three, one process, the table "which block instead", the way to Orleans without `IActorState`. Its anchors for old links go |
| `docs/concepts/actors/runtime.mdx` | Gets facade streams and observability from `integrations.mdx`, and "begin warm from a row" |
| `docs/concepts/actors/state-and-placement.mdx`, `integrations.mdx` | Go, with their entries in `meta.json` |
| `docs/capabilities/coordination.mdx` | Shrinks by about 120 of 480 lines: partition, proxy, "Actor home is a specialized role". Gets "Work for the holder" and the endpoint for the ingress. The part on locks does not change |
| `docs/capabilities/events/streams.mdx` | "Multi-node reach: home-served by design" becomes "Live values on every node"; the callout and the table say "batch them into a journal"; positions |
| `docs/capabilities/events/client-events.mdx` | The observer and the pull check without a home; a producer on every node; one that publishes for all |
| `docs/capabilities/events/backends.mdx`, `consuming-events.mdx`, `journals.mdx`, `docs/concepts/background-work.mdx` | The sentences on actors as consumers and on the role of a delivery |
| `docs/capabilities/connections/index.mdx`, `device-gateway.mdx`, `websocket.mdx`, `low-allocation.mdx` | The twin is the memory of the node with the connection; from other nodes rows and client calls; no proxy |
| `docs/capabilities/durable-objects.mdx` | The comparison: an actor is in one process and has no snapshot |
| `docs/capabilities/migrations.mdx`, `tenant-stores.mdx`, `entity-framework.mdx`, `serialization.mdx`, `hosting.mdx`, `telemetry.mdx`, `data-rate-shaping.mdx`, `transports/{server-streaming,http-endpoints,custom-transports}.mdx` | Single mentions |
| `docs/reference/attributes.mdx`, `diagnostics.mdx`, `packages.mdx`, `conventions.mdx` | Actor attributes, `ELACT*`, `ELJRN003`, the package, the lease's row |

Also `GLOSSARY.md` ("Actor" says one process; "Placement" goes; "Ordered stream" and "Role lease" lose the home), `docs/architecture.md`, `README.md`,
`.agents/skills/elarion/SKILL.md`, "Actors, connections, and live updates" in `.github/instructions/framework.instructions.md`, two cards of
`website/app/(home)/page.tsx`, and the XML comments that name the home (`IClientEventInterest`, `IClientEventSubscriptionObserver`,
`IClientConnection*`, `IRoleLease`, `ISqlCatalogSession`). `npm run check:links` finds the links to the two pages and the anchors that go.

## What this needs from other designs

| From | What | Until then |
|---|---|---|
| durable objects | The compiler checks the key's type, as `Get<TFacade>(Guid key) where TFacade : IActorFacade<Guid>` does for actors: the generated interface names its key, and `IDurableObjects.Get` asks for it | A wrong key throws at run time. Slice 4 can ship, but this is what coordinators move to, so it should come first |
| hints between nodes (spec 0150, whose plan has it now, because this one was built first) | A client-event topic can say that its publisher is on every node, so it stays in the node also with `Elarion.ClientEvents.PostgreSql` | Such an application gives the values out as a `StreamHub` behind `MapElarionStream`, which does not travel |
| map of the packages | `Elarion.Actors.PostgreSql` is gone. `Elarion.Coordination.PostgreSql` is one registration, one options class and a table: a package of its own or part of another | It keeps its name |

## Not verified

All five slices are built. `OneReaderFeedTests` kills the holder while pages follow the journal, with three hosts in one test process.

- The same with three processes on three machines, and with real network latency.
- SC-002, the 500 ms, holds in the spike and has no test: a limit on time fails on a loaded machine. The spike did not run on an idle
  one.
- An ingress in front of a real application. The endpoint has a test, and the Caddy configuration of the page was tried by hand with two
  small servers: the paths of the role followed the holder, and answered 503 while there was none.
- A rolling update across version 2 of `Elarion.Coordination` with a node of the former version running. The former statement was run
  against the new table and fails on the missing column; the new one runs against the old table.
- The branches in flight as they are when this one is merged. `feat/client-commands` is in; the designs of the contracts between releases
  and of the notifications between nodes change the journals and the generators too.
