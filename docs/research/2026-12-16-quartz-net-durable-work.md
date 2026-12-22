---
type: Research note
title: "Quartz.NET 4: durable one-off jobs, continuations and cluster recovery on PostgreSQL"
description: "How Quartz.NET 4.10 stores, claims, retries and recovers one-off and recurring jobs on PostgreSQL, how it joins an application transaction, how far its continuations go, and what a durable job queue in Elarion should take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Quartz.NET 4: durable one-off jobs, continuations and cluster recovery on PostgreSQL

Scope: what Quartz.NET offers for durable one-off jobs and multi-step work, read with a clustered PostgreSQL store.
It is input for the design of a durable job queue and durable workflows in Elarion and decides nothing. Companion
notes: [Hangfire](2026-12-16-hangfire-durable-work.md) and [TickerQ](2026-12-16-tickerq-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the documentation in the first-party repository, which is
also the source of the website, the release pages and the source code. Each claim carries the key of its source;
the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note, not a
statement of a source. Nothing was executed. "Could not verify" lists what was looked for and not confirmed.

Versions read:

- **Quartz.NET 4.10.0** (2026-12-11) [qz-release], documentation and source at tag `v4.10.0`. Version 4.0.0 is of
  2026-09-03, and a minor version followed every one to two weeks [qz-releases]. Statements about 3.x do not apply
  here.
- Numbers such as "(4.6)" name the minor version that the documentation gives for a feature.

## 1. What it is

- A job scheduler library: jobs, triggers that say when they fire, and a store, in memory or in a database. Several
  processes on one database form a cluster without a leader [qz-ops].
- License Apache-2.0 [qz-license]. No paid edition was found.
- 4.x needs .NET 10 or later; 3.x is kept for older frameworks, with 3.22.14 also of 2026-12-11 [qz-migration]
  [qz-releases].
- Very actively maintained: about ten minor versions in three months [qz-releases]. That also means a young 4.x
  line with frequent schema scripts (inferred; see section 7).

## 2. Programming model

```csharp
public sealed record SendInvoice(string CustomerId, decimal Amount);

public sealed class SendInvoiceJob : IJob<SendInvoice>
{
    public ValueTask Execute(IJobExecutionContext context, SendInvoice input, CancellationToken ct = default)
        => default;
}

var firing = await scheduler.ScheduleJob<SendInvoiceJob, SendInvoice>(
    invoice, TimeSpan.FromDays(7), OneOffJobOptions.Replacing($"invoice-{invoice.CustomerId}"), ct);
// firing.TriggerKey, firing.FirstFireTimeUtc, firing.Outcome: Created, Replaced or Kept
```

- A one-off job is **one durable job row per job type plus one trigger row per call** [qz-oneoff].
- The input is stored as JSON under the job-data key `QRTZ_JOB_INPUT` [qz-data]. The job is stored by its type name
  in `QRTZ_JOB_DETAILS.JOB_CLASS_NAME` [qz-trouble].
- A caller can trigger a job and wait for its outcome (4.9); in a cluster this reads the stored history
  [qz-outcomes].

## 3. Storage and delivery

- **PostgreSQL is first-party** (`UsePostgres`) [qz-stores]. The `QRTZ_*` tables hold job details, triggers with a
  table per trigger kind, fired triggers, scheduler state, locks, and optionally history [qz-db].
- **Schema**: by default the store validates the schema at start and refuses to run on an old one; creating it if
  missing is opt-in [qz-stores]. SQL scripts per minor version and an EF Core migrations package exist [qz-ops]
  [qz-ef].
- **Claim**: since 4.6 a round of jobs that may run concurrently claims each trigger row with a compare-and-swap on
  its fire time and fires in the same transaction, without a cluster lock. The lock row `TRIGGER_ACCESS` is still
  taken for serial jobs, overlap policies, cluster-wide limits, contention and nodes older than 4.6 [qz-ops].
- **Wake-up**: the node that schedules signals its own loop. A trigger written by another process is found when the
  idle loop asks again, after up to `IdleWaitTime`, 30 seconds by default [qz-leader] [qz-config]. No LISTEN/NOTIFY
  and no `SKIP LOCKED` was found in the source [qz-repo].
- **Crash detection is per node, not per job**: nodes check in every 7.5 seconds, and a peer declares a node failed
  about 15 seconds after its last check-in, by comparing with its own clock. Clocks must therefore agree [qz-ops]
  [qz-best].
- **Semantics**: **at most once by default**. A firing that was cut short by a crash runs again only when the job
  requests recovery, which makes it at least once [qz-best].
- **Enqueue in the application's transaction**: with `AcceptEnlistedTransactions`, the application hands over its
  own connection and transaction, from EF Core, Dapper or plain ADO.NET [qz-stores]:

```csharp
using (scheduler.EnlistTransaction(tx.GetDbTransaction()))
{
    await scheduler.ScheduleJob(job, trigger);
    await tx.CommitAsync();
}
```

- An ambient `TransactionScope` alone is not enough, which the documentation warns about [qz-stores].

## 4. Retries, delays, priorities, limits, de-duplication

- **Retries are opt-in**: a fixed, exponential or explicit policy per trigger, per job type or as a default. The
  wait is stored on the trigger, so it survives a restart and holds no thread [qz-retry].
- **Priority** is per trigger and orders triggers due at the same time [qz-triggers].
- **Queues**: execution groups. A node can serve only some groups (4.6), and a limit can apply per node or to the
  **whole cluster**; a cluster limit is exact, at the price of the lock [qz-groups] [qz-ops].
- **Per key**: a limit for every group that starts with a prefix, such as `tenant:` [qz-groups]. With the limit 1
  this is serialization per key (inferred). `[DisallowConcurrentExecution]` works per job, cluster-wide, and holds
  the trigger back instead of blocking a worker [qz-best].
- **De-duplication** by name while a firing is pending: `Throw` (default), `Replace` (debounce), `Keep` (idempotent
  enqueue), `KeepEarlier`. The store decides, so two nodes cannot both create it. Uniqueness for a period after the
  job ran is not covered [qz-oneoff].
- **Missed occurrences** follow a misfire instruction per trigger. The default fires once now and then resumes for
  cron schedules; firing every missed occurrence or none are the alternatives [qz-best].

## 5. Long-running jobs

- **Progress**: `context.ReportProgress(percent, message)`, stored and shown in the dashboard; log lines can be
  captured into the history [qz-progress].
- **Cancellation**: an interrupt reaches the node that runs the job, also from another node (4.6) [qz-ops].
- **Shutdown**: a job stopped by shutdown can be handed back to the cluster with
  `RecoverFiringsCancelledByShutdown` (4.4), which is off by default [qz-retry] [qz-config].
- **No lease to lose**: a job may run for hours while its node checks in [qz-ops]. A stalled node that is wrongly
  declared dead can cause a second, parallel run of a recoverable job [qz-ops].
- **Checkpoints**: none during a run. `[PersistJobDataAfterExecution]` saves job data only after a firing
  [qz-best].

## 6. Multi-step work

- **Continuations** (4.2): a trigger stored with `StartAfter(parentTriggerKey, condition)` waits in the state
  `Awaiting` until the parent's firing ends, then is released or discarded by outcome: success, failure,
  cancellation, veto or any [qz-cont].
- The store holds the wait, and the parent's completion settles it **in the same transaction**. A discard cascades
  to the continuations behind it. A parent that does not exist is refused, as is a loop [qz-cont].
- A gap: when the node running a one-shot parent dies, recovery deletes that parent, and its continuations are
  parked in `Error`, except those that wait for any outcome [qz-cont].
- Not found: fan-out with a join, passing a parent's result to a child, waiting for an external event, a workflow
  instance with state. The dashboard page says it is a scheduler console and not a workflow tool [qz-dashboard].

## 7. Deploying a changed version while jobs are stored

- **Renamed job type**: the stored name no longer resolves and the trigger goes to the state `ERROR`. The fix is an
  alias from the old name to the new type, in code or configuration, or an SQL update. The alias suits a rolling
  deployment [qz-trouble].
- **Changed payload**: the documentation calls an application's own stored types a versioning commitment: a renamed
  property can make the job throw months after the deployment [qz-data]. No upgrade hook or version field was
  found.
- **Upgrading Quartz**: run the SQL script first, then roll the nodes. Nodes of different minor versions work
  together, and newer features wait until the old nodes are gone [qz-ops].

## 8. Operating it

- **Dashboard**: `Quartz.Dashboard`, free: jobs, triggers, cluster, history, timeline, agenda, live logs and an
  action log. Startup fails unless the host chooses an authorization policy or explicitly allows anonymous access;
  it has a read-only mode [qz-dashboard]. The same operations exist as an HTTP API [qz-http].
- **History**: kept in memory by default, 24 hours and 2,000 entries; `UseExecutionHistory()` stores it in the
  database with a retention sweep [qz-dashboard] [qz-ops]. A finished one-off trigger is deleted from the store
  [qz-oneoff], so without history nothing records that it ran (inferred).
- **Telemetry**: an activity source and a meter, both named `Quartz`, in the main package [qz-otel].

## 9. Testing

- The documentation describes levels from calling the job class to running against a real store, computes fire
  times without waiting, and uses `TimeProvider` for the clock [qz-testing].

## 10. NativeAOT, trimming, source generation

- `Quartz` and seven side packages declare `IsAotCompatible`; canary applications are published natively and run on
  every pull request. They use a SQLite store; the PostgreSQL schema package has no native canary [qz-aot].
- An application registers its job types, the database driver and the JSON metadata of its inputs [qz-aot].
- A source generator turns `[QuartzJob]`, `[CronTrigger]` and `[SimpleTrigger]` into `AddDeclaredJobs()`, and an
  analyzer checks cron literals at build time [qz-attributes] [qz-compile].

## 11. What Elarion should take, and what not (inferred)

Take:

- **Enqueue in the caller's own database transaction**, and wake the local loop only after the commit. Elarion can
  do it without a ceremony, because its SQL session already is the unit of work.
- **The conflict vocabulary** `Throw`, `Replace`, `Keep`, `KeepEarlier` and an outcome that tells the caller which
  one happened.
- **Retry waits stored as a due time**, and **group limits with a cluster scope**, by prefix for "one at a time per
  customer".
- **Continuations settled in the parent's completion transaction**, with explicit outcomes and a refusal of unknown
  parents.
- **Aliases for renamed jobs**, and an error state that an operator can reset.
- **Schema validated at start.** Elarion's migration stream per package already covers the scripts.

Do not take:

- **At most once as the default for enqueued work.** It fits recurring jobs; a queue that silently drops a job when
  a node dies surprises its users.
- **Node-level check-in as the only lease.** A lease with a token per job makes a wrong takeover harmless to the
  job's own record, and it compares times on the database clock only.
- **A type name as identity.** A stable name in the attribute makes the alias the exception.
- **Thirty seconds of latency for a job written by another node.** LISTEN/NOTIFY with polling as the fallback is
  available on PostgreSQL.
- **The breadth**: trigger kinds, calendars, listeners and job stores are the product of a general scheduler.

## Could not verify

- Whether the PostgreSQL store has been run under NativeAOT: the published canaries use SQLite [qz-aot].
- Throughput on PostgreSQL. The operations page has numbers of its own; nothing was measured here.
- Whether any 4.x API passes a parent's result to a continuation. None was found in the pages read.

## Sources

[qz-release]: https://github.com/quartznet/quartznet/releases/tag/v4.10.0
[qz-releases]: https://github.com/quartznet/quartznet/releases
[qz-repo]: https://github.com/quartznet/quartznet/tree/v4.10.0
[qz-license]: https://github.com/quartznet/quartznet/blob/v4.10.0/docs/license.md
[qz-migration]: https://www.quartz-scheduler.net/documentation/quartz-4.x/migration-guide.html
[qz-ops]: https://www.quartz-scheduler.net/documentation/quartz-4.x/operations.html
[qz-config]: https://www.quartz-scheduler.net/documentation/quartz-4.x/configuration/reference.html
[qz-db]: https://www.quartz-scheduler.net/documentation/quartz-4.x/db/index.html
[qz-ef]: https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/entity-framework-core.html
[qz-oneoff]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/one-off-job.html
[qz-outcomes]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/job-outcomes.html
[qz-cont]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/job-continuations.html
[qz-retry]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/retrying-failed-jobs.html
[qz-progress]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/progress-and-execution-logs.html
[qz-leader]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/external-leader.html
[qz-aot]: https://www.quartz-scheduler.net/documentation/quartz-4.x/how-tos/trimming-and-native-aot.html
[qz-data]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-data-map.html
[qz-stores]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/job-stores.html
[qz-groups]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/execution-groups.html
[qz-triggers]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/more-about-triggers.html
[qz-testing]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/testing.html
[qz-attributes]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/declaring-jobs-with-attributes.html
[qz-compile]: https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/compile-time-checks.html
[qz-dashboard]: https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/dashboard.html
[qz-http]: https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/http-api.html
[qz-otel]: https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/opentelemetry-integration.html
[qz-best]: https://www.quartz-scheduler.net/documentation/best-practices.html
[qz-trouble]: https://www.quartz-scheduler.net/documentation/troubleshooting.html
