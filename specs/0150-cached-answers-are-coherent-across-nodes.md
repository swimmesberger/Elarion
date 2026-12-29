---
type: Specification
title: "Spec 0150: Cached answers are coherent across nodes"
description: "When a command commits, every node stops answering from the cached results it made old, before any client event about the change arrives. A computation that overlaps the change is not kept, a node that cannot hear the others does not answer from its cache, and settings and client events reach every node without a package or a call. A host is one node, and pays nothing for others, until one setting says that it has several."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:45:00Z }
status: stable
---
# Spec 0150: Cached answers are coherent across nodes

## Intent

The baseline is [Caching](../docs/capabilities/caching.mdx), [Client events](../docs/capabilities/events/client-events.mdx) and
[Settings](../docs/concepts/settings.mdx). A command evicts the cached results of what it writes, but only on the node that ran it. Every other
node goes on answering the old result until the entry expires, which is a minute by default. A page that is told by a client event to query again, and is
answered by another node, then shows the old value and gets no second hint. After this change a cached result leaves every node with the commit
of the command, and a page that queries again never sees the state from before the change. The application writes nothing for it: `[Cacheable]`,
`[CacheInvalidate]`, `[Reads]` and `[Writes]` stay as they are.

```csharp
[Handler, Cacheable(DurationSeconds = 120)]          // as today
public sealed class GetClient(ISqlSession db) : IHandler<GetClient.Query, Result<GetClient.Response>> { … }
```

Most hosts are one node, and that is the default. There everything happens in the process: no connection listens, and no commit carries a message. A host with several nodes on PostgreSQL says so with one setting, and then needs no package and no
call any more for settings changes and client events to reach all of them:

```json
{ "Elarion": { "SeveralNodes": true } }
```

Every node of such a host listens on one connection, and a package that has something to tell the other nodes sends a **hint** there.

## User scenarios

Where a scenario has several nodes, their host is set up for them, unless it says otherwise.

### A changed record is new on every node (P1)

- Given two nodes on one PostgreSQL database that have both cached a query, when a command on the first node commits a change to what the query reads, then
  the second node answers the new state within one second, although the entry's duration has not passed.
- Given the same, when the command fails or is rolled back, then both nodes go on answering from their cache.
- Given a command that another command sends inside its transaction, when the inner one has ended and the outer one has not, then no node evicts, and a query
  that runs in between leaves no old result behind once the outer one commits.
- Given an idempotent command that is replayed, or a preview, when it answers, then no node evicts.
- Given a job that commits after each row, when it has committed the first of many, then every node answers the new state of that row, although the job still runs and also when it fails later.
- Given an idempotent command that evicts, when the commits of other commands hold it up for longer than its lock timeout, then it waits and succeeds.

### A host of one node pays for no other (P1)

- Given a host on PostgreSQL with nothing set, when it uses every feature of this spec, then it holds no connection to listen, and an evicting command sends the same statements as one that evicts nothing.
- Given the same host, when a command commits a change to what a cached query reads, then the next caller gets the new state, and so does a request with `Cache-Control: no-cache` that arrives while the command is still being answered.
- Given the same host behind a pooler in transaction mode, or with its database away for a moment, then its cache works on.
- Given the same host, when it calls a client that is not connected, then the caller is told so at once.
- Given a second node that starts beside it without the setting, when a minute has passed, then the log of the second one warns, and names the setting.
- Given a deployment that starts the new process before it stops the old one, when the old one has committed a change that the new one had cached before, then the new one answers the new state, and a changed setting applies there, at most a minute after the
  old one has gone. Nothing warns when the overlap was shorter than a minute.

### A computation that overlaps the change is not kept (P1)

- Given a query on the second node that has read the old state and is still running, when a command on the first node commits and the second node has heard
  of it, then the query's result is not kept, and the next caller gets the new state.
- Given the same query still running, when another caller asks the same after the second node has heard of the change, then this caller does not wait for the
  old computation and gets the new state.
- Given the same on one node alone, then the same holds.
- Given twenty callers that wait for one computation, when its handler throws, then all twenty get that failure at once, and the handler ran once.
- Given the same twenty, when the request that started the computation is cancelled, then the others are still answered.

### A page that queries again sees the change (P1)

- Given a page that is told by a client event that a record changed, when it queries the record again and any node answers, then it gets the
  state after the change.
- Given a page that has sent a command, when it queries again after the answer and another node answers, then it gets the state
  after the command.
- Given a page whose stream was interrupted, when it is connected again and queries again, then it gets a state no older than the new connection.
- Given a thousand pages that query the same after one event, when they arrive at a node, then the handler runs once.
- Given a page with the parts of two modules, each with a generated client of its own, when one of them sends a command, then the queries of both ask for a current answer for five seconds, without a preflight they did not need before.
- Given a job that another node picks up right after the commit that created it, when it sends a cached query, then it gets the state after that commit.

### A node that cannot hear the others does not guess (P1)

- Given a node whose listening connection was cut, when a cached query is called, then the handler runs, and the answer is the current state.
- Given the same node, when it hears again, then it answers nothing it had cached before.
- Given a node that is just starting, when a cached query is called before the node hears the others, then the handler runs.
- Given a listening connection that is dead without an error, when 15 seconds have passed, then the node has noticed.
- Given a host whose database is behind a pooler in transaction mode, when it starts, then the log says once that the node does not hear and names the option for a direct connection, a metric says the same, and cached queries run their
  handlers. When the option is set, then the node hears.
- Given a node that cannot reach the database for ten seconds, when a hint is sent meanwhile, then the other nodes receive it afterwards. Given two minutes, then a warning says that it was dropped.
- Given a node that is stopped right after a command in a tenant's store has committed, then the other nodes still evict.

### Settings and events reach every node with one setting (P1)

- Given a host on PostgreSQL that has set `Elarion:SeveralNodes`, references no package for it and makes no call, when a setting is written on one node, then a watcher on another
  node fires after the commit, and not after a rollback.
- Given the same host, when a client event is published on one node, then a subscriber on another node receives it once, and one on the same node as well.
- Given the same host, when a client event is larger than a hint can carry, then an error is logged and publishing succeeds. When the database is away, then publishing succeeds too. On a host of one node an event of that size is delivered.
- Given a node that already listens for one feature, when another feature starts to listen, then no hint of the first is lost, and the node still holds one connection for it.
- Given two applications in two schemas of one database, when one publishes a client event or writes a setting, then the other hears nothing of it.
- Given a node that did not hear for a while, when it hears again, then every settings watcher fires, and every page connected to the node is told to query again.

### Inside a transaction (P2)

- Given a command that has changed a record, when it sends a cached query for the record in the same transaction, then it gets its own change.
- Given the same, when the command is then rolled back, then nobody is answered with the discarded change.
- Given a setting that is written inside a `TransactionScope`, when the scope completes, then every node hears of it, and when it does not, then none.

### Tenants (P2)

- Given two tenants in shared tables that have both cached the same query, when a command of the first one commits, then the entry of the second one stays, on every node.
- Given a store per tenant, when a command in a tenant's store commits, then the entries of that tenant leave every node within one second.

### A host without PostgreSQL (P2)

- Given a host on SQLite, in memory or without a SQL database, when a command succeeds, then its cached results leave the process, and nothing warns.
- Given such a host whose application registers a hint channel of its own, when a command on one node succeeds, then the cached results leave the
  other nodes as well, and settings and client events use the same channel.
- Given a host on PostgreSQL whose application registers a channel outside the database, such as Redis, when a command commits, then the cached results leave every node through that channel,
  and when it is rolled back, then nothing is sent.

### Limits, and nodes that are not alike (P2)

- Given a command that writes what no query of its host caches, when it commits, then its commit carries no hint, and one follows it. Given one with a declared `[CacheInvalidate]`, then the commit carries it.
- Given a deployment whose new build caches a query that the old one does not, when a command commits on a node of the old build, then the nodes of the new one answer the new state within one second.
- Given a memory limit of 1 MB, when results of 2 MB in all have been cached, then the node holds at most 1 MB of them, and those used last are still answered from memory. A single result above 1 MB is answered and not kept.
- Given an application that registers an `IHandlerCache` of its own, when a query is cached and a command evicts, then only that cache is used.
- Given a node of a newer build that sends an eviction an older one cannot read, when the older one hears it, then it drops all of its cached results. Any other text it cannot read, it ignores.
- Given an application that referenced the four packages, when it removes the references and the one call and sets `Elarion:SeveralNodes`, then it builds, and its nodes hear each other as before.

## Requirements

### When a cached result is gone

- **FR-001**: When a command that evicts commits, the node that ran it MUST have stopped answering the evicted results before the command answers. On a host that is set up for several nodes (FR-034), every other node on the same PostgreSQL database
  MUST do so within one second.
- **FR-002**: An eviction MUST take effect if and only if the outermost transaction the command runs in commits. A rollback, also one of a nested command alone, MUST drop
  its evictions. When the connection broke during the commit, so that nobody knows how it ended, evicting is right. A command that runs in no transaction MUST evict with every transaction it commits itself, and again when it ends, whatever its result.
- **FR-003**: A preview and a replayed answer of an idempotent command MUST NOT evict.
- **FR-004**: The result of a computation that was running when the eviction arrived MUST NOT be kept. A caller who asks after the eviction arrived MUST NOT get it.
- **FR-005**: A caller who asked before the eviction arrived MAY get the result of the computation it waits for.
- **FR-006**: Within an open transaction, a `TransactionScope` included, and while an EF Core context of the scope has unsaved changes, a cached query MUST run its handler, and its result MUST NOT be kept.
- **FR-007**: A failed result MUST NOT be kept, as today. When the handler throws, everybody who waits MUST get that failure, and the handler MUST NOT run again for them. When the
  caller whose request computes a result goes away, the others who wait MUST still be answered.

### Querying again

- **FR-008**: A client event MUST NOT reach a node's subscribers before the evictions of every command that committed before the event was published have
  taken effect on that node. Where the hint follows the commit (FR-023) this is a SHOULD.
- **FR-009**: A request over HTTP with `Cache-Control: no-cache` or `max-age=0` MUST get an answer that contains every change committed before the request arrived.
  Where the hint follows the commit (FR-023), it MUST contain every change of a command that was answered before the request arrived.
- **FR-010**: Such a request MUST be answered from the cache when the cached result fulfils FR-009, so that many of them do not run the handler many times.
- **FR-011**: The generated client MUST ask as FR-009 says with every query for 5 seconds after a command of the page was answered, after a client event and after the
  events client connected, whichever of the page's generated clients sent the command or received the event. It MUST NOT cause a CORS preflight that the request did not need before.

### When a node cannot hear

- **FR-012**: A node that is not listening MUST run the handler of a cached query. When it listens again it MUST NOT answer anything it cached before.
- **FR-013**: A node MUST notice within 15 seconds that its listening connection is dead or that nothing it is sent arrives, such as behind a pooler in
  transaction mode. It MUST log a warning, once per interruption, and a metric MUST say whether the node is listening.
- **FR-014**: When a node listens again, every settings watcher MUST fire, and every open events stream of the node MUST tell its client to query again.
- **FR-015**: A hint that could not be sent MUST be tried again for one minute and MUST then be logged as a warning. A node that stops MUST first send what waits, for up to 2 seconds. A text the channel cannot carry MUST be refused when it is
  handed over, so that it holds up no other.

### One channel

- **FR-016**: A node of several MUST hold at most one connection to listen, whatever features it uses, and the only node of a host none. Starting to listen for a further feature MUST NOT lose a hint of another one.
- **FR-017**: On PostgreSQL, settings changes and client events MUST reach every node of a host that is set up for several, without a further package or call.
  An event of a topic that the application declares as published on every node MUST stay on the node that published it.
- **FR-018**: A settings change MUST be announced if and only if its transaction commits, a `TransactionScope` included. Under a store per tenant it is announced right after the commit.
- **FR-019**: A subscriber MUST NOT receive a published client event twice, except when the connection failed while it was sent. An event larger than a hint can carry
  (8,000 bytes) MUST be logged as an error and not be sent, as today; on one node it has no such limit. Publishing MUST NOT fail because the database is away.
- **FR-020**: Queues, journals, devices, client calls, client commands and open sign-ins MUST behave as today on a host that is set up for several nodes. On one node they MUST wake what waits in the process and MUST NOT ask or tell others.
- **FR-021**: An application MUST be able to replace the channel with one registration. The cache, settings, client events and every other sender MUST then use it,
  and nothing MUST be sent through PostgreSQL any more.

### Tenants and hosts

- **FR-022**: The rules on which tenant's results an eviction reaches MUST stay as they are ([multi-tenancy](../docs/capabilities/multi-tenancy.mdx)).
- **FR-023**: Under a store per tenant, and with a channel that is not the application's database, the hint follows the commit, and FR-001 MUST hold as long as the node does not stop between the two. When it does, an old result MUST be gone when its
  `DurationSeconds` have passed.
- **FR-024**: On SQLite, in memory and without a SQL database, evictions, settings changes and client events MUST reach the process they happen in.

### Cost

- **FR-025**: A hit MUST NOT touch the database, except on several nodes for a request of FR-009, which shares one round trip with the others that arrive at the same time.
- **FR-026**: When no query of the host's modules is cached under what a command writes, its default eviction MUST NOT be part of the commit and the command MUST NOT wait for it. It MUST be sent after the commit, so that FR-001 holds for a node
  of another build and for another host on the same database; FR-008 and FR-009 are a SHOULD there. A declared `[CacheInvalidate]` MUST always go with the commit. On a host of one node nothing MUST be sent for either.
- **FR-027**: The cached results of a node MUST stay within a memory limit, 64 MB unless `Elarion:Caching:MemoryLimitMegabytes` says otherwise. A result above 1 MB MUST NOT be kept.

### What goes

- **FR-028**: `[Cacheable]` MUST work without a further package. `Elarion.Caching`, `Elarion.Caching.PostgreSql`, `Elarion.ClientEvents.PostgreSql` and `Elarion.Settings.PostgreSql` are no longer
  published, and `CHANGELOG.md` MUST say for each what to remove from the host.
- **FR-029**: An application's own `IHandlerCache` MUST still replace the cache of the framework.

### Side by side

- **FR-030**: A node MUST ignore a hint it does not know or cannot read, because two builds run side by side during a deployment. When it cannot read an eviction, it MUST drop all its cached results.
- **FR-031**: Two applications in different schemas of one database MUST NOT hear each other's hints. The scope and the connection the hints use MUST be configurable, `Elarion:Hints:Scope` and `Elarion:Hints:ConnectionString`.
- **FR-032**: A cached query that is sent by work which is no request, such as a job, an event consumer or a workflow step, MUST be answered as FR-009 says.
- **FR-033**: A commit MUST NOT fail because it carries a hint, whatever lock timeout its transaction has.
- **FR-034**: A host MUST count as one node unless `Elarion:SeveralNodes` is `true` or the application has registered a channel of its own. On one node nothing of this spec MUST open a connection, add a statement to a command or a query, or make a
  command wait for another one, except for the questions of FR-035. A request of FR-009 MAY wait for a commit that is under way.
- **FR-035**: A node on PostgreSQL that counts as the only one MUST find out at its start and a minute later whether another node uses the same database and schema, with one short query each. When another one is still there after the minute, it MUST log a
  warning that names the setting, once, and ask every minute until it is alone. When one was there and has gone, the node MUST drop its cached results, fire every settings watcher and tell its open events streams to query again.
- **FR-036**: Claims, leases and other checks that protect stored data MUST NOT depend on the setting.

## Success criteria

- **SC-001**: In 1,000 rounds over two nodes, in which a command on one node changes a record and a page told by an event queries it on the other, no
  answer is older than the change.
- **SC-002**: In 1,000 rounds in which the computation of a query overlaps the change of what it reads, no caller who asks after the change arrived gets the old state.
- **SC-003**: A host with two nodes and every feature of this spec holds one listening connection per node, where it holds three today. One with a single node holds none.
- **SC-004**: The requests per second of a command that writes nothing cached are the same as before, within the noise of the benchmark.
- **SC-005**: An application on PostgreSQL that uses all of it has four package references and one call fewer than today, and no other change to its code. With several nodes it has one setting more.
- **SC-006**: On a host of one node, the requests per second of a command that evicts a cached result are those of the same command without an eviction, within the noise of the benchmark, also with 32 of them at a time.

## Out of scope

- A cache that nodes share, or that survives a restart.
- Coherence between processes on SQLite.
- Publishing a re-query hint from every command by itself ([ADR-0091](../docs/decisions/0091-query-sources-and-requery-hints.md)). This spec makes the caches ready for it.
- Reads from a replica ([ADR-0037](../docs/decisions/0037-read-replica-routing-and-consistency-tokens.md)).
- Changes made past the application, such as a statement in `psql`. They evict nothing, as today.
- Transactions that an EF Core context runs itself because it is not on the SQL session (`AddDbContext`). The session never sees them, so FR-006 does not hold inside one, and a command that commits one evicts when it ends and not with it (FR-002).
- HTTP caching in browsers and proxies.

## Decisions

- [ADR-0300](../docs/decisions/0300-the-nodes-of-a-host-share-one-channel.md): the nodes of a host tell each other what changed over one channel.
- [ADR-0301](../docs/decisions/0301-cached-results-leave-every-node-with-the-commit.md): cached results live in each node's memory and leave every node with the commit.
