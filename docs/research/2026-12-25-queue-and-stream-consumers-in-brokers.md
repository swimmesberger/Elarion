---
type: Research note
title: "Queue and stream consumers in brokers: one log for both, or two primitives"
description: "How NATS JetStream, Pulsar, Kafka, Redis Streams, Google Pub/Sub, Amazon SQS FIFO and Azure Service Bus serve consumers that finish single messages and consumers that keep a position: the state each keeps, order per key under retries, the words that end a message, fan-out, retention, known traps, and what follows for ADR-0268."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T16:25:00Z }
status: draft
---

# Queue and stream consumers in brokers: one log for both, or two primitives

Question: [ADR-0268](../decisions/0268-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md)
proposes two separate primitives on PostgreSQL, a queue and a journal. Does that split hold against systems that serve
both kinds of consumer from one log, and which semantics does a serious design have to settle? RabbitMQ and the
projects inside PostgreSQL are in the note on [streams inside PostgreSQL](2026-12-25-streams-inside-postgresql.md),
Marten in [its own](2026-12-25-marten-event-streams.md); neither is repeated here.

Method: official documentation, design documents, source code and the vendors' own posts, read on 2026-12-25. Each claim
carries the key of its source under [Sources](#sources). A sentence marked "(inferred)" is a conclusion of this note.
Nothing was built, run or measured.

| System | What was read |
|---|---|
| NATS JetStream | documentation, design records and the server's `main`; features named up to 2.14 |
| Apache Pulsar | documentation and `master`; the rules for keys are those of 4.0 and later |
| Apache Kafka | documentation of 4.4.0 (2026-10-22), KIP-848, KIP-932, KIP-1191, KIP-1222 |
| Redis Streams | documentation up to Redis 8.8 |
| Pub/Sub, SQS, SNS, Service Bus | the services' documentation as of the day; they carry no version |

## The short version

- **Every system that serves queue consumers from a log keeps state per message beside the position**. Kafka, Pulsar and
  NATS also limit how far that state may run ahead of the oldest unfinished message.
- **Order per key survives a failure only where the key is held until the message ends** (SQS FIFO, Service Bus, Pub/Sub),
  and all three lose it at the dead letter. Kafka's share groups and Pulsar's `Key_Shared` give it up.
- **The best counterexample to the split is Google Pub/Sub.** One topic there has fan-out, single acknowledgements, order
  per key with a backoff, and replay. So sharing does not have to cost order, as ADR-0268 says of Kafka.
- **The nearest thing to one primitive builds the second one anyway.** The elastic consumer groups of NATS copy the
  stream into a hidden work-queue stream.
- The split of ADR-0268 holds. Five of the six points examined need a change or an addition, most of all the page that
  fails (points 5 and 12) and the reader that never comes back (point 14).

## 1. One primitive or two

| System | How the two meet | State per message | What queue consumption loses |
|---|---|---|---|
| NATS | One stream; the consumer's settings choose. The stream's retention makes it a log or a queue | Pending list, count and deadline per consumer [nats-consumers] [nats-code] | Order, unless one message is in flight at a time [syn-strict] |
| Pulsar | One topic; the type of the subscription chooses | Ranges of single acknowledgements per subscription [pulsar-conf] | `Shared`: order and cumulative ack. `Key_Shared`: order after a negative ack [pulsar-msg] |
| Kafka | One topic; the type of the group chooses | State and delivery count of the records in flight, in an internal topic [kip-932] | Order between batches, seeking, transactions of the consumer [kip-932] |
| Redis | One stream, read with or without a group | Pending entries list: owner, idle time, count [redis-streams] | Order between consumers [redis-streams] |
| Pub/Sub | One topic; every subscription acknowledges single messages, and can seek | Acknowledgement per message and subscription [gcp-replay] | Order, unless a key and a setting ask for it [gcp-order] |
| SQS with SNS | A queue only; an archive beside the FIFO topic replays into it [sns-replay] | Visibility and count per message [sqs-vis] | Replay from the queue itself |
| Service Bus | A queue only; Event Hubs is a separate service with offsets [sb-compare] [eventhubs] | Lock and count per message [sb-settle] | Replay [sb-compare] |

**The window.** A log with single acknowledgements has holes, and the holes have to be stored:

- Kafka lets 2,000 records per partition and share group be in flight by default. At the limit a fetch returns nothing
  more until some end [kip-932] [kafka-broker]. One stuck record therefore holds the window's start (inferred).
- Pulsar persists up to 200,000 ranges. Beyond them the rest is only in memory and is delivered again after a crash. The
  newer bitmap format is bounded by the length of the backlog instead [pulsar-conf].
- NATS stops at `MaxAckPending`, 1,000 by default [nats-consumers].
- SQS FIFO looks for free groups only in the first 120,000 messages, so a long backlog of one group hides the others
  [sqs-backlog].

A table with an index over waiting rows has no such window; ADR-0260 measured claims beside 1,000,000 waiting jobs. The
window is a property of logs, not of queues (inferred).

**Delay** is added beside the log each time:

- Pulsar tracks delayed messages in an index of the broker, for `Shared` and `Key_Shared` only; an exclusive or failover
  subscription gets them at once. A message with a long delay keeps the storage of all later ones, since only the front
  of a topic is deleted [pulsar-msg].
- NATS stores a schedule as a message and publishes a new one when it is due, with a subject of its own per schedule
  [nats-51].
- Kafka's share groups can accept, release, reject or renew; none of the four carries a delay [kip-932] [kip-1222].
- SQS FIFO has a delay per queue but not per message [sqs-timers].

**Priority** per message appears in none of the pages read. What NATS and Pulsar call priority ranks consumers
[nats-42] [pulsar-msg].

**What the maintainers say:**

- **Kafka** built the log because a broker that tracks each message has to store several states for it, while a partition
  with one reader needs one number [kafka-design]. KIP-932 says it does not add a queue but cooperative consumption of
  normal topics. It rejected reusing `KafkaConsumer`, because more than half of its methods make no sense for a share
  group and a switch by configuration would change the semantics of a running application. It also rejected writing the
  state into the user's log and keeps it in a topic of its own [kip-932].
- **Pulsar** presents both as a choice of the subscription on one topic, and says different topics may be set aside for
  real-time and queue use [pulsar-msg] [pulsar-queue].
- **Redis** describes a group as an amount of state about a stream, which has nothing to do with Kafka's implementation
  [redis-streams].
- **Synadia** (NATS) calls order and scale opposed, and builds groups with partitions as a client library [syn-pcg].
- **Microsoft** offers separate services and expects some systems to use both [sb-compare].

Even where the storage is shared, the consumer's API, its state and its rules are separate (inferred). That is the
evidence for the split, and it comes from the side that shares the log.

## 2. Order per key, together with retries

What happens to the later messages of a key:

| | One fails | One is delayed | One is dead-lettered |
|---|---|---|---|
| Kafka, consumer group | The application decides; the reader stops or moves on [confluent-errors] | The same | The same |
| Kafka, share group | They go on [kip-932] | No delay | They go on |
| Pulsar `Key_Shared` | They may overtake; the key stays with one consumer [pulsar-msg] [pip-379] | A retry topic is a new message, so they go on (inferred) | They go on (inferred) |
| NATS, `MaxAckPending` 1 | They wait, as does everything else of the consumer [syn-strict] | They wait: the delayed message stays pending [nats-code] | They go on: at `MaxDeliver` it leaves the pending list [nats-code] |
| Redis group | They go on [redis-streams] | No delay | The application moves it [redis-streams] |
| SQS FIFO | They wait until it is deleted or visible, then it comes first [sqs-fifo] | They wait for the visibility timeout [sqs-vis] | They go on; AWS advises against a dead-letter queue where exact order matters [sqs-dlq] [sqs-backlog] |
| Service Bus session | It is served again next [sb-sessions] | A scheduled message is appended when it is due, a deferred one is set aside: they go on [sb-seq] [sb-defer] | They go on; a message sent back later has lost its place [sb-sessions] |
| Pub/Sub ordering key | It and all later ones are delivered again, even those acknowledged [gcp-order] | They wait during the backoff [gcp-retry] | Order may break; forwarding is best effort [gcp-order] |

The differences that matter:

- **Pulsar promises less than its name suggests.** Since 4.0 the contract is that the messages of a key are unacknowledged
  at only one consumer at a time. PIP-379 excludes order under negative acknowledgements and says a real solution would
  have to block the key in the broker until the failed message ends [pip-379].
- **SQS and Service Bus lock the key, not a partition.** SQS withholds a group while one of its messages is in flight.
  Service Bus gives a receiver a lock on the session, which covers messages that arrive later [sb-sessions].
- **Pub/Sub repeats more than it must** to keep the order simple: a redelivery takes acknowledged messages with it.
- **After a dead letter none keeps the key blocked by itself.** ADR-0260, point 8, does so by default, with
  `ContinueAfterFailure` as the other choice. That is stricter than every broker queue here.

**When consumers join or leave:**

- **SQS FIFO** has no assignment. A consumer cannot ask for a group; it gets whichever is free [sqs-fifo]. So nothing has
  to be rebalanced (inferred).
- **Service Bus** moves a session when its lock is released or expires [sb-sessions].
- **Pub/Sub** keeps a key at one client while messages are outstanding, and may move it when none are [gcp-order].
- **Pulsar** splits a hash range of 65,536 among the consumers. After a change, a hash with unacknowledged messages is
  "draining" and blocked for its new owner until the old one acknowledged them or disconnected [pip-379]. Before 4.0 the
  new consumer waited for *all* earlier messages, so one stuck consumer kept it idle [pip-379].
- **Kafka** gives a partition to its new owner only after the old one gave it up, tracked by an epoch per member. The
  older protocol stopped the whole group at a barrier [kip-848].
- **NATS** waits for messages in flight, then pins another client. Its record warns not to call that exclusive: a client
  can still believe it is pinned [nats-42].

Two families follow (inferred). A lock per key needs no rebalance and lets a key move after each message; it is what the
queue of ADR-0268 does. An assignment of ranges is cheap per message but needs a handover protocol; that is the journal's
slices.

## 3. The words that end a message

| Meaning | NATS | Pulsar | Kafka share | Redis | Pub/Sub | SQS | Service Bus |
|---|---|---|---|---|---|---|---|
| Finished | Ack | acknowledge | ACCEPT | `XACK` | ack | delete | Complete |
| All up to here | AckAll | cumulative | – | – | – | – | – |
| Again, now | Nak | negative ack | RELEASE | `XNACK FAIL` | nack | visibility 0 | Abandon |
| Again, later | Nak with delay | `reconsumeLater` | – | – | policy of the subscription | visibility | – |
| Again, not counted | – | – | – | `XNACK SILENT` | – | – | close the session |
| Never again | Term | – | REJECT | `XNACK FATAL` | – | – | DeadLetter |
| Still working | AckProgress | – | RENEW | `XCLAIM` by itself | extend the deadline | visibility | renew the lock |
| Set aside | – | – | – | – | – | – | Defer |

Sources: [nats-deep] [pulsar-msg] [kip-932] [kip-1222] [redis-streams] [gcp-sub] [gcp-retry] [sqs-vis] [sb-settle]
[sb-sessions] [sb-defer]. Reading `XCLAIM` as a renewal is inferred.

What proved necessary, judged by what was added later (inferred from the dates):

- **Extending the lease.** Kafka shipped share groups without it and added RENEW in 4.2, the release that called them
  ready for production [kip-1222] [kafka-42].
- **Giving a message back at once, and saying whether it counts.** Redis had only the timeout until 8.8. `XNACK` then came
  with three ways to count: undo the delivery for a shutdown, keep it, or set it to the maximum [redis-streams].
- **A dead letter that exists.** Kafka only marked such records as archived until 4.4 [kip-1191] [kafka-44]. NATS still
  leaves it to the application [syn-wq].
- **A count that survives.** Pulsar's count under a negative ack lives in memory, so a restart resets it and the dead
  letter may never come. Only the retry topic stores it [pulsar-msg].
- **An answer per message inside a batch.** Pulsar redelivered whole batches until acknowledgement by index was added
  [pip-54]. Lambda returns a whole SQS batch when one message fails, unless the function names the failed ones; for a
  FIFO queue it should stop at the first failure and name that one and all after it [lambda-batch].

What did not prove necessary: **defer** exists in Service Bus alone. It is meant for workflows, and the application has to
remember the number, or the message is lost from sight [sb-defer]. **Acknowledging all up to here** belongs to a position;
Pulsar forbids it for shared subscriptions [pulsar-msg].

## 4. Fan-out

| System | Declared where | No consumer yet | Consumer added later |
|---|---|---|---|
| NATS | On the server, per stream | Limits: kept. Work queue: kept. Interest: not stored [syn-wq] | Chooses all, last, new, a number or a time [nats-consumers] |
| Pulsar | By the first consumer that connects, or an administrator [pulsar-msg] [pulsar-conf] | Not kept, unless retention is set [pulsar-retention] | Can start at the earliest message that is kept [pulsar-msg] |
| Kafka | By first use of a group's name [kip-932] | Kept | Share group: the end by default, or start or time [kafka-group] |
| Redis | A command creates the group | Kept | Chooses the id to start from [redis-streams] |
| Pub/Sub | On the server | A subscription sees only messages published after it was created | Can seek back if the topic retains messages [gcp-overview] |
| Service Bus | On the topic; each subscription is a virtual queue with its own copy [sb-topics] | No copy is made (inferred) | Starts empty (inferred) |

Two lessons (inferred). A copy per consumer and a shared log are both established for fan-out. And the consumer list is a
durable fact of the server in all of them, while ADR-0232 takes the consumers the *publishing node* knows: during a
rolling deployment, events from an old node have no message for a consumer that only the new build has.

## 5. Retention against a slow or abandoned consumer

- **Kafka** deletes by time or size, 7 days by default, whoever has read. For share groups this can silently remove
  records that were still to be delivered [kafka-broker] [kip-932]. A group without members loses its positions after 7
  days, and then starts again by its reset policy [kafka-broker] [kafka-consumer].
- **Pulsar** keeps what a subscription has not acknowledged, without a limit by default. A quota can hold the producer,
  refuse it, or drop the oldest messages of the slowest subscription. Inactive subscriptions stay for ever by default
  [pulsar-retention] [pulsar-conf].
- **NATS**: with interest retention, a durable consumer that was forgotten keeps messages until it is deleted or a limit
  removes them. The limits still apply to work queues, so unread messages can go [syn-wq] [nats-streams].
- **Pub/Sub** keeps unacknowledged messages 7 days, at most 31, then may drop them. A subscription without activity is
  deleted after 31 days by default [gcp-sub].
- **Redis** trims by length even what is still pending: the list keeps the id and the reader gets a null. Trimming only
  what every group acknowledged came with 8.2 [redis-xreadgroup] [redis-streams].
- **Service Bus** refuses new messages when the entity is full [sb-errors].

Each system had to choose who suffers: the reader (loss), the publisher (refusal) or the disk. Those that chose the disk
offer a limit as well (inferred).

## 6. Regrets and traps

1. **Order during a change of consumers is where the bugs are.** Pulsar replaced its rule twice for 4.0: PIP-282 repaired
   races in it, and PIP-379 replaced that before the release, calling the old contract hard to understand and not always
   kept [pip-282] [pip-379]. Reports about stuck `Key_Shared` consumers run from 2020 to 2025 [pulsar-issues].
2. **The number of partitions is a lasting choice.** Kafka maps a key anew when partitions are added, which can break its
   order, and cannot remove any [kafka-ops]. Users over-partition to have enough consumers, which KIP-932 names as its
   motive. The groups of NATS have a number frozen at creation [syn-pcg].
3. **A late acknowledgement counts.** NATS accepts an ack from the first consumer after the message went to a second one
   [nats-consumers]. There is no fence.
4. **Retention that doubles as a queue breaks copying.** Mirroring a work-queue or interest stream could lose messages,
   since sending them removed them; it took a new kind of consumer and acknowledgement in 2.14 [nats-60].
5. **A dead letter without its content.** Kafka's record leaves the content out by default, and cannot have it once the
   log dropped the original [kip-1191].
6. **An open transaction stops readers.** A share group that reads committed data cannot pass one [kip-932].
7. **Deduplication by a window** covers the producer's retry only: 2 minutes in NATS, 5 in SQS, 10 in Service Bus, all by
   default or fixed [nats-deep] [sqs-once] [sb-dup]. ADR-0268 needs none inside the database, because a send commits with
   its data (inferred).
8. **Exactly once ends at the log.** Kafka's loop of consume, process and produce puts the position and the output into
   one transaction, but only for data in Kafka; other targets need cooperation [kafka-design]. Points 3 and 4 of
   ADR-0268 have that cooperation by design, since effect and position share a database (inferred).

## 7. Verdict on ADR-0268

### Point 1, two primitives: keep

The strongest argument for **one journal with two kinds of consumer on PostgreSQL** runs like this (inferred):

> An event is written once, however many consumers it has, so publishing costs the same with one or with twenty. Each
> consumer keeps a position, and a row only for the exceptions: a message that failed or waits. The normal case then
> writes no row per message and leaves no dead rows; old data goes by dropping a partition. Every consumer can be added
> later, start in the past and read again. There is one API to publish, one place for retention, one operator's view.
> Pub/Sub shows that even order per key with a backoff fits in, and Kafka had to add its queue later.

It is a good argument for events and does not win as the base for everything (inferred):

- **Exceptions are not rare in a queue.** Delay, priority, limits, a role and competing workers all start messages out of
  order. Each is then a row per consumer and message with a due time and a lease: the queue's table, now with a reference
  into another one.
- **The gain of a log is mostly not available.** Kafka's comes from sequential files, from sending pages without a copy,
  and from avoiding B-trees [kafka-design]. In PostgreSQL both are a table with an index. What remains is fewer dead rows
  and one payload. ADR-0260 measured the latter: at 180 bytes and three consumers, 3,237 bytes of write-ahead log against
  3,297 on a lean table.
- **It couples lifetimes.** One message due in a month keeps its partition, as in Pulsar.
- **It taxes plain work.** A job that nobody will read again would still be an entry with a position and a retention.
- **The systems that did it still have two of everything above the storage,** and Synadia builds the ordered, elastic case
  by copying the stream into a work queue. Pub/Sub has one topic, but it advises against its backoff as a way to delay
  messages on purpose, repeats acknowledged ones and forwards dead letters by best effort [gcp-retry] [gcp-order].

The reason ADR-0268 gives has to be corrected, though. That a queue on a log gives up order is true of Kafka's share
groups and not of the idea. The better reasons are the ones above: a second table with the queue's columns anyway,
coupled lifetimes, and little to gain in PostgreSQL.

What would change the verdict: large payloads, ten or more consumers per event, or replay as the normal need of every
consumer. ADR-0268 has no measurement of a position with exceptions against a queue. One run would settle how
much the argument is worth.

### Point 5, four receipts: change

`Done`, `RetryAfter`, `Failed` and `Dead` cover what proved necessary; `Defer` should stay out. Add:

1. **Say what counts.** `RetryAfter` should use up no attempt and have a limit in all, as
   [ADR-0252](../decisions/0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md) decided for jobs. A shutdown
   should give the message back uncounted, as Redis added.
2. **One receipt for a batch is not enough.** `IBatchReceiver` returns one answer for many messages, so one bad message
   fails all, again and again, until all are dead. Because the batch is one transaction, the simple rule is: a batch that
   fails is rolled back and run again one by one, and only then do attempts count.
3. **Say that the lease is renewed by the runtime** and is no answer of the receiver.
4. **Repeat what a dead message does to its key**, blocked by default. No broker read does this, so nobody will expect it.

### Point 11, a fixed number of slices: change

Keep the lease and the update that names the old position. It is stronger than any handover above, since a reader that lost
its lease rolls back its effect too. But do not fix the number in the journal. Kafka and NATS must, because the partition is
part of where an entry is stored. Here the entries of all slices are in one table, so a slice is only a condition of the
read (inferred). Store a small hash of the key with the entry, as Pulsar's 65,536 hashes, and let a slice be a range of it
that belongs to the *reader*. A slice can then be split, both halves starting with its position. Joining two needs equal
positions and can be left out. Open question 1 becomes a default that can be corrected. Not tried.

### Point 12, a failure holds up its key: keep the idea, change the details

It is the pattern Confluent describes for keeping the order of redirected events, where the application tracks which keys
are in retry and sends their later events the same way [confluent-errors]. Doing it in the transaction that moves the
position removes that pattern's second topic and its local store (inferred). Open details:

1. **Which entry failed?** `ReadAsync` gets a page and returns nothing, so an exception does not say. Run the page again
   entry by entry, or let the reader name the entry.
2. **Copy the entry into the message.** A reference would keep the partition or, as in Redis and Kafka, end in nothing.
3. **A dead entry blocks its key,** so all later entries of a busy key pile up in the queue, past the journal's retention.
   Show the count, and offer the choice to go on after a failure.
4. **Resetting or removing a reader** must delete its parked messages in the same transaction. Kafka drops the state of the
   records in flight when a share group is reset [kip-932].
5. **"Most of a page" is a weak test:** a page can have one entry. Microsoft's advice is to stop receiving when a shared
   dependency such as the database is gone, not to set single messages aside [sb-defer]. Stopping after several different
   keys failed in a row, whatever the page, is closer to that.

### Point 14, retention: change

Keep "nothing is dropped unread in silence"; Kafka and Redis show the other way. But a warning alone is Pulsar's default
without its quota. The journal lies in the application's own database, so an abandoned reader fills the disk of everything
else (inferred). Add:

- **A second limit for unread entries**, by age or size. When it is reached, the partition goes and the reader stops in a
  state of its own that names the range it lost. It goes on only after an operator's decision. That is loud, not silent.
- **A reader no running build declares** is reported and holds nothing beyond that limit.
- **"Beginning" means the oldest entry kept**, and the page must say so.

### Point 15, events through the queue: keep, with an addition

A copy per consumer is how Service Bus works, and SNS adds an archive beside it, which is the shape of an event with a
journal. At small payloads the copy costs nothing worth saving, by ADR-0260's own numbers. Add **the bridge**: a reader that
sends each entry to a queue. It gives a queue consumer the past and its own retries at once, and it is what the elastic
groups of NATS do. It needs no new primitive, only a documented form with a stated start, so that a consumer moves over
without a gap or a repeat. Kafka added a tool in 4.4 to start a share group from a consumer group's positions [kafka-44].
Also state what a rolling deployment means for a new consumer (section 4).

## Could not verify

- Whether the bridge, the split of a slice and the re-run of a batch behave as described on PostgreSQL. None was tried.
- What a queue on a journal with rows for exceptions costs on PostgreSQL. No measurement was found or made.
- How SQS, Pub/Sub and Service Bus store their state. They are closed; only the documented behaviour was read.
- That Pub/Sub, Service Bus or SQS have no priority per message. The pages read do not mention one, which is no proof.
- Whether a proposal for order per key in share groups exists. KIP-932 names it as future work; a search found none.
- Pulsar's page on messaging still says that a new `Key_Shared` consumer gets nothing until all earlier messages are
  acknowledged, next to the section on 4.0 that says otherwise. The section and PIP-379 were followed.
- What Service Bus does with a message that matches no subscription, and what a new subscription sees, was not found stated
  in the pages read.
- The reasons in section 3 for later additions are read from dates and proposals, not from a maintainer's retrospective.

## Sources

Read on 2026-12-25. Repositories at these commits: `nats-io/nats.docs` `f115bec`, `nats-io/nats-architecture-and-design`
`72f1d6b`, `nats-io/nats-server` `1644187`, `apache/pulsar-site` `93ee4ff`, `apache/pulsar` `0ca0a9a`, `redis/docs`
`4233ea4`, `MicrosoftDocs/azure-docs` `2b343c0`.

- [nats-consumers] <https://github.com/nats-io/nats.docs/blob/f115becf6563e3bbe16bb94cbf87bfceb84199c1/nats-concepts/jetstream/consumers.md>
- [nats-streams] <https://github.com/nats-io/nats.docs/blob/f115becf6563e3bbe16bb94cbf87bfceb84199c1/nats-concepts/jetstream/streams.md>
- [nats-deep] <https://github.com/nats-io/nats.docs/blob/f115becf6563e3bbe16bb94cbf87bfceb84199c1/using-nats/jetstream/model_deep_dive.md>
- [nats-code] `getNextMsg` and `processNak` in <https://github.com/nats-io/nats-server/blob/164418744058e704ded16bd015c6804e6c06b5c0/server/consumer.go>
- [nats-42] <https://github.com/nats-io/nats-architecture-and-design/blob/72f1d6b71b35b9cb37d5d0e6b9d120a5e2bd4aab/adr/ADR-42.md>
- [nats-51] <https://github.com/nats-io/nats-architecture-and-design/blob/72f1d6b71b35b9cb37d5d0e6b9d120a5e2bd4aab/adr/ADR-51.md>
- [nats-60] <https://github.com/nats-io/nats-architecture-and-design/blob/72f1d6b71b35b9cb37d5d0e6b9d120a5e2bd4aab/adr/ADR-60.md>
- [syn-pcg] <https://www.synadia.com/blog/partitioned-consumer-groups> (2026-07-15)
- [syn-strict] <https://www.synadia.com/blog/process-jetstream-messages-strict-order> (2026-05-20)
- [syn-wq] <https://www.synadia.com/blog/jetstream-workqueue-no-consumer-fallback>
- [pulsar-msg] <https://github.com/apache/pulsar-site/blob/93ee4ffb8ad904d75c09a448f4ca2a3cdee4e464/docs/concepts-messaging.md>
- [pulsar-retention] <https://github.com/apache/pulsar-site/blob/93ee4ffb8ad904d75c09a448f4ca2a3cdee4e464/docs/cookbooks-retention-expiry.md>
- [pulsar-queue] <https://github.com/apache/pulsar-site/blob/93ee4ffb8ad904d75c09a448f4ca2a3cdee4e464/docs/cookbooks-message-queue.md>
- [pulsar-conf] <https://github.com/apache/pulsar/blob/0ca0a9a512e8c6e5be12c9cbc53f081e6cd2216a/conf/broker.conf>
- [pip-54] <https://github.com/apache/pulsar/wiki/PIP-54:-Support-acknowledgment-at-batch-index-level>
- [pip-282] <https://github.com/apache/pulsar/blob/0ca0a9a512e8c6e5be12c9cbc53f081e6cd2216a/pip/pip-282.md>
- [pip-379] <https://github.com/apache/pulsar/blob/0ca0a9a512e8c6e5be12c9cbc53f081e6cd2216a/pip/pip-379.md>
- [pulsar-issues] <https://github.com/apache/pulsar/issues/8115>, <https://github.com/apache/pulsar/issues/10167>, <https://github.com/apache/pulsar/issues/21199>, <https://github.com/apache/pulsar/issues/23999>
- [kafka-design] <https://kafka.apache.org/44/design/design/>
- [kafka-ops] <https://kafka.apache.org/44/operations/basic-kafka-operations/>
- [kafka-broker] <https://kafka.apache.org/44/configuration/broker-configs/>
- [kafka-consumer] <https://kafka.apache.org/44/configuration/consumer-configs/>
- [kafka-group] <https://kafka.apache.org/44/configuration/group-configs/>
- [kafka-42] <https://kafka.apache.org/blog/2026/02/17/apache-kafka-4.2.0-release-announcement/>
- [kafka-44] <https://kafka.apache.org/blog/2026/10/22/apache-kafka-4.4.0-release-announcement/>
- [kip-848] <https://cwiki.apache.org/confluence/display/KAFKA/KIP-848%3A+The+Next+Generation+of+the+Consumer+Rebalance+Protocol>
- [kip-932] <https://cwiki.apache.org/confluence/display/KAFKA/KIP-932%3A+Queues+for+Kafka>
- [kip-1191] <https://cwiki.apache.org/confluence/display/KAFKA/KIP-1191%3A+Dead-letter+queues+for+share+groups>
- [kip-1222] <https://cwiki.apache.org/confluence/spaces/KAFKA/pages/388893095/KIP-1222+Acquisition+lock+timeout+renewal+in+share+consumer+explicit+mode>
- [confluent-errors] <https://www.confluent.io/blog/error-handling-patterns-in-kafka/> (by a user of Kafka, on the vendor's blog; not a maintainer's text)
- [redis-streams] <https://github.com/redis/docs/blob/4233ea4cfc4b81081243da27aac04a8ac6070e7b/content/develop/data-types/streams/_index.md>
- [redis-xreadgroup] <https://github.com/redis/docs/blob/4233ea4cfc4b81081243da27aac04a8ac6070e7b/content/commands/xreadgroup.md>
- [gcp-order] <https://docs.cloud.google.com/pubsub/docs/ordering>
- [gcp-sub] <https://docs.cloud.google.com/pubsub/docs/subscription-properties>
- [gcp-overview] <https://docs.cloud.google.com/pubsub/docs/subscription-overview>
- [gcp-replay] <https://docs.cloud.google.com/pubsub/docs/replay-overview>
- [gcp-retry] <https://docs.cloud.google.com/pubsub/docs/subscription-retry-policy>
- [sqs-fifo] <https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/FIFO-queues-understanding-logic.html>
- [sqs-backlog] <https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/avoid-backlog-with-the-same-message-group-id.html>
- [sqs-dlq] <https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-dead-letter-queues.html>
- [sqs-vis] <https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-visibility-timeout.html>
- [sqs-timers] <https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-message-timers.html>
- [sqs-once] <https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/FIFO-queues-exactly-once-processing.html>
- [sns-replay] <https://docs.aws.amazon.com/sns/latest/dg/fifo-message-archiving-replay.html>
- [lambda-batch] <https://docs.aws.amazon.com/lambda/latest/dg/services-sqs-errorhandling.html>
- [sb-sessions] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/message-sessions.md>
- [sb-defer] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/message-deferral.md>
- [sb-seq] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/message-sequencing.md>
- [sb-dup] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/duplicate-detection.md>
- [sb-settle] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/message-transfers-locks-settlement.md>
- [sb-topics] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/service-bus-queues-topics-subscriptions.md>
- [sb-errors] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/service-bus-messaging-exceptions-latest.md>
- [sb-compare] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/service-bus-messaging/compare-messaging-services.md>
- [eventhubs] <https://github.com/MicrosoftDocs/azure-docs/blob/2b343c0d3a7f0d91e6e4794313f8c995ea1a18b2/articles/event-hubs/event-hubs-features.md>
