---
type: Research note
title: "NServiceBus: durable messages and sagas on PostgreSQL"
description: "How NServiceBus 10.2 runs durable work and multi-step processes on PostgreSQL: licence and price, queue tables read inside an open transaction, sharing that transaction with saga state, recoverability, saga timeouts, versioning, the service platform, the test clock and AOT, and what Elarion can take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# NServiceBus: durable messages and sagas on PostgreSQL

Scope: what NServiceBus offers for durable one-off jobs and durable multi-step work, with PostgreSQL as the only
infrastructure. It is input for the design of a durable job queue and durable workflows in Elarion and decides
nothing. The notes on [MassTransit](2026-12-16-masstransit-durable-work.md) and
[Wolverine](2026-12-16-wolverine-durable-work.md) use the same sections, so the three can be compared.

Method: primary sources only, all read on 2026-12-16: the documentation from its source repository, the code
repositories of the vendor, NuGet and the vendor's price page. Each claim carries the key of its source; the keys
resolve under Sources. "(inferred)" marks a conclusion of this note, not a statement of a source. "Could not verify"
lists what was looked for and not confirmed.

Versions read: NServiceBus 10.2.11, the PostgreSQL transport 9.3.0 (`NServiceBus.Transport.PostgreSql`, built in the
repository `Particular/NServiceBus.SqlServer`) and SQL persistence 9.1.1. Documentation and source were read on the
default branches as of 2026-12-16, which can be ahead of these releases; where that matters it is said.

## 1. What it is

A messaging framework for .NET from Particular Software, with a commercial platform for operations around it.

- **Version**: 10.2.11 of 2026-12-09 for `net10.0`; 9.2 also gets fixes [nuget]. A major version is supported for
  two years after its successor, plus two years of paid extension. Version 9.2 is supported until 2028-01-29; the
  mainstream support of 8.2 ended on 2026-04-16 [versions] [support-policy]. Of the three projects it has the most
  predictable maintenance (inferred).
- **Licence**: dual. The source is under the Reciprocal Public License 1.5, which asks users to publish the source
  of what they build with it; whoever does not want that needs the commercial agreement [license].
- **Price**: per logical endpoint in production. The price page's script holds the yearly prices and shows them
  divided by 365, which gives USD 0.75 (Basic), 1.25 (Professional), 2.00 (Premium) and 3.00 (Ultimate) per endpoint
  and day [pricing] [pricing-data]. Plans limit endpoints and messages per day. The Community plan is free for
  3 endpoints and 10,000 messages a day. Everything outside production is free [pricing] [pricing-faq].
- **Small companies**: 100 % discount below USD 1 million of income, expenses or assets, falling to 20 % at USD 4 to
  5 million [small-business].
- A missing or expired licence does not stop or slow an endpoint; it is logged [licensing].

## 2. Programming model

A handler implements `IHandleMessages<T>`. Since version 10.2 a class with `[Handler]` and a matching method is
enough [convention]. There is no job type; a job is a command sent to a handler (inferred).

A saga has a data class, an explicit mapping from messages to instances, and handler methods [sagas] [timeouts]:

```csharp
public class OrderSaga : Saga<OrderSagaData>,
    IAmStartedByMessages<StartOrder>,
    IHandleMessages<CompleteOrder>,
    IHandleTimeouts<OrderExpired>
{
    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<OrderSagaData> mapper) =>
        mapper.MapSaga(saga => saga.OrderId)
            .ToMessage<StartOrder>(message => message.OrderId)
            .ToMessage<CompleteOrder>(message => message.OrderId);

    public Task Handle(StartOrder message, IMessageHandlerContext context) =>
        RequestTimeout<OrderExpired>(context, TimeSpan.FromHours(1));

    public Task Handle(CompleteOrder message, IMessageHandlerContext context)
    {
        MarkAsComplete();
        return Task.CompletedTask;
    }

    public Task Timeout(OrderExpired state, IMessageHandlerContext context)
    {
        MarkAsComplete();
        return Task.CompletedTask;
    }
}
```

The documentation forbids I/O in a saga: it should only change its own state and send messages, because the saga row
is locked or versioned while it runs. External calls belong in separate handlers that reply [sagas].

## 3. Storage and delivery

| Part | What it does |
|---|---|
| Queue | one table per queue: `Id uuid`, `Expires`, `Headers` (JSON text), `Body bytea`, `Seq serial` [pg-design] [src-sql] |
| Claim | `DELETE ... WHERE id = (SELECT id ... ORDER BY Seq LIMIT 1 FOR UPDATE SKIP LOCKED) RETURNING ...`, one message per statement [src-sql] |
| Lease | none. The transaction of the `DELETE` stays open while the handler runs; a crash rolls it back and the row is visible again [src-receive] |
| Wake-up | polling. A peek estimates the backlog; an empty queue is peeked again after 1 s (recommended 100 ms to 10 s) [pg-design]. The transport source has no `LISTEN` or `NOTIFY` [src-transport] |
| Delay | a table of its own with a `Due` column. Due rows are moved to the queue in batches of 200 [pg-design] [src-sql] |

- **One mover at a time** (9.2): the instance that gets `pg_try_advisory_xact_lock` moves due messages, the others
  try again after 0.5 to 1 second. This replaced movers that competed and could deadlock [pg-design].
- **Receive, saga and send in one transaction.** In the mode `SendsAtomicWithReceive` the transport shares its
  connection and transaction with SQL persistence: removing the message, changing the saga and sending new messages
  commit together, without an outbox [pg-transactions] [pg-combine]. Marten and Entity Framework can share it too
  [pg-transport].
- **Outbox** for other cases: it stores the outgoing messages and the incoming message id in the business
  transaction and sends them afterwards. Records are kept for 7 days for de-duplication [outbox] [sql-outbox]. It
  cannot be combined with `SendsAtomicWithReceive` [pg-combine].
- **Sending outside a handler**, for example from a web request, needs the transactional session: it sends a control
  message first and stores the real messages in the outbox with the data; the endpoint then dispatches them
  [tx-session].
- The vendor points out that a connection per message in work counts against `max_connections`, and that polling
  adds up to the peek interval of latency [pg-transport].

## 4. Retries, delays, priorities, concurrency, ordering, de-duplication

- **Retries**: 5 immediate, then 3 delayed (10, 20 and 30 seconds), each with a full round of immediate ones, so 24
  attempts by default; then the error queue. Exception types can be declared unrecoverable [recoverability].
- **Attempts are counted in memory per instance**, because the rollback that returns the message also discards any
  counter. With several instances the number of attempts multiplies; six instances can make 144 attempts of 24
  [recoverability] [pg-transport].
- **Outage mode**: after a number of failures in a row, an endpoint can switch to one message at a time until one
  succeeds [recoverability].
- **Delay**: on sends; events and replies cannot be delayed [delayed].
- **Priority**: not offered. A concept page argues against it and suggests a separate endpoint [priority].
- **Concurrency**: a limit per endpoint instance, by default the larger of 2 and the number of processors. There is
  no limit across instances, and a sequential endpoint is not possible when scaled out [tuning].
- **Ordering**: first in, first out by `Seq` at the claim only; retries and parallel work change the order, and the
  documentation gives no guarantee [pg-design] [tuning]. No partition key was found.
- **De-duplication**: by message id through the outbox [outbox].

## 5. Long-running jobs

NServiceBus has no job feature: no progress, checkpoint or cancel for one message was found. The transaction of the
PostgreSQL transport stays open for as long as the handler runs [src-receive], so an hour of work means an hour-old
transaction, which holds back vacuum and occupies a connection (inferred). A handler gets a cancellation token that
fires on shutdown [cancellation].

The old scheduler, in memory and not durable, is gone from version 8 on. The page now points to timers, Quartz.NET,
Hangfire, the operating system or a saga that requests its next timeout [scheduling].

## 6. Multi-step work

- **Sagas are the only construct.** The documentation calls them an implementation of the process manager pattern,
  next to choreography with events [workflows]. Compensation is code the author writes; no routing slip or undo
  feature was found.
- **Storage**: one table per saga type with the data as JSON, up to two columns for correlation ids with a unique
  index, a version number and the assembly version of the saga [sql-saga].
- **Timeouts** are delayed messages. They cannot be cancelled or moved; a saga has to ignore one that no longer
  applies. Timeouts of a finished saga are dropped [timeouts].
- **External events** are messages that are mapped to the instance, or replies, which find their saga by a header
  [sagas]. A message without an instance is dropped by default; a handler can make it fail so that it is retried.
  The documentation warns that this default loses messages that arrive early [sagas].
- **Conflicts**: creating an instance is optimistic, with the unique index as judge. Later messages read the row with
  `SELECT ... FOR UPDATE` and wait for each other [sql-concurrency] [saga-concurrency].

## 7. Deploying a changed version while instances are in flight

- **Correlation property**: a *transitional* second correlation column lets old and new instances be found while the
  key changes [sql-saga].
- **State**: the saga row stores the assembly version, and a custom deserialiser can be chosen per saga type and
  version, so that old JSON is read without a migration [sql-saga].
- **Renamed saga**: a sample translates the saga type in the headers of pending timeouts and replies [saga-rename].
- **Messages**: new version as a new type; keep the old handler until the old messages are gone [evolving]. A
  handler that moves to another endpoint stays in both until the old queue is empty [moving].
- No single page on changing the logic of a running saga was found.

## 8. Operating it

- **ServicePulse** (web) shows failed messages grouped by exception type and stack trace, retries or deletes a whole
  group, and reports the progress. Editing a message before the retry exists and is off by default
  [failed-messages] [editing].
- **ServiceControl** is the server behind it: it reads the error and audit queues into a database of its own. From
  version 7 that can be PostgreSQL, but error instances also need a store for message bodies [sc-storage].
  It can also watch the error queues of MassTransit [sc-masstransit].
- ServiceInsight, the desktop client, ends on 10 February 2027; its diagrams moved to ServicePulse [serviceinsight].
- **Telemetry**: OpenTelemetry traces, metrics and logs; metrics cover critical time, handler time, retries and
  messages moved to the error queue. Their definitions may still change [otel].

## 9. Testing

- Handlers are tested with a fake context that records what was sent [testing].
- `TestableSaga` runs a saga scenario in memory: it checks the mapping, stores timeouts and fires them when the test
  calls `AdvanceTime`, each at its own due time. It returns a snapshot of the state per handled message, and can
  simulate replies of other handlers [testing-saga].
- From version 11 of the test package the clock is a `FakeTimeProvider` that the saga can receive, and timeouts
  requested by a timeout run in the same call [testing-saga].

## 10. NativeAOT, trimming and source generation

- **Registration is source-generated** since 10.2: `[Handler]` and `[Saga]` mark the types, the generator emits
  typed registration methods, and assembly scanning can be switched off. Analyzers report unmarked types; they are
  informational and can be raised to errors [registration] [convention].
- **NativeAOT is announced, not released**: the documentation says a trimmed or native endpoint needs the coming
  version 10.3 [saga-audit]. The default branch already marks the core as AOT-compatible and has an endpoint that is
  published natively as a check [src-core] [src-trimmed].
- **SQL persistence stays a gap**: it serialises saga data with Newtonsoft.Json [sql-saga] and its project has no
  AOT marker [src-persistence]. So 10.3 alone will not make a PostgreSQL saga endpoint native (inferred).
- SQL scripts for saga tables are generated at build time, from version 9 by a Roslyn generator [sql-8to9].

## 11. What Elarion should take, what it should not, and why

All of this section is inferred.

Take:

- **One transaction for job, state and follow-up work.** The shared transaction shows how simple the guarantee is
  when queue and data are in one database: no outbox, no de-duplication, no second delivery. For *short* jobs
  Elarion should complete the job row in the handler's own unit of work.
- **Correlation with a unique index**, so that two starts of the same workflow cannot both succeed, and a row lock
  that makes messages of one instance wait instead of fail.
- **No slow I/O inside a workflow decision.** Steps do the work; the decision is short because it holds the lock.
- **Build-time checks of the workflow definition**: a message without a mapping, an unmarked handler.
- **Outage mode**: when everything fails, probe with one job instead of filling the list of failed jobs.
- **Scenario tests with a clock that fires timeouts in order**, and a state snapshot per step.
- **Bulk retry by failure group.**

Do not take:

- **An open transaction as the lease for all work.** It is right for milliseconds and wrong for minutes: connection,
  vacuum, and no place for progress. Long jobs need a lease with renewal.
- **Attempts counted in memory.** A job that crashes its process is never counted and runs forever. The count must be
  committed with the claim.
- **Timeouts that cannot be cancelled**, and early messages that are dropped silently by default.
- **A separate table for delayed messages.** A due time on the job row needs no mover.
- **A table per queue.** It needs a schema change per queue; a queue column fits Elarion's migration stream.
- **A second server for operations.** At 1 to 10 nodes the failed jobs belong in the application's database, with an
  API of the framework.

As a dependency it is out: the licence obliges users, and AOT on PostgreSQL is not there.

## Could not verify

- What the yearly price includes beyond the figures in the page's script; a quote was not requested.
- The date of NServiceBus 10.3 and whether the PostgreSQL transport and SQL persistence will support NativeAOT.
- A partition key, a routing slip, progress reporting or job cancellation; no page mentions them, which is not proof
  of absence.
- Whether the PostgreSQL transport was measured with long-running handlers.

## Sources

[nuget]: https://www.nuget.org/packages/NServiceBus/10.2.11
[versions]: https://docs.particular.net/nservicebus/upgrades/supported-versions
[support-policy]: https://docs.particular.net/nservicebus/upgrades/support-policy
[license]: https://github.com/Particular/NServiceBus/blob/master/LICENSE.md
[licensing]: https://docs.particular.net/nservicebus/licensing/
[pricing]: https://particular.net/pricing
[pricing-data]: https://particular.net/js/plans.js
[pricing-faq]: https://particular.net/pricing/faq
[small-business]: https://particular.net/pricing/small-business-program
[convention]: https://docs.particular.net/nservicebus/handlers/convention-based
[registration]: https://docs.particular.net/nservicebus/handlers-and-sagas-registration
[sagas]: https://docs.particular.net/nservicebus/sagas/
[timeouts]: https://docs.particular.net/nservicebus/sagas/timeouts
[saga-concurrency]: https://docs.particular.net/nservicebus/sagas/concurrency
[saga-audit]: https://docs.particular.net/nservicebus/sagas/saga-audit
[pg-transport]: https://docs.particular.net/transports/postgresql/
[pg-design]: https://docs.particular.net/transports/postgresql/design
[pg-transactions]: https://docs.particular.net/transports/postgresql/transactions
[pg-combine]: https://docs.particular.net/persistence/sql/postgresql-combining-persistence-with-transport
[outbox]: https://docs.particular.net/nservicebus/outbox/
[sql-outbox]: https://docs.particular.net/persistence/sql/outbox
[sql-saga]: https://docs.particular.net/persistence/sql/saga
[sql-concurrency]: https://docs.particular.net/persistence/sql/saga-concurrency
[sql-8to9]: https://docs.particular.net/persistence/upgrades/sql-8to9
[tx-session]: https://docs.particular.net/nservicebus/transactional-session/
[recoverability]: https://docs.particular.net/nservicebus/recoverability/
[delayed]: https://docs.particular.net/nservicebus/messaging/delayed-delivery
[priority]: https://docs.particular.net/nservicebus/concepts/priority-queues
[tuning]: https://docs.particular.net/nservicebus/operations/tuning
[cancellation]: https://docs.particular.net/nservicebus/hosting/cooperative-cancellation
[scheduling]: https://docs.particular.net/nservicebus/scheduling/
[workflows]: https://docs.particular.net/architecture/workflows
[saga-rename]: https://docs.particular.net/samples/sql-persistence/saga-rename/
[evolving]: https://docs.particular.net/nservicebus/messaging/evolving-contracts
[moving]: https://docs.particular.net/nservicebus/messaging/moving-handlers
[failed-messages]: https://docs.particular.net/servicepulse/intro-failed-messages
[editing]: https://docs.particular.net/servicepulse/intro-editing-messages
[sc-storage]: https://docs.particular.net/servicecontrol/storage/
[sc-masstransit]: https://docs.particular.net/servicecontrol/masstransit/
[serviceinsight]: https://docs.particular.net/serviceinsight/
[otel]: https://docs.particular.net/nservicebus/operations/opentelemetry
[testing]: https://docs.particular.net/nservicebus/testing/
[testing-saga]: https://docs.particular.net/nservicebus/testing/saga-scenario-testing
[src-sql]: https://github.com/Particular/NServiceBus.SqlServer/blob/master/src/NServiceBus.Transport.PostgreSql/PostgreSqlConstants.cs
[src-receive]: https://github.com/Particular/NServiceBus.SqlServer/blob/master/src/NServiceBus.Transport.Sql.Shared/Receiving/ProcessWithNativeTransaction.cs
[src-transport]: https://github.com/Particular/NServiceBus.SqlServer/tree/master/src/NServiceBus.Transport.PostgreSql
[src-core]: https://github.com/Particular/NServiceBus/blob/master/src/NServiceBus.Core/NServiceBus.Core.csproj
[src-trimmed]: https://github.com/Particular/NServiceBus/tree/master/src/TrimmedEndpoint
[src-persistence]: https://github.com/Particular/NServiceBus.Persistence.Sql/blob/master/src/SqlPersistence/SqlPersistence.csproj
