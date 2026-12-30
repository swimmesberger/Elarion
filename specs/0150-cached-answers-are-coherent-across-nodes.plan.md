---
type: Plan
title: "Plan 0150: Cached answers are coherent across nodes"
description: "Hints move out of the SQL tier and learn to go with a commit; the handler cache becomes a small map in the core that a hint clears; requests can ask a node to catch up; settings, client events and sign-ins move onto the hints and four packages go. One node is the default, whose hints stay in the process. Five slices: the channel first, then the cache, which fixes the bug, then everything else on the channel."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# Plan 0150: Cached answers are coherent across nodes

Builds [spec 0150](0150-cached-answers-are-coherent-across-nodes.md) on
[ADR-0300](../docs/decisions/0300-the-nodes-of-a-host-share-one-channel.md) and
[ADR-0301](../docs/decisions/0301-cached-results-leave-every-node-with-the-commit.md). There is no migration to write. `elarion_cache` is left behind; the changelog says that it can
be dropped.

## What was tried first

Spikes of 2026-12-28 against HybridCache 11.0.0, Npgsql 10.0.3 and PostgreSQL 18.7. The code was thrown away; the numbers are in the ADRs.

- The bug and the race are real. A computation that overlaps the eviction is stored and served, on one node, and a caller who comes after the eviction joins it.
- A map with a slot per key, cleared by a `NOTIFY` in the transaction, answered nothing old in 1,500 rounds with an event right behind the commit.
- `LISTEN` for a new channel on the live connection loses nothing.
- `fetch` with `cache: 'no-cache'` sends `Cache-Control: max-age=0` by itself, for `POST` and `QUERY` too. Measured in Chromium against another origin: a `GET` gets no preflight, and the preflight of the others asks for the same headers as
  without it. A `Cache-Control` header set by hand does cause one. `cache: 'reload'` behaves the same with `no-cache`, but the runtime of Cloudflare Workers takes only `no-store` and `no-cache`.

Three mistakes cost time and are easy to make again in the listening loop, which waits for a notification and must be interrupted to run a statement:

- Never cancel the wait while holding the lock that the notification handler takes.
- Cancelling runs the loop's continuation inside `Cancel()`. Await the wait with `ConfigureAwait(ConfigureAwaitOptions.ForceYielding)`.
- Never give Npgsql's `WaitAsync` the token that somebody else cancels. Npgsql 10.0.3 looks at the token and then sets the timeout of its read, and a cancellation in between is forgotten: the wait goes on to its end, here seven seconds, and who asked gets a no after four. Measured on 2026-12-29 with a second thread that cancels as the wait begins: about one in 800 waits. Give it a token of its own and cancel that once the call has returned its task (`PostgreSqlHints.InterruptibleAsync`): none in 187,000.

A `WaitAsync` that reads can be cancelled: the connection stays open and nothing is lost.

## Interfaces

```csharp
namespace Elarion.Abstractions.Coordination;

public interface INodeHints {                                   // singleton, always registered
    bool ReachesOtherNodes { get; }                             // false on a host of one node; whoever would ask or tell others looks here first
    void Send(string channel, string text);                     // a wake-up: returns at once
    Task SendAsync(string channel, string text, Task<bool>? commit = null);    // ends when it is out, after 2 s at the latest, and then goes on trying
                                                                // with a commit: goes out when that ends with true, never on false; CatchUpAsync waits for it
    IAsyncDisposable Listen(string channel, INodeHintListener listener);
    ValueTask<bool> CatchUpAsync(CancellationToken ct);         // heard every hint that was out before the call, with a commit or by a SendAsync that ended; false: not within 2 s, or it does not hear at the moment
}

public interface INodeHintListener {                            // must not block; on PostgreSQL called one after the other, in the process on the thread that sends
    void Received(string text);
    void Listening();                                           // from now on it hears; look at everything
    void Interrupted();                                         // it may miss something from now on
}

public interface ICommitHints {                                 // scoped
    ValueTask SendAsync(string channel, string text, CancellationToken ct);         // with the commit; without an open unit of work now, and this node has heard it afterwards
    void SendAfterCommit(string channel, string text);                              // follows the commit, dropped on a rollback; nobody waits for it
    IDisposable BeforeEachCommit(Func<CancellationToken, ValueTask> work);          // runs in every transaction the scope commits, until it is disposed
}
```

```csharp
namespace Elarion.Sql;

// What an INodeHints implements as well when it lives in the application's database. PostgreSqlHints does; one on Redis does not.
public interface ISqlTransactionHints {
    bool IsCarriedBy(DbDataSource dataSource);                  // whether a transaction of this data source reaches the nodes; not that of a tenant's store
    ValueTask SendAsync(DbTransaction transaction, IReadOnlyList<NodeHint> hints, CancellationToken ct);   // its last statement
}
```

`IHandlerCache.InvalidateAsync` becomes `InvalidateWithCommitAsync`. It is called inside the transaction, where the old one was called after it, so the compiler has to point at every implementation. An implementation that evicts elsewhere, such as a
shared cache, does it in `IAfterCommit`.

Whether a scope wants a current answer is `ICacheFreshness` in `Elarion.Abstractions.Caching`. A scope wants one unless told otherwise (FR-032); the endpoints that answer requests tell it, from `Cache-Control`, where they seed the idempotency key.

## Pieces

| Package | What |
| --- | --- |
| `Elarion.Abstractions` | The interfaces above. `ISignInRelay` and its listener go |
| `Elarion` | `InProcessNodeHints`, the default of every host, whose `ICommitHints` without a SQL session sends at once, before the after-commit work of the handler; the cache: `HandlerCache`, its options (`Elarion:Caching`), its telemetry under the names it has. `CacheInvalidationDecorator` inside the unit of work. `OpenSignIns` on `INodeHints` |
| `Elarion.Sql` | `SqlCommitHints`, a step of `SqlSession` around its commit. `ISqlHints` and `SqlSignInRelay` go |
| `Elarion.Sql.PostgreSql` | `PostgreSqlHints` implements `INodeHints` and is registered in its place when `Elarion:SeveralNodes` is `true`; `OtherNodesCheck` (FR-035); the mark in the application name |
| `Elarion.Generators` | `AppendCacheInvalidationDecorator` moves inside the stages that own a unit of work, next to the audit success recorder; the module's registration names the resources its queries cache |
| `Elarion.AspNetCore`, `Elarion.Grpc`, `Elarion.AspNetCore.Mcp`, `Elarion.Connections` | Seed the freshness of a request: from `Cache-Control` for operations, HTTP endpoints and JSON-RPC over HTTP, next to the idempotency key (`IdempotencyKeyMiddleware`, `OperationEndpoint`); "need not be current" for the others |
| `elarion-client-generator` | `cache: 'reload'` on queries |
| `Elarion.Settings`, `Elarion.Settings.Sql` | One change source on the hints; `SettingsChangeDispatch`, `ISqlSettingsChangeNotifier`, `ISettingsChangePublisher` and `MultiInstanceChangeNotificationWarning` go |
| `Elarion.ClientEvents` | The publisher sends the envelope as a hint; a listener gives it to `IClientEventLocalDelivery`, which becomes internal. `IClientEventBroadcaster` goes |
| `Elarion.Queues`, `Elarion.Journals`, `Elarion.Devices`, `Elarion.Connections.PostgreSql`, `Elarion.ClientCommands` | `INodeHints` instead of a nullable `ISqlHints`. Their `ReachesOthers` asks `ReachesOtherNodes`; `ClientCalls` does before it asks the relay. `WakeOtherNodes` of queues and journals stays, for a host of several |
| Deleted | `Elarion.Caching`, `Elarion.Caching.PostgreSql`, `Elarion.ClientEvents.PostgreSql`, `Elarion.Settings.PostgreSql`; `Microsoft.Extensions.Caching.Hybrid` and `Microsoft.Extensions.Caching.Postgres` in `Directory.Packages.props` |

### One node

- `INodeHints` is resolved once: the application's own, else `PostgreSqlHints` when the host names PostgreSQL and sets `Elarion:SeveralNodes`, else `InProcessNodeHints`.
- **Commit** (FR-001, FR-034): right before `COMMIT` the session hands its texts to `SendAsync` with a task for the commit, and ends the task when the commit has ended. In the process that is a list and a counter. An unknown end counts as committed, because
  an eviction or a settings watcher too many does no harm.
- **`CatchUpAsync`** waits for the commits with hints that were under way when it was called, and ends without a wait when there is none. So a request with `no-cache` that arrives between the commit and the eviction does not get the old value.
- **Client events** go to the node's subscribers as objects, without JSON and without the limit of 8,000 bytes. The publisher awaits `CatchUpAsync` first (FR-008).
- A default eviction that no query of the host caches does nothing: `ReachesOtherNodes` is `false`.
- `Interrupted` is never called, so the cache is never off.
- **The check** (FR-035): the data source puts ` elarion:{scope}:{node id}` behind the application name, whose own part is cut so that all of it fits into 63 bytes. The question is one `SELECT DISTINCT application_name FROM pg_stat_activity` for the database and the
  scope, without the node's own mark. A node that two answers in a row name is the mistake the log warns about, so two deployments within a minute are none. When another node has gone since the last question, also while a third one stays, the listeners get `Listening`, which is what they get when a connection is back: the cache empties itself, the settings are read again, and the pages query again. A node shows up while it has a
  connection open, and Npgsql closes one that nobody has used for five minutes. A data source that the application handed over has no mark, and then there is no check; the page says so.

### Hints on PostgreSQL

All of this is for a host with `Elarion:SeveralNodes`.


- **Order** (ADR-0300, point 2): the pending set gets a list beside it. One send at a time stays, 50 per statement; PostgreSQL delivers the notifications of one transaction in their order.
- **Retry** (FR-015): the batch that failed stays in front and is sent again with a growing delay, for a minute. At 10,000 waiting texts the oldest go, with one warning until nothing waits any more.
- **What cannot be sent** (FR-015): a text with a NUL character or half a surrogate pair, or of 8,000 bytes, throws when it is handed over, as a channel name that is too long does today. PostgreSQL refuses the whole statement for one such text.
- **Stopping** (FR-015): `DisposeAsync` sends what waits for up to 2 seconds. Today it clears it, which was right for wake-ups.
- **Name** (FR-031): the channel's name gets the schema of the connection string's `Search Path` behind it, shortened to a hash where it would pass 63 bytes. Without a `Search Path` it stays as it is.
- **Connection** (FR-031): `Elarion:Hints:ConnectionString` for listening. Sending goes over the host's data source, which works through a pooler.
- **A new channel** (FR-016): `LISTEN` on the live connection, by interrupting the wait. It has the same limits as every other statement there, because a connection that is dead without an error may show here first. `Listening` is called for the new listener only. The same way serves `CatchUpAsync`.
- **Hearing** (FR-013): after `LISTEN` the node sends itself a text with a random id on `elarion_nodes`, over a connection of the data source and never over the listening one, and calls `Listening` when it arrives. No arrival within 5 seconds counts as a
  failure of the connection. The probe after 7 quiet seconds is a `SELECT 1` with a command timeout of 5. Npgsql waits 2 seconds more for its attempt to cancel (measured: 17.0 s with a wait of 10), which makes 14; `Cancellation Timeout=-1` on the connection would save them and needs a data source of its own.
- **Catching up** (FR-009): one `SELECT 1` on the listening connection. Callers that arrive while one is running wait for the *next*, never for the one that has already been sent, because it may have passed their commit. No answer within 2 seconds calls
  `Interrupted`, and the answer, when it comes, `Listening`.
- **Commit hints** (FR-002, FR-033): `SqlSession` does this itself around the commit of its own transaction and not as one of its participants, which flush in the order they enlisted and may not enlist another one meanwhile.
  When all participants have flushed, it runs what `BeforeEachCommit` registered and hands the texts to the channel in one statement: `SELECT set_config('lock_timeout', '0', true), pg_notify(…), …`. Nothing but `COMMIT` follows, so no
  other lock is waited for without a limit. A nested unit of work sends nothing; its texts wait for the outer one, and a savepoint that is rolled back takes them out of the list. After the commit the session awaits `CatchUpAsync`, so this node has
  heard them (FR-001).
- **`TransactionScope`** (FR-018): with a `Transaction.Current` and no transaction of the session, the texts are sent in `TransactionCompleted`, as `SessionSettingsChangeNotifier` does today.
- **After the commit** (FR-021, FR-023): when the registered `INodeHints` is no `ISqlTransactionHints`, or the session's database is not the one the nodes listen on, the session hands the texts
  to `INodeHints.SendAsync` with the task of the commit, as on one node, and awaits it once it has committed. That is before the after-commit work, so an event the same node publishes stays behind the evictions, and before the command answers. The session never writes `pg_notify` itself. `ISqlOwnStoreSession` tells the two apart, as
  the notifier of settings does today.

### The eviction stage

It stands inside the stages that own a unit of work. When one is open, it calls `InvalidateWithCommitAsync` after the handler has succeeded. When none is open (`[NoTransaction]`, `[Idempotent]` without a key, no database), it registers the same call with
`BeforeEachCommit` while the handler runs and makes it once more at the end, whatever the result (FR-002). A job that uses `RunEachInTransactionAsync` so evicts per item.

### The cache

- One map from key to slot, and one from tag to keys. A slot is in the map before its handler starts. An eviction removes the slots of a tag under one lock; the finished handler stores its value only if its slot is still
  in the map.
- The handler of a slot runs in the scope of the caller that started it. Callers that wait get its result, also a failed one, and its exception. Only when the starter's own cancellation ended it, the first who waits starts anew (FR-007).
- Values stay serialized, as in HybridCache, so that no caller changes another one's object. The bytes count against the limit, and the entry used longest ago goes first.
- `Interrupted` sets a flag that sends every call to its handler, and `Listening` empties the map and clears the flag. It starts set, until the first `Listening`.
- An open unit of work (`IUnitOfWork.IsOpen`), a `Transaction.Current` and unsaved changes of a participant (`PendingChanges`, which plan 0152 adds to `ISqlSessionParticipant`) go to the handler as well (FR-006).
- `InvalidateWithCommitAsync` sends the physical tags, hashed as today, on `elarion_cache`, several to a text. The tags of a default eviction that no query of the host caches go through `SendAfterCommit` instead (FR-026). The registry
  of cached resources is filled from all modules of the host, also disabled ones, because another node may have them enabled.
- A text it cannot read empties the map (FR-030).
- When the request demands a current answer (`ICacheFreshness`), the cache awaits `CatchUpAsync` before it looks. On `false` it runs the handler.

### The generated client

The time until which queries ask for a current answer is one value of the page, under `Symbol.for('elarion.currentAnswersUntil')` on `globalThis`. A page has several generated clients, one per packaged module, and the events client imports none of them, so a value in
one generated file would miss the others. On a server that renders pages the value is shared by requests, which costs some a shared round trip and nothing else. A command's answer sets it to five seconds from now, and the events client does for each event and for
`elarion.connected`, before it calls the handlers. While it lasts, a query's `fetch` gets `cache: 'no-cache'`. A `GET` of the HTTP client gets the same, which also passes the browser's own cache.

## What the build changed

- **`Send` beside `SendAsync`.** Five of the six users wake somebody and wait for nothing. Without it each of them discards a task.
- **`ISqlTransactionHints` says which database it is** (`IsCarriedBy`) and takes the transaction, so the session need not know what a catalog is.
- **What only the package of a database uses is internal to the core**: how it offers its hints, and the check of FR-035. `Elarion.Sql.PostgreSql` references the core anyway.
- **One policy, on bytes.** `IHandlerCachePolicy<TRequest>` and `IHandlerCachePayloadPolicy` are one `IHandlerCachePolicy<TRequest, TResponse>` that turns a response into UTF-8 bytes and back, with the
  metadata of the canonical options. A value is always kept as bytes, so there was nothing left for a policy without a payload.
- **The caller that computed a result gets it read back from the bytes too.** What a response loses in JSON shows at the first call and not only at the second.
- **`HandlerCacheTags` is how a host knows what is cached** (FR-026). Every assembly's `ElarionAssemblyServices` registers one, and the handler generator adds one with the tags of its `[Cacheable]`
  handlers, also for modules that are switched off. A host without generated composition registers none, and then every tag counts as cached, which costs a hint and never an old answer.
- **`IHandlerCacheInvalidationPolicy.IsDefault`** tells a command's default eviction from a declared one.
- **`ElarionCapability.Caching` is gone.** Every host has the cache, so no module can require it in vain. Its value 1 is not used again.
- **`ISqlSessionParticipant.PendingChanges` is a text**, the name of the context, because a sibling plan (0152) reports it in a message. `IUnitOfWork.HasPendingChanges` and `ISqlSession` say whether there is one.
- **A node listens for client events from its first subscriber on**, as the cache does from its first cached query. A worker reads none, and holds no connection for them. `ClientEventSubscriberRegistry` is the listener, so
  `IClientEventLocalDelivery` is gone and not internal.
- **The generated client asks with the cache mode `no-cache`**, so with `max-age=0`, and not with `reload`: see "What was tried first". A command that failed counts as well, because one that timed out may have changed something.
- **`CacheFreshness` is what a transport puts into its `DispatchScopeContext`**, and the scope of a dispatched call without one takes what the node has. So gRPC, MCP and connections needed no change, and a scope that no transport opened wants a current
  answer without anybody saying so. The tool call of an agent says so itself: it is dispatched, but it is work of the host.
- **`SettingsChangeHint` is public**, with the channel and `Write(scope, key)`: a settings store of the application's own has to tell of its changes, which `ISettingsChangePublisher` was for.
- **On several nodes a settings watcher is called on a thread of its own**, because its callback is the application's and would hold up the hints of the whole node, the evictions among them. On one node the write calls it, as before.
- **SC-001 is measured with the third slice**, on every host the scenarios of the cache run on: 1,000 rounds between two nodes on PostgreSQL, 50 on the others.
- **The review of the finished build found cases in which a node did not know what it had missed**, and each has a test now: a `LISTEN` on a connection that was dead without an error waited 30 seconds, a hint that was not
  out after 2 seconds left the old result on the node of its own command, and a listener that came while the last one left was told that it hears. `SendAfterCommit` went out at once inside a `TransactionScope`.
- **The website's own pages advertised the second level of the cache** (`website/app`), which the list of pages below did not name.

### Measured

`web-load` of the end-to-end web benchmark on 2026-12-28, on a machine that other work kept busy. So builds and commands took turns, and what counts is the median of ten rounds of
three seconds. The rounds of one row lie further apart (by a factor of two to six) than the rows of one column.

| One node, SQLite in memory, commands per second | One caller | 32 callers | Allocated |
| --- | ---: | ---: | ---: |
| `products.update`, whose resource no query caches, before this change (`f907fac8`) | 3,480 | 4,353 | 34.1 KB |
| The same, after it (SC-004) | 3,451 | 5,108 | 34.4 KB |
| `offers.update`, the same command on a resource with a cached query (SC-006) | 4,364 | 5,246 | 36.7 KB |

| PostgreSQL 17 in a container, one run of five seconds | One caller | 32 callers |
| --- | ---: | ---: |
| One node, `products.update` | 819 | 4,236 |
| One node, `offers.update` | 1,153 | 4,648 |
| `Elarion:SeveralNodes`, `products.update` | 1,060 | 4,693 |
| `Elarion:SeveralNodes`, `offers.update` | 810 | 1,962 |

Only the last row pays for the other nodes: commits that carry a hint wait for each other, as [ADR-0300](../docs/decisions/0300-the-nodes-of-a-host-share-one-channel.md) says. A cached
query answers 85,000 to 117,000 times a second, the same query without the cache 12,000 to 19,000 times.

## Slices

Each is one pull request, green alone. The channel comes first and everything else is built on it. The third and the fourth need the second as well, the fifth only the first. The measurement of SC-001 needs the third and the
fourth.

1. **The channel, with one node as the default.** The setting and the check. `INodeHints`, `ICommitHints`, `ISqlTransactionHints`, the implementation in the process and the one on PostgreSQL, with order, retry, `CatchUpAsync`, the live `LISTEN` and `Interrupted`.
   FR-013, FR-015, FR-016, FR-020, FR-021, FR-031, FR-033 to FR-036, and of FR-030 the first sentence. The six users of `ISqlHints` move in the same pull request, because each of their files changes anyway: queues, journals, devices, client calls,
   client commands and sign-ins, whose relay goes. With several nodes they behave as before, and their tests show it with the setting; on one node they send nothing. This is breaking for a host of several nodes, which must set the setting from here on. A new published page says what a hint is, which of the two ways to send to take, and how to replace the channel. The
   contract tests are written here and run against PostgreSQL, the single process and the channel of the test outside the database. `ICommitHints` has no user in the packages until the second slice, so its tests are the only thing that shows
   that it works.
2. **The cache. This fixes the bug.** FR-001 to FR-007, FR-012, FR-022, FR-023, FR-025 to FR-027, FR-029, and of FR-024, FR-028 and FR-030 what concerns the cache. After it a client event still comes over its own connection, so it can overtake an eviction by milliseconds
   (FR-008 is open), instead of the minute of today.
3. **Client events as hints.** FR-008, FR-014, FR-017, FR-019, FR-024, FR-028. `Elarion.ClientEvents.PostgreSql` goes. The channel's name and the JSON stay those of today, so that old and new nodes hear each other during the deployment. A topic whose publisher runs on every node (plan 0157, slice 2) is given to the node's own subscribers and
   sends no hint: `[PublishedOnEveryNode]` on the contract, or `PublishedOnEveryNode()` in the options.
4. **A request that wants a current answer.** FR-009 to FR-011 and FR-032, server and generated client. SC-001 is measured here, or in the third slice when that comes later.
5. **Settings as hints.** FR-014, FR-017, FR-018, FR-024, FR-028. `Elarion.Settings.PostgreSql` goes; name and JSON stay here too.

The bug could be fixed sooner by keeping HybridCache and sending it the evictions over `ISqlHints` as it is. That leaves the race, loses an eviction when a send fails, and the second slice would remove it again.

## Tests

| Seam | What it shows |
| --- | --- |
| Two hosts on one PostgreSQL, with real modules (`Elarion.Tests.Fixtures`) | FR-001 to FR-003, FR-008, FR-022, SC-001: **the bug**, a query cached on both nodes and a command on one; rollback, nested command, replay, preview |
| The cache with a handler that a test holds, and a hint it sends | FR-004, FR-005, FR-007, SC-002: **the race**, on a node that heard the eviction and on the node of the command |
| Two hosts on one PostgreSQL, of which one lacks the cached query | FR-026 |
| The cache with hints of the test | FR-006, FR-010, FR-012, FR-025 to FR-027 |
| A second session that holds the notify lock, because its commit waits for a standby that is not there (`synchronous_standby_names`), and a command with a lock timeout of 250 ms | FR-033 |
| One host on PostgreSQL with nothing set, whose statements and connections are counted; a commit that a test holds between `COMMIT` and its end | FR-001, FR-008, FR-009, FR-016, FR-020, FR-034, SC-003 |
| Two hosts on one PostgreSQL without the setting, with the clock of the test; one that leaves before the minute; two in two schemas | FR-035: **the warning, and the overlap of a deployment** |
| `INodeHints` as a contract: the PostgreSQL and the in-process implementation run the same tests | Order, `CatchUpAsync` with a commit under way, a listener that is added while others hear, commit, rollback, savepoint, no unit of work, several commits in one scope, `TransactionScope`, a text that cannot be sent, stopping with texts that wait |
| PostgreSQL with the listening connection ended by `pg_terminate_backend`, with a proxy that swallows it, and with a listener that never hears itself; two hosts in two schemas | FR-012 to FR-015, FR-031 |
| A store per tenant | FR-018, FR-023 |
| SQLite and a host without a database | FR-024 |
| A channel of the test outside the database, shared by two hosts, once on PostgreSQL and once without a database. It keeps the order, can be interrupted and catches up with an id of its own, as one on Redis would; it also runs the contract tests of `INodeHints` | FR-021, FR-023 |
| The HTTP endpoints with `Cache-Control`; the generated client against a `fetch` of the test | FR-009 to FR-011 |
| The existing tests of settings, client events, queues, journals, devices, client calls, client commands and sign-ins | FR-020; those about options and packages that go are deleted with them |
| Generator snapshots | Where the eviction stands in the pipeline, the registry of cached resources |
| `Elarion.AotHost` | `[Cacheable]` and an eviction in the native binary |
| `WebEndToEnd` benchmark, one command that writes nothing cached, one that evicts, on one node and with the setting, and one query that is cached | SC-004, SC-006 |

`HybridHandlerCache*`, `PostgreSqlHandlerCache*`, `CacheDefaultsGeneratorTests`, `ElarionHostRequirementsTests`, `CompositionEntryTests` and `PinnedVersionsTableTests` name the packages that go.

## Documentation

- `docs/capabilities/caching.mdx`: rewritten for one level; when an entry is gone, `no-cache`, the limit, what a second host on the database needs. Its section on the second level goes.
- `docs/capabilities/events/client-events.mdx`, `docs/concepts/settings.mdx`, `docs/capabilities/tenant-stores.mdx`: the sections on several nodes shrink to a paragraph.
- `docs/capabilities/multi-tenancy.mdx`, `jobs.mdx`, `operating-jobs.mdx`, `migrations.mdx`, `postgres-extensions.mdx`, `blob-storage.mdx`, `open-sign-ins.mdx`, `events/streams.mdx`, `telemetry.mdx`,
  `docs/concepts/persistence-and-transactions.mdx`: names and links. A new page, `docs/capabilities/node-hints.mdx`, says what hints are, which way to send to take and how to replace the channel (slice 1).
- `docs/reference/packages.mdx`, `attributes.mdx`, `conventions.mdx`, `diagnostics.mdx`, `configuration.mdx` (`Elarion:SeveralNodes`, `Elarion:Hints`); `docs/getting-started/installation.mdx`; `docs/tutorial/hosting.mdx`, which says what to set for a second node or a worker beside the web
  application, and for a deployment that overlaps; `features.mdx`; `docs/architecture.md`, which names `Elarion.Caching` as its example.
- `GLOSSARY.md`: **Hint** gets the text and the two ways to send. `AGENTS.md`: "not built yet" goes from the rule on scale (slice 1). `CHANGELOG.md`: first, that a host with several nodes must set `Elarion:SeveralNodes`; for each package and call that goes, what to delete, that nodes of the old and the new version do not evict each
  other's results while a deployment replaces them, that a host with a schema or a channel name of its own exchanges no events and settings between the two versions meanwhile, and that `IHandlerCache.InvalidateAsync` became
  `InvalidateWithCommitAsync` and is called before the commit. The skill in `.agents/skills/elarion/`.
- `samples/Billing`: three references go.
- ADR-0020 and ADR-0024 are marked as superseded; the note at their top that the packages still work goes with the slice that removes them.
