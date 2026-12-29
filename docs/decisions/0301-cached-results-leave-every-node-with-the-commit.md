---
type: Architecture Decision Record
title: "ADR-0301: Cached results live in each node's memory and leave every node with the commit"
description: "The handler cache is the node's own memory, without HybridCache and without a second level. A command's eviction is part of its commit and reaches every node; it also ends computations that are still running; a node that does not hear the others answers nothing from memory; a request that must not be old asks the node to catch up first. A host of one node pays for none of this."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# ADR-0301: Cached results live in each node's memory and leave every node with the commit

- Status: Accepted
- Date: 2026-12-28
- Related: [ADR-0300](0300-the-nodes-of-a-host-share-one-channel.md) (the channel between the nodes),
  [ADR-0124](0124-commands-invalidate-the-queries-that-read-what-they-write.md) (a client queries again after its command),
  [ADR-0043](0043-client-events.md) (a hint and a re-query converge), [ADR-0091](0091-query-sources-and-requery-hints.md) (named the race),
  [ADR-0146](0146-pipeline-stages-and-slots.md) (the stages of the pipeline),
  [ADR-0037](0037-read-replica-routing-and-consistency-tokens.md) (read replicas, not built),
  [spec 0150](../../specs/0150-cached-answers-are-coherent-across-nodes.md)
- Supersedes: [ADR-0020](0020-postgres-unlogged-l2-cache.md) (a second level in PostgreSQL)
- Amends: [ADR-0004](0004-handler-result-caching.md) (what stands behind `[Cacheable]`), [ADR-0017](0017-dependency-light-core.md)
  (the cache needs no package of its own any more), [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (which commands evict)

## Context

`[Cacheable]` stands on HybridCache: a first level in the memory of each node, and a second level in a PostgreSQL table. An eviction reaches the
memory of the node that ran the command and the table. The other nodes go on answering from their memory until the entry expires, after 60 seconds by default
and 120 in Billing's `GetClient`. The published page promises coherence across instances.

It is worse than an old value for a while. A client queries again after its command (ADR-0124) or after a client event (ADR-0043). When another
node answers that query, the client gets the old value and no second hint. The page stays wrong until somebody reloads it.

Looking at it showed three more ways to an old answer. None of them needs a second node:

- **A computation that overlaps the eviction is kept.** ADR-0091 suspected it. A read starts, the command commits and evicts, the read ends and stores what it
  saw before the commit. HybridCache keeps that as valid, and a caller who asks *after* the eviction joins the running computation and gets the old value.
- **A command inside another command evicts too early.** The eviction runs outside the transaction stage. For a nested command that is when its savepoint is
  released, before the outer transaction commits. A read in between stores the old value again.
- **A cached query sent inside an open transaction** stores what it read there, for everybody, also when the transaction then rolls back. And
  it answers from memory what the transaction has already changed.

The last two were found by reading the code. The spec has a test for each.

## Decision

1. **The cache is the memory of each node, and there is no second level.** It is Elarion's own and lives in `Elarion`. HybridCache goes, with
   `Elarion.Caching` and `Elarion.Caching.PostgreSql`. `IHandlerCache` stays the seam for an application that brings another cache.

2. **An eviction is part of the commit.** The stage moves inside the unit of work and hands the tags to `ICommitHints`. What that costs between nodes is paid only by a host that says it has several (ADR-0300, point 11); on one node the eviction
   is a step in memory, and no statement is added. The tags reach every node when, and
   only when, the outermost transaction commits, and before any client event that follows from it (ADR-0300). The node that ran the command has evicted
   before the command answers. A command without a transaction of its own that commits several, such as a job that commits per row, evicts with each of them, and once more when it ends, also when it failed: what it wrote is there.

3. **An eviction finds a computation that is still running.** An entry is in the map from before its handler starts. An eviction takes it out, finished
   or not. Those who already waited get its value, which was current when they asked. It is not kept, and whoever asks later starts anew. No clock is involved.

4. **A node that does not hear the others answers nothing from memory.** It runs the handler, until it hears again and starts empty. So a hint that was
   sent is no case to handle: either the node heard it, or it knows that it did not. What remains is a connection that is dead without anybody knowing, for 15 seconds at most, and a hint that never left its sender. One that goes
   with the commit cannot be lost there; one that follows it can (point 8).

5. **Inside an open unit of work the cache is neither read nor filled**, nor while an EF Core context of the scope has changes it has not saved, which its queries would see.

6. **A request can demand that nothing is older than itself.** That is what `Cache-Control: no-cache`, or `max-age=0`, says in HTTP: check before you answer from the store. The node
   catches up (ADR-0300) and may then answer from memory. The generated client sends it for five seconds after an answered command and after a client
   event. This closes the gap that order alone leaves: the re-query can land on a node that is a few milliseconds behind the one that sent the event.
   Work that is no request, such as a job or the consumer of an event, always demands it: nobody would ask again.

7. **A default eviction goes with the commit only when a query of the host is cached under the resource.** Otherwise it is sent after the commit, and the command does not wait for it. Commits that notify wait for each other,
   and most commands write nothing that is cached. It is not dropped, because a node knows only its own build: another host on the database, or a newer build during a deployment, may cache what this one does not.
   There the eviction can come some milliseconds late. A declared `[CacheInvalidate]` always goes with the commit. On a host of one node nothing is sent at all.

8. **Tenants keep their rules.** Keys and tags carry the tenant as they do today. Under a store per tenant the eviction follows the commit instead of being part of it.
   If the node dies in between, or an event of another node overtakes it, other nodes keep the old value until the entry expires.

9. **The memory is bounded**, 64 MB by default. HybridCache's first level has no limit unless the host sets one.

## Why HybridCache cannot stay

Its public API can evict on a node and compute once per key, but it cannot do the following:

| Needed | HybridCache 11.0.0, measured on 2026-12-28 |
|---|---|
| Evict in the memory of every node | Only the calling node and the second level. The other node answered the old value. Calling `RemoveByTagAsync` on every node works, and each node then writes the eviction to the second level again |
| Not keep a computation the eviction overlapped | Kept as valid, on one node |
| Not join it after the eviction | Joined: the later caller got the old value |

An epoch per tag in the key closes the race through the public API, and was measured to do so. It leaves every earlier entry in memory until it expires: 100 keys
and 200 evictions held 20,000 entries. For a second level, all nodes would also have to agree on the epoch, which is a row that every command
updates and holds locked until its commit.

What replaces it is small, a map, an index by tag and a limit. A spike of it answered no old value in 1,500 rounds over two nodes, nor in the race.

## What the second level was good for

It kept entries over a restart and let ten nodes share one computation. A node now computes for itself, so an expensive query runs up to ten times per
eviction instead of once. The second level sits in the database the query asks, so for a query by key it saved nothing. A result that is so
expensive that ten nodes must not compute it is data: a job writes it into a table.

It could be made correct. An entry would have to keep the snapshot it was read in, and every eviction would be a row, so that an entry counts only when its snapshot has seen all
evictions of its tags. That is a table to write in every command and to clean, for a cache.

## Consequences

- A re-query with `no-cache` after a command or a client event never reads an answer from before the change, on any node, with one database. ADR-0043 and ADR-0124 hold as
  they are written.
- Without `no-cache`, a node can answer an old value for the milliseconds until it hears of the commit. A client that is not generated sends the header itself when that matters.
- A hit costs no database round trip. With `no-cache` it costs a share of one between several nodes and none on one node, so nobody can use the header to get around the cache.
- On a host of one node an evicting command costs no statement and waits for nobody. With several nodes it costs one statement more, and commands that evict wait for each other's flush, on the whole server: a few hundred a second on a slow disk, thousands on a fast one. A
  resource that is written that often is no use in a cache.
- On a host with several nodes and a cache every command sends a hint, most of them after the commit. Equal ones that wait go once, and one send at a time carries up to 50.
- A command that sends a cached query runs it every time.
- A host needs no package for `[Cacheable]`, and one that starts is cold.
- `IHandlerCache` gets a new method for evictions, so that an application's own cache does not compile until somebody has looked at it: it is now called before the commit, where it was called after it.
- Redis as a second level is gone. Two seams are left for it, and they are independent. As the *channel* it replaces `INodeHints` and the cache stays as it is (ADR-0300). As the *cache* it replaces `IHandlerCache`, and
  then needs no channel, because all nodes read the same entries. Such a cache keeps a version per tag, which an eviction raises after the commit (`IAfterCommit`); an entry stores the versions that were read before its
  handler ran and counts only while they are current. That closes the race there, at the price of a round trip per hit.
- A cache is of one process unless the host sets `Elarion:SeveralNodes` on PostgreSQL or registers an `INodeHints`. One that runs several processes without that keeps old answers for `DurationSeconds` in the others.
- When reads go to a replica one day (ADR-0037), a computation must not read a replica that is behind the eviction. Until then nothing does.

## Rejected alternatives

- **Dropping a default eviction that no query of the host needs.** A deployment that makes a query `[Cacheable]` runs old nodes beside new ones. The old ones would drop what the new ones need, and those would answer the old value until it
  expires.
- **Nodes that tell each other what they cache.** Exact as well, but a node would have to wait before it caches, until all others know. The late hint costs no measurable time and needs no such protocol.
- **HybridCache, evicted on every node by a hint.** The smallest change. The race stays, and so does the caller who joins it.
- **HybridCache with epochs in the keys.** See above.
- **A version per tag in the database, read with every hit.** Exact, and then every hit is a round trip and every command holds a row lock.
- **Catching up on every hit.** Exact without the client's help, and measured cheap here. A hit would then cost about what a query by key costs, and the database would
  answer for every node all the time.
- **A shorter default duration.** It makes the wrong page less likely and no less wrong.
- **Sending a second client event when an eviction comes late.** Nobody knows that it was late.
- **Letting `no-cache` run the handler.** After a popular event every page would run its query at once, which is what the cache is for.
- **Sending a page always to the same node.** It needs a balancer that does it, and does nothing for a change made by somebody else.
- **FusionCache.** It has a backplane between nodes, over Redis. It is another dependency and another channel, and an event could overtake its eviction.
