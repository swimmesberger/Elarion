---
type: Architecture Decision Record
title: "ADR-0300: The nodes of a host tell each other what changed over one channel"
description: "The hint becomes the one way a node tells the others that something changed: a short text over one listening connection per node, heard in commit order. What a poll would find is sent after the commit, what nothing else finds goes with it. A node knows when it may have missed something, and can ask whether it has caught up. A host is one node unless one setting says that it is several, and then nothing leaves the process. The listeners of settings and client events, the sign-in relay and their packages go."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# ADR-0300: The nodes of a host tell each other what changed over one channel

- Status: Accepted
- Date: 2026-12-28
- Related: [ADR-0301](0301-cached-results-leave-every-node-with-the-commit.md) (cached results, which need this),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (one to ten nodes on one PostgreSQL),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (one session is the unit of work on both host tiers),
  [ADR-0091](0091-query-sources-and-requery-hints.md) (re-query hints, not built; it sends through `IClientEventBroadcaster`, which goes, so its publication would be a hint),
  [spec 0150](../../specs/0150-cached-answers-are-coherent-across-nodes.md)
- Supersedes: [ADR-0024](0024-postgres-listen-notify-settings-changes.md) (a listener for settings)
- Amends: [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md) (what a hint is; its point 4 stays),
  [ADR-0043](0043-client-events.md) (the fan-out between nodes), [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (how a
  settings write in a tenant store is announced), [ADR-0290](0290-what-is-open-is-asked-again-whether-its-sign-in-holds.md) (the sign-in relay),
  [ADR-0282](0282-a-client-call-reaches-a-connection-on-any-node-and-is-never-kept.md) (when other nodes are asked)

## Context

Six subsystems tell the other nodes something through `ISqlHints`, over one listening connection per node: queues, journals, devices,
client calls, client commands and sign-in checks. Settings and client events each have a listener of their own beside it, a copy of the same loop with the
same reconnect, the same probe and their own options. Sign-in checks need an interface of their own, `ISignInRelay`, only because the hints
live in the SQL package. The handler cache tells the other nodes nothing at all, which is the bug that started this
([ADR-0301](0301-cached-results-leave-every-node-with-the-commit.md)).

The copies cost more than code. A page is told by a client event to query again, and must then not read an old cached answer. That needs an
order between two messages, the eviction and the event, and there is none between two connections.

`ISqlHints` is made for wake-ups. A hint may be lost at the sender, when the node stops after the commit or the send fails, and nobody
notices. For a queue that costs one polling interval. An eviction or a settings change is polled by nobody.

## Decision

1. **The hint is the one way a node tells the others that something changed.** `ISqlHints` becomes `INodeHints` in `Elarion.Abstractions`.
   `Elarion` has one that stays in the process, which is what a host gets (point 11), and PostgreSQL has the one between nodes. So there is always one, and no caller asks whether it is there.
   No package opens a `LISTEN` of its own.

2. **A hint is a short text on a channel, and that is the payload form.** It is below 8,000 bytes, as `NOTIFY` wants it. A client event is
   light by contract, so its envelope is the text. Texts are sent in the order they were given. Equal ones that still wait go once, which
   never joins two client events, because each has an id.

3. **What a poll would find is sent after the commit; what nothing else would find goes with the commit.** Queues, journals, devices, client calls,
   client commands and sign-in checks stay as they are (ADR-0225). Evictions and settings changes use the scoped `ICommitHints`: on PostgreSQL the `pg_notify` is
   the last statement of the transaction, so it exists exactly when the commit does. A rollback, also one to a savepoint, drops it. The
   sending node hears its own hint over the same connection as everybody else, and the commit returns to its caller once it has (point 6). There is one way to hear something, and each text comes once.

4. **A node hears everything in the order of the commits.** All channels come over one connection, and the listeners are called one after the
   other. So whoever hears a client event has heard every eviction that was committed before the event was published.

5. **A node knows when it may have missed something.** A listener is told when the node stops hearing and when it hears again, and looks at everything
   then. A node counts as hearing only after a hint it sent itself, over another connection, came back: behind a pooler in transaction mode `LISTEN` succeeds and
   nothing ever arrives. A quiet connection is asked after 7 seconds and has 5 to answer, and Npgsql takes up to 2 more to give up, so a dead one is known within 15. A host whose database is behind such a pooler names a direct connection for the hints.

6. **A node can catch up.** After `CatchUpAsync` a node has heard every hint sent before the call. On PostgreSQL it asks one question on the listening
   connection, which gets its answer after what is waiting, and a hint sent with a commit is sent by the commit, so the node has heard of every commit from before the call. Callers that wait at the same time share
   the question. When there is no answer within 2 seconds, the node counts as not hearing until there is one, so nobody waits for a dead connection twice.

7. **A failed send is tried again for a minute**, then dropped with a warning. Today one broken pooled connection loses a hint. A node that stops sends what waits first, for up to 2 seconds, because every deployment stops every node.
   A command does not wait longer than 2 seconds for its hint. When it is not out by then, the node tells its own listeners directly, so that the command's own node never answers what it has changed; they may hear the text a second time. The other nodes hear it when it is out.

8. **Where the commit and the channel are not in one database, the hint follows the commit.** That is so under a store per tenant, where the nodes listen on the catalog, and for a channel
   that is not PostgreSQL. The command answers when the hint is out, so whoever asks another node after the answer is not faster than the hint. The channel says itself whether it can be part of a transaction, so nothing is written to PostgreSQL for a host that replaced it.
   A node that dies in between loses the hint, as ADR-0166 already accepts for settings. Without PostgreSQL the hints reach the process itself.
   SQLite gets no channel between processes.

9. **The commit that carries a hint waits for the notify lock without a limit.** PostgreSQL takes one lock for the whole server while a transaction with a `NOTIFY` commits, and `lock_timeout` counts there. The session sets one,
   5 seconds, and 250 ms for an idempotent command. Without this rule such a command fails at its commit, after all of its work, when others notify at the same time. The statement that notifies is the last one of the
   transaction and lifts the timeout, so every statement before it keeps the limit.

10. **Applications in different schemas of one database do not hear each other.** `NOTIFY` knows databases and no schemas. The schema of the connection becomes part of the channel's name; without one the names are those of today.

11. **A host is one node until it says that it is several.** `Elarion:SeveralNodes` is `false` by default. Then the hints stay in the process, on PostgreSQL too: no connection listens, no commit carries a `NOTIFY`, no message is
   sent, and a client call whose connection is not here is answered at once instead of asking others. The process delivers a hint when its commit has ended and before the command answers. `CatchUpAsync` waits for the commits of this
   process that are under way, and there is mostly none. With `true` the points above hold. A host has several nodes as soon as a second process works on its database: a second copy, or a worker beside the web application. An
   `INodeHints` that the application registers itself needs no setting.

   What protects stored data (claims, leases, checks of a version) never asks this setting. A deployment that starts the new process before it stops the old one has two nodes for a moment.

12. **A node that believes to be the only one makes sure.** It asks PostgreSQL at its start and a minute later which other nodes are connected, and finds them by a mark that Elarion puts at the end of the connection's application name. When it is alone
   both times, it never asks again. When another one is still there after the minute, it writes a warning that names the setting, and asks every minute until it is alone. When one was there and has gone, a deployment has overlapped: the node drops what it has cached and
   reads its settings again, because it heard nothing of what the other one did.

## Evidence

Measured on 2026-12-28 on one busy machine, PostgreSQL 18.7, Npgsql 10.0.3.

A command changes a row and evicts, another connection publishes an event as soon as the commit is there, and the second node reads its
cache when it hears the event:

| The eviction is sent | Old answers |
|---|---|
| in the transaction | 0 of 1,500 |
| after the commit | 353 of 1,500 |

What a `NOTIFY` in the transaction costs, with a disk that takes 5.5 ms to flush (the slowest case; pgbench, one inserted row, 32 clients):

| Transactions | Per second | Latency |
|---|---|---|
| none notifies | 2,684 | 12 ms |
| all notify in the transaction | 207 | 154 ms |
| all notify after the commit | 2,750 | 12 ms |
| 32 clients that do not notify, beside 100 a second that do | 3,019 | 11 ms (the notifying ones 88 ms) |

So commits that notify wait for each other, about one per flush, and the others do not notice them. The lock belongs to the server: commits that notify in one database wait for those in another. On a disk that flushes in 0.05 ms no
difference was visible. The point is to have few of them, and ADR-0301 sends an eviction with the commit only for a resource that some query caches, and after it otherwise. A host of one node pays none of it (point 11).

The lock timeout, shown with a transaction that holds the lock because it waits for a standby that does not answer: a second one with `lock_timeout = 250ms` and a `NOTIFY` failed at `COMMIT` with `55P03` and its row was gone, the
same one without a `NOTIFY` committed, and one that lifted the timeout in the notifying statement waited and committed. Under load it also happens on a disk that flushes fast: of 64 clients at 250 ms, 344 of
31,549 commits failed without the rule and none of 25,221 with it.

A hint sent after the commit was missing on the other node in 16 of 1,000 rounds when the command did not wait for it, a millisecond after its answer, and in none when it did.

Catching up: when the commit returned to its caller, the other node had not heard of it in 938 of 1,000 rounds; after catching up in 0. It took
0.06 ms at the median and 0.22 ms at the 99th percentile, and 2,000 callers at once shared 9 questions. Without it the other node
heard within 4 ms in 99 % of the rounds, and once after 112 ms.

A new channel can be added on the live connection: 20 were, while 1,000 hints arrived, and none was lost. Today a new channel reconnects.

The mark of point 12 was tried with two logins that have no rights beyond connecting: a node saw the other nodes of its application, also one with another login, and neither itself nor an application with another scope. The question took 3 ms.

## Another channel, with Redis as the example

PostgreSQL is the channel, because the application has it already and because only it can make a hint part of the commit. The contract asks for nothing else that is special to it:

| The contract | PostgreSQL | Redis Pub/Sub |
|---|---|---|
| Send to every node | `pg_notify` | `PUBLISH` |
| One order over all channels | One connection | [Messages arrive in the order they were published](https://redis.io/docs/latest/develop/pubsub/). One Redis channel for all hints and one handler that takes them in order keep it in the client library too |
| Know when something may be missed | The connection broke | The same. A message is delivered at most once, so what was sent meanwhile is lost there as well |
| Catch up | A question on the listening connection | Publish a random id and wait until it comes back |
| Go with the commit | Yes | **No.** It is published right after the commit |

The last row is what a host gives up. A node that dies between commit and `PUBLISH` leaves the others with the old value until the entry expires, and for that moment a node cannot catch up with a commit it was
not told of. An event that the same node publishes still comes after its evictions, because both leave through one ordered queue; one that another node publishes may overtake them. In return, no commit
waits for another one. So Redis is a choice for a host whose notifying commits have become the limit, or that has several processes and no PostgreSQL.

Elarion ships no such package. The tests run the contract against a channel outside the database, so the seam is known to hold.

## Closest existing blocks

- **`ISqlHints`** is this block. It is moved, renamed and extended instead of getting a sibling.
- **The journal** keeps what it carries and gives it a number after the commit. It is read by a poll or after a hint, so it cannot tell a node
  *now*, and an eviction is worth nothing a second later.
- **Client events** reach browsers and are authorized per subscriber. They travel over this channel between nodes.
- **Integration events** are work that must happen once, somewhere. A hint is for every node and keeps nothing.
- **`IClientCallRelay`** stays: it waits for an answer and keeps a row. It uses the hints to say that the row is there.

## Consequences

- `Elarion.Settings.PostgreSql` and `Elarion.ClientEvents.PostgreSql` are deleted. With them go `AddElarionPostgreSqlSettingsChanges`,
  `AddElarionPostgreSqlClientEvents` and their options, `IClientEventBroadcaster`, `ISettingsChangePublisher`, `ISqlSettingsChangeNotifier`,
  `ISignInRelay` and `SqlSignInRelay`. A host of one node has all of it with nothing to set, and one of several nodes with one setting.
- The channel names cannot be set any more. Two applications in one database are kept apart by their schemas (point 10). Two in one schema share the framework's tables already, and hear each other.
- One server carries about one notifying commit per flush for all of its databases together. That is the number to look at when many instances share a server.
- An application that replaces the channel registers one `INodeHints` and gets cache, settings, client events and wake-ups on it at once. The section on Redis says what that takes.
- A host that runs several nodes today must set `Elarion:SeveralNodes`. Without it, wake-ups come with the next poll, client calls and client events do not reach the other nodes, and those keep old settings and cached results. The warning of point 12 is there for the
  host that forgets it. It comes from the node that started later, and only on PostgreSQL.
- While a deployment of a one-node host overlaps, the two do not hear each other. An old answer can last until a minute after the old process has gone. A host that cannot accept that sets the setting.
- A node of several needs one listening connection instead of three, and the only node of a host none.
- Client events share one send per node instead of a connection per publish, so a burst costs less, and publishing no longer waits for the database.
- Behind a pooler in transaction mode a node says in the log that it hears nothing, and which option names a direct connection. Today it believes that it hears.
- A command that sends hints with its commit waits for its own node to hear them, 0.06 ms at the median.
- Text sent as a hint can be read by every role that may connect to the database, as today.

## Rejected alternatives

- **The channel on for every host on PostgreSQL.** It is right for everybody without a setting. Most hosts are one node, and they would pay for it with a connection, a probe every few seconds and a lock around their commits, for nobody.
- **Nodes that find out by themselves how many they are**, and send only when they are two. A lock that each one holds on its connection would count them exactly. It costs that connection on every host, and a second node could only start to work when the first has
  confirmed that it sends from now on. That is a protocol on the path of every commit, to replace one line of configuration.
- **A package as the switch**, as today with `Elarion.ClientEvents.PostgreSql`. How many nodes there are belongs to a deployment and not to a build: the same build is one node in a test environment and three in production.
- **A seam per subsystem, each on the hints** (as `ISignInRelay`). It removes the second loop but leaves an interface, a registration and a
  package for each, and all of them say the same.
- **Every hint in the transaction.** ADR-0225 measured the price for queues, where a lost hint costs a poll.
- **Every hint after the commit.** An event overtakes the eviction (the table above), and a node that dies after the commit leaves the others with the
  old value and no sign of it.
- **A row per eviction, read before an event is delivered.** Exact as well, and commits would not wait for each other. It costs a write in every
  command, a read on every node for every event, and a table to clean. It is the way to go if notifying commits ever become the limit.
- **Telling the nodes before the commit to stop caching, and after it to go on.** It would make a store per tenant exact too. It needs a second
  connection while the first holds a transaction, and a time limit for a writer that dies. The gap it closes is a crash within a millisecond.
- **The payload of a client event in a table, with only its id in the hint.** A write and ten reads for an event that is an id already.
- **Waiting until every node has confirmed.** It needs a list of the nodes, and one slow node would slow every command.
- **A Redis package beside the one for PostgreSQL.** One to ten nodes on one PostgreSQL do not need a second server (ADR-0025). The seam is there for those who do.
- **The name "signal".** The glossary has it for workflows. A hint is what this already is.
