---
type: Research note
title: "Durable work in the Durable Task family"
description: "How the Durable Task Framework, the Durable Task .NET SDK, the Durable Task Scheduler and pg_durable store, replay, version and operate workflows, and what of it fits a framework that runs on one PostgreSQL."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in the Durable Task family

Scope: the Durable Task Framework (DTFx), the Durable Task .NET SDK, the managed Durable Task Scheduler (DTS) and
Microsoft's PostgreSQL extension pg_durable, read as input for durable workflows and a durable job queue in Elarion.
Durable Functions appears only where its documentation is the one that describes shared behavior.

Method: primary sources only, all read on 2026-12-16: the documentation on Microsoft Learn and the first-party
repositories. Each claim carries the key of its source; the keys resolve to the URLs under Sources. A sentence marked
"(inferred)" is a conclusion of this note, not a statement of a source. "Could not verify" lists what was looked for
and not confirmed.

Versions read:

- DTFx: `durabletask.core-v3.11.3`, 2026-11-13, Apache-2.0 [dtfx-rel]
- Durable Task .NET SDK: v1.28.0, 2026-11-04, MIT [sdk-rel]
- DTFx SQL Server provider: v1.8.1, 2026-08-06, MIT [mssql-rel]
- pg_durable: v0.2.9, 2026-10-07, PostgreSQL License, labelled Preview [pgd-rel] [pgd]
- duroxide, the engine inside pg_durable: v0.2.0, 2026-11-19, MIT, labelled Preview [duroxide]

## 1. What it is

Four things share one name and one model (an orchestrator that is replayed over its history).

- **DTFx** is the original library. It runs in the application's process and needs a storage provider. It is
  community-maintained without official Microsoft support; for new projects Microsoft points to Durable Functions or
  to the Durable Task SDKs with the Scheduler [dtfx].
- **The .NET SDK** is a separate, newer programming model. It connects to a "sidecar" process or to the managed
  endpoint; it does not host a storage backend [sdk]. The SDKs use the Durable Task Scheduler exclusively [choose].
- **DTS** is a managed Azure service that applications reach over gRPC with TLS and that pushes work items to them
  [dts]. The emulator is a Docker container for development [dts-dev], keeps state in memory and is not for
  production [dts].
- **pg_durable** is a PostgreSQL 17/18 extension that runs graphs of SQL steps inside the database. It needs
  `shared_preload_libraries`, a restart and a superuser role for its background worker [pgd] [pgd-guide].

So the maintained .NET SDK always needs a second process or Azure, and the library that needs neither is the one new
projects are steered away from (inferred).

## 2. Programming model

With the .NET SDK, an orchestrator is a class; `[DurableTask]` lets a source generator emit typed call methods and
the registration [sdk] [gen]. Timers and events are methods on the context [timers] [events].

```csharp
[DurableTask(nameof(OrderWorkflow))]
public class OrderWorkflow : TaskOrchestrator<Order, string> {
    public override async Task<string> RunAsync(TaskOrchestrationContext context, Order order) {
        var reservation = await context.CallActivityAsync<string>("Reserve", order);
        await context.CreateTimer(TimeSpan.FromHours(1), CancellationToken.None);
        var approved = await context.WaitForExternalEvent<bool>("Approval");
        return approved ? await context.CallActivityAsync<string>("Charge", reservation) : "rejected";
    }
}
```

pg_durable has no host language: `df.start('SELECT ...' |=> 'batch' ~> 'UPDATE ...')` builds a graph from SQL strings
with operators, plus `df.if`, `df.join`, `df.loop`, `df.http` and `df.wait_for_signal` [pgd-guide].

## 3. Storage and execution

- **Providers.** DTFx lists Service Bus, Azure Storage, Service Fabric, Netherite, SQL Server and an in-memory
  emulator. SQL Server is described as production ready and actively maintained. No PostgreSQL provider is listed
  [dtfx]. For Durable Functions, Netherite support ends on 2028-03-31, and instances cannot move between providers
  [storage].
- **PostgreSQL from .NET without another server: no** (inferred from [dtfx] [choose]). The Go SDK dropped its SQLite
  and PostgreSQL backends as well; DTS is its only runtime [overview] [go].
- **Event history.** Every orchestrator is event sourced: an append-only history, a checkpoint at each await, and the
  whole function executed again from the start when a result arrives [orch].
- **Claims in the SQL Server provider.** Tables `Instances`, `History`, `NewEvents`, `NewTasks` and `Payloads` in an
  own schema, created and upgraded by the provider. Nodes are competing consumers without partitions. Polling starts
  at 0-50 ms and backs off to 3 s [mssql-arch]. A claim is `UPDATE TOP (1)` with `READPAST` that sets `LockedBy` and
  `LockExpiration`; a worker renews the lock, and an expired lock is free again. One procedure writes a checkpoint
  (history, new messages, instance state) in one transaction [mssql-sql].
- **Claims in duroxide's PostgreSQL provider.** A candidate select, `pg_advisory_xact_lock` on the instance,
  `FOR UPDATE ... SKIP LOCKED` on the queue row, and an `instance_locks` row with a token and `locked_until`
  [duroxide-pg].

## 4. Determinism

Orchestrators must not read the clock, random values, environment variables or static state, must not do I/O, and
must not use `Task.Run`, `Task.Delay` or `ConfigureAwait(false)`. The context offers `CurrentUtcDateTime`, `NewGuid`
and `CreateTimer` as replacements [constraints]. Three things enforce this, none of them completely:

- **Analyzers** DURABLE0001 to DURABLE0011: clock, GUID, delay, threads, I/O, environment, cancellation tokens,
  non-contextual loggers, and a `while(true)` without continue-as-new. DURABLE2001 to 2004 check input and output
  types and missing functions [analyzers].
- **Thread detection** at run time, which the documentation says not to depend on [constraints].
- **History comparison.** During replay the sequence number, the action type and the activity name are compared with
  the history. A mismatch throws an exception that asks whether the code changed after the instance had started
  [tocontext].

There is no sandbox in .NET (inferred; none is documented).

## 5. Retries, timeouts, heartbeats, cancellation, compensation

- Retry policies have a maximum number of attempts, a first interval, a backoff coefficient (default 1), a maximum
  interval and a total timeout. Custom retry handlers exist in .NET [errors].
- Activities run at least once and need a stable idempotency key for external effects [model].
- Termination is queued and does not reach running activities or sub-orchestrations [mgmt].
- Compensation is written by hand with `try`/`catch` [errors]. In pg_durable it is a proposal [pgd-comp].

## 6. Waiting

- Timers may be arbitrarily long in .NET. An unused timer must be cancelled, otherwise the instance does not complete
  until it fires [timers].
- External events are delivered at least once, may be duplicated, and are buffered when they arrive before the
  orchestrator waits for them [events].
- Human approval is a timer raced against an external event [timers] [events]. A caller reads progress through a
  custom status; a synchronous update handler was not found.

## 7. Versioning running workflows on deploy

- An instance keeps the version it was created with. A default version is set on the client, and the orchestrator
  branches on `context.Version` [versioning].
- A worker states which versions it accepts (none, strict, current or older). On a mismatch the work item is rejected
  back to the queue (the default) or the instance fails [versioning].
- Old code paths must stay exactly as they were; otherwise replay throws the non-determinism error [versioning].
- The SDK also accepts one class per version in the same worker, `[DurableTask("OrderWorkflow", Version = "v2")]`,
  and `ContinueAsNewOptions.NewVersion` moves an instance at a point where no history has to be replayed [sdk].

## 8. History growth and limits

- Continue-as-new restarts with the same instance ID and an empty history. Incomplete tasks are discarded;
  unprocessed events are kept by default in .NET [eternal].
- DTS allows 1 MB for each input, output and event, 3.9 MB for one work-item completion, and 100 ASCII characters for
  an instance ID [dts]. Moving large payloads to Azure Blob Storage is in preview [large].

## 9. Transactions

- **Activity result and application data: not atomic.** The documentation says that neither Durable Functions nor DTS
  provides ACID transactions across the application's databases; an external change can succeed while recording the
  completion fails, and the activity then runs again [orch].
- **Starting inside the application's transaction: not through the SDK**, where a start is a gRPC call [dts]
  (inferred). The SQL Server provider offers `CreateInstance` as a stored procedure with its own
  `BEGIN TRANSACTION`/`COMMIT` pair [mssql-sql]; called inside an open SQL Server transaction, it would nest and
  commit with it (inferred; the documentation does not promise it).
- **pg_durable does it.** `df.start()` joins the caller's transaction by default: a rollback discards the workflow,
  and `transaction_mode => 'new'` opts out. Each SQL step runs as one statement on its own autocommit connection
  [pgd-guide], so a step and its recorded completion are two commits (inferred).

## 10. Operating and testing

- DTS has a dashboard to filter, inspect, pause, terminate and restart [dts]. The management API can query, suspend,
  resume, terminate, purge, restart, and rewind a failed instance so that only its failed activities run again;
  rewind does not support instances that use durable timers [mgmt].
- Automatic purge is on by default: terminal instances after 30 days, 90 at most [purge]. Distributed tracing is
  documented for Application Insights [diag].
- `DurableTaskTestHost` runs orchestrations in process against an in-memory store and exposes the history [testhost].
  Unit tests mock the orchestration context [unit].

## 11. NativeAOT, trimming, source generation

- The generator emits typed calls and registration; the README calls it preview for Functions [sdk] [gen].
- The Worker and Abstractions projects target `netstandard2.0` without trim or AOT properties [worker] [abs]. The
  default converter calls the reflection-based `JsonSerializer` overloads, with replaceable options [json]. No
  statement of AOT support was found.

## 12. What Elarion should take, and what not

All points are inferred.

Take:

- **Start inside the caller's transaction, as the default.** pg_durable proves the semantics users expect. Elarion's
  state and the application's data share one database and one session, so it can go further and commit a step's
  result with the step's data, which no member of this family offers to application code.
- **Claims as a lease on a row**: owner, expiry, renewal, skip locked rows. The SQL Server provider shows that
  polling with backoff and no partitions is a complete design for a few nodes.
- **The version stamped on the instance**, several versions registered in one process, and "reject back to the queue"
  as the mismatch default, so that a rolling deploy does not fail instances.
- **Typed step calls and registration from a generator**, and, if the workflow method is replayed, the analyzer list
  above as the minimum rather than an extra.
- **Retention that is on by default.**

Do not take:

- A sidecar, a scheduler service or a database extension: each is one more thing to run, and an extension must stay
  optional for Elarion.
- Whole-method replay without weighing its cost. Most of the DURABLE00xx rules guard against it, and the
  versioning rules exist because of it. A persisted step cursor needs neither, but loses plain C# control flow.
- SQL strings as the workflow language: handlers already are the unit of work.
- Two schedulers for one model. The split between DTFx and the SDK left users without a self-hosted PostgreSQL path.

## Could not verify

- Activity heartbeats: no mention in the pages read. How a long activity keeps its claim is documented only as lock
  renewal in the SQL Server provider.
- Time skipping in tests, or a tool that replays a recorded history against new code: none found.
- NativeAOT or trimming: no statement, no analyzer property and no relevant issue found in the .NET repository.
- A duroxide SDK for .NET: the README speaks of unreleased .NET updates; no public repository was found.
- Whether `dt.CreateInstance` is supported inside an application transaction.

## Sources

All accessed 2026-12-16.

[dtfx]: https://github.com/Azure/durabletask/blob/main/README.md
[dtfx-rel]: https://github.com/Azure/durabletask/releases
[tocontext]: https://github.com/Azure/durabletask/blob/main/src/DurableTask.Core/TaskOrchestrationContext.cs
[sdk]: https://github.com/microsoft/durabletask-dotnet/blob/main/README.md
[sdk-rel]: https://github.com/microsoft/durabletask-dotnet/releases
[gen]: https://github.com/microsoft/durabletask-dotnet/blob/main/src/Generators/README.md
[analyzers]: https://github.com/microsoft/durabletask-dotnet/blob/main/src/Analyzers/AnalyzerReleases.Shipped.md
[testhost]: https://github.com/microsoft/durabletask-dotnet/blob/main/src/InProcessTestHost/README.md
[worker]: https://github.com/microsoft/durabletask-dotnet/blob/main/src/Worker/Core/Worker.csproj
[abs]: https://github.com/microsoft/durabletask-dotnet/blob/main/src/Abstractions/Abstractions.csproj
[json]: https://github.com/microsoft/durabletask-dotnet/blob/main/src/Abstractions/Converters/JsonDataConverter.cs
[mssql-rel]: https://github.com/microsoft/durabletask-mssql/releases
[mssql-arch]: https://github.com/microsoft/durabletask-mssql/blob/main/docs/architecture.md
[mssql-sql]: https://github.com/microsoft/durabletask-mssql/blob/main/src/DurableTask.SqlServer/Scripts/logic.sql
[go]: https://github.com/microsoft/durabletask-go/blob/main/README.md
[pgd]: https://github.com/microsoft/pg_durable/blob/main/README.md
[pgd-rel]: https://github.com/microsoft/pg_durable/releases
[pgd-guide]: https://github.com/microsoft/pg_durable/blob/main/USER_GUIDE.md
[pgd-comp]: https://github.com/microsoft/pg_durable/blob/main/docs/spec-compensation.md
[duroxide]: https://github.com/microsoft/duroxide/blob/main/README.md
[duroxide-pg]: https://github.com/microsoft/duroxide-pg/blob/main/migrations/0013_add_capability_filtering.sql
[choose]: https://learn.microsoft.com/en-us/azure/durable-task/common/choose-orchestration-framework
[overview]: https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-task-overview
[storage]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-storage-providers
[model]: https://learn.microsoft.com/en-us/azure/durable-task/common/programming-model-overview
[orch]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-orchestrations
[constraints]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-code-constraints
[errors]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-error-handling
[timers]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-timers
[events]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-external-events
[versioning]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-orchestration-versioning
[eternal]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-eternal-orchestrations
[mgmt]: https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-instance-management
[diag]: https://learn.microsoft.com/en-us/azure/durable-task/durable-functions/durable-functions-diagnostics
[unit]: https://learn.microsoft.com/en-us/azure/durable-task/durable-functions/durable-functions-unit-testing
[dts]: https://learn.microsoft.com/en-us/azure/durable-task/scheduler/durable-task-scheduler
[dts-dev]: https://learn.microsoft.com/en-us/azure/durable-task/scheduler/develop-with-durable-task-scheduler
[large]: https://learn.microsoft.com/en-us/azure/durable-task/scheduler/durable-task-scheduler-large-payloads
[purge]: https://learn.microsoft.com/en-us/azure/durable-task/scheduler/durable-task-scheduler-auto-purge
