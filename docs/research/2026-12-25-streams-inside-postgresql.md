---
type: Research note
title: "Streams inside PostgreSQL: how other projects build them, and what sits on what"
description: "How Emmett, Message DB with Eventide, Commanded's EventStore, SQLStreamStore, Propulsion, PgQ, Brighter and DBOS keep a durable, ordered, replayable stream on PostgreSQL: the commit order problem and its five solutions, the consumer's position, failing messages, replay, and whether queue, stream, inbox and outbox are layered; with RabbitMQ streams and Kafka share groups for comparison."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T16:00:00Z }
status: draft
---

# Streams inside PostgreSQL: how other projects build them, and what sits on what

Question: how do projects other than Marten build a durable, ordered, replayable stream with a position per consumer
on plain PostgreSQL, and how do they layer queue, stream, inbox and outbox? Marten has its own note. The note of
[2026-12-23](2026-12-23-queues-inside-postgresql.md) covers pgmq, PgQue and DataHub's pgQueue; of that family only
PgQ's way of reading by snapshot is added here, because the older note does not explain it.

Method: source code at the commits listed under [Sources](#sources), official documentation and the maintainers' own
posts, read on 2026-12-25. Each claim carries the key of its source. None of the projects was built or run. A sentence
marked "(inferred)" is a conclusion of this note. One marked "[test]" was tried with plain SQL on PostgreSQL 18.7, see
[What was tried](#what-was-tried).

## The commit order problem

`nextval` hands out a number at once and never takes it back, so that transactions need not wait for each other; an
abort leaves a hole [pg-seq]. A reader that keeps "the last number I saw" therefore passes a number whose transaction
is still open, and never comes back for it [dudycz-order] [test]. A hole looks the same whether its transaction rolled
back or is still running [dudycz-order].

### 1. Transaction id below the oldest running one: Emmett

The append stores `pg_current_xact_id()` in an `xid8` column beside the number from the sequence [emmett-append]. The
reader's position is the pair, and the read stops at the oldest transaction that still runs [emmett-read] (shortened):

```sql
SELECT ... FROM emt_messages
WHERE partition = $1 AND is_archived = FALSE
  AND transaction_id < pg_snapshot_xmin(pg_current_snapshot())
  AND (transaction_id, global_position) > ($2, $3)
ORDER BY transaction_id, global_position
LIMIT $4;
```

An index on `(transaction_id, global_position)` serves it [emmett-tables]. Comparing by the number alone is not
enough, even with the `xmin` condition: a transaction that started earlier can hold the higher number, and the reader
would then skip the lower one. This is why the post ends with the pair [dudycz-order].

- **Cost:** no lock for the writers; 8 bytes and an index per row.
- **A long open transaction stops every reader.** Nothing appended after it started is delivered until it ends
  [emmett-pg-docs]. Any transaction that has a transaction id counts, not only those that append. PostgreSQL computes
  `xmin` over all running transactions of the server without looking at their database; those without an id, which
  only read, are left out, and so are vacuum and logical decoding [pg-procarray]. So a long import, or a writer in
  another database of the same server, holds the stream back (inferred). A long report does not [test].
- **The order is that of the transaction ids, not of the commits.** The author says so: it follows the start of the
  transactions, which he calls fine for most cases [dudycz-order]. It can turn the order of one key around, even when
  the appends of the key are serialized by a lock. Transaction A writes something and gets id 768. B gets 769, appends
  for key K and commits. A then appends for K and commits. The reader sees A's message first [test]. Emmett allows
  appends inside a transaction that the application opened [emmett-pg-docs], so this can happen there (inferred).

### 2. A lock at the append, held to the commit: Message DB

`write_message` calls `acquire_lock`, which does `pg_advisory_xact_lock(hash_64(category(stream_name)))`, before the
insert takes its number [mdb-write] [mdb-lock]. All writes of one category run one after the other. The documented
reason is this very problem: a write must not complete after a consumer has gone past its position [mdb-docs]. The
read is then simple [mdb-category]:

```sql
SELECT ... FROM messages
WHERE category(stream_name) = $1 AND global_position >= $2
ORDER BY global_position ASC LIMIT $3;
```

- **Guarantee:** within a category the numbers follow the commits, and a hole is always a rollback or another category
  (inferred). Across categories nothing is promised, and a consumer reads one category only [eventide-consumers].
- **Cost:** one writer at a time per category, for as long as its transaction lasts, not only for the insert
  (inferred). Two transactions that write two categories in opposite order can deadlock (inferred).
- **A long open transaction** that has written to the category stops its other writers. It stops no reader and no
  other category (inferred).

### 3. A counter row instead of a sequence: Commanded's EventStore

Each append also links its events into a stream `$all`, whose number comes from the same statement [es-insert]:

```sql
UPDATE streams SET stream_version = stream_version + $2::bigint
WHERE stream_id = 0
RETURNING stream_version - $2::bigint AS initial_stream_version;
```

- **Guarantee:** one gapless order over everything, equal to the order of the commits. A rollback also rolls the
  counter back [test].
- **Cost:** the row lock is held to the commit, so all appends of the store run one after the other. A second append
  waits [test]. Dudycz lists the same idea, tried it for an outbox and found the loss of speed too large
  [dudycz-order]. Every append also leaves a dead version of the one hot row (inferred).
- **A long open transaction** that has appended stops every append in the store (inferred).

### 4. Wait and look again: SQLStreamStore

The reader looks for a hole in the numbers of a page. When it finds one at the end of the stream, it waits 3 seconds,
reads the page again and takes what it gets [sss-gap].

- **Cost:** every rollback near the end of the stream delays its readers by 3 seconds (inferred).
- **A long open transaction loses messages.** The wait happens once and nobody asks whether the transaction still
  runs, so an append that commits after more than 3 seconds can be skipped for good (inferred from the code). A page
  with a single message is not checked at all [sss-gap]. The project says it is no longer maintained [sss-readme].

### 5. The position is a snapshot, not a number: PgQ

PgQ stores a snapshot with every tick, and a batch is what became visible between two of them [pgq-batch]. Its source
explains the simple form (shortened):

```sql
WHERE ev_txid >= xmin1 AND ev_txid <= xmax2
  AND NOT txid_visible_in_snapshot(ev_txid, sn1)
  AND txid_visible_in_snapshot(ev_txid, sn2)
ORDER BY ev_id
```

The real query limits the range to the ids between the two `xmax` and adds the transactions that were open at the
first snapshot and had ended by the second as a list. Otherwise every batch during a long transaction would scan from
that transaction's start [pgq-batch].

- **Guarantee:** a batch is sorted by event id [pgq-batch], and each committed event is in exactly one batch (inferred
  from the query).
- **A long open transaction stops neither writers nor readers.** The others go on; its own events come in the first
  batch after its commit (inferred from the query, [test]). This is the only one of the five with that property.
- **Order per key** needs one more step. If the append takes a lock on the key before the number and holds it to the
  commit, the numbers of the key follow its commits, no snapshot can show the later event without the earlier one, and
  sorting by number inside a batch is right. So snapshot windows and a key lock together give the commit order per
  key, which way 1 does not (inferred, and seen in [test]).
- **Cost:** something has to take the snapshots, which is the tick and its delay; the position is a snapshot and not a
  number an operator can read or compare (inferred).

### 6. Logical replication

Dudycz describes an outbox read from the write-ahead log through a replication slot, instead of by polling
[dudycz-push]. A slot gives changes in the order they were made on the server, and a separate slot is needed for each
consumer in most cases. The slot belongs to one database, has one reader at a time, and can send changes again after a
crash [pg-slots].

- **Cost:** `wal_level = logical` [dudycz-push]. A slot nobody reads keeps the log on disk and holds vacuum back from
  the system catalogs; the documentation warns that in extreme cases the database shuts down to prevent a wraparound
  of transaction ids [pg-slots].
- It is a transport to a consumer and no store: a new consumer cannot start before its slot (inferred). None of the
  projects read here builds its stream on it.

## The consumer's position

| | Where it is stored | Commits with the effect | Who owns a consumer | Parallel by key |
| --- | --- | --- | --- | --- |
| Emmett | Table `emt_processors`, a row per processor, partition and version [emmett-tables] | Yes. Batch and position share one transaction, and the update names the expected old position and the owner [emmett-processor] [emmett-checkpoint] | A lease on the same row, 30 seconds, renewed every 10, taken over when it is stale [emmett-lock] | One active instance per processor and partition, where a partition is a list partition of the table (tenants) [emmett-pg-docs]; no hash groups were found |
| Eventide | A stream of its own in the message store, `category+position` [eventide-consumers] | No. Written after the handler, every 100 messages by default [eventide-code] | Nobody checks. Two consumers with one identifier skip messages [eventide-consumers] | Group size and member number are arguments; the read filters by a hash of the stream's id modulo the size [mdb-category] |
| EventStore | Table `subscriptions`, column `last_seen` [es-ack] | No. The subscriber acknowledges, then the position is written; at least once [es-subs] | A session advisory lock per subscription, over all nodes [es-lock] | One owner deals out to several subscribers, with an optional function for the key [es-subs] |
| Propulsion on Message DB | Table `propulsion_checkpoint` per source, category and group [propulsion-checkpoint] | No. The handler never sees that connection (inferred) | Nothing for this source; sharing one source over instances by hash is listed as not implemented [propulsion-docs] | In the process: many streams at once, each in order [propulsion-mdb] |
| PgQ | Table `pgq.subscription`, the last tick [pgq-batch] | Possible, since it is SQL in the caller's transaction (inferred) | Not read | Not read |

Three details are worth keeping:

- **Emmett fences by position and owner.** The function that stores the position updates only where the old position
  is the expected one and the instance still owns the row. It answers "taken over" or "ahead" otherwise, and since the
  position is in the same transaction as the handler's writes, a loser's writes are rolled back [emmett-checkpoint].
- **Its lease had a bug that is easy to repeat.** It compared times with `now()`, which stands still inside a
  transaction, so retries in one transaction never saw the lease run out. The fix is `clock_timestamp()` [dudycz-now].
- **A fixed group size is a deployment setting.** Each member keeps its own position, so changing the size moves keys
  to members whose positions differ. Eventide's page gives no way to do that (inferred).

## A failing message

In every stream below, a failure holds back what is behind it, and none has a dead letter that is ready to use.

- **Emmett** handles the batch again up to three times when the error can clear, and otherwise stops the processor.
  The handler can answer "skip" to pass over one message [emmett-errors]. Other processors go on. The author's reason
  is that neither stopping nor skipping is right for everyone; a dead letter was announced and not there in December
  2025 [dudycz-consumers], and none was found in the source read here.
- **Eventide** raises by default, and the consumer ends the process, on purpose: an error is a condition for an
  operator [eventide-consumers].
- **EventStore** gives events that were not acknowledged to another subscriber when theirs ends [es-fsm]. No limit of
  attempts was found.
- **Propulsion** lets other keys run on up to a limit of batches read ahead, then stops; the position never passes the
  batch with the failing message. The documentation compares this with pulling the cord on a production line and names
  it as the most important difference from a queue, whose purpose is to keep things moving [propulsion-docs].

## Replay, new consumers, retention

- **A new consumer is a new name.** Emmett starts from the beginning, the end or a position, and replays by resetting
  one processor's position [dudycz-consumers]. EventStore offers origin, current or a number [es-subs]. Propulsion
  takes a new group name with a chosen position [propulsion-docs].
- **Two versions side by side:** Emmett has the version in the key of the position, so a rebuilt consumer can run
  beside the old one [emmett-tables] (the use is inferred).
- **Retention is mostly missing**, because these are event stores: the events are the data. Message DB has no function
  that deletes [mdb-repo]. EventStore refuses updates and deletes by trigger unless hard deletes are enabled
  [es-init]. Emmett moves streams to an archive partition by a flag [emmett-tables]. Only SQLStreamStore has an age
  and a count per stream [sss-sql], and PgQ drops data by truncating tables, as the older note says. A stream for
  messages needs its own answer (inferred).

## What sits on what

- **Emmett: one stream, no queue.** Inbox and outbox are roles of a stream. A workflow has one stream that records its
  inputs and its outputs, so all about one instance is in one place, and the consumer's position in the handler's
  transaction makes the effect in the database happen once [emmett-rfc]. The author separates the consumer, which
  reads a source, from the processor, which owns position, errors and idempotency, because source and processing
  change for different reasons [dudycz-consumers]. A list of processed ids is not needed when position and order are
  reliable [dudycz-checkpoint].
- **Eventide: one stream for both.** Commands and events are categories in the same store [eventide-consumers], but
  the documentation says that publish and subscribe is for events and not for commands [eventide-pubsub]. Group
  members share a category by hash, never by single message [mdb-docs].
- **EventStore: one stream.** Its "competing consumers" are the processes of one owner, which share the work of one
  subscription [es-subs].
- **Propulsion: a stream, and a queue where it fits.** Its documentation weighs both. For the queue: single messages
  can be retried later, dead-lettered and shared by more workers. Against it: no rewind, little or no order, and each
  new reader needs another queue that is filled from then on. The advice is not to copy a store's events blindly into
  a queue, and to use one for the phase of the work that needs it [propulsion-docs].
- **Brighter: a queue, an outbox and an inbox, three separate things.** The PostgreSQL transport is one table with a
  visible time, claimed with `FOR UPDATE SKIP LOCKED`, deleted when done; a dead letter is a row under another queue
  name [brighter-queue] [brighter-dlq]. The outbox is another table with a `dispatched` time, read newest first, so it
  keeps no order [brighter-outbox]. The inbox is a table of command ids per handler [brighter-inbox]. They are apart
  because the same outbox serves every broker (inferred). So with PostgreSQL as the broker, a message is stored twice.
- **DBOS: two primitives that share little.** Work is queued as workflow rows. A stream belongs to one workflow and
  key, is append-only, and has an offset as its place [dbos-streams]. The offset is the highest one plus one under a
  primary key, so two writers of one key collide instead of leaving a hole [dbos-code]. The reader keeps its own
  offset, so this is output to follow and not a bus (inferred).

### How the brokers do it

- **RabbitMQ has two primitives behind one way of publishing.** Streams were added to complement queues, not to
  replace them, for large fan-out, replay, throughput and long backlogs. Reading a stream removes nothing, and it has
  no dead letters, no priorities and no expiry per message. Order with takeover comes from a single active consumer,
  and partitions from "super streams" made of several streams [rabbit-streams]. Quorum queues have a delivery limit
  against poison messages [rabbit-quorum].
- **Kafka builds the queue on the log.** A consumer group gives a partition to one member and keeps an offset. A share
  group lets members share a partition: each record is acquired for a time, 30 seconds by default, acknowledged alone,
  and given up after five attempts. The state is kept beside the log, as a window between a start and an end offset
  with a state per record inside. Order is given up, and records can disappear by the topic's retention before they
  were handled [kip-932]. The proposal says it does not add a queue as such, but a kind of shared subscription
  [kip-932]. Share groups are called ready for production since 4.2 [kafka-42]. Dead letters are a later, accepted
  proposal [kip-1191].
- **Kafka has the commit order problem too.** With `read_committed`, a reader stops at the last stable offset, so an
  open transaction holds back everything behind it [kip-932]. That is the price of way 1, in a system built as a log.

## Comparison

| | Commit order | What a long transaction stops | Order the reader sees | A failing message | Replay | Queue and stream |
| --- | --- | --- | --- | --- | --- | --- |
| Emmett 1.0.0-rc.3 | Transaction id below `xmin` | All readers | By transaction id | Retries, then stops the processor; skip by hand | Yes | Stream only; inbox and outbox are streams |
| Message DB, Eventide | Advisory lock per category | Writers of that category | By commit, in a category | Ends the consumer | Yes | Stream only |
| EventStore 1.4.12 | Counter row | All appends | By commit, over everything | Given out again | Yes | Stream only |
| SQLStreamStore | Waits 3 seconds once | Nothing; can lose its messages | By number | Not read | Yes | Stream only |
| Propulsion | Message DB's lock | As Message DB | By key | Others run on to a limit, then stop | Yes | Stream; a queue beside it |
| PgQ | Snapshot windows | Nothing | By window, then by number | See the older note | Within retention | Log |
| Brighter 10 | None needed, claims rows | Not read | None | Dead letter by queue name | Outbox rows by cause [brighter-replay] | Queue, outbox and inbox apart |
| DBOS streams | Highest plus one per key | Writers of that key (inferred) | By offset, per key | Does not apply | Yes, per workflow | Two primitives |
| RabbitMQ | The broker's | Does not apply | Stream: by offset | Queue: limit, dead letter; stream: neither | Stream only | Two primitives |
| Kafka | Last stable offset | `read_committed` readers | Group: by partition; share group: none | Share group: five attempts | Yes | Queue on the log |

## What was tried

Plain SQL on a temporary PostgreSQL 18.7, one table with a `bigserial` and an `xid8` column, two to four sessions:

1. A slow transaction took number 1, a fast one took 2 and committed. The reader read 2, then asked for numbers above
   2 after the slow commit and got nothing. Number 1 was lost to it.
2. With the condition of way 1, an open `REPEATABLE READ` transaction that only read did not hold the reader back. An
   open transaction that had inserted a row **in another database** of the server did.
3. Two transactions appended for one key under `pg_advisory_xact_lock`, held to the commit; the one that committed
   second had written elsewhere before and so had the lower transaction id. The reader of way 1 returned them in the
   wrong order. Reading by snapshot windows sorted by number returned them in the right order, in two windows and in
   one, and delivered the first while the other transaction was still open.
4. A second `UPDATE` of a counter row waited for the first transaction, and a rollback left no hole.

This shows that the effects exist. It says nothing about speed.

## What Elarion should take, and what not

All of this section is inferred.

**Take:**

1. **Two primitives, one database, no layer between them.** Where a project has both, they are separate (RabbitMQ,
   DBOS), except Kafka, which began with the log and had to add a state per record and give up order. A queue changes
   the state of one row; a stream moves one position. The job store stays the queue, as
   [ADR-0260](../decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md) decided, and
   a stream would be a second primitive beside it. That ADR rejected a log as the task queue, and called it the right
   shape for facts at a rate Elarion is not built for. So the reason for a stream here cannot be speed. It would be
   what one job per consumer cannot give: replay, and a consumer that is added later and reads the past.
2. **Join them at one place: a consumer of the stream that enqueues jobs.** Position and jobs commit together, so each
   message becomes a job once. What needs retry, delay or a dead letter for a single message happens in the job, and
   the stream never waits for it. This is Propulsion's advice, with one database instead of two systems. It gives up
   the order of the stream unless the job has an ordered key.
3. **The position commits with the effect, and its update is the fence.** Emmett's update names the old position and
   the owner. With that, a consumer that writes to the same database needs no inbox. A consumer that calls another
   system still needs to be idempotent.
4. **Settle the commit order by snapshot windows with a lock per key, and prototype that first.** It is the only way
   that neither blocks writers of other keys nor stops all readers behind one long transaction, and it keeps the order
   per key. ADR-0260, point 8, already takes such a key lock at an ordered enqueue. Way 1 is simpler and proven, and
   is the fallback, with its two limits documented: any writer on the server delays all consumers, and the order per
   key can turn. To be measured: the window query under a long transaction, a first read over a long history, and
   whether a window can be read in parts, which needs both snapshots and a number as the position. Messages without a
   key would have no promised order, and two transactions that take several keys in different orders can deadlock.
5. **Say what a failure does, per consumer.** Stopping the consumer or its key is the right default for a projection,
   and wrong for a mail. Skipping must leave a trace that an operator can find.
6. **Retention from the first day**, by time, in partitions that are dropped, with a rule for a consumer that is
   behind. The event stores offer no model here; the brokers cut the log and move the consumer on.

**Do not take:**

- **A wait for holes** with a fixed time: it loses messages.
- **One counter row** for the whole stream, or a lock per topic, as the general rule: the lock lasts as long as the
  business transaction. For a stream with few writers it is the simplest correct answer.
- **Logical replication as the base:** it needs a server setting, a slot per consumer that can fill the disk, and
  gives no history.
- **A fixed group size** set by hand. A lease per part, as Emmett has per processor, fits one to ten nodes better.
- **Event sourcing.** Most of what these projects contain, such as expected versions and streams per aggregate, serves
  another purpose than messages between modules.
- **A share group on the stream.** Kafka needed it because it had no queue. Elarion has one.

The name needs care: `GLOSSARY.md` already uses "ordered stream" for a sequence with one live sequencer, and "stream
handler" for an answer in parts.

## Could not verify

- No project's speed was measured, and no number for the cost of the five ways was found in a primary source, beyond
  Dudycz's remark that the counter row was too slow for him.
- Whether Emmett's order within one stream turns around in practice. The rule was tested with plain SQL, not with
  Emmett.
- What a dump restored into a new server does to stored transaction ids. Its counter starts low, so old rows could
  stay above `xmin` and out of sight for a long time (inferred). None of the sources read mentions it.
- How PgQ and PgQue assign a consumer to one owner, and Brighter's lock around its outbox sweeper: not read.
- `rabbitmq.com` refused the request, so its pages were read from the website's source repository.
- In which Kafka release dead letters for share groups arrive. The proposal is accepted; no release note that names it
  was found.
- Rebus, Equinox and Eventide's older posts were not read.

## Sources

Read on 2026-12-25. Code at these commits: Emmett `b68de78` (1.0.0-rc.3), Message DB `25da82b`, Eventide `consumer`
`5674f17` (2.4.0.1) and `consumer-postgres` `1619390`, EventStore `8722e16` (1.4.12), Propulsion `98407ee`,
SQLStreamStore `c55d9db`, PgQ `77055f8`, Brighter `8d04444` (10.0.0), DBOS Transact for Python `92efdb3`, RabbitMQ's
website `a426647`, PostgreSQL `e2b196d` (branch `REL_18_STABLE`).

- [pg-seq] <https://www.postgresql.org/docs/18/functions-sequence.html>
- [pg-slots] <https://www.postgresql.org/docs/18/logicaldecoding-explanation.html>
- [pg-procarray] `GetSnapshotData` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/backend/storage/ipc/procarray.c>
- [dudycz-order] <https://event-driven.io/en/ordering_in_postgres_outbox/> (2022-10-28)
- [dudycz-push] <https://event-driven.io/en/push_based_outbox_pattern_with_postgres_logical_replication/>
- [dudycz-consumers] <https://event-driven.io/en/consumers_processors_in_emmett/> (2025-12-01)
- [dudycz-checkpoint] <https://event-driven.io/en/checkpointing_message_processing/> (2025-12-08)
- [dudycz-now] <https://event-driven.io/en/how-soon-is-now-in-postgresql/> (2026-05-25)
- [emmett-append] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/packages/emmett-postgresql/src/eventStore/schema/appendToStream.ts>
- [emmett-read] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/packages/emmett-postgresql/src/eventStore/schema/readMessagesBatch.ts>
- [emmett-tables] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/packages/emmett-postgresql/src/eventStore/schema/tables.ts>
- [emmett-checkpoint] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/packages/emmett-postgresql/src/eventStore/schema/storeProcessorCheckpoint.ts>
- [emmett-processor] `processors.ts` in <https://github.com/event-driven-io/emmett/tree/b68de781acf4b018fd130e3157c136db35ad82af/src/packages/emmett/src/processors> and `consumers/postgreSQLProcessor.ts` in the PostgreSQL package
- [emmett-lock] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/packages/emmett-postgresql/src/eventStore/projections/locks/postgreSQLProcessorLock.ts>
- [emmett-pg-docs] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/docs/event-stores/postgresql.md>
- [emmett-errors] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/docs/guides/error-handling.md>
- [emmett-rfc] <https://github.com/event-driven-io/emmett/blob/b68de781acf4b018fd130e3157c136db35ad82af/src/rfc/001-Workflow.md>
- [mdb-repo] <https://github.com/message-db/message-db/tree/25da82b044f94416202ac3daa1866791b385badc/database/functions>
- [mdb-write] `write-message.sql`, [mdb-lock] `acquire-lock.sql` and [mdb-category] `get-category-messages.sql` in [mdb-repo]
- [mdb-docs] <https://eventide-project.org/user-guide/message-db/server-functions.html>
- [eventide-consumers] <https://eventide-project.org/user-guide/consumers.html>
- [eventide-pubsub] <https://eventide-project.org/core-concepts/pub-sub.html>
- [eventide-code] <https://github.com/eventide-project/consumer/blob/5674f17a9a8ac6321e052acdc015d4a16e47ac13/lib/consumer/consumer.rb> and `defaults.rb` beside it
- [es-insert] <https://github.com/commanded/eventstore/blob/8722e16a7c572229af993ed7e588bfafe76b9842/lib/event_store/sql/statements/insert_events.sql.eex>
- [es-ack] `subscription_ack.sql.eex` beside [es-insert]
- [es-lock] <https://github.com/commanded/eventstore/blob/8722e16a7c572229af993ed7e588bfafe76b9842/guides/Cluster.md>
- [es-init] <https://github.com/commanded/eventstore/blob/8722e16a7c572229af993ed7e588bfafe76b9842/lib/event_store/sql/init.ex>
- [es-subs] <https://github.com/commanded/eventstore/blob/8722e16a7c572229af993ed7e588bfafe76b9842/guides/Subscriptions.md>
- [es-fsm] <https://github.com/commanded/eventstore/blob/8722e16a7c572229af993ed7e588bfafe76b9842/lib/event_store/subscriptions/subscription_fsm.ex>
- [sss-gap] <https://github.com/SQLStreamStore/SQLStreamStore/blob/c55d9db469ea00ee3cb44dd2efac46041061eef9/src/SqlStreamStore/Infrastructure/ReadonlyStreamStoreBase.cs>
- [sss-sql] <https://github.com/SQLStreamStore/SQLStreamStore/tree/c55d9db469ea00ee3cb44dd2efac46041061eef9/src/SqlStreamStore.Postgres/PgSqlScripts>
- [sss-readme] <https://github.com/SQLStreamStore/SQLStreamStore/blob/c55d9db469ea00ee3cb44dd2efac46041061eef9/README.md>
- [propulsion-checkpoint] <https://github.com/jet/propulsion/blob/98407eeb97c3b71107fbf37088b40402e6bd3d7e/src/Propulsion.MessageDb/ReaderCheckpoint.fs>
- [propulsion-mdb] <https://github.com/jet/propulsion/blob/98407eeb97c3b71107fbf37088b40402e6bd3d7e/src/Propulsion.MessageDb/Readme.md>
- [propulsion-docs] <https://github.com/jet/propulsion/blob/98407eeb97c3b71107fbf37088b40402e6bd3d7e/DOCUMENTATION.md>
- [pgq-batch] <https://github.com/pgq/pgq/blob/77055f8267b86f0443e4257425d52bf1c3595a5c/functions/pgq.batch_event_sql.sql>
- [brighter-queue] <https://github.com/BrighterCommand/Brighter/blob/8d04444fcdcfcededa7a6631b1d50084b50c00b4/src/Paramore.Brighter.MessagingGateway.Postgres/PostgresMessageConsumer.cs>
- [brighter-dlq] <https://github.com/BrighterCommand/Brighter/blob/8d04444fcdcfcededa7a6631b1d50084b50c00b4/docs/adr/0041-postgres-dlq-brighter-managed.md>
- [brighter-outbox] <https://github.com/BrighterCommand/Brighter/blob/8d04444fcdcfcededa7a6631b1d50084b50c00b4/src/Paramore.Brighter.Outbox.PostgreSql/PostgreSqlQueries.cs>
- [brighter-inbox] <https://github.com/BrighterCommand/Brighter/blob/8d04444fcdcfcededa7a6631b1d50084b50c00b4/src/Paramore.Brighter.Inbox.Postgres/PostgreSqlQueries.cs>
- [brighter-replay] <https://github.com/BrighterCommand/Brighter/blob/8d04444fcdcfcededa7a6631b1d50084b50c00b4/docs/adr/0057-replay-outbox-on-inbox-duplicate.md>
- [dbos-streams] <https://docs.dbos.dev/python/tutorials/workflow-communication>
- [dbos-code] `_stream_insert` in <https://github.com/dbos-inc/dbos-transact-py/blob/92efdb3172cfb81fc9c83e313e062642dda1b11a/dbos/_sys_db.py>, table in `_schemas/system_database.py`
- [rabbit-streams] <https://github.com/rabbitmq/rabbitmq-website/blob/a426647fcea21f1aabe16e6cff6b608989036750/docs/streams.md>
- [rabbit-quorum] <https://github.com/rabbitmq/rabbitmq-website/blob/a426647fcea21f1aabe16e6cff6b608989036750/docs/quorum-queues/index.md>
- [kip-932] <https://cwiki.apache.org/confluence/display/KAFKA/KIP-932%3A+Queues+for+Kafka> (last updated 2026-01-26)
- [kip-1191] <https://cwiki.apache.org/confluence/display/KAFKA/KIP-1191%3A+Dead-letter+queues+for+share+groups>
- [kafka-42] <https://kafka.apache.org/blog/2026/02/17/apache-kafka-4.2.0-release-announcement/>
