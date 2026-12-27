---
type: Research note
title: "How Marten builds an ordered, replayable event stream on PostgreSQL"
description: "The append, the high water mark, the async daemon, parking, replay and the split between stream and messages, read from Marten 10.7.0, JasperFx.Events and Wolverine."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T16:10:00Z }
status: draft
---

# How Marten builds an ordered, replayable event stream on PostgreSQL

Scope: how Marten stores events in one global order on plain PostgreSQL, how independent consumers read them, what
happens when a number is missing or an event fails, and where messages take over. The question behind it: which of
these primitives could serve an application that wants the useful parts of Kafka and RabbitMQ on the PostgreSQL it
already runs. Wolverine's own inbox, outbox and queues are in the
[Wolverine note](2026-12-16-wolverine-durable-work.md) and are not repeated here. Other queues on PostgreSQL are in
the [queues note](2026-12-23-queues-inside-postgresql.md).

Method: official documentation, source code at a named commit, issues, and the maintainer's own posts. Every claim
carries a source key in brackets that resolves under [Sources](#sources). A sentence marked "(inferred)" is a
conclusion of this note. Nothing was built, run or measured. The blog posts were read through a tool that summarises a
page, so they carry less weight than the code.

Versions read:

| Project | Commit | State |
| --- | --- | --- |
| Marten | `7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86`, 2026-12-23 | 10.7.0; 10.0.0 is from 2026-12-10 |
| JasperFx (holds JasperFx.Events, the shared daemon) | `2f087e700d78e0ce76dc76502e571a421cade448`, 2026-12-23 | 3.38.1, the version Marten references |
| Wolverine | `484797dd532c99a49357fe6e2ad7d74d47e445a4`, 2026-12-25 | `main`; release number not checked |

## The short version

- The stream is one table, `mt_events`, numbered by one PostgreSQL sequence. A number is taken **before** commit, so
  numbers do not follow commit order. Everything difficult in Marten follows from that one choice (inferred).
- A separate detector computes a **high water mark**: the highest number below which nothing can still appear. No
  consumer reads above it.
- A consumer is a name and a position in `mt_event_progression`. The position moves in the same transaction as the
  consumer's own writes, with a compare-and-set.
- Work that must happen outside that transaction goes through Wolverine's outbox and becomes an ordinary message.

The layers, from the bottom (inferred from the code read):

| Layer | Primitive | Table |
| --- | --- | --- |
| 1. Append | per-stream version under a row lock, global number from a sequence | `mt_streams`, `mt_events` |
| 2. Safe mark | the number up to which reading is safe, plus a record of every skip | `mt_event_progression`, `mt_high_water_skips` |
| 3. Consumer | name, position, one owner at a time | `mt_event_progression`, advisory locks |
| 4. Page | ordered batch, effect and position in one transaction | the consumer's own tables |
| 5. Failure | parked identity, dead letter, paused shard | `mt_parked_identities`, `mt_doc_deadletterevent` |
| 6. Projection, subscription | folding events into documents, or arbitrary code | documents |
| 7. Messages | outbox and queues | Wolverine's tables |

## 1. Append

### Tables

`mt_streams` has one row per stream [m-streams]:

| Column | Meaning |
| --- | --- |
| `id` | uuid or varchar, primary key (with `tenant_id` under conjoined tenancy) |
| `type` | aggregate type, nullable |
| `version` | the stream's current version |
| `timestamp`, `created` | `timestamptz`, default `now()` |
| `tenant_id`, `is_archived` | tenancy and archiving |
| `compacted_version` | bigint, default 0 |

`mt_events` has one row per event [m-events]:

| Column | Meaning |
| --- | --- |
| `seq_id` | bigint, primary key, the global number |
| `id` | uuid of the event |
| `stream_id`, `version` | the stream and the position in it; unique together through `pk_mt_events_stream_and_version` |
| `data`, `bdata` | jsonb, or bytea for binary events |
| `type`, `mt_dotnet_type` | event type name, .NET type |
| `timestamp`, `tenant_id` | |
| correlation, causation, headers, user name | optional columns |
| `is_skipped`, `is_archived` | flags the daemon filters on |

An index on `(type, seq_id)` is optional [m-events]. The global number comes from the sequence `mt_events_sequence`
[m-feature].

### Modes

`EventAppendMode` has three values, and Marten's default is `QuickWithServerTimestamps` since version 9
[jfx-appendmode] [m-eventgraph] [m-migration].

- **Rich** makes one round trip to read the state of the streams, reserves numbers with
  `select nextval('mt_events_sequence') from generate_series(1, N)`, assigns version and number on the client, then
  inserts [m-seqfetcher]. Versions are read before numbers are reserved, because the other order could give a later
  version a lower number [m-6098].
- **Quick** does everything in the function `mt_quick_append_events`: lock the stream row with
  `for no key update`, compare the expected version, insert each event with its own `nextval`, update the version
  [m-quickfn]. The documentation gives 40 to 50 % less append time than Rich and fewer skipped events under heavy load.
  Inline projections do not see version and number in this mode [m-doc-appending].

### Locks and concurrency

- Within one stream the row lock makes number order equal version order. The expected version is checked before any
  number is drawn, so a lost optimistic append burns nothing [m-quickfn] [m-4749].
- A save that touches several streams locks their rows first, in stream order, to avoid deadlocks [m-lockstreams].
- Optimistic appends fail with `EventStreamUnexpectedMaxEventIdException`. Exclusive appends keep the row lock until the
  save, and a timeout becomes `StreamLockedException` [m-doc-appending] [m-doc-command].
- **Across streams nothing is serialised.** Transaction A can draw 10, transaction B can draw 11 and commit first. A
  reader then sees 11 and not 10 (inferred from [m-quickfn] and stated as the reason for the mark in [m-doc-daemon]).
- A failed save leaves numbers that no row will ever carry. Marten writes placeholder `tombstone` events with those
  numbers in the background, so that the gap closes [m-doc-appending] [m-processing]. A process that dies cannot do so
  (inferred).

## 2. The gap problem

A missing number has two possible reasons, and the table does not say which: a transaction rolled back and the number
is gone, or it is still open and the event will appear later. Waiting too long stalls every consumer. Not waiting loses
the event.

### How the mark is found

1. One SQL statement, so one snapshot, reads three things above the last mark: whether the first number is missing,
   the first gap between neighbours (`lead(seq_id) over (order by seq_id)`), and `max(seq_id)` [m-gapdetector].
2. No gap: the mark moves to the maximum. A gap: the mark moves to the edge of the gap and stops [m-gapdetector].
3. The mark is stored in `mt_event_progression` under the name `HighWaterMark` [m-hwdetector].

The detector runs every 250 ms while the mark moves and every second when it is caught up [jfx-settings].

### How long it waits

A gap must stay for `StaleSequenceThreshold`, 3 seconds, before Marten considers a skip [jfx-settings]
[m-doc-daemon]. Then, by default, it asks PostgreSQL whether anyone could still fill the gap [m-probe]
[m-projoptions]:

| Evidence | Source |
| --- | --- |
| a transaction that began before the gap was seen and holds a `RowExclusiveLock` on the events table | `pg_locks` |
| any client transaction in this database that began before the gap was seen | `pg_stat_activity.xact_start` |
| a write transaction in progress below the recorded snapshot | `pg_current_snapshot()`, prepared transactions |

Sessions that have been idle in a transaction since before the missing numbers were allocated do not count, nor do
sessions holding advisory locks that are registered as harmless [m-probe] [m-doc-daemon].

- **Someone could:** the mark holds, for as long as that transaction lives. A warning is logged after a while
  [m-hwdetector].
- **No one could:** the gap is proven dead. The mark jumps over it, and a row goes into `mt_high_water_skips` with the
  range, the reason (`Proven`, `LiveTransaction`, `WallClock`, `Manual`) and the time [m-skipsql] [m-hwdetector].

The consequence: while a gap is open, one long transaction **anywhere in the database**, even one that never touches
events, stops every consumer. Without an open gap it stops nobody (inferred from [m-gapdetector] and [m-probe]). The
documentation recommends `idle_in_transaction_session_timeout` as the backstop [m-doc-daemon].

### Can an event be skipped?

With the defaults of 10.7.0, not knowingly. These ways remain:

| Way | Default |
| --- | --- |
| `SkipStaleGapsDespiteLiveTransactionsAfter`: a cap on the hold, after which a live transaction is passed | off [m-projoptions] |
| `UseTransactionEvidenceForGapSkipping = false`: the old rule, skip after 3 seconds of wall clock | off [m-projoptions] |
| `AdvanceHighWaterMarkToLatestAsync()`: an operator moves the mark | manual [m-doc-daemon] |
| The stream is archived before a consumer reached its events; there is no guard | possible [m-doc-shrinking] |
| Another database role hides `xact_start` from the probe, and that session has no transaction id yet | possible (inferred from [m-probe]) |
| A defect, see the history below | |

Marten can look for events that committed inside a skipped range. It probes the recorded gaps every 10 seconds for one
hour, writes findings to `mt_high_water_late_events`, and rebuilds the affected streams of async single-stream
projections [m-late]. Subscriptions and other projections are not repaired [m-doc-daemon]. The feature is **off by
default**, because it overloaded an installation with 512 databases [m-6309]. With it off, nothing reports a late event
(inferred).

### What the history says

| When | What |
| --- | --- |
| 2016 | The first daemon missed events under heavy concurrent writes. The answer was to read only events older than 3 seconds and to load a page with gaps again [post-2016]. |
| 2023 | A gap at the tail held the mark forever [m-2681]. |
| June 2026 | A lost optimistic append left a gap that stalled the daemon [m-4749]. |
| July 2026 | A user reports that a projection says it is caught up while committed events are missing [m-4953]. The maintainer reproduces it for both append modes: nothing is logged, counted or recorded [m-4964]. |
| 18 July 2026 | 9.16.1 closes four causes: gap checks spread over several snapshots, rebuilds that ran up to the reserved number, a jump to 32 below the last number, and a clock that cannot tell a slow transaction from a rolled-back one. The transaction evidence is introduced here [m-9161]. |
| July to October 2026 | The new hold stalls instead: idle sessions, the daemon's own lock, transactions of other databases on the server [m-5057] [m-5125] [m-5605] [m-5791]. |
| August 2026 | A fallback loader reports a ceiling it has not scanned, and events are skipped [m-5239]. |
| November 2026 | Pages read from a lagging standby are compared with a mark from the primary, and events are skipped silently [m-5888]. A repair command moves slow consumers forward past unread events [m-6185]. |

So the problem was known in 2016, and the present solution is under six months old. Each fix for a loss produced a stall
and each fix for a stall risked a loss (inferred).

## 3. Consumers

### What a consumer is

A **projection** folds events into documents. It runs inline in the appending transaction, live on read, or async in the
daemon. A **subscription** is arbitrary code over ordered pages of events, on the same daemon [m-doc-daemon]
[m-doc-subscriptions]. The daemon is disabled until the application chooses `Solo` or `HotCold` [m-doc-daemon].

`mt_event_progression` holds one row per consumer [m-progression]:

| Column | Meaning |
| --- | --- |
| `name` | primary key, projection name, version, shard key and tenant |
| `last_seq_id` | the position |
| `last_updated` | |
| optional | mode, node, heartbeat, status, pause reason, failure details, `parked_count` |

### Position and effect

A page is `seq_id > floor and seq_id <= mark order by seq_id limit 500` with filters on type and archive flag
[m-loader] [jfx-asyncoptions]. When a page comes back short, the position moves to the mark, not to the last event
read. Consumer safety therefore rests wholly on the mark (inferred from [jfx-eventpage]; [m-4964] and [m-5888] are what
happens when it is wrong).

The position moves with this statement, in the same transaction as everything the page wrote [m-updateprogress]:

```sql
update mt_event_progression
set last_seq_id = :ceiling, last_updated = transaction_timestamp()
where name = :name and last_seq_id = :floor
```

No row updated means another process moved it. The transaction fails with `ProgressionProgressOutOfOrderException` and the
shard stops [m-updateprogress] [m-doc-daemon].

- Writes through the consumer's Marten session take effect **once** (inferred).
- Everything else, such as an HTTP call or another connection, is **at least once** [m-doc-daemon].

### Order and parallelism

- One consumer reads in global order in one process [m-doc-subscriptions].
- Different consumers run side by side. Within an aggregation page, identities are processed in parallel
  [jfx-aggrunner].
- **One consumer cannot be split over nodes.** Every projection is a single shard with the key `All`. Only tenant
  partitioning gives several [m-6002]. The proposal is a fixed 1,024 hash slices per stream id, with shards as contiguous
  ranges so that a split copies a position and a merge takes the lower one. It is open [m-6005].

### Ownership

| Way | How | Limit |
| --- | --- | --- |
| `HotCold` | `pg_try_advisory_lock` per shard, held by a session; every node tries about every 5 seconds | failover only: the first node usually gets everything [m-doc-daemon] [jfx-distributor] [m-6008] |
| `UseAdvisoryLockTransaction` | `pg_try_advisory_xact_lock`, for PgBouncer in transaction mode | keeps a transaction open [m-doc-daemon] |
| Wolverine-managed | an elected leader assigns shards evenly to nodes | needs Wolverine's node tables [w-distribution] |

Two owners at once are possible for a moment. The compare-and-set on the position is what keeps that harmless for
database work (inferred). On shutdown the daemon drains for 5 seconds [jfx-settings].

### Wake-up

Polling at 250 ms and 1 second [jfx-settings]. `UseListenNotifyForEventAppends` adds a `pg_notify` per save and one
listening connection per database, and polling stays on [m-notify] [m-doc-daemon]. In 2016 the maintainer already judged
notifications insufficient alone [post-2016].

## 4. When one event fails

A transient error first repeats the whole page, up to three times [m-doc-daemon]. After that, or for an error in
the code:

| Response | What happens to the event | What happens to the events behind it |
| --- | --- | --- |
| **Park** | the identity (one stream, one document) gets a row in `mt_parked_identities` in the transaction that moves the position | other identities continue; later events of that identity wait for the replay |
| **Pause** | the position stays before it | all wait; the built-in coordinator tries again after 5 seconds |
| **Skip** | a `DeadLetterEvent` in `mt_doc_deadletterevent` | all continue, also those of the same stream |

Sources: [jfx-parked] [m-doc-daemon] [jfx-coordinator].

- Since version 10, Park is the default in continuous running and Pause in a rebuild. Version 9 skipped [m-migration].
- **Only aggregations can park.** Their identity can be folded again from its events. Subscriptions, event projections
  and flat tables pause instead, so for a subscription one bad event stops everything behind it [jfx-parked].
- An operator replays a parked identity, which folds it again from the stream, or discards it [jfx-parked].
- Limits: 1,000 parked identities per shard, and a page that parks at least 20 identities and more than half of what it
  holds pauses the shard, since then the code is broken and not the data [jfx-parked].
- A subscription can record a dead letter itself and continue, or stop part-way and keep the work done so far
  [m-doc-subscriptions].

The reason given for parking: the shard was the unit of progress, failure and rebuild at once, so one bad event had no
proportionate answer. A survey of other tools led to the ordering key as the unit [m-6002].

## 5. Replay and new consumers

- **Rebuild** deletes the projection's data, resets the position and reads from the start. Side effects do not run
  [m-doc-rebuilding] [m-doc-sideeffects].
- **A new consumer** starts at the beginning by default. The other choices [jfx-asyncoptions]:

| Option | Start |
| --- | --- |
| `SubscribeFromPresent` | the mark at the moment the shard starts |
| `SubscribeFromSequence`, `SubscribeFromTime` | a fixed point |
| `SubscribeFromFirstRun` | the mark at the very first start, stored in `mt_event_projection_floors` and kept |
| `SubscribeFromPriorVersionMark` | where the previous version stopped, stored in `mt_event_range_marks` |
| `SubscribeAsInlineToAsync` | for a projection that ran inline before |

  `SubscribeFromFirstRun` exists because "from now", evaluated at start, is not one point when several nodes start
  (inferred; its comment says that concurrent first starts agree on the stored value).
- **Blue/green:** raising a projection's `Version` gives it new tables and its own position. Both versions run until the
  new one has caught up. Its side effects are held back until it passes the old version's position; a small overlap can
  repeat some [m-doc-rebuilding] [m-doc-sideeffects].
- An "optimised rebuild" by stream was removed in 8.0, because it was correct only when a single projection read a
  stream [m-doc-rebuilding].

## 6. Retention and size

Left alone, `mt_events` only grows [m-doc-shrinking].

| Means | Effect | Condition |
| --- | --- | --- |
| Archive a stream | sets `is_archived`; reads and consumers ignore it; no space freed | no guard: a consumer that is behind never sees the events [m-doc-shrinking] |
| Partition by `is_archived` | archived rows move to a cold partition | opt-in; appends measured 5 to 9 % slower, bulk loading about 2.5 times slower [m-doc-archiving] |
| Compact a stream | old events are deleted, one `Compacted<T>` snapshot stays | refuses while an async consumer is behind [m-doc-compacting] |
| Delete a stream | permanent | [m-doc-archiving] |
| Partition by tenant | sequence, mark and consumers per tenant | quick modes only; not together with archive partitions [m-doc-tenancy] |

- Even the guard of compacting trusts the position. After a skip the position does not prove that a late event was
  read, so compacting can delete it first [m-6114, open].
- No time-based partitions and no removal by age were found (inferred). That fits event sourcing, where the events are
  the data. It does not fit a transport log, which wants to drop whole partitions by age (inferred).

## 7. Stream and messages

Marten has no message transport. Its seam is `IMessageOutbox`, and the default implementation **discards** messages
without an error [m-eventgraph]. `IntegrateWithWolverine()` puts Wolverine's outbox behind it, in the same transaction.

| Way | Runs | Guarantee | Order |
| --- | --- | --- | --- |
| Event forwarding | at commit of the append, through the outbox | as the outbox: at least once | none [w-forwarding] |
| `PublishEventsToWolverine` | a daemon subscription that writes envelopes with the position | envelope stored once per event (inferred), then as the queue | published in stream order; afterwards the queue decides (inferred) [w-subscriptions] |
| `ProcessEventsWithWolverineHandlersInStrictOrder` | a daemon subscription that calls handlers one by one | at least once: handler work and position are separate commits (inferred from [w-invoker]) | strict, on one node [w-subscriptions] |
| A custom batch subscription | the daemon's page | once for work in its session | strict [w-subscriptions] |
| `RaiseSideEffects` in a projection | with the page's commit; not in a rebuild | stored with the page, then as the queue | by page [m-doc-sideeffects] |

When a strict handler fails for good, Wolverine writes a dead letter and continues, or pauses the subscription at that
event, depending on `SkipApplyErrors` [w-subscriptions].

The advice in the documentation: forwarding is faster and spreads over the cluster, subscriptions keep order but lag and
run in one place, and one application should not use both for the same events [w-forwarding] [w-subscriptions]. The
posts say the same [post-2022] [post-2025-order].

The division that follows (inferred):

| Goes to the stream | Goes to the queue |
| --- | --- |
| read models and anything built from history | work with its own retries, delay, priority and timeout |
| a reader added later that needs the past | many workers competing for independent items |
| relaying facts in order | one slow or failing item that must not hold the next |

## 8. Lessons and regrets of the maintainers

No single post lists regrets. These come from issues, documentation and posts:

- **The shard was the wrong unit** of failure, repair and scale. It should be the consumer and an ordering key [m-6002].
- **A skip must leave a trace.** The 2026 loss was hard to find because it was silent [m-4964]. Now each skip is a row
  with a reason.
- **Skipping a bad event was the wrong default.** Version 10 parks instead [m-migration].
- **Growth needs an answer early.** The maintainer was too hesitant to make archive partitioning the default
  [post-2025-faster]. It is still opt-in, now with its cost measured [m-migration].
- **Quick append should have come first** (inferred): it was twice as fast and seemed to remove most skipping, but
  stayed opt-in from 7.25 to 9.0 so as not to disturb users [post-2024-725] [m-migration].
- **`HotCold` is not distribution.** The request to spread shards dates from 2021 and went to Wolverine [m-6008].
- **A buffer table was rejected in 2016**, because it allows neither a rebuild nor a consumer added later [post-2016].

## Could not verify

- The blog posts were read as summaries. Their wording and numbers were not checked against the page.
- Whether the statement on Wolverine's subscription page that `SkipApplyErrors` is on by default still holds. Marten 10
  parks by default, which suggests the page is out of date.
- How `MartenEnvelopeTransaction` stores envelopes. That it joins the daemon's session was seen in the caller only.
- Whether the sequence is created with a cache larger than 1.
- That the defects listed as closed are gone. Only the issues and the code were read.
- Any throughput or latency. The percentages are Marten's own.
- Which Wolverine release contains the commit read.
- The effect of a hidden `xact_start` under a second database role; this is a reading of the probe, not a test.

## What Elarion should take, what it should not, and why

All of this section is inferred. It assumes the state after
[ADR-0260](../decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md): the job store is
the queue, an integration event is one job per consumer, and there is no log with readers of their own. That record
turned down a log as the job broker and called it the right shape for a stream of facts. Marten supports both halves.

### Take

1. **Two primitives, not one.** A queue (claim, retry, delay, competing workers) and a stream (append, position,
   replay). Marten and Wolverine kept them apart and connected them at one point: a consumer writes messages in the
   transaction that moves its position. Building jobs on a stream would give up independent retry.
2. **The position as a compare-and-set in the consumer's transaction.** It gives once-in-effect for database work and
   makes a second owner harmless. It works with any kind of ownership, also a lease.
3. **The ordering key as the unit of failure.** Park the key, let the rest pass, stop the consumer when most of a page
   fails. Elarion's ordered jobs already block per key; a stream consumer should do the same. Unlike Marten's
   subscriptions, it should do so for plain handlers too, by keeping the parked key's later events for the replay.
4. **Slices from the first version.** A fixed number of hash slices per key and a position per slice range. Marten is
   trying to add this after ten years.
5. **A stored starting point.** "From now" is evaluated once and written down. A new version of a consumer has its own
   position, and its side effects wait until it passes the old one.
6. **No silent loss.** Every number a consumer passes without an event is recorded with a reason. Deleting events is
   refused while a registered consumer has not read them, or needs an explicit choice.
7. **Polling as the truth, notification as the wake-up,** which Elarion's jobs already do.

### Do not take

1. **A number drawn before commit, with a detector for gaps.** This is the main lesson. It took Marten ten years, three
   kinds of evidence and a table of skips, and it still needs one rule for loss and one for stalls. The alternatives:

| Way | Safe without guessing | Price |
| --- | --- | --- |
| A lock per topic or slice, taken before the number and held to commit | yes: number order is commit order inside the slice, and a gap is always dead | writers of one slice wait for each other for the rest of the transaction |
| Read only rows whose transaction id is below `pg_snapshot_xmin(pg_current_snapshot())` | yes | any long write transaction in the server delays all readers, also a transactional job |
| Number the rows after commit, by one sequencer per topic | yes | one more write per event, one more step of delay, one owner |

   The first is what ordered jobs do per key, and the measured cost is in ADR-0260. The third keeps writers independent
   and is the closest to a Kafka partition leader. The second is the simplest, but it has the stall that made ADR-0260
   reject the "oldest open transaction" rule. The first and the third deserve a measurement before a decision.
2. **One global order.** Few consumers need order across all topics. A mark per topic or slice also keeps one slow
   writer from stopping everyone.
3. **Skipping after a time.** A clock cannot tell a slow transaction from a dead one.
4. **A position moved to the mark on a short page** without an independent check. Every error in the mark then becomes a
   silent loss.
5. **Ownership by session advisory lock.** It needs a pinned connection, does not work through a transaction pooler and
   does not spread load. Elarion has leases.
6. **Retention as an afterthought.** A transport log needs partitions by time or number from the start, so that old data
   is dropped and not deleted row by row.
7. **An outbox seam that discards messages by default.** Without a provider, the call should fail.
8. **Event sourcing itself.** Aggregates, inline projections and rebuilt documents are a programming model. The stream
   below them is useful without it.

### Open questions for a design

- Is there a need for replay and for readers added later? Without it, one job per consumer already covers delivery, and a
  stream adds a second system.
- Which price for the order: waiting writers, or a sequencer with a little delay?
- What happens to a consumer that is behind when its events reach the retention limit: keep the data, or cut the consumer
  off and say so?

## Sources

Marten, all at commit `7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86`:

- [m-streams] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Schema/StreamsTable.cs>
- [m-events] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Schema/EventsTable.cs>
- [m-progression] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Schema/EventProgressionTable.cs>
- [m-quickfn] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Schema/QuickAppendEventFunction.cs>
- [m-feature] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/EventGraph.FeatureSchema.cs>
- [m-eventgraph] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/EventGraph.cs>
- [m-processing] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/EventGraph.Processing.cs>
- [m-seqfetcher] `EventSequenceFetcher.cs` in <https://github.com/JasperFx/marten/tree/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events>
- [m-lockstreams] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Operations/LockStreamsForAppend.cs>
- [m-notify] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Operations/NotifyEventAppendedOperation.cs>
- [m-gapdetector] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Daemon/HighWater/GapDetector.cs>
- [m-probe] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Daemon/HighWater/GapLivenessProbe.cs>
- [m-hwdetector] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Daemon/HighWater/HighWaterDetector.cs>
- [m-late] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Daemon/HighWater/LateEventRecovery.cs>
- [m-skipsql] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Schema/SQL/mt_mark_progression_with_skip.sql>
- [m-loader] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Daemon/Internals/EventLoader.cs>
- [m-updateprogress] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Daemon/Progress/UpdateProjectionProgress.cs>
- [m-projoptions] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/src/Marten/Events/Projections/ProjectionOptions.cs>
- [m-doc-appending] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/appending.md>
- [m-doc-command] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/scenarios/command_handler_workflow.md>
- [m-doc-daemon] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/projections/async-daemon.md>
- [m-doc-rebuilding] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/projections/rebuilding.md>
- [m-doc-sideeffects] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/projections/side-effects.md>
- [m-doc-subscriptions] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/subscriptions.md>
- [m-doc-archiving] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/archiving.md>
- [m-doc-compacting] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/compacting.md>
- [m-doc-shrinking] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/shrinking.md>
- [m-doc-tenancy] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/events/multitenancy.md>
- [m-migration] <https://github.com/JasperFx/marten/blob/7a003bf19c2b0cc5719d6a929fd33b2bf4c9ed86/docs/migration-guide.md>

Marten issues, discussion and release:

- [m-2681] <https://github.com/JasperFx/marten/issues/2681>
- [m-4749] <https://github.com/JasperFx/marten/issues/4749>
- [m-4953] <https://github.com/JasperFx/marten/discussions/4953>
- [m-4964] <https://github.com/JasperFx/marten/issues/4964>
- [m-5057] <https://github.com/JasperFx/marten/issues/5057>
- [m-5125] <https://github.com/JasperFx/marten/issues/5125>
- [m-5239] <https://github.com/JasperFx/marten/issues/5239>
- [m-5605] <https://github.com/JasperFx/marten/issues/5605>
- [m-5791] <https://github.com/JasperFx/marten/issues/5791>
- [m-5888] <https://github.com/JasperFx/marten/issues/5888>
- [m-6002] <https://github.com/JasperFx/marten/issues/6002>
- [m-6005] <https://github.com/JasperFx/marten/issues/6005>
- [m-6008] <https://github.com/JasperFx/marten/issues/6008>
- [m-6098] <https://github.com/JasperFx/marten/issues/6098>
- [m-6114] <https://github.com/JasperFx/marten/issues/6114>
- [m-6185] <https://github.com/JasperFx/marten/issues/6185>
- [m-6309] <https://github.com/JasperFx/marten/issues/6309>
- [m-9161] <https://github.com/JasperFx/marten/releases/tag/V9.16.1>

JasperFx, all at commit `2f087e700d78e0ce76dc76502e571a421cade448`:

- [jfx-appendmode] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/EventAppendMode.cs>
- [jfx-settings] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/Daemon/DaemonSettings.cs>
- [jfx-distributor] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/Daemon/SingleTenantProjectionDistributor.cs>
- [jfx-coordinator] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/Daemon/ProjectionCoordinatorBase.cs>
- [jfx-aggrunner] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/Daemon/AggregationRunner.cs>
- [jfx-eventpage] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/Projections/EventPage.cs>
- [jfx-asyncoptions] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/src/JasperFx.Events/Projections/AsyncOptions.cs>
- [jfx-parked] <https://github.com/JasperFx/jasperfx/blob/2f087e700d78e0ce76dc76502e571a421cade448/docs/events/parked-identities.md>

Wolverine, all at commit `484797dd532c99a49357fe6e2ad7d74d47e445a4`:

- [w-subscriptions] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/durability/marten/subscriptions.md>
- [w-forwarding] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/durability/marten/event-forwarding.md>
- [w-distribution] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/durability/marten/distribution.md>
- [w-invoker] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/src/Wolverine/Persistence/EventSourcing/Subscriptions/InlineEventInvoker.cs>

Posts of the maintainer, read as summaries:

- [post-2016] <https://jeremydmiller.com/2016/08/31/building-martens-async-daemon/>
- [post-2022] <https://jeremydmiller.com/2022/10/10/marten-and-friends-hopefully-big-future/>
- [post-2024-725] <https://jeremydmiller.com/2024/07/24/marten-7-25-is-better-faster-stronger/>
- [post-2025-order] <https://jeremydmiller.com/2025/05/21/message-concurrency-parallelism-and-ordering-with-wolverine/>
- [post-2025-faster] <https://jeremydmiller.com/2025/06/02/making-event-sourcing-with-marten-go-faster/>
