---
type: Research note
title: "Hangfire: durable jobs, retries and continuations on PostgreSQL"
description: "How Hangfire 1.8 and the community PostgreSQL storage store, claim, retry and recover background jobs, what is paid, what does not work on PostgreSQL, and what a durable job queue in Elarion should take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Hangfire: durable jobs, retries and continuations on PostgreSQL

Scope: what Hangfire offers for durable one-off jobs and multi-step work, read with PostgreSQL as the store. It is
input for the design of a durable job queue and durable workflows in Elarion and decides nothing. Companion notes:
[Quartz.NET](2026-12-16-quartz-net-durable-work.md) and [TickerQ](2026-12-16-tickerq-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the official documentation, the pricing page, and the source
code and issues of the first-party repositories. Each claim carries the key of its source; the keys resolve to the
URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note, not a statement of a source.
Nothing was executed. "Could not verify" lists what was looked for and not confirmed.

Versions read:

- **Hangfire.Core** 1.8.25 (2026-08-28) [hf-release], source at tag `v1.8.25`.
- **Hangfire.PostgreSql** 1.21.1 (2026-02-11), source on `master` at commit `d5db9cb` (2026-12-08), slightly newer
  than the release [pg-repo].
- **Documentation**: docs.hangfire.io, "latest".

## 1. What it is

- A background job library for .NET: the application enqueues method calls, and servers inside any process of the
  application take them from shared storage and run them [hf-methods].
- Core is LGPL v3, or a commercial license [hf-license]. The paid editions are Startup (500 USD per organization
  and year, adds Hangfire.Pro and Redis), Business (1,500 USD, adds Hangfire.Ace) and Enterprise (4,500 USD)
  [hf-pricing].
- **Batches** are in Hangfire.Pro [hf-batches]. **Mutexes, semaphores and rate limits** are in Hangfire.Ace
  [hf-throttling].
- **The PostgreSQL storage is a community project**, not a product of the Hangfire company: LGPL v3, in its own
  GitHub organization [pg-repo].
- Maintenance: both repositories had commits in December 2026 [hf-repo] [pg-repo]. An open issue of 2026-11-20
  reports that concurrent job creation became several times slower, with failures, after storage version 1.21,
  which moved to Dapper.AOT [pg-431].

## 2. Programming model

```csharp
public class EmailSender(IMailer mailer)
{
    [AutomaticRetry(Attempts = 5)]
    [Queue("mail")]
    public Task Send(Guid messageId, CancellationToken ct) => mailer.SendAsync(messageId, ct);
}

var id = BackgroundJob.Enqueue<EmailSender>(x => x.Send(messageId, CancellationToken.None));
BackgroundJob.Schedule<EmailSender>(x => x.Send(messageId, CancellationToken.None), TimeSpan.FromDays(1));
BackgroundJob.ContinueJobWith<AuditLog>(id, x => x.Record(messageId));
```

- A job is any public method. There is no job interface and no registration; the call is an expression tree that is
  taken apart when it is enqueued [hf-methods].
- What is stored: the type name with namespace and assembly, the method name, the parameter types and the argument
  values as JSON [hf-methods] [hf-invocation]. The JSON library is Newtonsoft.Json [hf-invocation].
- The documentation asks for small arguments (an id, not an entity) and for methods that can safely run again
  [hf-best].

## 3. Storage and delivery

- **Tables** in schema `hangfire`: `job`, `state`, `jobparameter`, `jobqueue`, `server`, `lock`, `set`, `hash`,
  `list`, `counter`, `aggregatedcounter`, `schema`. The storage runs its own numbered install scripts at start
  unless `PrepareSchemaIfNecessary` is false [pg-repo] [pg-options].
- **Claim**: one `UPDATE jobqueue SET fetchedat = NOW()` on a row chosen with `FOR UPDATE SKIP LOCKED LIMIT 1`,
  where `fetchedat` is null or older than the invisibility timeout. One job per statement, committed at once
  [pg-queue].
- **Wake-up**: polling every 15 seconds by default. `EnableLongPolling` adds LISTEN/NOTIFY on the channel
  `new_job`; it is off by default and holds a separate connection for each waiting fetch [pg-options] [pg-queue].
- **Lease**: an invisibility timeout of **30 minutes, fixed by default**. `UseSlidingInvisibilityTimeout` turns it
  into a lease that the worker renews every fifth of the timeout; acknowledging and renewing then check the
  `fetchedat` the worker wrote, which works as a fencing token [pg-options] [pg-fetched]. With the default, a job
  that runs longer than 30 minutes becomes visible to a second worker while the first still runs (inferred).
- **Distributed locks** are rows in `lock`, removed as expired after 10 minutes, not renewed, and waited for by
  polling [pg-lock].
- **Enqueue in the application's transaction**: the storage joins an ambient `System.Transactions` transaction
  (`EnableTransactionScopeEnlistment`, on by default) [pg-options] [pg-storage]. Nothing in the read code accepts
  an `NpgsqlTransaction`, so an application that opens an ordinary transaction gets a second, independent commit
  (inferred). A collaborator's comment says otherwise for EF Core [pg-400]; see "Could not verify".
- **Semantics**: at least once. The worker removes the queue row after the state change, and its comments state
  that a job runs at least once [hf-worker].

## 4. Retries, delays, priorities, limits, de-duplication

- **Retries**: on by default for every job, 10 attempts, with a delay that grows with the fourth power of the
  attempt number plus a random part. Attempts, delays, exception filters and the final action (fail or delete) are
  settings of the attribute [hf-retry].
- **Delays**: a scheduled job sits in a sorted set; a poller moves due jobs to their queue, every 15 seconds by
  default [hf-delay] [hf-server-options].
- **Queues and priorities**: named queues per server [hf-queues]. On PostgreSQL the order between queues is the
  **alphabetical order of their names** [pg-queue]. There is no priority per job.
- **Concurrency**: a worker count per server, by default five times the processor count and at most 20
  [hf-server-options]. No cluster-wide limit in Core.
- **Per key**: `DisableConcurrentExecution("order:{0}", timeout)` takes a distributed lock from inside the running
  job: it occupies a worker while it waits, then throws [hf-disable]. The paid mutex reschedules instead of
  waiting, but is described as best effort, and is supported on SQL Server, Pro.Redis and in-memory storage, **not
  on PostgreSQL** [hf-throttling].
- **De-duplication** of one-off jobs: none found in Core. Only recurring jobs have an id chosen by the application
  [hf-recurring].
- **Recurring jobs missed in downtime**: the default `MisfireHandlingMode.Relaxed` creates one job however many
  occurrences were missed; `Strict` creates one for each; `Ignorable` creates none [hf-misfire].

## 5. Long-running jobs

- **Cancellation**: a `CancellationToken` parameter is filled in at run time. It fires on server shutdown and when
  the job's state changes, for example when an operator deletes it; the state is checked every 5 seconds
  [hf-cancel] [hf-server-options].
- **Shutdown**: the server waits 15 seconds by default [hf-server-options]. An interrupted job goes back to the
  queue and starts from the beginning [hf-cancel].
- **Crash**: the job runs again after the invisibility timeout, so with the PostgreSQL defaults up to 30 minutes
  later (inferred from [pg-options]).
- **Progress and checkpoints**: none in Core. A job that must resume has to store its own position (inferred).

## 6. Multi-step work

- **Continuations** (Core): `ContinueJobWith(parentId, call, options)` runs after the parent succeeded, was
  deleted, or reached any final state [hf-cont-options]. The result of the parent can be passed on [hf-cont].
- **Batches** (Pro): create many jobs atomically, continue when all have finished, nest them, cancel them. The
  documentation lists SQL Server, Pro.Redis and in-memory as supported storages, **not PostgreSQL** [hf-batches].
- No workflow with its own state, no memoised steps and no wait for an external event were found in the read pages.
  Fan-out and join on PostgreSQL is therefore application code (inferred).

## 7. Deploying a changed version while jobs are stored

- The stored identity is the CLR type and method. By default the assembly-qualified name is written; a simpler
  serializer without version and a custom type resolver can be configured [hf-typehelper].
- A renamed or moved type or method, or a changed parameter list, no longer resolves. The load error is recorded on
  the job, which then fails like a job whose code threw [hf-invocation] [hf-worker].
- Arguments are matched by position to the stored parameter types [hf-invocation], so adding a parameter breaks
  stored calls unless the old overload is kept (inferred).
- Changes of Hangfire's own format are gated by a compatibility level that the application raises after all servers
  are upgraded [hf-upgrade].

## 8. Operating it

- **Dashboard** in Core, free: jobs by state, retries, recurring jobs, servers; requeue and delete. Only local
  requests are allowed by default; remote access needs an authorization filter, and a read-only mode exists
  [hf-dashboard] [hf-local].
- **Retention**: succeeded and deleted jobs expire after one day by default, failed jobs are kept until someone
  acts [hf-dashboard-ret].
- **Telemetry**: a search of the Core source at 1.8.25 found no `ActivitySource` and no `Meter` [hf-repo].

## 9. Testing

- Code that enqueues takes `IBackgroundJobClient`; the documentation shows a mock that checks the created `Job` and
  its state [hf-tests]. The job itself is a plain method.
- A first-party in-memory storage runs the real server without a database [hf-inmemory].

## 10. NativeAOT, trimming, source generation

- Not supported. In an issue about it a maintainer calls it planned but a very large amount of work [hf-2478].
  Expression trees, type names and Newtonsoft.Json are the reasons visible in the code (inferred).
- No source generator was found in the repository [hf-repo].

## 11. What Elarion should take, and what not (inferred)

Take:

- The **`SKIP LOCKED` claim with a timestamp as fencing token**. It is small, fits one PostgreSQL, and is proven.
- **Retries on by default** with a growing, jittered delay stored as a due time, so that a wait holds no worker.
- **Failed jobs stay, succeeded jobs expire.** That split is what makes an operator's list useful.
- **Local-only or explicitly authorized** operator access, never open by default.

Do not take:

- **A fixed lease.** Thirty minutes is too long after a crash and too short for a long job. Use a short, renewed
  lease.
- **Type and method names as identity, positional arguments.** A handler needs a stable name that survives a
  rename, and one named payload type.
- **Ambient transactions.** The enqueue should go through the SQL session that already is the unit of work; this is
  the clearest advantage available over Hangfire on PostgreSQL.
- **Locks taken inside the running job** for per-key serialization. The claim query should skip a busy key, so that
  no worker waits.
- **A core feature that does not work on the main database.** Fan-out and limits must work on PostgreSQL.

## Could not verify

- Whether `Enqueue` inside an explicit EF Core or Npgsql transaction (no `TransactionScope`) commits with it. The
  code reads only the ambient transaction; a collaborator's comment claims it works [pg-400]. Nothing was run.
- The cause of the slowdown in [pg-431], and whether a later storage version fixes it.
- The current versions of Hangfire.Pro and Hangfire.Ace, whose sources are not public.

## Sources

[hf-release]: https://github.com/HangfireIO/Hangfire/releases/tag/v1.8.25
[hf-repo]: https://github.com/HangfireIO/Hangfire/tree/v1.8.25
[hf-license]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/LICENSE.md
[hf-pricing]: https://www.hangfire.io/pricing/
[hf-methods]: https://docs.hangfire.io/en/latest/background-methods/index.html
[hf-best]: https://docs.hangfire.io/en/latest/best-practices.html
[hf-delay]: https://docs.hangfire.io/en/latest/background-methods/calling-methods-with-delay.html
[hf-recurring]: https://docs.hangfire.io/en/latest/background-methods/performing-recurrent-tasks.html
[hf-cancel]: https://docs.hangfire.io/en/latest/background-methods/using-cancellation-tokens.html
[hf-batches]: https://docs.hangfire.io/en/latest/background-methods/using-batches.html
[hf-tests]: https://docs.hangfire.io/en/latest/background-methods/writing-unit-tests.html
[hf-throttling]: https://docs.hangfire.io/en/latest/background-processing/throttling.html
[hf-queues]: https://docs.hangfire.io/en/latest/background-processing/configuring-queues.html
[hf-dashboard]: https://docs.hangfire.io/en/latest/configuration/using-dashboard.html
[hf-upgrade]: https://docs.hangfire.io/en/latest/upgrade-guides/upgrading-to-hangfire-1.8.html
[hf-invocation]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/Storage/InvocationData.cs
[hf-typehelper]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/Common/TypeHelper.cs
[hf-worker]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/Server/Worker.cs
[hf-retry]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/AutomaticRetryAttribute.cs
[hf-disable]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/DisableConcurrentExecutionAttribute.cs
[hf-misfire]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/MisfireHandlingMode.cs
[hf-server-options]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/BackgroundJobServerOptions.cs
[hf-cont]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/ContinuationsSupportAttribute.cs
[hf-cont-options]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/JobContinuationOptions.cs
[hf-local]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/Dashboard/LocalRequestsOnlyAuthorizationFilter.cs
[hf-dashboard-ret]: https://github.com/HangfireIO/Hangfire/blob/v1.8.25/src/Hangfire.Core/JobStorage.cs
[hf-inmemory]: https://github.com/HangfireIO/Hangfire.InMemory
[hf-2478]: https://github.com/HangfireIO/Hangfire/issues/2478
[pg-repo]: https://github.com/hangfire-postgres/Hangfire.PostgreSql
[pg-queue]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/d5db9cb/src/Hangfire.PostgreSql/PostgreSqlJobQueue.cs
[pg-options]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/d5db9cb/src/Hangfire.PostgreSql/PostgreSqlStorageOptions.cs
[pg-lock]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/d5db9cb/src/Hangfire.PostgreSql/PostgreSqlDistributedLock.cs
[pg-fetched]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/d5db9cb/src/Hangfire.PostgreSql/PostgreSqlFetchedJob.cs
[pg-storage]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/blob/d5db9cb/src/Hangfire.PostgreSql/PostgreSqlStorage.cs
[pg-400]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/issues/400
[pg-431]: https://github.com/hangfire-postgres/Hangfire.PostgreSql/issues/431
