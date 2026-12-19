---
type: Research note
title: "TickerQ: durable jobs, stored chains and fenced leases, under a commercial license since 10.5"
description: "How TickerQ 10.6 stores, claims, retries and recovers jobs on PostgreSQL through EF Core, how its job chains and deployment fencing work, what the license change of version 10.5 means, and what a durable job queue in Elarion should take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# TickerQ: durable jobs, stored chains and fenced leases, under a commercial license since 10.5

Scope: what TickerQ offers for durable one-off jobs and multi-step work, read with PostgreSQL as the store. It is
input for the design of a durable job queue and durable workflows in Elarion and decides nothing. Companion notes:
[Hangfire](2026-12-16-hangfire-durable-work.md) and [Quartz.NET](2026-12-16-quartz-net-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the official documentation, the license files, the release
notes and the source code of the first-party repository. Each claim carries the key of its source; the keys resolve
to the URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note, not a statement of a
source. Nothing was executed. "Could not verify" lists what was looked for and not confirmed.

Versions read:

- **TickerQ 10.6.0** (2026-11-30) [tq-release], source at tag `v10.6.0`. The major number is the .NET version:
  8.6.0, 9.6.0 and 11.6.0 are the same release. The project calls this functional line "6.x".
- **Documentation** on tickerq.net. Most pages are labelled 5.x, the line of 10.5.0 (2026-10-25) [tq-changelog].

## 1. What it is

- A job scheduler for .NET with a source generator, a persistence provider and a dashboard. Besides EF Core there
  are providers for MongoDB, Redis and in-memory storage [tq-cancel] [tq-ef].
- **The license changed.** From 10.5.0 (and 8.5.0, 9.5.0) all packages are under the source-available TickerQ
  Software License Agreement. Earlier versions keep their MIT or Apache-2.0 license [tq-licensing].
- Three entitlements: Community (free, for eligible individuals, nonprofits, education, and companies with a
  consolidated gross revenue below 5 million USD), a 30-day non-production evaluation, and a paid subscription
  [tq-license-doc].
- **A certificate file must be deployed with the application.** If it is missing or invalid, jobs do not run; after
  expiry there are only warnings [tq-license-doc].
- Maintenance: active, with commits on the day of reading. One contributor has by far the most commits [tq-repo].

## 2. Programming model

```csharp
public record InvoiceRequest(Guid OrderId);

public class OrderJobs(ILogger<OrderJobs> logger)
{
    [TickerFunction("Orders.Invoice")]
    public Task InvoiceAsync(TickerFunctionContext<InvoiceRequest> context, CancellationToken ct)
        => Task.CompletedTask;
}

await timeTickerManager.AddAsync(new TimeTickerEntity
{
    Function = "Orders.Invoice",
    ExecutionTime = DateTime.UtcNow,
    Request = TickerHelper.CreateTickerRequest(new InvoiceRequest(orderId)),
}, ct);
```

- A function is a method with an attribute, a class that implements `ITickerFunction<TRequest>`, or a delegate. The
  source generator writes the dispatch code for attributed methods [tq-functions] [tq-registration].
- What is stored is the **function name**, not a type. For classes the default name is the class name
  [tq-functions] [tq-registration].
- The request is serialized JSON, one typed value per job. A fingerprint of its contract is stored with the job and
  compared before the job runs [tq-requests] [tq-handler].

## 3. Storage and delivery

- **PostgreSQL works through EF Core only**, with the application's `DbContext` or a separate one. There is no
  provider without EF [tq-ef]. The documentation counts 18 tables, all of them created whether a feature is used or
  not; 10.6 adds more, such as `TickerQPromises` [tq-ef] [tq-changelog]. The application generates the migrations.
- **Claim**: a conditional `UPDATE` per job that checks the row's last `UpdatedAt` and writes the owner, a new
  `AcquisitionToken` and the state [tq-provider]. No `SKIP LOCKED` and no LISTEN/NOTIFY was found in the source
  [tq-repo]. The documentation states that TickerQ relies on serializable transactions and repeats conflicts itself
  [tq-ef].
- **Wake-up**: the scheduler sleeps until the next known due time and is woken by local notifications; a scan for
  overdue work runs every 30 seconds [tq-scheduler]. A job added by another process can wait for that scan
  (inferred).
- **Lease**: 45 seconds, renewed every 15 seconds, per job. A final write must match the job id and the acquisition
  token, so a worker that lost its lease cannot overwrite the result of its successor [tq-reliability].
- **Poison jobs**: a job whose lease expires is restarted at most three times (`MaxStaleRestarts`), counted apart
  from ordinary retries. A job can choose `Cancel` instead of a restart [tq-cancel].
- **Semantics**: at least once [tq-reliability].
- **Enqueue in the application's transaction**: `StageAsync` adds the job to the tracked `DbContext`; it is stored
  by `SaveChangesAsync` or the EF transaction around it, and the scheduler is notified after the commit. `AddAsync`
  commits on its own. `TransactionScope` and commits on a raw connection are not supported [tq-staging].

## 4. Retries, delays, priorities, limits, de-duplication

- **Retries are opt-in** per job: a count and an array of delays in seconds, with helpers for fixed and exponential
  delays. A timeout does not consume a retry [tq-cancel].
- **The retry delay is an in-process wait** (`Task.Delay`) in the worker that ran the job [tq-handler]. It counts
  against the limit of active root jobs, 128 per host [tq-scheduler]. A long delay therefore occupies a place, and
  after a crash the job takes the lease recovery path (inferred).
- **Priorities** high, normal and low, served 4:2:1, on one host only [tq-scheduler].
- **Concurrency limits** per host and per function and host. There is no cluster-wide limit and no distributed
  lock; overlap protection for cron jobs is also per host, except for recurring chains [tq-scheduler].
- **Per key and de-duplication**: neither was found. The documentation asks for a business idempotency key in the
  handler [tq-functions].
- **Missed occurrences**: a stored occurrence that is late runs once by default and can be skipped beyond a limit;
  cron slots that passed while no scheduler ran have a separate catch-up setting [tq-late].

## 5. Long-running jobs

- **Progress**: percent and message, written with the acquisition token, so a late report of an old attempt is
  dropped [tq-progress].
- **Cancellation**: cooperative, also across nodes through a command table [tq-cancel].
- **Shutdown**: running work gets 30 seconds to finish [tq-scheduler].
- **Checkpoints**: none within a job. Splitting the work into a chain is the way to resume in the middle
  (inferred).

## 6. Multi-step work

```csharp
await timeTickerManager.AddChainAsync(chain => chain
    .StartWith<PrepareInvoiceJob, InvoiceRequest>(request)
    .Then<ChargeInvoiceJob>(step => { step.Retries = 2; step.RetryIntervals = [5, 30]; })
    .Then<NotifyInvoiceJob>(), ct);
```

- **A chain is a stored graph**: each step has its own status, retries, result and log [tq-chains].
- **Fan-out and join**: `ThenMany` starts branches; `ThenAfterAll`, `ThenAfterAnyFailed`,
  `ThenAfterAnyFailedOrCancelled` and `ThenAfterAllCompleted` run after every branch has settled [tq-chains].
- **Results**: a child reads the committed result of its direct parent. Results of branches are not combined
  [tq-requests] [tq-chains].
- **Retry from a step**: after the chain has settled, `RetryFromAsync` runs a step and what follows it again
  without calling the completed steps before it [tq-progress].
- The graph is fixed when it is created; a recurring chain copies its template for each occurrence [tq-recurring].
- Not found: a wait for an external event, a timer inside a chain, a loop or a branch on data. A chain is a static
  graph, not a workflow in code (inferred).

## 7. Deploying a changed version while jobs are stored

- Function names are the stored identity, so a renamed method with an explicit name keeps working; a renamed class
  without one does not [tq-functions] [tq-registration].
- **Changed request type**: the stored fingerprint no longer matches. The job is reported as contract drift and is
  not run until its payload is updated. The documentation asks to inspect pending jobs before the rollout
  [tq-requests] [tq-handler].
- **Deployment fencing**: each host computes a fingerprint of the TickerQ version, the functions with their
  contracts and the seeds. A host with a new fingerprint takes over, and hosts of the previous deployment stop
  taking work at that moment. A rolled-back build takes over once no newer node has run for 30 seconds [tq-config].
- The price: during a rolling deployment that changes any contract, only the new nodes work (inferred).

## 8. Operating it

- **Dashboard**: part of the product, under the same license. Startup is refused without authentication unless
  anonymous access is chosen explicitly. It can use the host's own users and policies, and has roles [tq-auth].
- **Retention** is off by default, so finished jobs stay forever; windows can be set for succeeded, failed,
  cancelled and skipped jobs [tq-retention].
- **Telemetry**: an activity source and a meter named `TickerQ`. The trace of the enqueuing request is not stored
  with the job [tq-otel].
- **Promises** are checks for work that was never scheduled: rows of a query that must get a successful job within
  a time limit, with optional automatic repair [tq-promises].

## 9. Testing

- In-memory storage without further setup, a replaceable `ITickerClock`, and `RunNowAsync` with
  `WaitForCompletionAsync`. The clock does not move the scheduler's polling, and a licensed host is needed to run
  jobs in a test [tq-progress].

## 10. NativeAOT, trimming, source generation

- The scheduler, the dashboard, the Redis provider and the telemetry support NativeAOT, with JSON metadata supplied
  by the application. **The EF Core and MongoDB providers do not** [tq-aot]. TickerQ on PostgreSQL is thus not
  available to a NativeAOT application (inferred).

## 11. What Elarion should take, and what not (inferred)

Take:

- **A lease per job with a fencing token**, checked by every write of the worker: result, progress, renewal.
- **A separate counter for lost leases**, so a job that kills its process stops after a few restarts.
- **A stable function name** as identity, generated dispatch, one typed payload.
- **The chain vocabulary**: outcome joins that wait for all branches, results committed with the step, and a retry
  from a step that does not repeat what succeeded.
- **The trace gap as a warning**: store the trace context with the job.

Do not take:

- **The product itself.** A license certificate that blocks execution cannot be the default of a reusable
  framework.
- **EF Core as the only way to PostgreSQL.** It closes the NativeAOT host tier.
- **Retry delays in memory, and limits per host only.** Both belong in the row and in the claim query.
- **Stopping all old nodes when any contract changes.** An old node can decline only the jobs whose contract it
  does not know.
- **Unbounded history as the default**, and tables for features that are not used.

## Could not verify

- Prices of the paid subscription: the portal page is a script application whose content was not readable.
- How long a job that was added by another process waits in practice; the 30 seconds follow from the settings.
- How many tables 10.6 creates: the page that counts 18 describes the 5.x line.

## Sources

[tq-release]: https://github.com/Arcenox-co/TickerQ/releases/tag/v10.6.0
[tq-repo]: https://github.com/Arcenox-co/TickerQ/tree/v10.6.0
[tq-licensing]: https://github.com/Arcenox-co/TickerQ/blob/v10.6.0/LICENSING.md
[tq-license-doc]: https://tickerq.net/docs/getting-started/licensing
[tq-changelog]: https://tickerq.net/docs/changelog
[tq-functions]: https://tickerq.net/docs/guides/defining-jobs
[tq-registration]: https://tickerq.net/docs/guides/function-registration
[tq-requests]: https://tickerq.net/docs/guides/requests-results
[tq-ef]: https://tickerq.net/docs/entity-framework
[tq-staging]: https://tickerq.net/docs/entity-framework/transactional-scheduling
[tq-reliability]: https://tickerq.net/docs/guides/reliability
[tq-cancel]: https://tickerq.net/docs/guides/job-lifecycle
[tq-scheduler]: https://tickerq.net/docs/guides/scheduler
[tq-late]: https://tickerq.net/docs/guides/schedule-policies/late-starts
[tq-progress]: https://tickerq.net/docs/guides/progress-retries-testing
[tq-chains]: https://tickerq.net/docs/guides/job-chaining
[tq-recurring]: https://tickerq.net/docs/guides/recurring-chains
[tq-config]: https://tickerq.net/docs/guides/configuration
[tq-auth]: https://tickerq.net/docs/dashboard/authentication
[tq-retention]: https://tickerq.net/docs/guides/retention
[tq-otel]: https://tickerq.net/docs/opentelemetry
[tq-promises]: https://tickerq.net/docs/guides/promises
[tq-aot]: https://tickerq.net/docs/guides/native-aot
[tq-provider]: https://github.com/Arcenox-co/TickerQ/blob/v10.6.0/src/TickerQ.EntityFrameworkCore/Infrastructure/BasePersistenceProvider.cs
[tq-handler]: https://github.com/Arcenox-co/TickerQ/blob/v10.6.0/src/TickerQ/Src/TickerExecutionTaskHandler.cs
