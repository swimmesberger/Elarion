---
type: Research note
title: "MassTransit: durable jobs, sagas and routing slips on PostgreSQL"
description: "How MassTransit 9.3 and 8.5 run durable jobs and multi-step work on PostgreSQL: licence and end of v8 support, the SQL transport's claim and lease, job consumers, saga state machines, routing slips, operations, testing and AOT, and what Elarion can take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# MassTransit: durable jobs, sagas and routing slips on PostgreSQL

Scope: what MassTransit offers for durable one-off jobs and durable multi-step work, with PostgreSQL as the only
infrastructure. It is input for the design of a durable job queue and durable workflows in Elarion and decides
nothing. The notes on [Wolverine](2026-12-16-wolverine-durable-work.md) and
[NServiceBus](2026-12-16-nservicebus-durable-work.md) use the same sections, so the three can be compared.

Method: primary sources only, all read on 2026-12-16: the official documentation, the vendor's site and licence,
NuGet, and the public source repository. Each claim carries the key of its source; the keys resolve under Sources.
"(inferred)" marks a conclusion of this note, not a statement of a source. "Could not verify" lists what was looked
for and not confirmed.

Versions read:

- **Documentation**: the v9 documentation at masstransit.massient.com. Its change log describes 9.3.1, which NuGet
  has only as a `develop` pre-release; the latest stable version is 9.3.0.
- **Source**: tag `v8.5.13` of `MassTransit/MassTransit`. The source of v9 is not public, so statements about
  tables, SQL and defaults that cite `[src-*]` hold for 8.5.13 and may differ in v9.

## 1. What it is

A message bus for .NET: consumers, sagas, routing slips and job consumers over a broker or over a SQL database.

| Line | State on 2026-12-16 | Licence |
|---|---|---|
| v9 | 9.0.0 released 2026-01-06, latest stable 9.3.0 of 2026-11-18; targets `net10.0`, `net11.0`, `netstandard2.0`, `net472` [nuget-9] | commercial, copyright Massient, Inc. [license] |
| v8 | latest 8.5.13 of 2026-12-13; targets .NET 8, 9 and 10 [nuget-8] | Apache-2.0 [gh] |

- **v8 ends with the year.** The vendor's FAQ says v8 and earlier keep their open-source licences and that support
  for v8 ends on 31 December 2026 [massient]. The original announcement promised patches at least until the end of
  2026 and no official maintenance afterwards [v9-announcement]. Version 8 received fixes until this week,
  including RabbitMQ fixes ported from v9 [gh]. From January 2027 it is usable but unmaintained (inferred).
- **v9 is closed.** The NuGet package names `github.com/Massient/MassTransit` as its repository, which answers 404;
  the licence agreement treats source code as confidential [nuget-9] [license].
- **A key is required from v9 on**, from an environment variable, a file or code. It is checked locally, without a
  licence server. An expired key produces a warning in the log, and the right to use versions released during the
  subscription is perpetual [cfg-license] [massient].
- **Price model**: a flat subscription per organisation, not per developer, endpoint or message. The plans are
  Single Line (one product, e-mail support within 72 hours) and Multiple Line (several products, 48 hours).
  Development and test use is included. Organisations below USD 1 million gross annual revenue may qualify for a
  100 % discount without support [massient]. The current amounts are in "Could not verify"; the announcement of
  April 2025 named targets of USD 400 a month or 4,000 a year for small and mid-size companies and USD 1,200 a
  month or 12,000 a year for large ones [v9-announcement].
- v9 sends anonymous usage telemetry once, five minutes after the bus started, unless it is switched off
  [telemetry].

## 2. Programming model

A consumer implements `IConsumer<T>`; since 9.2.1 a convention-based class with `[Consumer]` also works
[cfg-consumers] [changelog]. Long work implements `IJobConsumer<T>` [job-consumers]:

```csharp
public class ConvertVideoConsumer : IJobConsumer<ConvertVideo>
{
    public async Task Run(JobContext<ConvertVideo> context) { /* minutes to hours */ }
}

x.AddConsumer<ConvertVideoConsumer>(cfg => cfg.Options<JobOptions<ConvertVideo>>(o =>
    o.SetJobTimeout(TimeSpan.FromMinutes(15)).SetConcurrentJobLimit(10)));

Guid jobId = await publishEndpoint.SubmitJob<ConvertVideo>(new { Path = path });
```

A saga is a state machine class with declared states and events, plus one persisted instance per correlation id
[saga-concept]:

```csharp
public class OrderStateMachine : MassTransitStateMachine<OrderState>
{
    public State Submitted { get; private set; } = null!;
    public Event<SubmitOrder> SubmitOrder { get; private set; } = null!;
    public Event<OrderAccepted> OrderAccepted { get; private set; } = null!;

    public OrderStateMachine()
    {
        InstanceState(x => x.CurrentState);
        Event(() => SubmitOrder, x => x.CorrelateById(m => m.Message.OrderId));
        Event(() => OrderAccepted, x => x.CorrelateById(m => m.Message.OrderId));
        Initially(When(SubmitOrder).TransitionTo(Submitted));
        During(Submitted, When(OrderAccepted).Finalize());
        SetCompletedWhenFinalized();
    }
}
```

## 3. Storage and delivery

The SQL transport runs on PostgreSQL or SQL Server, with tables and functions and no extension. It uses a schema
(`transport` by default) and a role of its own; a hosted service can create the database objects at startup
[sql-transport].

| Aspect | What it does (8.5.13 source) |
|---|---|
| Tables | `queue`, `topic`, `topic_subscription`, `queue_subscription`, `message` (body, headers, scheduling token), `message_delivery` (queue, priority, `enqueue_time`, `expiration_time`, partition key, `consumer_id`, `lock_id`, `delivery_count`, `max_delivery_count`), queue metrics [src-migrator] |
| Claim | function `fetch_messages`: due rows below their delivery limit, ordered by priority, `enqueue_time` and id, `FOR UPDATE SKIP LOCKED`; the update increments `delivery_count`, sets `consumer_id` and `lock_id` and moves `enqueue_time` forward by the lock duration [src-migrator] |
| Lease | `enqueue_time` is at once due time, retry time and lease end. Renew, complete, release and move all match `(message_delivery_id, lock_id)`, so a consumer that lost its lease changes nothing [src-migrator] |
| Wake-up | a trigger calls `pg_notify` for the queue when a delivery is due now; polling covers the rest [src-migrator] [sql-transport] |
| Defaults | poll every 1 s, lock 1 min and renewed while the consumer runs, at most 12 h [src-receive]; 10 deliveries [src-migrator] |

- `NotifyThrottleInterval` (9.2, default 10 ms) limits notifications; the documentation reports 20 to 25 % more
  throughput at 40 ms [sql-transport].
- Since 9.2 an endpoint can archive processed messages into partitioned tables with a retention time
  [sql-transport].
- **Transactional enqueue goes through a second table.** The transport uses its own connection [src]. Atomicity
  with business data comes from the outbox for EF Core or MongoDB: `OutboxMessage` and `OutboxState` for sending,
  `InboxState` for de-duplication. The bus outbox captures messages of a scope until `SaveChanges`, then a delivery
  service sends them; the consumer outbox does the same around a consumer [outbox] [cfg-outbox]. On one PostgreSQL
  a message is therefore written twice, to the outbox and to the transport (inferred).
- 9.1 changed the outbox tables, so that upgrade needs a schema migration [changelog].

## 4. Retries, delays, priorities, concurrency, ordering, de-duplication

- **Retry** runs in memory while the message stays locked. **Redelivery** is the second level and reschedules the
  message; the SQL transport does it in place. What still fails goes to the `_error` queue, unhandled messages go to
  `_skipped` [exceptions] [cfg-redelivery].
- **Delay**: the SQL transport schedules to any future time, and a scheduled message can be cancelled by its token
  [schedulers].
- **Priority** is a column on the delivery and first in the claim order [src-migrator].
- **Ordering per key**: the SQL transport has the receive modes Normal, Partitioned, PartitionedConcurrent,
  PartitionedOrdered and PartitionedOrderedConcurrent. The partitioned modes process one message per key across all
  nodes; in the ordered modes later messages of a key wait while an earlier one is retried or rescheduled
  [sql-transport]. `UsePartitioner` in the pipeline works only inside one process [partitioner].
- **Concurrency**: a limit per endpoint and per consumer; for job consumers also a limit per instance and a global
  limit [job-consumers] [cfg-job]. Circuit breaker and kill switch are middleware [kill-switch].
- **De-duplication**: the inbox drops a repeated `MessageId` within `DuplicateDetectionWindow` [cfg-outbox].

## 5. Long-running jobs

Job consumers exist for work that takes longer than a message should be held, roughly five minutes. The message is
acknowledged at once and the job runs outside the message lock [job-consumers].

- **Mechanism**: three saga state machines (job, attempt, job type) in a saga repository, a message scheduler and a
  temporary queue per instance. The documentation itself warns of the overhead of this bookkeeping [job-consumers]
  [cfg-job].
- **Liveness**: heartbeat every minute, a job is suspect after five minutes without one, and it is restarted up to
  three times by default [src-job-options].
- **Progress and checkpoint**: `SetJobProgress(value, limit)`, buffered by count and time; `SaveJobState(obj)` and
  `TryGetJobState` (since 8.3) let a new attempt continue where the last one stopped [job-consumers].
- **Control**: `CancelJob`, `RetryJob`, `FinalizeJob`; a timeout per job and a separate grace period for
  cancellation. Jobs are not retried unless a retry policy is set. Completed jobs are removed by default, faulted
  and cancelled jobs stay until they are finalised [job-consumers] [cfg-job].
- **Scheduled and recurring**: `ScheduleJob` and `AddOrUpdateRecurringJob(name, message, cron)` with optional start
  and end. A recurring job is one job that is rescheduled after each run, so runs never overlap; it can also be run
  on demand [job-consumers].
- The change logs of 9.1.2, 9.2 and 9.3 fix job events that arrive twice, early or late [changelog]. A job kept as
  three cooperating state machines is hard to get right (inferred).

## 6. Multi-step work

**Saga state machine**:

- A timeout is a scheduled event: `Schedule(() => Timeout, x => x.TokenId, ...)` with `.Schedule` and
  `.Unschedule`, which cancels it by its token [saga-schedule].
- An external event is a message correlated by id or by a query. `OnMissingInstance` decides what happens without
  an instance: discard, fault, execute or redeliver [saga-event]. Composite events join several events [composite].
- Concurrency with EF Core is pessimistic by default (row lock, serializable isolation) or optimistic with a version
  column or `xmin`. A conflict throws, so a retry policy and the outbox are needed [cfg-ef]. The two pages disagree
  on which to prefer: the concept page recommends optimistic for most cases, the EF Core page only for special ones
  [saga-concept] [cfg-ef].

**Routing slip**: a list of activities decided at run time [rs-concept]. An activity implements
`Execute` (complete with a log, fault, terminate or revise the itinerary) and `Compensate(log)`; when a later
activity faults, the completed ones are compensated in reverse order [cfg-activity] [rs-concept]. The itinerary,
the variables and the logs travel inside the message; there is no central state, so watching a routing slip needs a
saga that subscribes to its events [rs-execute] [rs-monitor].

## 7. Deploying a changed version while instances are in flight

The documentation gives advice for message contracts only, for example that a big base class hurts once several
versions must be supported [messages]. No page on changing a state machine, its states or a job while instances are
running was found. What follows from the model: an instance is a row with a state name, so a renamed or removed
state strands the rows that hold it, and a scheduled message keeps its old type name (inferred).

## 8. Operating it

- **Dashboard**: an early-access preview since 9.2.0, in the application (`AddMassTransitDashboard`, route
  `/masstransit`). It has a fault inbox, bulk requeue, purge, the topology, saga diagrams and, with an extra
  registration, the jobs. `RequireAuthorization` is **false** by default; since 9.2.1 managing has its own policy
  [dashboard] [changelog]. v8 has none (inferred from the version marks).
- **Failed work**: the `_error` queue, `Fault<T>` events, and SQL functions such as `requeue_messages` and
  `purge_queue` [exceptions] [sql-functions].
- **Telemetry**: OpenTelemetry traces and metrics are built in [observability].

## 9. Testing

`AddMassTransitTestHarness` replaces the transport, the saga repository and the scheduler with in-memory versions.
A test awaits what happened (`harness.Consumed.Any<T>()`) and inspects a saga through its own harness; 9.2 added
collections of events and state changes [testing] [testing-saga]. No virtual clock was found (see below), so a test
of a timeout waits in real time or sends the timeout itself (inferred).

## 10. NativeAOT, trimming and source generation

No documentation page read mentions NativeAOT or trimming. The 8.5.13 source has no `IsAotCompatible` or
`IsTrimmable` and no `RequiresDynamicCode` annotation, and 81 source files build generic types, emit code or compile
expressions at run time [src]. It ships Roslyn analyzers but no source generator [src]. So v8 makes no
AOT promise and very likely fails in a NativeAOT application (inferred, not tried); v9 could not be checked.

## 11. What Elarion should take, what it should not, and why

All of this section is inferred.

Take:

- **One due-time column that is also the lease**, with an attempt counter and a lock token checked by every later
  statement. One index serves delay, retry, crash recovery and claim, and a late worker cannot complete a job it
  lost. It needs no node registry and no leader.
- **`NOTIFY` as a throttled wake-up over polling**, sent only for rows that are due now.
- **Partition key with the choice "ordered or not" when a job is rescheduled**: whether later jobs of a key wait is
  a property the author must be able to state.
- **Progress, saved job state and cancel as part of the job context**, with suspect-job restart. They make long jobs
  safe without a workflow.
- **One row per recurring job**, rescheduled after each run, so that runs cannot overlap.
- **Compensation that receives the log of its own step**, as in routing slips.

Do not take:

- **Outbox to transport in the same database.** Elarion's SQL session is the unit of work, so a job can be inserted
  in the caller's transaction; a second table and a delivery service would double the writes.
- **A job service built from three state machines, a scheduler and temporary queues.** One row with lease, attempts,
  progress and state covers the same features at 1 to 10 nodes.
- **State carried in the message** as the only record of a workflow. An operator must be able to list what is
  running.
- **A state machine DSL of expressions and generic events**: it needs run-time code and reads worse than handlers.
- **A dashboard that is open by default.**

As a dependency it is out: v8 loses its maintenance in two weeks, v9 is closed and paid, and neither is shown to run
under NativeAOT.

## Could not verify

- The current v9 prices. The vendor's page shows them only inside Stripe purchase buttons; the amounts in section 1
  are targets of April 2025.
- Whether v9 changed the tables, the claim or the defaults read in 8.5.13, and whether v9 supports NativeAOT. Its
  source is not public and the documentation read does not say.
- Official guidance on changing a saga or a job with instances in flight.
- A virtual clock in the test harness.

## Sources

[massient]: https://massient.com
[license]: https://massient.com/license
[v9-announcement]: https://web.archive.org/web/20251212070758/https://masstransit.io/introduction/v9-announcement
[nuget-9]: https://www.nuget.org/packages/MassTransit/9.3.0
[nuget-8]: https://www.nuget.org/packages/MassTransit/8.5.13
[gh]: https://github.com/MassTransit/MassTransit
[changelog]: https://masstransit.massient.com/reference/change-log
[telemetry]: https://masstransit.massient.com/reference/usage-telemetry
[sql-functions]: https://masstransit.massient.com/reference/sql-functions
[cfg-license]: https://masstransit.massient.com/configuration/license
[cfg-consumers]: https://masstransit.massient.com/configuration/consumers
[job-consumers]: https://masstransit.massient.com/concepts/job-consumers
[cfg-job]: https://masstransit.massient.com/configuration/job-consumer
[messages]: https://masstransit.massient.com/concepts/messages
[exceptions]: https://masstransit.massient.com/concepts/exceptions
[outbox]: https://masstransit.massient.com/concepts/outbox
[cfg-outbox]: https://masstransit.massient.com/configuration/middleware/outbox
[cfg-redelivery]: https://masstransit.massient.com/configuration/middleware/redelivery
[partitioner]: https://masstransit.massient.com/configuration/middleware/partitioner
[kill-switch]: https://masstransit.massient.com/configuration/middleware/kill-switch
[schedulers]: https://masstransit.massient.com/configuration/schedulers
[sql-transport]: https://masstransit.massient.com/configuration/transports/sql
[saga-concept]: https://masstransit.massient.com/concepts/saga-state-machines
[saga-event]: https://masstransit.massient.com/guides/saga-state-machines/event
[saga-schedule]: https://masstransit.massient.com/guides/saga-state-machines/schedule-event
[composite]: https://masstransit.massient.com/guides/saga-state-machines/composite-event
[cfg-ef]: https://masstransit.massient.com/configuration/saga-repositories/entity-framework
[rs-concept]: https://masstransit.massient.com/concepts/routing-slips
[cfg-activity]: https://masstransit.massient.com/configuration/routing-slip-activity
[rs-execute]: https://masstransit.massient.com/guides/routing-slips/execute
[rs-monitor]: https://masstransit.massient.com/guides/routing-slips/monitor-using-a-saga
[dashboard]: https://masstransit.massient.com/configuration/dashboard
[observability]: https://masstransit.massient.com/configuration/observability
[testing]: https://masstransit.massient.com/guides/unit-testing
[testing-saga]: https://masstransit.massient.com/guides/unit-testing/saga
[src]: https://github.com/MassTransit/MassTransit/tree/v8.5.13/src
[src-migrator]: https://github.com/MassTransit/MassTransit/blob/v8.5.13/src/Transports/MassTransit.SqlTransport.PostgreSql/SqlTransport/PostgreSql/PostgresDatabaseMigrator.cs
[src-receive]: https://github.com/MassTransit/MassTransit/blob/v8.5.13/src/MassTransit/SqlTransport/SqlTransport/Configuration/SqlReceiveSettings.cs
[src-job-options]: https://github.com/MassTransit/MassTransit/blob/v8.5.13/src/MassTransit/Configuration/JobSagaOptions.cs
