---
type: Specification
title: "Spec 0071: durable primitives"
description: "Three small additions to jobs, for PostgreSQL first: an enqueue that happens once per key, the waiting job of a key found and cancelled without its id, and a commit that wakes the workers of other nodes."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T20:00:00Z }
status: stable
---
# Spec 0071: durable primitives

## Intent

[Spec 0068](0068-durable-jobs.md) is the baseline: a job is stored with the caller's data and runs once at a time per
key. A caller that may be called twice, such as a webhook, still has to remember whether it enqueued. A deadline that is
no longer needed can only be cancelled by a job id that somebody stored. And a job that one node commits waits for
another node's next poll. After this change the first two are one call each, and the third happens by itself. The hand-out
to tenants ([spec 0070](0070-jobs-across-tenants.md)), [durable objects](0072-durable-objects.md) and later workflows are
built from them, so nothing has to solve them again.

```csharp
// Once: the provider may send this webhook five times.
await jobs.EnqueueAsync(new BookPayment.Command(payment.Id), new JobOptions { OnceKey = $"stripe:{evt.Id}" }, ct);

// A deadline: one waiting job per order. Enqueue again to move it, cancel it without knowing its id.
await jobs.EnqueueAsync(new CancelUnpaidOrder.Command(orderId), new JobOptions { DueAt = deadline }, ct);
CancelWaitingOutcome outcome = await jobs.CancelWaitingAsync<CancelUnpaidOrder.Command>(orderId, ct);
```

## User scenarios

### The same request arrives twice (P1)

- Given a command that enqueues with a once-key, when it runs twice, then there is one job, and the second enqueue answers
  that job's id and says that it was already there.
- Given the first job has already ended, when the same key is enqueued again, then no job is added.
- Given two nodes that enqueue the same key at the same moment, then there is one job.
- Given a command that enqueued and then rolled back, when it runs again, then its job is added.
- Given two jobs of different names with the same once-key, then there are two.
- Given an enqueue that was merged into a job that runs in 30 days, when the same key comes again after 31 days, then no
  job is added.
- Given a deployment that renames a job, when an old and a new node enqueue the same key, then there is one job.

### A deadline is moved or no longer needed (P1)

- Given a job that waits under a key, when a command cancels by the same key, then the job never runs, and the caller
  never had to store an id.
- Given the command that cancels rolls back, then the job still waits.
- Given the job already runs, when it is cancelled this way, then the run goes on, and the answer says that it runs.
- Given a page that shows the deadline, when a command has just moved it and not yet committed, then the page does not wait
  and shows the old time.
- Given a job that may wait many times under one key, when a developer cancels it by key, then the build says that the
  key does not name one job.
- Given a deadline enqueued before the job was renamed, then it is still found by its key.

### A web node enqueues, a worker node runs (P1)

- Given web nodes that run no jobs and one worker node on PostgreSQL, when a web node commits a job that is due, then the
  worker node starts it at once and not at its next poll.
- Given the wake-up gets lost because a connection broke, then the job starts at the next poll.
- Given the enqueue rolls back, then nobody is woken.

## Requirements

### Once

- **FR-001**: An enqueue with `JobOptions.OnceKey` MUST add at most one job for the same job, tenant and key, also when
  enqueues run at the same time on several nodes, for as long as the store keeps the job that took the command.
- **FR-002**: A repeated enqueue MUST answer the id of that job and `EnqueueOutcome.AlreadyEnqueued`, and MUST change
  neither its command nor its due time.
- **FR-003**: FR-001 and FR-002 MUST also hold when the first enqueue was kept for, replaced or merged into a job that
  already waited, and when the job has a new name and lists the old one in `Aliases`.
- **FR-004**: A rollback MUST make the key free again.
- **FR-005**: The documentation MUST say that a once-key ends with the retention of its job, and how that differs from
  `[Idempotent]`, which repeats the answer of a command.

### The waiting job of a key

- **FR-006**: `IJobs.FindWaitingAsync<TCommand>(key)` MUST answer the waiting job of that command with that key, or
  nothing, without waiting for another transaction.
- **FR-007**: `IJobs.CancelWaitingAsync<TCommand>(key)` MUST cancel that job when the caller's unit of work commits, and
  MUST answer whether it was cancelled, runs, or does not exist. It MUST NOT stop a job that runs.
- **FR-008**: The build MUST reject both for a job declared with `WhenWaiting.Add`, and for a key whose type is not that of
  the job's `[JobKey]` (`ELJOB012`). Where the build cannot judge, the call MUST throw.
- **FR-009**: Both MUST see only jobs of the caller's tenant, and MUST find a job stored under a former name.

### Waking up

- **FR-010**: On PostgreSQL a job that is due when its enqueue commits MUST wake the workers of other nodes when the
  enqueuing node cannot run it, so that one with room starts it without waiting for its polling interval.
- **FR-011**: A lost wake-up MUST NOT lose a job or delay it by more than a polling interval.
- **FR-012**: A host on PostgreSQL MUST get this without registering anything, and MUST be able to turn it off.
- **FR-013**: A node MUST NOT need more than one additional connection for it, however many tenant stores there are.

### Composition

- **FR-014**: All of this MUST come with `Elarion.Jobs` and work on PostgreSQL, with and without Entity Framework Core,
  under a store per tenant and under NativeAOT. The once-key and the waiting job of a key MUST also work on SQLite, where
  jobs already run (spec 0068, FR-045): they are statements on the tables of the job store. The wake-up is for PostgreSQL
  only; on SQLite the workers keep polling, and the published page MUST say so.

## Success criteria

- **SC-001**: The hand-out to tenants, the alarm of a durable object and the deadline of an order are built on these calls,
  without a table of due times or a background loop of their own.
- **SC-002**: With enqueuing and running on different nodes, half of the due jobs on an idle PostgreSQL start within
  50 milliseconds of the commit.

## Out of scope

- A once-key that outlives its job, and one across several jobs.
- Finding or cancelling waiting jobs by anything but their key. Changing many jobs at once belongs to operating.
- The cursor of a long job (`SaveAsync` and `LoadAsync` in [durable work](../docs/durable-work.md), 3.5).

## Decisions

- [ADR-0225](../docs/decisions/0225-the-job-row-is-the-one-durable-wake-up.md): the job row is the one durable wake-up.
- [ADR-0224](../docs/decisions/0224-tenancy-builds-on-jobs.md): tenancy builds on jobs.
