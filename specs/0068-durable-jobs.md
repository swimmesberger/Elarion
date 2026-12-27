---
type: Specification
title: "Spec 0068: durable jobs"
description: "A command handler marked [Job] can be enqueued: the job commits with the caller's data, runs once at a time per key on any node, is retried, survives a restart on PostgreSQL and SQLite, and can be followed, cancelled and run again; it replaces the in-memory one-off jobs."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T10:00:00Z }
status: stable
---
# Spec 0068: durable jobs

## Intent

The published page [Runtime jobs](../docs/capabilities/scheduling/runtime-jobs.mdx) is the baseline: a one-off job
lives in the memory of one process and is lost with it. After this change a developer marks a command handler with
`[Job]` and enqueues the command. The job exists exactly when the data that caused it does, runs on any node, is tried
again after a failure or a crash, and never runs twice at the same time for the same thing. Recurring jobs
(`[ScheduledJob]`) and integration events stay as they are; [spec 0069](0069-schedules-and-node-timers.md) then moves
recurring jobs onto this store.

```csharp
[Job("stacks.deploy", WhenWaiting = WhenWaiting.Merge, OnInterrupted = OnInterrupted.Fail)]
[JobKey("stack", nameof(Command.StackId))]
[NoTransaction]
public sealed class DeployStack(…) : IHandler<DeployStack.Command, Result<Unit>> { … }

await jobs.EnqueueAsync(new DeployStack.Command { StackId = id }, ct);
```

## User scenarios

### A command leaves work behind that cannot get lost (P1)

- Given a command that stores an invoice and enqueues the mail for it, when the command commits, then the job runs and
  finds the invoice.
- Given the same command, when it fails or rolls back after the enqueue, then no job exists.
- Given a committed job that has not started, when every process is stopped and started again, then the job runs.
- Given a job enqueued for Friday, when Friday comes, then it runs, and not before.

### A job's data changes once, whatever crashes (P1)

- Given a job whose handler runs in the command transaction, when the process dies at any moment of the run, then after
  the next run its data was changed exactly once.
- Given a `[NoTransaction]` job, when the process dies after the handler called another system, then the handler runs
  again with the same job id.
- Given a worker that lost its lease and finishes late, when its handler completes, then its data changes are rolled
  back and the job's state stays that of the newer run.

### A failure is retried when that can help (P1)

- Given a job whose handler throws, when it is due again, then it runs again, with a growing delay, up to its number of
  attempts, and then ends as failed with the last error.
- Given a job whose handler answers a business-rule error, then it ends as failed after one attempt.
- Given a job that answers that it wants to run again in five minutes, then it runs again after five minutes.

### Work on one thing runs one at a time (P1)

- Given a running deployment of stack 42, when a backup of stack 42 with the same key scope is due on another node,
  then it starts only after the deployment ended, and a deployment of stack 43 starts at once.
- Given a deployment of stack 42 that waits, when another is enqueued under `Merge`, then one job waits and carries the
  merged command.
- Given the same under `Keep`, then the waiting job stays; under `Replace`, then it carries the newer command and due
  time.
- Given a queue limited to one job per node, when three of its jobs are due on one node, then one runs, and jobs of
  other queues are not held up.

### Work that must not start again unasked (P1)

- Given a running job with `OnInterrupted.Fail`, when its process dies, then the job ends as interrupted and does not
  run.
- Given the same job still waiting, when the process restarts, then it runs.
- Given an interrupted job, when someone runs it again, then it waits and runs like a new one.

### Following and stopping a job (P2)

- Given the id an enqueue returned, when the application asks for the job on any node, then it gets its state, its
  attempts, its due time and its last error.
- Given a waiting job, when it is cancelled, then it never runs.
- Given a job running on another node, when it is cancelled, then its cancellation token is cancelled, and the job
  ends as cancelled when the handler stops for it.

### A new version is deployed while jobs wait (P2)

- Given a waiting job that only the new version knows, when an old node looks for work, then it leaves the job alone
  and a new node runs it.
- Given a job whose name changed, when the handler lists the former name, then jobs stored under it run.

### Testing (P2)

- Given a test that sends a command, then it can assert which jobs the command enqueued, and run all that are due,
  without waiting for a worker.

## Requirements

### Declaring

- **FR-001**: `[Job("name")]` on the handler of a command MUST make the command enqueueable with `IJobs.EnqueueAsync`,
  without any other attribute on the handler.
- **FR-002**: The build MUST reject an empty or malformed job name (`ELJOB001`) and two jobs of one compilation that
  share a name or a former name (`ELJOB002`).
- **FR-003**: The host MUST refuse to start when composed modules declare two jobs that share a name or a former name.
- **FR-004**: The build MUST reject `[Job]` on anything but the handler of a command that is a class (`ELJOB003`).
- **FR-005**: The build MUST reject an enqueue of a command whose handler in the same compilation has no `[Job]`
  (`ELJOB004`).
- **FR-006**: An enqueue the build cannot judge MUST throw, naming the command, when no handler with `[Job]` takes it.
- **FR-007**: The build MUST reject `[Job]` together with `[Idempotent]` or with a declared authorization requirement,
  and say that a job has no caller (`ELJOB005`).
- **FR-008**: `[JobKey(scope, member)]` MUST accept the same scopes and member types as `[Exclusive]`, with at most one
  member, and the build MUST reject anything else (`ELJOB006`). A handler MUST have at most one `[JobKey]`, which the
  compiler enforces.
- **FR-009**: The build MUST reject `WhenWaiting.Merge` on a command that does not implement `IMergeableJob<TSelf>`
  (`ELJOB007`).

### Enqueueing

- **FR-010**: A job enqueued inside a unit of work MUST become visible to workers exactly when that unit of work
  commits, and MUST NOT exist when it rolls back.
- **FR-011**: A job enqueued outside a unit of work MUST be stored when the call returns.
- **FR-012**: An enqueue MUST accept either a due time or a delay, and MUST reject both together.
- **FR-013**: An enqueue MUST answer the job's id and whether the job was created, or a waiting one was kept, replaced
  or merged.
- **FR-014**: `WhenWaiting.Keep`, `Replace` and `Merge` MUST leave at most one waiting job per tenant, name and key, also
  under concurrent enqueues; without a `[JobKey]` the rule holds for the tenant and the job name. A job that waits under
  a former name of the job counts as one of that job, here and in FR-032 and FR-042, and MAY wait under the present name
  from then on. A job of one tenant MUST NOT be kept
  for, replaced by or merged into a job of another.
- **FR-015**: `Keep` MUST keep the waiting job's command and give it the earlier of the two due times.
- **FR-016**: `Replace` and `Merge` MUST give the waiting job the newer due time and a fresh number of attempts.

### Running

- **FR-017**: A job MUST run through the same pipeline as any other call of its handler, as an application call
  without a user, inside the tenant and under the trace that enqueued it.
- **FR-018**: A job MUST NOT start before its due time.
- **FR-019**: A job MUST NOT start while another job with the same key runs, on any node.
- **FR-020**: A worker MUST leave a job alone whose name its application does not know, and SHOULD log a warning that
  names such jobs once they are overdue.
- **FR-021**: The database work of a job that runs in the command transaction MUST take effect exactly once.
- **FR-022**: A `[NoTransaction]` job MUST run at least once, with the same `IJobContext.JobId` in every attempt.
- **FR-023**: `IJobContext` MUST be injectable into every handler and tell whether the handler runs as a job.
- **FR-024**: Waiting jobs of one queue SHOULD start in the order of their due times.
- **FR-025**: A queue MUST NOT run more jobs than its limit per node and its limit across nodes allow, and a changed
  limit MUST apply without a restart.
- **FR-026**: A node MUST be able to enqueue without running jobs.
- **FR-027**: The worker SHOULD log a warning when a job holds the command transaction for longer than 30 seconds.

### Failing, crashing and stopping

- **FR-028**: An exception, an internal error and a `concurrency.*` conflict MUST be retried; every other failed
  result MUST end the job as failed.
- **FR-029**: Without a policy a job MUST get ten attempts, with delays that start at ten seconds, double up to one
  hour and are randomized; `[Job(Retry = …)]` MUST apply the named resilience policy's attempts, delays and timeout
  instead.
- **FR-030**: A handler MUST be able to answer `AppError.RetryAfter(delay)`, which sets the next due time.
  Whether it uses up an attempt, how long a job may wait this way and what it does to the queue is specified in
  [spec 0092](0092-a-job-postponed-by-a-busy-service.md), which replaces the first version of this requirement.
- **FR-031**: A job that waits for its retry MUST NOT occupy a worker, its queue's limit or its key.
- **FR-032**: A job that would wait again, for a retry, a postponement or after an interruption, while a newer one waits under `Keep`,
  `Replace` or `Merge` MUST end as superseded, and under `Merge` its command MUST first be merged into the newer one.
- **FR-033**: A job whose process died MUST be taken over by any other process that knows it, or by the same
  application after its restart, within two minutes. A job whose process lives but could not record how the run ended,
  because the database was away, MUST run again by the same rules once the database is back. One job that cannot be
  moved MUST NOT keep the others from running, and neither may a transaction of the application that is still open: such
  a job MUST stay as it is until the transaction ends.
- **FR-034**: A run that was taken over MUST NOT change the job's state afterwards.
- **FR-035**: A worker that cannot renew its lease SHOULD cancel the tokens of its running jobs before another process
  may take them over.
- **FR-036**: A job of a process that still runs SHOULD NOT be taken over while another transaction keeps the database
  busy.
- **FR-037**: With `OnInterrupted.Retry` an interrupted run MUST NOT use up an attempt, and the job MUST end as
  interrupted after its process died three times.
- **FR-038**: With `OnInterrupted.Fail` a run cut off by a dead process or a shutdown MUST end the job as interrupted.
- **FR-039**: At shutdown the worker MUST start no further job and cancel the running ones' tokens after a grace
  period, ten seconds by default.

### Following and stopping

- **FR-040**: `IJobs.GetAsync(id)` MUST answer the job's state (waiting, running, succeeded, failed, interrupted,
  cancelled or superseded), attempts, due time, start, end and last error, on every node.
- **FR-041**: `IJobs.CancelAsync(id)` MUST answer whether the job was cancelled, asked to stop, or had already ended.
- **FR-042**: `IJobs.RetryAsync(id)` MUST let a failed, interrupted or cancelled job wait again with a fresh number of
  attempts, whose number in `IJobContext.Attempt` starts at 1 again, and MUST refuse when a newer one waits under `Keep`,
  `Replace` or `Merge`.
- **FR-051**: Called in a tenant, `GetAsync`, `CancelAsync` and `RetryAsync` MUST answer for a job of another tenant, or
  of none, as for an id that does not exist, also when all tenants share one database.
- **FR-043**: Cancelling and retrying inside a unit of work MUST take effect when it commits.
- **FR-044**: Ended jobs MUST be deleted after a retention period, by default seven days for succeeded, cancelled and
  superseded ones and ninety days for failed and interrupted ones.

### Composition

- **FR-045**: Jobs MUST work on PostgreSQL and on SQLite, with and without Entity Framework Core, and under a store per
  tenant.
- **FR-046**: Referencing `Elarion.Jobs` in a host with a SQL database MUST be enough to enqueue and run jobs.
- **FR-047**: A host that composes a job without `Elarion.Jobs` or without a SQL database MUST refuse to start, naming
  the job.
- **FR-048**: Each attempt MUST be recorded as a trace span, the counts of ended and retried jobs and the duration of
  their attempts as metrics by job name, and the counts of waiting and started ones and their delay by queue.
- **FR-049**: The test support MUST list enqueued jobs and run the due ones on request, with the test's clock.
- **FR-050**: `IJobScheduler.EnqueueAsync`, `ScheduleAsync` and `CancelJobAsync`, `IScheduledJob<TPayload>` and
  `ScheduledJobOptions` MUST be removed; recurring jobs and the cancellation of one run MUST keep working unchanged.

## Success criteria

- **SC-001**: In the Billing sample no invoice mail is lost when the process is killed at any point after the invoice
  was stored.
- **SC-002**: The sample's background mail takes fewer lines than before, with no after-commit callback around it.
- **SC-003**: A test that kills workers at random while 1,000 jobs run on two nodes ends with every transactional job's
  effect present exactly once.
- **SC-004**: An application can replace a hand-written queue that has one running and one merged waiting job per key
  without a table or a background service of its own.

## Out of scope

- Workflows: steps, waiting for signals, compensation.
- Progress, a stored cursor for long loops, log lines of a job.
- Operations, commands and pages for operating jobs, changes to many jobs at once among them; this spec gives the
  application the calls to build them.
- A job's result value: what a handler returns beside success or failure is not kept.
- Strict order per key, priorities, batches and fan-out.
- Recurring jobs on this store: [spec 0069](0069-schedules-and-node-timers.md).
- Encrypting the stored command, and validating it when it is enqueued rather than when it runs.

## Decisions

- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a durable job is a command handler
  that runs later, and a schedule enqueues it.
