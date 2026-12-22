---
type: Research note
title: "Wolverine: durable messages, sagas and actors on PostgreSQL"
description: "How Wolverine 7.1 runs durable jobs and multi-step work on PostgreSQL: the inbox, outbox and queue tables, node ownership, sagas instead of replayed workflows, compensation, changing running sagas, operations, the test clock and AOT, and what Elarion can take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Wolverine: durable messages, sagas and actors on PostgreSQL

Scope: what Wolverine offers for durable one-off jobs and durable multi-step work, with PostgreSQL as the only
infrastructure. It is input for the design of a durable job queue and durable workflows in Elarion and decides
nothing. The notes on [MassTransit](2026-12-16-masstransit-durable-work.md) and
[NServiceBus](2026-12-16-nservicebus-durable-work.md) use the same sections, so the three can be compared.

Method: primary sources only, all read on 2026-12-16: the documentation and the source in the project's repository,
its releases, and the vendor's support page. Each claim carries the key of its source; the keys resolve under
Sources. "(inferred)" marks a conclusion of this note, not a statement of a source. "Could not verify" lists what was
looked for and not confirmed.

Versions read: the `main` branch at commit `cc5cef27` of 2026-12-15, one day after release 7.1.1. The documentation
on `main` also describes 7.2, which is not released; such statements are marked. A version in parentheses is the one
the documentation gives for a feature.

## 1. What it is

A mediator, message bus and background-work library for .NET from JasperFx, with brokers, local queues or database
tables as transport.

- **Version**: 7.1.1 of 2026-12-14, for `net10.0` and `net11.0`. Version 7.0.0 is five days old (2026-12-11), and
  100 releases appeared between 6 August and 14 December 2026 [releases]. Much of what this note describes is
  new in 7.0 and has little production history (inferred).
- **Licence**: MIT [license].
- **Support**: v7 is current, v6 gets severe fixes for six months after 7.0, v5 and older are out of support
  [support-policy]. Paid support costs USD 3,000, 6,000 or 15,000 a year [support-plans].
- **CritterWatch**, the management console, is a separate product: reading is free, actions such as replaying dead
  letters need a commercial licence [critterwatch].

## 2. Programming model

A handler is a method found by convention, static or on an instance; what it returns is sent as further messages
[handlers]. A job is a message on a durable local queue:

```csharp
public record ConvertVideo(Guid VideoId);

public static class ConvertVideoHandler
{
    public static async Task<VideoConverted> Handle(ConvertVideo job, IConverter converter, CancellationToken ct)
    {
        await converter.RunAsync(job.VideoId, ct);
        return new VideoConverted(job.VideoId);   // becomes the next message
    }
}
```

A saga is a class with state and one handler method per message [sagas]:

```csharp
public record OrderTimeout(string Id) : TimeoutMessage(1.Minutes());

public class Order : Saga
{
    public string? Id { get; set; }

    public static (Order, OrderTimeout) Start(StartOrder order) =>
        (new Order { Id = order.OrderId }, new OrderTimeout(order.OrderId));

    public void Handle(CompleteOrder complete) => MarkCompleted();
    public void Handle(OrderTimeout timeout) => MarkCompleted();
    public static void NotFound(CompleteOrder complete) { }
}
```

**There is deliberately no workflow engine with replay.** One page explains this to users of Temporal and Durable
Functions, translates the vocabulary and links their samples rebuilt as sagas. It also names the cost: sequential
orchestration and fan-in are easier to read as workflow code [for-workflow-users].

## 3. Storage and delivery

Two parts, usable separately [postgresql]:

| Part | Tables | Mechanism |
|---|---|---|
| Message store | incoming and outgoing envelopes, dead letters, nodes, node assignments, de-duplication, recurring messages, saga tables [src-schema] | a node owns an envelope through `owner_id`; 0 means nobody [src-incoming] |
| Queue transport | `wolverine_queue_{name}` and `wolverine_queue_{name}_scheduled` per queue [postgresql] | `DELETE ... LIMIT n FOR UPDATE SKIP LOCKED`, inserted into the inbox in the same statement [src-listener] |

- **Claim by node, not by lease.** Received messages belong to the node that took them, without an expiry per
  message. Every node records a health check every 10 seconds; a node that is silent for a minute is ejected and its
  envelopes are released [leadership] [src-durability]. A hung handler on a healthy node is not recovered by this
  (inferred); the handler timeout covers it (section 5).
- **One leader per cluster** assigns recurring schedules and other agents. It is elected with a session-level
  advisory lock, which does not work through PgBouncer in transaction mode [leadership] [postgresql].
- **Polling delivers.** The scheduled-message poll runs every 5 seconds by default [src-durability]; each queue has
  its own interval. `LISTEN`/`NOTIFY` is optional since 6.50 and off by default: idle latency falls from about
  650 ms to under 3 ms, for one permanent connection per database and process and about 8.6 % less send throughput.
  A notification only wakes the poller [postgresql].
- **Transactional enqueue**: with Marten, EF Core and the other integrated stores, the handler's data, the saga
  state and the outgoing messages commit in one transaction. Endpoints must be marked durable, for example with
  `UseDurableLocalQueues`; a queue in buffered mode can lose messages [durability] [postgresql].
- Two lessons from its issues are in the code and documentation. Inbox partitioning is off by default again,
  because it slowed a durable queue from a median of 1 ms to 1.4 s [postgresql]. The 7.0 ordering column is added
  only to new tables, because adding it rewrites an existing table under an exclusive lock [src-queue-table].
- Tables are created at startup, or by the `resources setup` and `db-apply` commands [managing].

## 4. Retries, delays, priorities, concurrency, ordering, de-duplication

- **Retries** are rules per exception type: retry now, retry with cooldown in memory, requeue, schedule a retry
  (durable), discard, move to dead letters, pause the listener; with jitter and circuit breaker. An exception marked
  terminal (`[TerminalFailure]`, 7.0) skips all retries [errors].
- **Delays**: any message can be scheduled. Since 7.0 scheduled messages can be cancelled or moved by id, group,
  type, time window or saga id. The call reports how many were cancelled, were too late or cannot be cancelled, and
  refuses to run without a filter [cancellation].
- **Priority**: none per message in the PostgreSQL queue (its tables have no such column [src-queue-table]); the
  documentation uses separate local queues [local].
- **Concurrency**: parallelism per queue; rate limits across nodes need a shared store, and the page shows only SQL
  Server [rate-limiting].
- **Order per key**: messages with the same group id run one after another. Across the cluster this needs several
  sharded queues, each read by one node at a time. Inline retries hold back the group; scheduled retries and dead
  letters let later messages pass [partitioning].
- **De-duplication**: by envelope id for five minutes after handling, and by a logical `DeduplicationId` (6.31) with
  a window of 24 hours. The claim on that id is written in the handler's transaction, so a failed handler does not
  block its own retry [idempotency].

## 5. Long-running jobs

- A handler is cancelled after 60 seconds unless `[MessageTimeout]` or the global setting says otherwise [timeout].
- Long work belongs in an **actor** (7.0): a saga that lives on one node at a time with its own mailbox [actors].
  There are two shapes:
  1. one chunk per message, with the cursor saved in the same transaction and the next chunk sent to itself;
  2. one long step outside the mailbox, with progress reports, skip, fail, an expected progress interval, and cancel
     and progress queries from any node.
- A step interrupted by a restart runs again on the next owner, without counting as an attempt (7.1). The actor's
  state rolls back then, so a checkpoint has to be stored elsewhere [actors].
- **Recurring** (6.34): cron schedules are declared in code. One node schedules the next occurrence ahead, with the
  de-duplication id `{name}:{occurrence}`, so two nodes cannot produce it twice. `SkipWhileRunning` prevents
  overlap. Missed occurrences are skipped and never made up. Schedules can be paused, resumed and triggered
  [recurring].

## 6. Multi-step work

- **State**: JSON in a table per saga class, or a document or entity of the integrated store. The lightweight tables
  always use optimistic concurrency [sagas].
- **Timeouts** are scheduled messages to the saga. One that arrives after the saga ended is dropped silently; any
  other message without a saga throws, unless the saga has `NotFound` or opts out. `[ReplacesEarlierTimeouts]` keeps
  only the latest [sagas].
- **External events** are messages that carry the saga id [sagas].
- **Conflicts**: retries alone are not enough for fan-in. In the project's own test with 25 parallel replies, 8 and
  then 9 of them used up their retries and the saga never finished. The advice is to run the messages of one saga one
  at a time: partition by saga id, or use an actor. The state should keep a set of open items, so that a duplicate
  reply is harmless [fan-in].
- **Failure of a step**: a saga can handle `Fault<T>` or declare `Compensate(failedMessage, exception)` (7.0).
  `CompensatingSaga` adds a status, a log and an undo stack: each step pushes its undo message, and the author calls
  for them. Nothing is undone automatically, and the failed message still becomes a dead letter, tagged with the
  result of the compensation [compensation] [sagas].
- `[RetainWhenCompleted]` keeps finished sagas, `[RecordSagaHistory]` records their steps [sagas].

## 7. Deploying a changed version while instances are in flight

Wolverine has a page for this, and its argument is the strongest one for sagas as data: without replay, a new version
only has to read the old data [changing-sagas].

| Safe | Needs care |
|---|---|
| changed handler logic | renamed or removed message types: stored messages carry the .NET full name |
| new handlers and timeouts | renamed state properties |
| added or removed state properties | a changed saga id type or a renamed saga class, which is also the table name |
| added message properties | a changed wait: instances that wait for something nobody sends any more |

The remedies are a stable message name (`[MessageIdentity]`), an alias for the old name and an explicit table name
[changing-sagas]. Since 7.0 a startup check can warn about stored messages whose type no handler knows; it is off by
default [managing].

## 8. Operating it

- **Dead letters** are rows with the exception. They are replayed by a flag, a command or a REST API, and can be
  grouped by a hash of exception type and first application stack frame (6.54). They expire after 10 days by default
  since 7.0 [dead-letters]. Silent deletion of failed work by default is a surprise (inferred).
- **Telemetry**: OpenTelemetry traces and metrics, including the number of open sagas [logging].
- **Console**: CritterWatch, see section 1.

## 9. Testing

- A tracked session sends a message and waits until all follow-up work is done; the result lists what was sent and
  handled [testing].
- `PlayScheduledMessagesAsync(advanceBy: 1.Hours())` (7.0) moves a virtual clock and runs what became due. The
  scheduler, the durable poller and recurring schedules read the registered `TimeProvider` [testing].
- A saga is a plain class and can be tested without a host [testing].

## 10. NativeAOT, trimming and source generation

- Handler adapters are C# code generated **at run time with Roslyn** in development. For production,
  `codegen write` writes them into the project and `TypeLoadMode.Static` loads them [codegen].
- Since 7.0, static mode is the default in production and a missing type stops the start. Nothing detects generated
  code that is stale [codegen].
- NativeAOT is supported on this path, and CI publishes and runs native binaries, one with a saga on SQLite. A
  publish still prints trim warnings, about 280 from dependencies in the Marten case. JSON needs a
  `JsonSerializerContext` [aot]. A startup check for missing JSON metadata is documented for 7.2, unreleased [aot].
- Handlers are not produced by a Roslyn source generator [codegen].

## 11. What Elarion should take, what it should not, and why

All of this section is inferred.

Take:

- **Workflows as data plus messages, without replay**, as the first step. It keeps deterministic-code rules out of
  handlers and reduces versioning to reading old JSON. Say openly, as Wolverine does, where it reads worse.
- **Stable names for jobs and messages, required at build time.** Wolverine has to repair renames afterwards with
  aliases; a generator can demand a name and reject duplicates. The check for stored types that no handler knows
  should be on by default.
- **Serial execution per workflow instance as the default.** Their fan-in result shows that optimistic concurrency
  with retries loses messages under normal load.
- **De-duplication ids claimed in the handler's transaction**, and deterministic ids for recurring occurrences.
- **Terminal failures, failure groups, and cancellation that reports "too late"** instead of a boolean.
- **The undo stack** as explicit compensation that the author triggers.
- **A test clock that drives the scheduler and the poller**, not only the handler.

Do not take:

- **Ownership by node with a health check.** A lease per job needs no node table, no leader and no session-level
  lock, recovers a hung job and works behind a transaction-mode pooler.
- **Deleting from the queue and inserting into an inbox.** With jobs in the application's own database one table is
  enough.
- **Durability that must be switched on per endpoint.** In Elarion an enqueued job should always be durable; the
  in-memory scheduler already covers the rest.
- **Run-time code generation** with a static mode that can go stale.
- **Expiry of failed work by default**, and a 60-second timeout that long jobs meet only in production.
- **Actors as the only answer to long jobs.** Progress, checkpoint and cancel can belong to a plain job.

## Could not verify

- An outbox for a plain ADO.NET transaction without EF Core, Marten or another integrated store. The documentation
  read describes none.
- Priority per message for the PostgreSQL transport; no page mentions it.
- A PostgreSQL store for distributed rate limits; the page shows SQL Server only.
- The prices of CritterWatch on its own licence page, which was not read.
- Production experience with the 7.0 features (actors, compensation, the test clock): they are days old.

## Sources

[releases]: https://github.com/JasperFx/wolverine/releases
[license]: https://github.com/JasperFx/wolverine/blob/main/LICENSE
[support-policy]: https://github.com/JasperFx/wolverine/blob/main/docs/introduction/support-policy.md
[support-plans]: https://jasperfx.net/support-plans/
[critterwatch]: https://critterwatch.jasperfx.net/
[handlers]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/handlers/index.md
[sagas]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/sagas.md
[for-workflow-users]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/sagas-for-workflow-users.md
[changing-sagas]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/changing-running-sagas.md
[compensation]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/saga-compensation.md
[fan-in]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/saga-fan-in.md
[actors]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/actors.md
[durability]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/index.md
[postgresql]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/postgresql.md
[leadership]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/leadership-and-troubleshooting.md
[managing]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/managing.md
[idempotency]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/idempotency.md
[dead-letters]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/durability/dead-letter-storage.md
[errors]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/handlers/error-handling.md
[timeout]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/handlers/timeout.md
[rate-limiting]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/handlers/rate-limiting.md
[cancellation]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/messaging/scheduled-cancellation.md
[partitioning]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/messaging/partitioning.md
[recurring]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/messaging/recurring.md
[local]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/messaging/transports/local.md
[logging]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/logging.md
[testing]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/testing.md
[codegen]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/codegen.md
[aot]: https://github.com/JasperFx/wolverine/blob/main/docs/guide/aot.md
[src-schema]: https://github.com/JasperFx/wolverine/tree/cc5cef276232270d829d8ac2998fbf14f4bbfdf0/src/Persistence/Wolverine.Postgresql/Schema
[src-incoming]: https://github.com/JasperFx/wolverine/blob/cc5cef276232270d829d8ac2998fbf14f4bbfdf0/src/Persistence/Wolverine.Postgresql/Schema/IncomingEnvelopeTable.cs
[src-listener]: https://github.com/JasperFx/wolverine/blob/cc5cef276232270d829d8ac2998fbf14f4bbfdf0/src/Persistence/Wolverine.Postgresql/Transport/PostgresqlQueueListener.cs
[src-queue-table]: https://github.com/JasperFx/wolverine/blob/cc5cef276232270d829d8ac2998fbf14f4bbfdf0/src/Persistence/Wolverine.Postgresql/Transport/QueueTable.cs
[src-durability]: https://github.com/JasperFx/wolverine/blob/cc5cef276232270d829d8ac2998fbf14f4bbfdf0/src/Wolverine/DurabilitySettings.cs
