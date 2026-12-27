---
type: Research note
title: "How the mature PostgreSQL queues are built, and whether they separate the queue from the job"
description: "What Solid Queue, GoodJob, Que, Graphile Worker, pg-boss, Procrastinate, River, Oban, Hatchet, Trigger.dev, Inngest and pgmq learned about tables, claim, bloat, finishing, leases, wake-up, batches and upgrades, with the incidents behind it, and a verdict on the queue half of ADR-0275."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T20:00:00Z }
status: draft
---

# How the mature PostgreSQL queues are built, and whether they separate the queue from the job

Question: what have the PostgreSQL queues of other ecosystems learned about building the queue itself, and does any of
them separate the queue from the job, as
[ADR-0275](../decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) proposes?
The notes of 2026-12-16 on [Oban](2026-12-16-oban-durable-work.md), [River](2026-12-16-river-durable-work.md) and
[Rails](2026-12-16-rails-durable-work.md), and the one of 2026-12-23 on [queues inside
PostgreSQL](2026-12-23-queues-inside-postgresql.md), describe the features. This one is about the implementation and
its failures.

Method: source code at the commits listed under [Sources](#sources), issues, release notes and the maintainers' own
posts, read on 2026-12-25. Nothing was built or run, so every number is the source's own, from its own machine. Each
claim carries the key of its source. A sentence marked "(inferred)" is a conclusion of this note. Reports by users in
an issue are marked as such when no maintainer confirmed them.

Versions: Solid Queue 1.7.2, GoodJob 4.24.3, Que 2.4.1, Graphile Worker 0.18.1, pg-boss 12.43.0, Procrastinate 3.12.0,
River after 0.51, Oban 2.24.3, Hatchet of 2026-12-24, pgmq 1.13.2, PostgreSQL 18 and 19.0.

## Short answer

- **Two projects separate the record of the job from the row the workers poll:** Solid Queue since February 2023 and
  Hatchet since its rewrite of 2025. Graphile Worker recommends the same split to its users, built on its public
  function. No project offers the queue below its jobs as a public product of its own.
- **Solid Queue supports "a job is a message and a record" and warns against going further.** Its cost comes from a
  table per state, foreign keys and counters, not from the record.
- **The worst incidents have five causes (inferred):** a transaction that holds back vacuum, finished rows in the
  table of the claim, a claim that reads past work it may not take, an end that does not check who owns the claim, and
  a wake-up per message.

## 1. Tables

### Three shapes

| Shape | Projects | The finished job |
|---|---|---|
| One row that changes state | GoodJob, Que, River, Oban, Procrastinate, pg-boss | stays in the table until pruned |
| One row, deleted at the end | Graphile Worker, pgmq | gone, or moved to pgmq's archive |
| A record, and rows in other tables that come and go | Solid Queue, Hatchet | the record stays |

### Who changed, and why

- **Solid Queue: one to several, February 2023,** before its first release. One jobs table became an archive with the
  data of the job, plus small tables for ready, claimed and failed work [sq-split]. The stated reason is that the
  polled table stays as small as possible, with an index that covers and sorts the poll [sq-post]. There is no
  published comparison of the two shapes. The published result: about 1,300 polls a second at 110 microseconds and 5.6
  million jobs a day at first [sq-post], later about 20 million a day with 4,900 polls a second [sq-talk], on MySQL
  [sq-508].
- **Hatchet: one to several, 2025.** Each task cost at least five transactions, and a queue on `SKIP LOCKED` alone
  broke down when many tasks waited while many workers polled [ha-hn]. In v1 `v1_task` is the record, partitioned by
  day. `v1_queue_item` is the lean row the scheduler reads, and it is deleted on assignment. `v1_task_runtime` holds
  what runs now. The authors considered partitions by status and chose tables [ha-hn] [ha-schema].
- **GoodJob: the job and its runs, 2023 to 2024.** Each retry used to be a new row in the same table. Now one row is
  the job and a second table holds one row per run, because the lock needs one row per job [gj-928]. That splits off
  the history, not the queue.
- **pg-boss: several to one, September 2025.** Version 11 removed its archive table, because nobody could tell whether
  a finished job was in the archive or still in the job table [pb-11]. Finished jobs now stay in the job table for
  seven days by default. Version 10 had introduced a partition per queue, and version 11 made it an option again:
  thousands of queues meant thousands of tables, and the plan caches behind a pooler ran out of memory [pb-10]
  [pb-11].
- **Oban Pro: partitions by state,** so that a change of state moves the row. A user saw more CPU than without
  partitions, and a rescue that failed because the row had moved to another partition; the maintainer pointed to fixes
  in the next version [ob-1030].

The two directions do not contradict each other (inferred). pg-boss had two places for the **same** fact, "this job is
finished". Solid Queue and Hatchet have one place for each fact.

### What the split costs

Row writes of one successful job without limits, counted from the source (inferred):

| | Enqueue | Claim | End | Sum |
|---|---|---|---|---|
| One row, kept | insert | update | update | 3, and the delete of the pruner |
| One row, deleted | insert | update | delete | 3 |
| Message and record (ADR-0275) | 2 inserts | update | update, delete | 5, and the pruner |
| Solid Queue | 2 inserts | insert, delete | update, delete | 6, and the pruner |

- Solid Queue's own worst case is **11 writes**, for a scheduled job with a concurrency limit [sq-talk].
- **Foreign keys cost more than the rows.** Clearing 500 finished jobs on PostgreSQL took about 20 ms, of which about
  16 ms were the checks of six foreign keys. The maintainer called it a trade-off of the schema [sq-403].
- **Moves between tables brought deadlocks:** the dispatcher against inserts on MySQL, and two dispatchers that took
  the locks of several keys in different order [sq-162] [sq-812]. Hatchet writes into its SQL why the locks are taken
  in one order, before the first delete [ha-queue].
- **An operator's view has to join.** Solid Queue derives the state of a job from the table that has a row for it.

### The closest thing to the proposal

- **Graphile Worker's documentation describes it as advice.** Its tables are private. To track jobs it recommends a
  table in the application's own schema: wrap the enqueue function, write a row of your own beside it, put the id of
  that row into the payload, and let the task update it [gw-schema]. It warns that a foreign key into the private
  table has a cost.
- **Hatchet built it.** The queue item names its record by id and number of the attempt, without a foreign key, and is
  written by a trigger on the record [ha-schema].
- **Inngest says the same of a queue that is not PostgreSQL:** the queue owns the time of a run, the state store owns
  its data and results, and that border should be drawn from the first day [in-easy].

## 2. The claim

### The statement

Nearly all use the same one: a CTE that selects ids in order with `LIMIT` and `FOR UPDATE SKIP LOCKED`, then an update
that returns the rows [rv-sql] [ob-basic] [pb-plans] [gw-get]. Differences that matter:

- **The CTE is a fence.** Without it the planner may run the limited subselect more than once, and more rows are
  updated than `LIMIT` says. Oban's source explains it, including attempts above the maximum as a result [ob-basic].
  GoodJob needs `MATERIALIZED` since PostgreSQL 12, which otherwise merges the CTE into the query [gj-changelog].
- **Advisory locks lose ground.** Que walks the index with a recursive CTE and tries one lock per row [que-poll].
  GoodJob held a session lock for the whole job, so a connection per job. Since April 2026 it offers `SKIP LOCKED` as
  a strategy, which also works behind a pooler in transaction mode [gj-1731] [gj-985].
- **The scheduler that hands out work.** Hatchet's scheduler takes a lease per queue, reads without locks and writes
  assignments in batches [ha-lease] [ha-queue]. It fits a server between workers and database. At ten nodes it is one
  more moving part (inferred).

### The index

The index has to have the order of the claim, and only the rows that can be claimed:

- pg-boss led with the due time for years, so that each poll sorted every waiting job. At 500,000 rows the claim fell
  from 47.8 to 0.11 ms, and from 5,257 to 16 buffers, with `(name, priority desc, created_on, start_after)` where the
  job waits [pb-1230]. The due time at the **end of the key**, not as an included column, lets the index skip jobs
  that are not due; without it an idle queue with 50,000 later jobs rose from 0.04 to 18 ms [pb-plans]. Issues had
  reported the sort since 2021 [pb-228] [pb-418].
- DBOS measured the same: an index without the order forced a sort, and above 8,000 a second the maintenance of
  indexes used most of the CPU, until they became partial [dbos-scale].
- Every form of the claim needs its own plan. Solid Queue has exactly two, all queues or one queue, so that one index
  covers each [sq-ready]. Wildcards and paused queues need the list of names first, which on PostgreSQL was a scan of
  the table until a recursive CTE replaced `DISTINCT` in July 2026 [sq-567] [sq-loose].

### Order, limits and fairness

This is where the claims broke. **A claim that reads work it may not take becomes slow with that work:**

| Project | What the claim read | Before | After |
|---|---|---|---|
| Graphile Worker | jobs of a locked named queue, 100,000 of them | about 40 jobs/s | 843 jobs/s: lock the free queues first. Without named queues 11,800 [gw-get] |
| Procrastinate, no key | every other job, for each job without a key | 18.8 s for one job at 12,700 waiting | about 6 ms: test for "no key" before the subquery [pc-1636] |
| Procrastinate, with key | an index with the key in second place | 238 ms, 16 workers, 100,000 waiting | 2.4 ms: an index that starts with the key [pc-1664] |
| pg-boss | jobs of a group at its limit | 53 to 71 ms at 200,000 waiting | read a bounded window, then hop from group to group [pb-984] |

In the first Procrastinate case the plan was made while the queue was empty and stayed with the long-lived connection
[pc-1636]. ADR-0260 met the same trap.

How each keeps order or a limit:

- **Look at the claim:** Procrastinate, pg-boss, pgmq [pgmq-sql]. The cost grows with the backlog, as the table shows.
- **A row per key that is locked:** Graphile Worker's named queues, Solid Queue's semaphores. A key with much traffic
  becomes a hot row. A user on PostgreSQL reported a full CPU, more than 100,000 blocked jobs, and fewer running than
  allowed [sq-630].
- **Blocked rows freed at the end:** Solid Queue keeps them out of the polled table. That is also what
  [ADR-0260](../decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md) measured as
  the better way. But Solid Queue frees by priority and promises no order [sq-readme].
- **A batch must take one per key.** Graphile Worker's prefetch took several jobs of one named queue in one claim and
  ran them side by side. Its serial guarantee was broken without an error until 0.18.0 [gw-621].
- **Order and mutual exclusion are two wishes.** In Procrastinate a job retried in 24 hours held up thousands of ready
  jobs with the same key. The answer was a mode: `ordered` or `mutex` [pc-1599].

**Fairness between tenants** was built three ways. Hatchet first gave ids in blocks per group at the insert, so that
the claim reads in turn without a window function: 21 ms at a million waiting, but only 500 to 1,000 writes a second
[ha-fair]. pg-boss walks the groups with a cursor [pb-plans]. Inngest keeps an index of queues and lets workers pick
from it in weighted random order [in-fair]. One `ORDER BY` over the table is
not fair (inferred), and pg-boss gives up
strict order between groups for it [pb-workers].

## 3. Bloat

### Incidents

| Who | What happened | What helped |
|---|---|---|
| Que's user Brandur Leach, 2015 | a long analytics transaction, on a **follower**; the claim walked over dead index entries, 60,000 jobs of backlog in an hour of the reproduction | ending the transaction drained the queue at once; start behind the last claimed id, and forget it every 60 s [brandur] |
| Trigger.dev, 2024-08-15 | about 660,000 dead rows in Graphile Worker's job table that vacuum could not remove; claims of 2 s, CPU at 95 % for over five hours | nothing until a failover to a replica; the holder of the horizon was never found [tr-xmin] |
| GoodJob user, 2023 | 4.5 million finished jobs in the table, the claim rose from 30 ms to 1.7 s for a day | delete after seven days [gj-813] |
| GoodJob user, 2024 | the claim was the first query by load at 45 ms | keep successful jobs a minute, not 14 days: 2 to 3 ms [gj-1549] |
| Solid Queue user on PostgreSQL, 2025 | up to half a second to poll a table of fewer than 100 rows, after 500,000 had passed in 15 minutes | vacuum every few seconds by a timer, and still contention; no fix in the project [sq-508] |
| River user, 2026 | 210 GB of leftovers of reindexing that ran into its timeout each night | detect the numbered leftovers; Oban raised its timeout to an hour [rv-1296] [ob-changelog] |
| River users | autovacuum's workers were busy with large tables for hours and never came to the job table | vacuum the queue on a timer, every five minutes [rv-59] |

The Solid Queue row is the important one. **A small table is not enough on PostgreSQL:** its dead rows are the traffic
since the last vacuum, not its live rows (inferred). MySQL, where Solid Queue was measured, is another engine.

### Measures

- **Settings on the table.** Hatchet ships them: scale factor 0.1, threshold 25, cost limit 1,000 [ha-schema]. Oban
  documents them: scale factor 0.02, cost limit 2,000, delay 1, fillfactor 85 [ob-scaling]. Que ships fillfactor 90
  [que-4]. Oban Pro sets them for its small table of producers since 1.8 [ob-pro]. pgmq, Solid Queue, GoodJob and
  Graphile Worker set none.
- **HOT updates do not save a claim.** They are possible only when no indexed column changes [pg-hot]. A state in the
  condition of a partial index changes with every claim (inferred). Fillfactor helps heartbeats and progress, not the
  claim (inferred).
- **A remembered start.** Brandur's mitigation, Hatchet's lowest open id [ha-queue] and ADR-0260's point 6 are the
  same idea.
- **Watch the horizon.** pg-boss warns since 12.30 about whatever holds it, on by default, and slows its own counting
  when that would starve autovacuum [pb-1230]. It also cut its maintenance into small transactions, because one large
  delete held the horizon itself [pb-1238]. PlanetScale repeated the test of 2015 on PostgreSQL 18: `SKIP LOCKED` in
  batches degrades too, and what helped was to limit the long queries [ps]. (A vendor, not a queue maintainer.)
- **Partitions** help to drop history, not to claim. Autovacuum never analyzes the parent of a partitioned table
  [pg-maint]. In Hatchet queries became ten times slower until a job ran `ANALYZE` on the parents [ha-part].

## 4. Finishing

| | In a batch, later | In the handler's transaction |
|---|---|---|
| Who | River's completer (a tick of 50 ms) [rv-completer], Oban Pro, Graphile Worker (opt-in), Hatchet | Que's advice, River's `JobCompleteTx`, pg-boss's `transactional` |
| Gain | far fewer transactions: Graphile Worker 15,600 to 184,000 trivial jobs a second together with prefetch [gw-perf] | the effect and the end commit together |
| Price | the handler can run again after a crash; the end can get lost or stuck | one commit per job, and an open transaction for as long as the handler runs |

- What went wrong with batches: Graphile Worker's batch completion is not retried, and one deadlock stops the pool
  (open) [gw-636]. After asynchronous completion a named queue ran one job per poll [gw-650]. Oban Pro left finished
  jobs as executing when a flush hit a deadlock, until 1.8.6 [ob-pro].
- pg-boss documents the limits of the other way: every running handler holds a connection, the open transaction holds
  back vacuum for the whole database, and a caught SQL error still leaves the transaction aborted [pb-workers].
- **Follow-up work belongs outside.** Solid Queue unblocks the next job after the commit, so that a failure there
  cannot undo a finished job [sq-claimed]. Its price is a lost signal, which its semaphore's time limit has to repair
  (inferred).
- **What the proposal gives up** is Graphile Worker's kind of throughput, for no second run after the commit. Its
  batch receiver is the way to get the rate back: many messages in one transaction (inferred).

## 5. Leases, heartbeats, rescue

First versions got the same two things wrong: how to tell that a worker is dead, and what a dead worker may still do.

- **No fence at the end.** In Solid Queue a worker whose heartbeat paused was declared dead, its jobs failed and its
  slot was given back. Then it finished and gave the slot back again. A user reported up to 11 runs side by side under
  a limit of one, after a heartbeat failed on a broken connection to PostgreSQL [sq-11x]. Fixed in 1.5.0: the end
  locks the claim row and does nothing if it is gone [sq-761]. Procrastinate has the hole today: the end and the retry
  check the state and not the worker, so an old worker can finish or restart the job of a new one [pc-1633]. Graphile
  Worker's completion deletes by id alone, while its failure checks worker and attempt [gw-complete] [gw-fail]. River
  fixed a rescue that overwrote jobs claimed again in between, in 2026 [rv-changelog]. pg-boss settles only the
  attempt that was claimed [pb-plans].
- **The heartbeat stopped before the work did.** Solid Queue and Procrastinate both ended it at the start of a
  shutdown, so that others took the jobs of a worker that was still draining [sq-568] [pc-1633]. A worker that cannot
  renew must also stop itself; Solid Queue does since 1.7.1 [sq-778].
- **By time instead of by lease.** River rescues after an hour, Graphile Worker after four [gw-reset]. Graphile's paid
  version adds heartbeats [gw-recovery].
- **What a lost job becomes.** Solid Queue marks it failed, because it may have killed its worker. Users with rolling
  deployments had to build their own retry [sq-422]. Counting the attempt at the claim, as Elarion does, solves both
  (inferred).

## 6. Wake-up

- **`NOTIFY` takes one lock for the whole server at commit.** It is an exclusive lock on "database 0", taken before
  the commit and held to its end, so that commits with a notification run one after the other [pg-async]. Recall.ai
  had three outages in March 2025 from it, with tens of thousands of writers, and moved the notifications out
  [recall].
- **PostgreSQL 19 does not remove it.** The post now says that a commit in core did. That commit makes `NOTIFY` wake
  only the backends that listen to the channel [pg-282], and the release notes say no more [pg-19]. The source of 19.0
  still takes the lock [pg-async].
- **The trend is fewer notifications.** River moved to the client with a debounce and
  scoped the channel to the schema [rv-changelog]. Oban dropped its trigger in migration 12 and advises busy systems
  to turn inserts' notifications off [ob-12] [ob-scaling]. Que notifies one chosen listener [que-4]. pgmq throttles
  with a row per queue, 250 ms by default [pgmq-sql]. pg-boss requires opting in twice [pb-workers].
- **A poll always remains,** because a notification can be lost: 0.1 s in Solid Queue, 1 s in Oban, 2 s in pg-boss and
  30 s with notifications, 10 s in GoodJob [gj-readme]. pg-boss's workers also ask for the next due time before they
  sleep [pb-workers].
- **Poolers** in transaction mode break `LISTEN` and session locks [pb-workers] [gj-1731].

For Elarion: at most one notification per transaction and queue, sent only when someone can be idle, and never one per
message (inferred).

## 7. Batches and partial failure

All four that offer batches ended with **a result per message**:

- pg-boss 10 handed over arrays with one outcome. Users reported that one bad job repeated the good ones [pb-474]. It
  now has `perJobResults`: each job is completed, failed or dead. A job the handler does not mention is failed, and a
  throw fails all [pb-workers].
- Graphile Worker takes a list of results of the same length, and only the rejected ones run again [gw-tasks].
- River's workers for several jobs return results per job [rv-changelog]. Hatchet settles each task of a list by its
  id and attempt [ha-tasks].

pg-boss **refuses** results per job together with one transaction for the batch, because one transaction has one
outcome [pb-workers]. That is a limit of its API, not of PostgreSQL. In one transaction a receiver can write for the
good messages, and end the good ones as done and the bad ones as failed, all in the same commit. It works as long as a
bad message is found before its writes, or its writes sit behind a savepoint (inferred). An SQL error or an exception
still takes the whole batch down. Then the queue should deliver the messages one by one, or in halves, so that one bad
message does not use up the attempts of the others (inferred).

## 8. Upgrades beside a running old version

- **A version on the row.** Que writes the version of its schema on each job, and a worker claims only its own
  [que-5].
- **Two halves.** Procrastinate has a migration before the deployment and one after, and versions its SQL functions by
  name. No step may be skipped [pc-migrations]. A new version started before its first half was applied fails on a
  missing function [pc-1358].
- **A bridge release.** GoodJob 1.99 took both forms of its lock, and version 4 needs a check that no old job is left
  [gj-changelog]. Its locking strategies must not run side by side without the `hybrid` one [gj-1731].
- **Tolerate, then require.** Solid Queue adds a column in one release and requires it in a later one. 1.7 runs
  without its new tables until 2.0 [sq-upgrading].
- **Old code runs on, new features wait.** pg-boss lets old instances run on a newer schema and says that they ignore
  what is new, for example a paused queue. Large indexes are built in the background after the migration [pb-install]
  [pb-1230].
- **Stop everything.** Graphile Worker's breaking migrations need that; workers refuse a newer schema [gw-changelog].
  pg-boss 10 and 11 had no migration at all for their new tables [pb-10] [pb-11].

What decides is whether old and new take **the same lock and the same condition** at the claim. A new column is
harmless until the claim depends on it (inferred). For the step from the job store to the queue it means: two claims
on two tables, and the old one drains (inferred).

## 9. Verdict on ADR-0275

| Point | Verdict | In one line |
|---|---|---|
| 2, only the public API below | **keep, name two gaps** | right, but the queue must offer a read side and tell its layer about ends it did not run |
| 5, four answers | **keep, change the batch** | a receipt per message, and dead messages outside the claim's index |
| 6, what acts inside the claim | **keep, with four rules** | keys, limits and pause have each slowed or broken a claim somewhere |
| 7, a finished message is deleted | **keep** | the best supported point |
| 8, a job is a message and a record | **keep, change the content of the message** | two rows, never a table per state; the message carries what the claim needs |

All of this section is inferred from the sections above.

**Point 2.** Graphile Worker had to rename its tables to private ones to stop users from building on them
[gw-changelog], and then showed users how to build on the function instead. No foreign keys: they were most of Solid
Queue's clean-up. Without them the consistency of the two rows is a promise, so test it, and offer a check that finds
orphans. Two gaps would force a layer below the API:

- **Ends without a receiver.** When a lease runs out on the last attempt, the queue makes the message dead and no code
  of the job runs. Nor can a failed attempt write its error into the record in the handler's transaction, because that
  one rolled back. The queue needs a hook that runs in **its** transaction for every end and every failed attempt, or
  the job's view has to read the dead state from the queue. Graphile Worker's shadow table has this hole.
- **Reading and acting in bulk.** State, attempts, due time and holder by a list of ids, and cancel, retry and move
  for many ids, on the caller's session.

**Point 5.** The four answers are close to pg-boss's results. For batches return a receipt per message, with `Done` for
all as the short form. A message that is not mentioned should be failed, not done. Specify what an exception does to the
attempts of the innocent ones. Dead messages need a state outside the partial index of the claim, or a table of their
own, and an age at which they go. They must not hold up their key without a way to see it: pg-boss lists the keys that
a failed job blocks [pb-queues].

**Point 6.** The list is right: Graphile Worker, pg-boss and Procrastinate all paid for keys or limits with the plan
of their claim. The rules:

1. A message that may not run is not in the index of the claim. This holds for order, for limits and for pause.
2. A batch takes at most one message per ordered key, or all of them in order for one receiver.
3. Every end, retry and renewal checks worker and attempt, and says so when the claim is lost.
4. A limit across nodes is counted from the claims that exist, not in a counter that is raised and lowered. Solid
   Queue's counter drifted; its fixes took until 1.7.2 [sq-831].

Also say whether a delayed retry holds its key. In Procrastinate both answers were needed. Weight and fairness between
tenants are the least settled part, so keep them out of the first public API if they are not built yet.

**Point 7.** Finished rows in the table of the claim caused the incidents at GoodJob, River [rv-785] and pg-boss.
pg-boss's archive shows the danger of a second home: "finished" must be read in the record alone. Deleting does not
reduce dead rows, though: it makes as many as an update. So the queue table needs its settings for autovacuum in the
migration, the remembered start of ADR-0260, and a warning about a transaction that holds the horizon.

**Point 8.** Solid Queue runs such a split on 74 machines [sq-talk], and Hatchet moved to one. Four changes:

- **Two rows and no more.** The message changes its state in place. Solid Queue's deadlocks and 11 writes come from
  moving rows between tables.
- **"Only the id" is too strict.** Copy everything the claim or the choice of a worker needs: queue, handler,
  priority, key, due time, role. Solid Queue and Hatchet both copy. The command can stay in the record; it is read by
  primary key after the claim, in one query for a batch.
- **The record does not repeat what the message knows.** "Waiting", "running" and the attempt live in the message. The
  record gets a write at the enqueue and at an end. Else the claim writes two rows as well, and the two can disagree.
- **One order of locks,** record or message first, for enqueue, end, cancel and retry, written down as a rule.

The measurement that is missing is the cost of 5 row writes against 3. ADR-0260 has a close one: a lean table with a
history wrote 1,685 bytes of log a message against 1,590. Measure with a record that is inserted at the enqueue, with
its indexes for operators, because these may cost more than the row. If the bar of a tenth is missed, first remove indexes
from the record.

**Does Solid Queue's experience support or contradict it?** It supports the split: its record and its ready row are
the proposal's record and message, and it never went back. It contradicts two further steps, a table per state and
foreign keys between them, and it shows that a lean table does not make vacuum on PostgreSQL unnecessary. The [Rails
note](2026-12-16-rails-durable-work.md) advised against a table per state, and that still holds.

## Could not verify

- A measured comparison of one table and several by any project. Solid Queue and Hatchet give reasons and results, no
  experiment.
- Solid Queue at scale on PostgreSQL. The published numbers are from MySQL.
- The cost of the proposal's two rows. The count of row writes in section 1 comes from reading, not from a trace.
- Oban Pro's Smart engine: its source is not public and its page was not reachable. Only the public changelog was
  read.
- Which PostgreSQL versions Recall.ai and Trigger.dev ran, and what held Trigger.dev's horizon.
- The cause of the slow lock step in River's scheduler [rv-785]. Less retention and another index helped, the
  maintainers did not explain it.
- The user reports in issues, among them the 11 jobs side by side and the 210 GB. They are single reports; the
  maintainers fixed the causes.
- The posts of Hatchet, Trigger.dev, Inngest, Recall.ai, PlanetScale and DBOS were read through a tool that summarises
  pages, so numbers were not compared with their charts. The same holds for the slides of Solid Queue.
- RudderStack's queue on PostgreSQL uses append-only status rows and tables that are dropped whole [rudder]. It is
  close to PgQ, which the note of 2026-12-23 covers, and was not studied.

## Sources

Solid Queue, `rails/solid_queue` at b9c646a (2026-11-03):

- [sq-split] <https://github.com/rails/solid_queue/commit/6976519a0bb621bb95fe7e391479e00bb70efea6>
- [sq-ready] <https://github.com/rails/solid_queue/blob/b9c646a8486ef3e76f70919568cac070276da0e1/app/models/solid_queue/ready_execution.rb>
- [sq-claimed] <https://github.com/rails/solid_queue/blob/b9c646a8486ef3e76f70919568cac070276da0e1/app/models/solid_queue/claimed_execution.rb>
- [sq-readme] <https://github.com/rails/solid_queue/blob/b9c646a8486ef3e76f70919568cac070276da0e1/README.md>
- [sq-upgrading] <https://github.com/rails/solid_queue/blob/b9c646a8486ef3e76f70919568cac070276da0e1/UPGRADING.md>
- [sq-loose] <https://github.com/rails/solid_queue/commit/e66e435852c73e56a8e3c0a9425f0874b573c123>
- [sq-post] <https://dev.37signals.com/introducing-solid-queue/>
- [sq-talk] <https://speakerdeck.com/rosapolis/solid-queue-internals-externals-and-all-the-things-in-between>
- [sq-162] <https://github.com/rails/solid_queue/issues/162>
- [sq-403] <https://github.com/rails/solid_queue/issues/403>
- [sq-422] <https://github.com/rails/solid_queue/issues/422>
- [sq-508] <https://github.com/rails/solid_queue/issues/508>
- [sq-567] <https://github.com/rails/solid_queue/issues/567>
- [sq-568] <https://github.com/rails/solid_queue/issues/568>
- [sq-630] <https://github.com/rails/solid_queue/issues/630>
- [sq-11x] <https://github.com/starburstlabs/solid_queue/pull/11>, a fork's fix that [sq-761] took over
- [sq-761] <https://github.com/rails/solid_queue/pull/761>
- [sq-778] <https://github.com/rails/solid_queue/pull/778>
- [sq-812] <https://github.com/rails/solid_queue/pull/812>
- [sq-831] <https://github.com/rails/solid_queue/pull/831>

GoodJob, `bensheldon/good_job` at 8188a2e (2026-12-24):

- [gj-readme] <https://github.com/bensheldon/good_job/blob/8188a2e55310c2b3fff65879c77fb3b057a1c3d5/README.md>
- [gj-changelog] <https://github.com/bensheldon/good_job/blob/8188a2e55310c2b3fff65879c77fb3b057a1c3d5/CHANGELOG.md>
- [gj-813] <https://github.com/bensheldon/good_job/issues/813>
- [gj-928] <https://github.com/bensheldon/good_job/pull/928>
- [gj-985] <https://github.com/bensheldon/good_job/issues/985>
- [gj-1549] <https://github.com/bensheldon/good_job/issues/1549>
- [gj-1731] <https://github.com/bensheldon/good_job/pull/1731>

Que, `que-rb/que` at 57cfa4a (2026-09-08):

- [que-poll] <https://github.com/que-rb/que/blob/57cfa4a4d4ad3f23a4f20972ff2c7f4ceed58d85/lib/que/poller.rb>
- [que-4] <https://github.com/que-rb/que/blob/57cfa4a4d4ad3f23a4f20972ff2c7f4ceed58d85/lib/que/migrations/4/up.sql>
- [que-5] <https://github.com/que-rb/que/blob/57cfa4a4d4ad3f23a4f20972ff2c7f4ceed58d85/lib/que/migrations/5/up.sql>
- [brandur] <https://brandur.org/postgres-queues>

Graphile Worker, `graphile/worker` at 14b3146 (2026-12-18):

- [gw-get] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/src/sql/getJobs.ts>
- [gw-complete] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/src/sql/completeJobs.ts>
- [gw-fail] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/src/sql/failJobs.ts>
- [gw-reset] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/src/sql/resetLockedAt.ts>
- [gw-changelog] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/CHANGELOG.md>
- [gw-schema] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/website/docs/schema.md>
- [gw-perf] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/website/docs/performance.md>
- [gw-tasks] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/website/docs/tasks.md>
- [gw-recovery] <https://github.com/graphile/worker/blob/14b31469629e40d0071f1fa125a887cdb000af8c/website/docs/pro/recovery.md>
- [gw-621] <https://github.com/graphile/worker/issues/621>
- [gw-636] <https://github.com/graphile/worker/issues/636>
- [gw-650] <https://github.com/graphile/worker/issues/650>

pg-boss, `timgit/pg-boss` at 6d6e49e (2026-12-21):

- [pb-plans] <https://github.com/timgit/pg-boss/blob/6d6e49e54470d79cdcad552fc68b75478821dd02/src/plans.ts>
- [pb-workers] <https://github.com/timgit/pg-boss/blob/6d6e49e54470d79cdcad552fc68b75478821dd02/docs/api/workers.md>
- [pb-queues] <https://github.com/timgit/pg-boss/blob/6d6e49e54470d79cdcad552fc68b75478821dd02/docs/api/queues.md>
- [pb-install] <https://github.com/timgit/pg-boss/blob/6d6e49e54470d79cdcad552fc68b75478821dd02/docs/install.md>
- [pb-10] <https://github.com/timgit/pg-boss/releases/tag/10.0.0>
- [pb-11] <https://github.com/timgit/pg-boss/releases/tag/11.0.0>
- [pb-1230] <https://github.com/timgit/pg-boss/releases/tag/12.30.0>
- [pb-1238] <https://github.com/timgit/pg-boss/releases/tag/12.38.0>
- [pb-228] <https://github.com/timgit/pg-boss/issues/228>
- [pb-418] <https://github.com/timgit/pg-boss/issues/418>
- [pb-474] <https://github.com/timgit/pg-boss/issues/474>
- [pb-984] <https://github.com/timgit/pg-boss/issues/984>

Procrastinate, `procrastinate-org/procrastinate` at de0a2c0 (2026-11-30):

- [pc-migrations] <https://github.com/procrastinate-org/procrastinate/blob/de0a2c0d270a0005d03161094267216fb41600fd/docs/howto/production/migrations.md>
- [pc-1358] <https://github.com/procrastinate-org/procrastinate/issues/1358>
- [pc-1599] <https://github.com/procrastinate-org/procrastinate/issues/1599>
- [pc-1633] <https://github.com/procrastinate-org/procrastinate/issues/1633>
- [pc-1636] <https://github.com/procrastinate-org/procrastinate/issues/1636>
- [pc-1664] <https://github.com/procrastinate-org/procrastinate/issues/1664>

River, `riverqueue/river` at 33eb4bc (2026-12-24):

- [rv-sql] <https://github.com/riverqueue/river/blob/33eb4bc936bf3de9278aa3b3a607d192c7b800d1/riverdriver/riverpgxv5/internal/dbsqlc/river_job.sql>
- [rv-completer] <https://github.com/riverqueue/river/blob/33eb4bc936bf3de9278aa3b3a607d192c7b800d1/internal/jobcompleter/job_completer.go>
- [rv-changelog] <https://github.com/riverqueue/river/blob/33eb4bc936bf3de9278aa3b3a607d192c7b800d1/CHANGELOG.md>
- [rv-59] <https://github.com/riverqueue/river/issues/59>
- [rv-785] <https://github.com/riverqueue/river/issues/785>
- [rv-1296] <https://github.com/riverqueue/river/issues/1296>

Oban, `oban-bg/oban` at 2ac1bf7 (2026-12-21):

- [ob-basic] <https://github.com/oban-bg/oban/blob/2ac1bf75bb71131528c7ff948726f62d0546c08c/lib/oban/engines/basic.ex>
- [ob-12] <https://github.com/oban-bg/oban/blob/2ac1bf75bb71131528c7ff948726f62d0546c08c/lib/oban/migrations/postgres/v12.ex>
- [ob-scaling] <https://github.com/oban-bg/oban/blob/2ac1bf75bb71131528c7ff948726f62d0546c08c/guides/advanced/scaling.md>
- [ob-changelog] <https://github.com/oban-bg/oban/blob/2ac1bf75bb71131528c7ff948726f62d0546c08c/CHANGELOG.md>
- [ob-1030] <https://github.com/oban-bg/oban/issues/1030>
- [ob-pro] <https://oban.pro/docs/pro/changelog.html>

Hatchet, `hatchet-dev/hatchet` at b97bde3 (2026-12-24):

- [ha-schema] <https://github.com/hatchet-dev/hatchet/blob/b97bde3e696ea81a774ee87d7ed3a6731a7dd777/sql/schema/v1-core.sql>
- [ha-queue] <https://github.com/hatchet-dev/hatchet/blob/b97bde3e696ea81a774ee87d7ed3a6731a7dd777/pkg/repository/sqlcv1/queue.sql>
- [ha-lease] <https://github.com/hatchet-dev/hatchet/blob/b97bde3e696ea81a774ee87d7ed3a6731a7dd777/pkg/repository/sqlcv1/lease.sql>
- [ha-tasks] <https://github.com/hatchet-dev/hatchet/blob/b97bde3e696ea81a774ee87d7ed3a6731a7dd777/pkg/repository/sqlcv1/tasks.sql>
- [ha-hn] <https://news.ycombinator.com/item?id=43572733>, the authors' post and answers 43575497 and 43575918
- [ha-fair] <https://hatchet.run/blog/multi-tenant-queues>
- [ha-part] <https://hatchet.run/blog/postgres-partitioning>

Others:

- [tr-xmin] <https://trigger.dev/blog/stopping-xmin-horizon-blocking-postgres-vacuuming>
- [in-easy] <https://www.inngest.com/blog/the-queue-is-the-easy-part>
- [in-fair] <https://www.inngest.com/blog/building-the-inngest-queue-pt-i-fairness-multi-tenancy>
- [dbos-scale] <https://dbos.dev/blog/making-postgres-queues-scale>
- [ps] <https://planetscale.com/blog/keeping-a-postgres-queue-healthy>
- [recall] <https://www.recall.ai/blog/postgres-listen-notify-does-not-scale>
- [rudder] <https://www.rudderstack.com/blog/scaling-postgres-queue/>
- [pgmq-sql] <https://github.com/pgmq/pgmq/blob/85461cc64/pgmq-extension/sql/pgmq.sql>
- [pg-async] <https://github.com/postgres/postgres/blob/REL_19_0/src/backend/commands/async.c>, the same lock in `REL_18_STABLE`
- [pg-282] <https://github.com/postgres/postgres/commit/282b1cde9dedf456ecf02eb27caf086023a7bb71>
- [pg-19] <https://github.com/postgres/postgres/blob/REL_19_STABLE/doc/src/sgml/release-19.sgml>
- [pg-hot] <https://www.postgresql.org/docs/18/storage-hot.html>
- [pg-maint] <https://www.postgresql.org/docs/18/routine-vacuuming.html>
