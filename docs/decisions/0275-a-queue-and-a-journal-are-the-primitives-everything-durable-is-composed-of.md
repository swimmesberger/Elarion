---
type: Architecture Decision Record
title: "ADR-0275: A queue and a journal are the primitives everything durable is composed of"
description: "Elarion gets two public primitives on its database: a queue, whose messages are claimed, retried and finished one by one, and a journal, whose entries are numbered after their commit and read in order by consumers with a position of their own. Handlers consume both; jobs, integration events, workflows and durable objects are built on their public API alone."
status: stable
---
# ADR-0275: A queue and a journal are the primitives everything durable is composed of

- Status: Accepted (2026-12-25), and built. Jobs, durable objects and workflows stand on the queue, and integration events are
  kept in a journal; Web Push, streams and actors use them since the last step of the migration
- Date: 2026-12-25
- Amended by: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) and
  [ADR-0310](0310-a-role-lease-elects-a-holder-and-routes-nothing.md) (actors no longer consume a journal, and
  `RoleOf` of a consumer goes)
- Related: [ADR-0147](0147-transaction-declaration-and-repeated-runs.md),
  [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (durable jobs),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0231](0231-a-durable-object-is-a-class-whose-calls-are-transactions.md) (durable objects)
- Amends: [ADR-0260](0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md),
  points 1, 2, 5, 9 and 10, which no longer hold; its claim, lease, fence and order per key (points 3, 4 and 6 to 8)
  move into the queue. And [ADR-0195](0195-an-integration-event-without-a-consumer-is-published-to-no-one.md): a publish
  without a consumer writes an entry
- Amended by: [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md) (the rule of point 2 about internals holds for
  every package), and [ADR-0291](0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md) (a message can
  expire, and its consumer can be outside the application)
- Supersedes: [ADR-0232](0232-an-integration-event-is-delivered-as-one-job-per-consumer.md)

## Context

Elarion wants to replace a broker, not to sit in front of one: what an application takes RabbitMQ or Kafka for should
work on the PostgreSQL it already runs. ADR-0260 made the job store the queue and offered no queue of its own. Three
things speak against leaving it there.

**The job store already is a shared layer, without a contract.** ADR-0260 rejected a queue below jobs because the seam
would have "one real user". The code says otherwise. `Elarion.Workflows` and `Elarion.DurableObjects` see the internals
of `Elarion.Jobs`: workflows map `elarion_jobs` to records of their own and have a foreign key to it, durable objects write
it with conflict clauses of their own. Integration events build `JobRow`s, which have 34 members for the needs of all of
them. An application cannot do what these packages do.

**A queue is half of a broker.** Nothing in Elarion keeps facts in order for several consumers, lets one read them again,
or lets a consumer that is added later read the past. An integration event has no order either, not even per key.

**An event knows its consumers.** A publish writes one job for each consumer the publishing node knows. During a rolling
deployment, the events of old nodes have no message for a consumer that only the new build has.

Compatibility is no constraint here. Architecture, the API and what can be composed come first. Six notes are the
ground: [Marten](../research/2026-12-25-marten-event-streams.md),
[streams in PostgreSQL](../research/2026-12-25-streams-inside-postgresql.md),
[brokers](../research/2026-12-25-queue-and-stream-consumers-in-brokers.md),
[PostgreSQL queues](../research/2026-12-25-how-postgresql-queues-are-built.md),
[APIs](../research/2026-12-25-apis-for-queues-and-logs.md) and
[the reader's position](../research/2026-12-25-a-snapshot-as-a-readers-position.md).

## Decision

1. **Two public primitives: the queue and the journal.** A queue changes the state of one message, a journal moves one
   position. Each has tables and a migration stream of its own. The journal uses the queue for what fails (point 17); the
   queue does not know the journal, and neither knows jobs or events.

2. **A layer uses only the public API of the layer below.** No `InternalsVisibleTo` between packages (tests excepted), no
   statement on another layer's tables, no foreign key into them. A layer that cannot be built this way shows a gap in the
   primitive, which is closed there.

   | Layer | Built from |
   |---|---|
   | Queue | the SQL session, worker leases, hints |
   | Journal | the same, and the queue for failing keys |
   | Jobs | a message, and a record: command, history, progress, saved state, schedule |
   | Integration events | an entry in a journal; a message per consumer that wants its own retries |
   | Workflows | their own state, jobs for their steps, a keyed message to go on |
   | Durable objects | their own state, a keyed message for the alarm |

3. **Everything is written on the caller's SQL session,** so an enqueue and an append commit with the data they belong to.
   That is the outbox, and no other one exists.

4. **The end commits with the effect.** A consumer ends its message or moves its position in the transaction of its own
   writes. That is the inbox for work in this database. Calls of other systems happen at least once; the message's id is
   the key to send along.

5. **A consumer is a handler of the plain type.** `IHandler<T>` handles one message and `IHandler<Batch<T>>` many in one
   transaction. Pipeline, `[NoTransaction]`, telemetry and tests are those of every handler, and nothing is wrapped around
   the message. A handler that needs its id or attempt injects **`IMessageContext`**, which works as `IJobContext` does:
   - The id is the same in every attempt. In a job, both contexts name the same id.
   - The id of a journal entry is made from the consumer and the entry. So it stays the same when the entry goes through
     the consumer's private queue, and two consumers never send the same key to another system.
   - Where there is no single message, in a batch or outside a queue and a journal, reading `Id` throws and says why. A batch
     answers `batch.IdOf(index)`.

   ```csharp
   [NoTransaction]
   public sealed class MailSender(IMail mail, IMessageContext message) : IHandler<SendMail> {
       public async ValueTask<Result> HandleAsync(SendMail m, CancellationToken ct) {
           await mail.SendAsync(m.To, m.Text, idempotencyKey: message.Id.ToString("N"), ct);
           return Result.Success();
       }
   }
   ```

6. **The `Result` ends the message,** by the rules jobs have: success is done and commits. An exception, an internal error
   or a `concurrency.*` conflict is tried again. `AppError.RetryAfter` waits without using up an attempt. Every other error
   is dead: the message is kept with its error, and an operator finds it and sends it again.

7. **A batch that fails is rolled back and halved** until the message that fails stands alone. The author writes nothing for
   it. `batch.Fail(index, error)` names a message only where the effect lies in another system and cannot be rolled back.

### The queue

```csharp
[Queue("media.make-thumbnail", Key = nameof(ImageId), InOrder = true)]
public sealed record MakeThumbnail(Guid ImageId, int Width);

await thumbnails.EnqueueAsync(new MakeThumbnail(image.Id, 320), ct);        // IQueue<MakeThumbnail>

public sealed class ThumbnailMaker(ISqlSession db) : IHandler<MakeThumbnail> { … }

[ConsumeQueue(BatchSize = 500)]                                             // optional: tuning only
public sealed class SearchIndexer(ISqlSession db) : IHandler<Batch<IndexChange>> { … }
```

8. **The message carries its contract, the handler its tuning, the configuration the limits.** Name, former names, key and
   order stand on the message, because the sender needs them and may live in another module. Nothing is registered by hand.

9. **What acts inside the claim belongs to the queue:** due time, attempts, lease and fence, key, order, limits, priority,
   weight, pause, role, tenant, trace, and **at most one waiting message per key**, since only the queue knows what waits.
   Four rules hold for its implementation:
   - A message that may not run is not in the claim's index: blocked and dead ones are outside it.
   - Every end, retry and renewal checks worker and attempt.
   - A delayed retry in an ordered key holds the later ones back, and a dead one does until it is sent again or skipped.
     `ContinueAfterFailure` lets them go on. The operator's view counts what waits behind a dead message.
   - A limit across nodes counts the running messages and keeps no counter.

10. **A finished message is deleted.** The queue has no history. Its table ships with vacuum settings of its own, and the
    worker warns of a transaction that keeps dead rows alive.

11. **A second, untyped API is for layers.** What the generator emits for a handler, a layer can register itself: a
    descriptor with a name, a handler and **`EndedAsync`**. The queue calls it in its own transaction for every end, also one
    no handler saw: a worker that died in the last attempt, or a cancel. `IQueueStore` enqueues by name with an id of the
    caller, and finds, moves, cancels and retries by id.

12. **A job is a message and a record with the same id.** The record holds the command and what an operator sees; it does not
    repeat what the queue knows (waiting, running, attempt). `EndedAsync` writes its outcome.

13. **A dead message can have a handler,** `IHandler<DeadMessage<T>>`, for the application that has to mark its own row as
    failed. It carries the message, its id and its error, because the failure is what this handler handles. It is a message
    of its own, written where the first one ends, so it comes also when the worker died.

14. **A waiting message can be brought forward by its key,** never put off. A change can so ask for "sooner" in its own
    transaction. How soon is the caller's to say, since the queue keeps nothing about earlier runs.

### The journal

```csharp
[Journal("orders", Key = nameof(OrderId), KeepDays = 90)]
public abstract record OrderEntry(Guid OrderId);

[JournalEntry("placed")] public sealed record OrderPlaced(Guid OrderId, decimal Total) : OrderEntry(OrderId);
[JournalEntry("paid")]   public sealed record OrderPaid(Guid OrderId) : OrderEntry(OrderId);

await orders.AppendAsync(new OrderPlaced(order.Id, order.Total), ct);       // IJournal<OrderEntry>

[ConsumeJournal("order-state", Start = JournalStart.Beginning)]             // the name of its position
public sealed class OrderState(ISqlSession db) : IHandler<Batch<OrderEntry>> { … }
```

15. **An entry gets its number after its commit.** The append takes a transaction lock on the key and writes to an inbox
    table. A *step* moves what it can see into the journal and numbers it, one step at a time, under a row lock; whoever
    reads runs it first. So numbers have no holes, a later one is never visible before an earlier one, entries of one key
    keep the order of their commits, and an open transaction delays nobody but itself. The position is one number.

16. **A consumer has a position and a lease per slice,** a range of the key's hash, so the nodes share its work and a key
    stays in order. The entry stores the hash and not a slice, so the number of slices can change later.

17. **A failure holds up its key, not the consumer.** The failing entry and the later ones of its key go to a private queue
    of the consumer, in order, in the transaction that moves the position. Retry, delay and dead messages are then the
    queue's. The rule that keeps the order: lock the position, and *in a later statement* ask which keys still have a message
    there, dead ones included; entries of those keys follow. When most entries fail, the consumer stops and says so.

18. **A new consumer starts at the beginning or at the end,** and where the end was is stored at its first start. Reading
    again resets one consumer and deletes its private messages.

19. **Retention drops partitions of the journal by number,** by the age of their entries. A consumer that is behind keeps
    them up to a second limit. Past that it stops, names the range it lost and waits for an operator: an abandoned consumer
    must not fill the application's database.

### Integration events

20. **An event is an entry; the consumer chooses how to read.** A publish appends once, whoever listens. An event type
    without a journal of its own goes to the journal `events`, kept for seven days.
    - `[ConsumeEvent]`: each event becomes a message of the consumer, with its own retries and beside the others. A reader
      that enqueues in the transaction of its position does it, in batches.
    - `[ConsumeJournal]`: in order, from a position, with the past.

### Boundaries

21. **No broker protocol and no access for other languages.** A relay to a broker is a consumer in the application.
22. **SQLite has both, without partitions** (ADR-0226). An old part is deleted there instead of dropped.

## When to use what

| You want | Take |
|---|---|
| Work a person follows, cancels or runs again, or that runs by a schedule | a job |
| Many small messages with one handler and no history | a queue |
| To tell others what happened | an integration event |
| Facts in order, to read again or to build a view from | a journal |

## What the other packages gain

Read in the code on 2026-12-25. Each gain is a change of its own with its own spec, after the step of the migration it
needs. None is measured.

| Package | Today | With the primitives | Needs |
|---|---|---|---|
| Leased work rows | A package for queue tables of the application, with claim, lease, retry and giving up to put together by hand | **Removed.** A queue does it. Points 13 and 14 exist because this package can do both | Queue |
| Web Push | One send goes to all devices of a user, a failed device is not retried, and a retry by the caller reaches the others twice | **Built** ([spec 0123](../../specs/0123-web-push-per-device.md)). A message per device: only the failed one is retried, at the time the push service names | Queue |
| Ordered streams over HTTP | The past is a ring in the memory of one node. Browsers must reach that node, and a restart begins a new sequence | **Built** ([spec 0124](../../specs/0124-streams-from-a-journal.md)). A journal as the source: any node serves it, and a browser resumes from its position after a restart, as far as retention reaches | Journal |
| Actors that consume events | Each event is delivered alone, so two events of one actor can arrive in the wrong order | **Built** ([spec 0125](../../specs/0125-actors-in-order.md)). The actor's key is the entry's key, and they arrive in order, on the node where the actor lives | Journal |
| Work after the commit | Lost when the process stops; the durable way is a job with its record | **Documented** ([background work](../concepts/background-work.mdx)). The same contract, and a queue message as the cheap durable way | Queue |

**What stays as it is,** though it looks like one of the two:

- **The audit trail.** Its seals already number records after their commit, and one lock per key would make commands wait for
  each other. Where the trail is sealed, an export can read seal by seal.
- **The changes of calendar and address book collections.** They are counted per collection under its row lock, and the
  client's sync token has to be right inside the same transaction. A journal numbers later.
- **Client events, changed settings and dropped cache entries.** They go to every node and are healed by reading again. A
  position per node would keep state for nodes that are gone.
- **Clean-up by age** (blobs, uploads, idempotency keys). One statement finds what is due; a message per row adds work.
- **Signals of a workflow.** A wait looks for one by name, not for the next. Only the wake-up becomes a message.
- **`StreamHub` and the answer of an agent's turn.** Prices and tokens come too often for a write each.

## Evidence

PostgreSQL 18 in a container on a laptop that other work used too; the figures compare designs and are no capacity.

**The numbering.** 12 writers and 4 processes reading for two consumers, with savepoints, rollbacks and readers that rolled
back after their work; the server was crashed five times in 26 seconds. Both consumers got each of the 73,086 committed
entries once and in the order of its key, without a hole in the numbers.

**The rivals of the numbering,** 37,368 entries, 50 keys, one transaction open for 8 seconds:

| Position of the reader | Lost | Wrong order in a key | Longest delay |
|---|---|---|---|
| The last number of a sequence | 6,668 | 0 | 28 ms |
| Transaction id below the oldest running one | 0 | 1,563 | 8,015 ms |
| A snapshot | 0 | 0 | 54 ms |

The snapshot is the fastest correct one, but holds only under six rules that fail silently, and a dump restored into a new
server lost entries and repeated others. Numbering after the commit passed that restore without a repair, in a form that
fills a column instead of moving the entry.

**A job as one row or as message and record,** 180 bytes of command, 100,000 ended jobs in the table, three runs in turns:

| Jobs a second | One row | Message and record |
|---|---|---|
| 1 worker | 3,228 to 3,344 | 3,026 to 3,228 |
| 10 workers | 12,056 to 12,428 | 11,600 to 12,548 |

The log per job was about equal (1,636 to 1,686 bytes against 1,633 to 1,685; a checkpoint fell into the last run of each and
is left out).

**An event with a message per consumer, or in a journal,** bytes of log per event, full page writes off:

| 180 bytes of payload | 1 consumer | 3 consumers | 10 consumers |
|---|---|---|---|
| A message per consumer | 869 | 2,562 | 8,018 |
| Journal, read in pages | 777 | 780 | 793 |
| Journal, one entry in ten through the queue | 859 | 1,029 | 1,625 |
| Journal, one entry per page | 1,061 | 1,403 | 2,600 |

With 2,000 bytes and one consumer the journal writes more (5,099 against 3,065), since an entry is written twice. A
`[ConsumeEvent]` consumer pays for both, about 1,650 bytes with one consumer and 3,340 with three (added up, not measured).

**The API.** Mail, a search index with refusals, a read model, a payment webhook, a small job layer and the alarm of a durable
object were written against stubs and compile. The job layer and the alarm needed the untyped API only. Writing them found
two rules:

- A layer that wakes something must not *move* a message that may be running, or the wake-up is lost. It enqueues a new one
  with the same key, which runs after it.
- "At most one waiting" cannot live in the job's record (point 9).

**Not measured:** two hops from publish to a `[ConsumeEvent]` consumer, hours of an open write transaction beside the step
(35 seconds made a step 10 to 16 ms), halving, a restore with the inbox table, and anything
through .NET.

## Migration

Every step is done (2026-12-26).

1. **The queue is cut out of the job store,** and jobs move onto it. Bar: the tests of specs 0068 and 0104 for order, retry,
   crash and limits pass, and the load mode loses no more than a tenth of its rate.
2. **Durable objects and workflows** move to the public API, and the two `InternalsVisibleTo` go. The leased work package goes
   too, once its tests for giving up and bringing forward pass on the queue.
3. **The journal** with its consumers and retention. Bar: the crash test above, through .NET.
4. **Events** move onto it. Bar: an event reaches a `[ConsumeEvent]` consumer within 10 ms of its commit in the median.
5. **Web Push, streams from a journal and actors in order,** each when it is wanted.

## Consequences

Good:

- An application can build what the framework's own packages build, with the same guarantees.
- Delivery, retry and order are explained once, and every consumer is written like every other handler.
- Order per key, replay and consumers added later exist without Kafka. A publisher knows no consumer.
- A position is a number an operator can read, and a restored backup works.
- One package goes, and three others get a guarantee they cannot give today.

Bad:

- Two more public APIs to keep, one of them for layers.
- A job and a queue message look alike in code. The table above has to be the first thing on their pages.
- An event with one consumer that wants its own retries is written about twice as often as today.
- Appends for one key wait for each other until the commit, and transactions that take several keys can deadlock; one runs
  again (ADR-0147). `AppendManyAsync` takes its locks in one order, and one lock for the whole journal above a number of
  keys, because thousands of locks in one transaction exhaust the server's lock table.
- A long write transaction makes the step slower the longer it runs.

## Rejected alternatives

- **The job store stays the queue (ADR-0260).** The smallest design. But its users already reach through it, and an
  application gets less than the framework's own packages.
- **One table with a public queue API over it.** It saves a row that costs almost nothing, and every message then carries the
  columns of jobs.
- **One journal with two kinds of consumer,** as Pub/Sub, Pulsar and NATS have. The strongest rival, and cheaper with three
  consumers. As the base of everything it loses: delays, priorities, limits and competing workers make the exception the
  normal case, and its state per message is then the queue's table again. For events, point 20 takes its good part.
- **A message per consumer at the publish (ADR-0232).** Cheaper with one consumer. But the publisher has to know the
  consumers, and there is no past and no order.
- **A snapshot as the position.** The first draft of this record. See Evidence.
- **A number before the commit and a detector for gaps,** as Marten: years of fixes for lost events and stalls in turn.
- **A lock per journal,** as Message DB: every writer waits for every other one until it commits.
- **`IReceiver`, `IReader` and a `Receipt`,** also from the first draft. In .NET a reader and a receiver are objects one
  pulls from, a `Receipt` repeats `Result`, and one receipt cannot say which message of a batch failed.
- **`IHandler<Message<T>>`,** beside `IHandler<T>` or as the only form. Beside it, one consumer can be written in two ways.
  Alone, every handler and every test pays with a wrapper for an id few of them need. What it does better: the need shows in
  the method and not in the constructor, and a test needs no fake context.
- **Event sourcing.** Aggregates, expected versions and projections are a programming model. A journal can carry one; it does
  not ask for it.

## Terms

**Message**, **dead message**, **journal**, **entry** and **position** are in `GLOSSARY.md`. **Queue** widens from the name a
job waits under to the primitive, and **consumer** from events to both primitives, when each is built. *Slice* and *step*
stay internal. "Stream" is avoided: the glossary has *ordered stream* and *migration stream*.

## What the first slice answered

One queue, a batch handler and a small job layer were built through .NET on 2026-12-25, before the rest.

- **Attempts, when a batch kills its process.** The claim counts the attempt. A message whose worker died runs in a call of
  its own, after the second death one at a time per node, and after the third it is dead whatever attempts are left. In two
  runs of 5,000 messages with 3 deadly ones, nine processes died; no message was lost or handled twice. The price is that
  kills from outside count too: with a node killed every 1.5 seconds, 25 of 20,000 healthy messages were declared dead.
- **`Batch<T>` in the pipeline and the generators.** The pipeline takes it as it is. The generator needs one rule: a request
  that is a queue's message, or a batch of one, gets a transaction.
- **A layer on the public API.** A job layer that runs generated `[Job]` handlers needs no internals. It has to put its
  command into the message: reading it from the record cost 13 % at one node.

A job as message and record ran at 90 % of the job store's rate on three nodes (3,464 against 3,832 a second) and at the
same rate on one. The slice did less than the job store does, so this is an upper bound. Batches of 64 reached 79,130 a
second on one node.

## What moving the jobs answered

The job store was moved onto the queue's public API on 2026-12-26, and its own claim, lease, order and limits went.

- **The bar.** The old and the new store ran in turn on one laptop, two rounds of 10,000 jobs without work, `fsync` on:

  | Jobs a second | Before, 1 node | After | Before, 3 nodes | After |
  |---|---|---|---|---|
  | In a transaction | 2,825 and 2,983 | 2,948 and 2,889 | 4,193 and 4,392 | 4,097 and 4,091 |
  | `[NoTransaction]` | 3,264 and 3,546 | 3,351 and 3,403 | 5,025 and 5,158 | 4,707 and 4,619 |
  | Deliveries of events | 2,941 and 2,916 | 3,001 and 2,931 | 4,413 and 4,414 | 3,974 and 4,093 |
  | In order per key | 2,528 and 2,423 | 2,687 and 2,807 | 3,771 and 3,730 | 3,684 and 3,819 |

- **What it costs.** An enqueue outside a transaction fell from about 9,000 a second to about 5,000: it writes a message
  and a record, in a transaction of their own. Inside the caller's transaction it is one more statement.
- **What a node does for the others has a loop of its own.** Taking over the messages of a dead worker may wait for a
  command that holds one of them. In the loop that renews the lease, that wait cost the healthy node its own lease.
- **A claim whose answer is lost** leaves messages with a node that does not know them. Each node compares what the table
  says it runs with what it runs, and gives the difference back without counting a loss.
- **SQLite cannot renew a lease while a handler's transaction holds the file.** So a worker does not stop its runs by the
  clock there; it asks the store whether it was taken over, and a takeover looks twice before it believes that a node is
  gone. That was not enough for handlers that write one after the other: SQLite's writers wait for the file in no order, so
  a renewal waited 15 seconds beside transactions of 150 milliseconds, live nodes took each other's messages and their own,
  and a message lost three times that way was dead though no process had died. So on SQLite whatever a worker of the queue
  writes, a claim or an end, renews its lease in the same transaction. That helps only a node that gets to write: the one
  that just committed has the file again before the others, which sleep for 150 milliseconds between two tries, ask for it.
  Beside two nodes with 130 such jobs, a lease was over for up to 6 seconds of a lease of two. So a node starts nothing while
  another worker misses its renewals, until that one renewed or had the file to itself for a second, and takes nothing from
  one that had no such turn. Rejected: a longer lease, which moves the limit and lets the messages of a dead process wait; a
  renewal that asks more often, as next to no time lies between the two transactions; and a pause after every handler, which
  costs throughput all the time and gives the file to anyone. PostgreSQL's renewal waits for nobody.
- **On PostgreSQL a worker stops its runs at nine tenths of its lease** (2026-12-28). It did at the end of the lease, which is
  when another node may take them over. Of ten measured runs five were asked to stop up to 0.8 ms after that, and more than
  2 ms in a busy CI run. Four renewals can still fail before a run is stopped. A takeover that waits longer instead was
  rejected: every lost message would run again later, not only those of a node that cannot reach the database.
- **A former name ends at the next chance.** A message stored under one takes the present name when it is enqueued into or
  waits again, so at most one waits per key without a second index.
- **A postponed start is no attempt,** in what a handler reads as well. The number of postponements says how often.

## What building the journal answered

The journal was built on 2026-12-26 ([spec 0113](../../specs/0113-journals.md)).

- **Sixteen slices.** An idle node asks one statement a poll for all consumers, so slices cost no statements. Ten idle nodes
  with three consumers asked ten looks a second of 0.09 ms each, and had 4 to 6 of the 48 slices each. An entry stores one of
  64 buckets, so the number of slices can change without touching entries.
- **Crashes.** Two processes appended and consumed, with rollbacks and savepoints, and one was killed every three seconds.
  After 19 kills, 20,016 committed entries were handled once by each of two consumers, in the order of their keys.
- **Latency and rate.** From the commit to the consumer it took 6 ms in the median and 10 ms at the 95th percentile, on a
  laptop with `fsync` on. A consumer that takes entries one by one, each in a transaction of its own, did about 2,000 a
  second.
- **Parts instead of ranges of numbers.** A range partition needs its upper end when it is created, and a quiet journal would
  never fill one. A list partition per *part* needs none: the step begins a new part once the current one is a tenth of
  `KeepDays` old.
- **No transaction around the handler for the position.** The move names the old position, the version and the worker, and
  fails when any of them changed. That gives the rule of point 17 without a row lock for the length of the call.
- **Dead workers starved the living one.** Slices were first divided among all workers whose lease ran. With processes that
  die faster than leases end, the oldest worker on the list was always a dead one, and nobody read the slices that fell to
  it; a crash run stood still after 20 seconds. Now a worker that missed two renewals gets no slice, and a new one waits
  for a fifth of the lease beside an older one, so a node in a crash loop takes no work from the healthy ones.
- **When entry after entry fails, the consumer waits** before each next one, from the third on. It does not stop for good,
  and `AppError.RetryAfter` says how long when the handler knows.
- **SQLite uses the inbox and the step too.** Numbering in the append would have been a second way to do the same thing.
- **On SQLite the nodes of a journal take turns too.** A node whose calls follow each other wrote 58 times in a row, for 13
  seconds beside a lease of two, and the other node lost its slices though it lived. Renewing the lease along with each
  write did not help there, as the other node got to write nothing. The journal shares the turns of the queue's workers.

## What moving the events answered

Integration events moved on 2026-12-26 ([spec 0127](../../specs/0127-integration-events-on-the-journal.md)).

- **Latency and rate.** From the commit of a publish to the start of a `[ConsumeEvent]` consumer it took 5 to 6 ms in the
  median on one node and 7 to 9 ms on three, with 100 events a second. The bar was 10 ms. A job of the same handler took
  6 ms, so the way through both primitives (the reader of the journal writes one message, the queue delivers it) costs an
  event little. One node delivered 2,100 to 2,400 events a second to a transactional consumer. Three runs each, on a laptop
  with `fsync` on that did other work too: the 99th percentile was 10 to 90 ms and says little.
- **The step in between is worth it.** A consumer that read the journal itself would hold back the later events of its slice
  while it waits for a retry. As a message each event has attempts, a role and a place of its own, and a dead one is found
  like any other.
- **What ends a delivery is the message, not the job.** The pipeline asked whether a *job* runs before it let the handler's
  transaction end the delivery. A consumer then ran in a transaction that did not end its message, and a crash after the
  commit ran it again. It asks for the message now, which holds for every layer on the queue.
- **An event nobody consumes is stored too.** The build wrote JSON metadata for consumed events only. It now does so for each
  event a module declares, also in its contract assembly.

## What the actors answered

Actors consume a journal since 2026-12-26 ([spec 0125](../../specs/0125-actors-in-order.md)).

- **Who reads and who handles can be two nodes.** The slices of a consumer are divided among the nodes that run it, and the
  shards of actors by their own rule. An entry for another node therefore goes through the consumer's private queue with
  the role of that node, and the later ones of its key follow it, as behind a failed one (point 17). The journal needed one
  new member for it, `RoleOf` of the consumer's descriptor. Each such entry costs a message.
- **The turn and the position are two commits,** because an actor has a scope of its own. A crash between them runs the turn
  again, as it does for an event.
