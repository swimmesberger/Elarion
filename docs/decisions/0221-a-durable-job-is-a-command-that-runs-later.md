---
type: Architecture Decision Record
title: "ADR-0221: A durable job is a command handler that runs later, and a schedule enqueues it"
description: "[Job] on a command handler makes the command enqueueable: the job is a row written in the caller's unit of work, in a store of its own on PostgreSQL or SQLite, marked done in the handler's own transaction, leased per worker process; [Schedule] on the same handler enqueues it by the clock, [NodeTimer] on a method repeats work of one process in memory, and both replace [ScheduledJob]; the outbox stays for events."
status: stable
---
# ADR-0221: A durable job is a command handler that runs later, and a schedule enqueues it

- Status: Accepted
- Date: 2026-12-17
- Related: [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (application calls),
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (framework stores on the SQL session),
  [ADR-0147](0147-transaction-declaration-and-repeated-runs.md) (repeated runs of an aborted transaction),
  [ADR-0156](0156-a-command-may-name-what-excludes-it.md) (`[Exclusive]`),
  [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) (work in every store)
- Supersedes: [ADR-0025](0025-distributed-scheduler-coordination.md) (both the claims for recurring jobs
  and the planned one-offs on the outbox; its scale positioning stays in `AGENTS.md`)
- Amends: [ADR-0123](0123-after-commit-work.md) (a job is the durable form of after-commit work)
- Amended by: [ADR-0252](0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md) (decision 7:
  `JobError.RetryAfter` postpones the job and uses up no attempt),
  [ADR-0260](0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md) (decision 12: claims of
  jobs without a key, in queues without a limit across nodes, run side by side) and
  [ADR-0324](0324-a-node-timer-takes-the-services-of-a-run-as-parameters.md) (proposed; decision 10: the method of a node timer takes
  services as parameters)

## Context

The scheduler keeps a one-off job in the memory of one process. A restart loses it, no other node knows it, and a job
enqueued inside a command can run before the command commits. ADR-0025 planned durable one-offs as messages of the
outbox and named when a store of their own would be right: when volume, run time or per-job behaviour outgrow the
shared pipeline.

The [survey of nine consuming applications](../research/2026-12-16-durable-work-in-consuming-applications.md) says this
is the normal case. Their work runs for minutes to hours, must not run twice at the same time for one thing, is
cancelled by a person, and must sometimes not start again after a crash. One of the nine has an outbox, and three run on
SQLite, where the outbox does not exist. Each wrote its own substitute. [Durable work](../durable-work.md) compares
eighteen other projects and proposes jobs first and workflows on top; this ADR decides the jobs.

## Decision

1. **A job is a command handler.** `[Job("invoices.sendEmail")]` on the handler of an `ICommand` makes the command
   enqueueable with `IJobs.EnqueueAsync(command)`. There is no job base class and no payload type. The run goes through
   the handler's whole pipeline as an application call without a user.
   - The name is required and is what the store keeps; a renamed job lists its former names in `Aliases`.
   - A handler needs neither `[Handler]` nor a route to be a job, and may have them.
   - A requirement declared on the handler (`[RequirePermission]`) would refuse every run, because an application call
     still checks declared requirements (ADR-0141) and a job has no user. It is a build error, and so is
     `[Idempotent]`, whose key only a caller has.

2. **Enqueueing writes a row in the caller's unit of work**, on the SQL session (ADR-0145). The job exists exactly when
   the caller's data does. A worker that has not seen the commit has not seen the job.

3. **Jobs get a store of their own, `Elarion.Jobs`**, for PostgreSQL and SQLite, with its own migration stream. The
   outbox keeps events: a fact for any number of consumers. A job is one instruction to one handler.

4. **The handler's transaction marks the job done.** A stage directly inside the transaction updates the job row after
   the handler succeeded, guarded by the attempt number; when the row no longer belongs to this attempt, everything
   rolls back. The database work of a job therefore takes effect once. A `[NoTransaction]` handler is marked done
   after it returned and runs at least once; `IJobContext.JobId` is the same in every attempt and serves as the
   idempotency key towards another system.

5. **The lease belongs to the worker process, not to the job.** A process has a random id and one row it renews. A
   running job names its worker and its attempt number, and every later write of the job checks that number. Attempts
   are counted when the job is claimed, so a job that kills its process is counted too.
   - **A takeover has two steps**: one sweep marks a worker whose lease expired as suspected, a later one takes its jobs
     when the lease is still not renewed.

6. **What excludes and what replaces is declared on the handler**, not passed by each caller:
   - `[JobKey("stack", nameof(Command.StackId))]`: no two running jobs share a key, across nodes and across jobs that
     name the scope. Scope and member follow `[Exclusive]`, with at most one member.
   - `WhenWaiting` says what an enqueue does when a job of the same name and key already waits: `Add` (the default),
     `Keep`, `Replace` or `Merge`. `Merge` calls a static method the command implements.
   - A job that would wait for its retry while a newer one waits under such a rule ends as *superseded*.

7. **A failure is retried when trying again can help**: an exception, `ErrorKind.Internal`, and the conflicts the
   framework itself reports for concurrent work (`concurrency.*`). Every other failed result is final. Ten attempts, ten
   seconds doubling to an hour with jitter, or the named `[ResiliencePolicy]`. Between attempts the job is a waiting row
   and occupies no worker.

8. **`OnInterrupted` decides about a run that was cut off** by a dead process or a shutdown: `Retry`, the default, or
   `Fail`, which ends the job as *interrupted*. A lost worker is not a failure of the job and has a count of its own;
   after three, the job ends as interrupted too.

9. **A schedule enqueues a job, and nothing else.** `[Schedule(Cron = …, TimeZone = …)]` or `[Schedule(Every = …)]`
   stands beside `[Job]` on the handler. From there on it is a job like any other: one store, one set of states, one
   way to retry, cancel and test.
   - The schedule is a row of its own per job, which holds the time up to which it was handled. Each worker computes the
     next time from that and from its own code, so a changed schedule needs no migration and a rolling deployment no
     agreement.
   - Runs of one schedule never overlap, at most one waits, and after a downtime one run catches up. These are rules,
     not options.
   - A local time that the clock change skips runs at the next valid time.

10. **Work of one process is not a job.** `[NodeTimer("5m")]` on a method repeats it in memory, on every node, without a
    name, a retry, a history or a cron expression.

11. **`[ScheduledJob]` and the in-memory scheduler are removed**, with `IJobScheduler`, `IScheduledJob<TPayload>`, the
    inspector, the occurrence claims and the package `Elarion.Scheduling.PostgreSql`. Work after a commit that may be
    lost has `IAfterCommit`.

12. **Workers poll**, and the node that enqueued wakes its own worker after the commit. One claim runs at a time per
    database.

**Nobody chooses "durable".** The question a developer answers is whose work it is. The application's work is a command
handler, and it is durable; one process's work is a method, and durability would be useless, because what it works on
dies with the process. Each attribute compiles only on its own kind. What no compiler sees is the application's work
written as a timer method: there only the missing cron expression, name and retry point to the other attribute.

## Evidence

Two experiments with plain SQL on one machine; neither is a load test.

- **A lease per job loses work.** Renewing it updates the row a transactional job must update to finish. On PostgreSQL
  18.7 a handler under repeatable read or serializable then failed with "could not serialize access due to concurrent
  update", and its data was rolled back. With the lease on the worker's row both levels succeeded. A worker
  that had been given up updated no row when it finished late.
- **A takeover in one step runs a live job twice on SQLite.** SQLite has one writer, so a transaction longer than the
  lease keeps a healthy worker from renewing. With two workers on one file, the waiting sweep got in before the waiting
  renewal in four of five runs. With two steps it did in none of ten, and a dead worker's jobs were still taken over.

## Consequences

- Enqueue, the job's data and its completion are in the application's own commits. No after-commit callback, polling for
  a commit or recovery command is needed around a job.
- One handler serves a user, a job and, later, a workflow step, with the same validation, telemetry and tests.
- **The removal breaks every application with a recurring or one-off job.** A payload class becomes the command, a job
  method the handler. A one-method cleanup gains an empty command and a `Result`, and loses the unit of work it opened
  by hand. An application without a database has timers and no jobs.
- A recurring run survives a crash, is retried with a delay that occupies nobody, and is visible and cancellable from
  every node. `Every = "1d"` counts from the last run, where a fixed rate today starts anew with each process.
- Twelve options of `[ScheduledJob]` become four. An application that relied on running occurrences of one job side by
  side, or on catching up every missed one, has to enqueue those jobs itself.
- **Under a store per tenant a schedule runs once in each tenant's store.** Work for the whole application, beside the
  tenants, has no durable place there in the first version.
- A rolling deployment that changes a schedule can start one extra run, because old and new nodes each follow their
  code.
- **External effects are at least once**, and no design changes that. The handler needs a guard or the job id.
- **A key excludes starts, not a run that nobody can reach.** A worker cut off from the database cancels its jobs before
  others may take them over; a handler that ignores its token can then still overlap with the next run.
- A transactional job holds its transaction as long as it runs. On SQLite that blocks every other write, so long work
  belongs in a `[NoTransaction]` handler; the worker warns.
- A dead worker's jobs start again after about a minute, not at once.
- A job enqueued on another node's behalf waits up to one polling interval.
- The claim is serial. At the tier Elarion targets this is enough: with ten nodes one database starts 2,700 to 3,200
  jobs per second ([plan 0068](../../specs/0068-durable-jobs.plan.md), "With the cheaper claim"), and an application
  beyond it needs a dedicated engine.
- The command is stored as JSON for as long as the job is kept. Its members are a stored contract: a waiting job of an
  older version must still be readable.

## Rejected alternatives

- **`Durable = true` on one attribute.** The reader cannot tell from a schedule whether it survives a crash, and the
  default is wrong for someone. Elsa, whose scheduler is in memory unless configured, shows where that leads
  ([note](../research/2026-12-16-elsa-durable-work.md)).
- **Keeping `[ScheduledJob]` beside `[Job]`**, as the first draft of this ADR had it. Two kinds of job would share a
  word and differ in store, states, retry, cancellation and tests. Of 22 recurring jobs in the surveyed applications,
  21 are the application's work.
- **The schedule as properties of `[Job]`** (`[Job("x", Cron = "…")]`). Shorter by a line, but the schedule also stands
  on a workflow, and it is the one part an operator pauses.
- **The next run as a waiting job**, without a row for the schedule. A start by hand under `Keep` or `Replace` would
  then move or overwrite the next scheduled run. Temporal also keeps the schedule apart from what it starts and calls
  that more flexible than its older cron property ([note](../research/2026-12-16-temporal-durable-work.md)).
- **Overlap and catch-up policies.** Temporal has six of the first. None of the surveyed jobs uses more than one.

- **Jobs as outbox messages** (ADR-0025, phase 2). The outbox delivers one group at a time per node under one lease
  for the batch, so an encode of an hour delays every event. It has no key, limit, cancellation or delay, and does not
  run on SQLite. Adding them makes a job store inside the outbox.
- **A library.** Quartz.NET is the closest and runs an enqueued job at most once by default; Hangfire stores type names;
  MassTransit 9 and TickerQ are commercial. None marks a job done in the handler's own transaction on both databases.
- **A lease per job**: see Evidence. It is also one write per job and interval instead of one per process.
- **An open transaction as the lease**, as NServiceBus does: simple and exact for short work, but it holds a connection
  for the whole run of a long one, and a claim cannot count the attempt.
- **A leader** that assigns jobs: a failover protocol for what one short claim does.
- **The key and the duplicate rule as options of each enqueue.** More flexible, and one caller that forgets the key runs
  two deployments of one stack. They are properties of the work.
- **`[Exclusive]` as the key.** It holds a lock for a transaction, so it cannot mean anything on a `[NoTransaction]`
  handler, which is what long jobs are; there it would hold for jobs and silently not for direct calls. It still works
  on a transactional job, beside the key.
- **A `Keep` rule that ignores a job waiting for its retry.** Two waiting jobs of one kind would then exist, the state
  the rule exists to prevent.
- **Retrying every failed result.** A refused business rule would be refused ten times.
- **Running a job as the user who enqueued it.** The user's rights may be gone when it runs, and their claims would have
  to be stored. The job was decided by a command that was authorized; the user's id is kept for the audit trail.
- **Keeping the in-memory one-offs beside the durable ones.** Two ways to enqueue, of which one forgets, is how the
  applications lost work.
- **`NOTIFY` to wake other nodes.** It needs a package per driver, as the settings have, for at most one polling
  interval on a job that its own node did not take. It can be added without changing the contract.
- **PostgreSQL first, SQLite later.** Three of nine applications would keep their own queue, and the two-step takeover
  would have been found after the store had shipped.

## References

- [Durable work](../durable-work.md), the proposal this decides a part of, with a research note per project.
- [Spec 0068](../../specs/0068-durable-jobs.md), durable jobs, and its [plan](../../specs/0068-durable-jobs.plan.md).
- [Spec 0069](../../specs/0069-schedules-and-node-timers.md), schedules and node timers, and its
  [plan](../../specs/0069-schedules-and-node-timers.plan.md).
