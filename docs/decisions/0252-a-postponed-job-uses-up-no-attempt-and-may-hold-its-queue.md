---
type: Architecture Decision Record
title: "ADR-0252: A postponed job uses up no attempt, waits a limited time in all, and may hold its queue"
description: "JobError.RetryAfter postpones a job instead of failing an attempt: the job waits for the delay without using up one of its attempts, the sum of its delays is bounded by [Job(MaxPostponed)], a day by default, after which the next postponement ends it as failed; holdQueue: true also stops every node from starting a job of its queue in its store for the delay; the state stays Waiting and JobInfo.Postponement says why; the same on PostgreSQL and SQLite; amends ADR-0221."
status: stable
---
# ADR-0252: A postponed job uses up no attempt, waits a limited time in all, and may hold its queue

- Status: Accepted
- Date: 2026-12-21
- Amends: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (decision 7: which answers are failures)
- Amended by: [ADR-0315](0315-a-released-contract-is-kept-until-somebody-takes-it-back.md) (a second reason to wait
  without using up an attempt: the node cannot read the message)
- Related: [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first, SQLite second)

## Context

A handler that answers `JobError.RetryAfter(delay)` makes its job wait for exactly that delay, and the attempt counts
as failed. The answer exists for another system that said it is busy and for how long, and nothing about the job is
wrong then. A job that calls a rate-limited service through a long backlog is told so again and again: a batch of a
thousand images sent to a shared AI gateway, which allows each caller a few waiting requests and answers more with
`429` and `Retry-After`, ends with images failed after their ten attempts that were never wrong. Lowering the queue's
`AcrossNodes` limit to the gateway's limit per caller avoids most `429`s, but a gateway whose budget runs out answers
`429` for hours.

The store already counts a job's starts (`attempt`, also the fence of its writes), its failed attempts (`failures`,
compared with its attempts) and its lost runs (`losses`) apart. An interrupted run, a paused queue and a workflow run's
wait already make a job wait without a failure. What is missing is an answer of the handler that does the same.

A second effect follows from the first. When one job of a backlog is told "busy", the next job of its queue starts at
once and is told the same, so every waiting job calls the busy service once per delay, and a service may count the
refused calls against the caller.

[Postponing a job in other job engines](../research/2026-12-21-postponing-a-job-in-other-job-engines.md) compares five
engines: Oban, River and BullMQ do not count such an answer and do not bound it; Sidekiq Enterprise bounds it by a count
of its own that lasts about a day; Temporal counts it and bounds the total time; only BullMQ holds back the rest of the
queue.

## Decision

1. **`JobError.RetryAfter` postpones the job.** The job waits for the delay, and the attempt is no failed attempt:
   the job's retries, its state and its telemetry do not count it. It is the only form; there is no second answer that
   counts. A postponed job is a waiting job for every rule: it occupies no worker, place or key, can be cancelled and
   found by its key, falls under `Keep`, `Replace` and `Merge`, and ends as superseded when it would wait while a newer
   job of its key waits under one of them. A delay below one second waits one second. Two rules differ from a job that
   waits for its retry, because the service said when to come back: an enqueue under `Keep` does not make the job due
   earlier, and the next time of its schedule is covered by it instead of taking its place.

2. **A limit on the time in all bounds it.** `[Job(MaxPostponed = "3d")]` says how long a job may be postponed for in
   all; one day when it says nothing. The time counted is the sum of the delays the job waited after each
   postponement, not the time it ran, waited for a retry, or waited for a place in its queue. A postponement that would
   take the sum past the limit ends the job as failed at once, with `job.postponed_too_long`, which names the limit and
   the reason the handler gave.

3. **What gives fresh attempts gives fresh time, and nothing else.** A retry by an operator and a new command under
   `Replace` or `Merge` start the sum again. A takeover after a crash, a run cut off by a shutdown, a failed attempt and
   `Keep` keep it.

4. **A handler may hold its queue.** `JobError.RetryAfter(delay, message, holdQueue: true)` postpones the job and, in
   the transaction that writes the end of its attempt, stops every node from starting a job of the queue the job waits
   in, in the job's store, until the delay has passed. A later hold extends an earlier one and never shortens it; a hold
   lasts no longer than the holding job's `MaxPostponed`; it stops no running job and refuses no enqueue;
   `jobs.queues.resume` ends it as it ends a pause. It is per store, as a pause is. Nothing is held unless the handler
   asks.

5. **The state stays `Waiting`, and the job says why.** `JobInfo.Postponement` holds whether the job waits now because
   of its last postponement, how often and how long in all it was postponed, its limit and the handler's reason.
   `LastError` stays the error of the last failed attempt, so a postponed job that never failed has none.
   `jobs.queues.list` answers until when a queue is held and why. The attempt's outcome is `postponed`, without an error
   status.

6. **SQLite gets all of it.** A postponement is columns of the job's row, and a hold is a row beside the pauses that the
   claim reads by its key; both work on SQLite with the same behaviour, so nothing is refused there (ADR-0226).

## Consequences

- A batch through a busy service finishes when the service answers again, as long as it answers within a day per job,
  or the job's own limit.
- With `holdQueue`, a busy service receives no more calls per delay than the queue has places across nodes, however
  long the backlog. Without it, each waiting job calls it once per delay, which is right when the jobs of the queue call
  different services or callers.
- **A handler that answered `RetryAfter` to count a failure changes behaviour.** The jobs have not reached `main`, so no
  released application depends on it; the published page, spec 0068 (FR-030) and the existing test change with the
  code. An application that wants a failure with a delay of its own returns an internal error and names a policy.
- In a store that tenants share, a hold holds every tenant's jobs of the queue. That is right for one service account
  of the application and wrong for a service account per tenant, where the handler does not hold the queue.
- `JobInfo.Attempts` goes on counting starts, so a job that was postponed three hundred times shows three hundred and
  one; the postponement count says why.
- A hold ends within a polling interval, one second by default; no node is woken for it.
- The claim reads the holds in the statements it already sends, so a host that never holds a queue sends nothing more.
- The row of a job gains four columns, and each job stream a table: one migration step each.

## Rejected alternatives

- **A second answer beside a counting `RetryAfter`** (`JobError.Busy` or `JobError.Postpone`). It keeps an answer
  that counts a failure but waits a delay of the handler's choosing, and neither of the uses the page names for
  `RetryAfter` (a busy service, a file not there yet) is a failure. Two answers that differ only in whether
  attempts count would be chosen by which one a developer finds first, and `RetryAfter`, named after the header it
  handles, would keep producing the failures this change removes.
- **No bound**, as Oban, River and BullMQ have. A job that a service keeps busy would wait for ever, and no operator
  would see it end. Oban's own example caps snoozes in user code.
- **A count of postponements**, as Sidekiq Enterprise has. Its meaning depends on the delay, which the other service
  chooses: a hundred postponements are two minutes at one second and four days at an hour.
- **The job's retention.** Retention deletes jobs that ended, and a waiting job is never deleted; tying the limit to it
  would either delete waiting work or never end it.
- **A deadline from the first postponement.** A long job that saves its state and is told "busy" once in a while
  between hours of progress would fail for the hours it ran, not for the minutes it waited.
- **The time until the next start**, instead of the delay asked for. It counts the backlog of the queue, its limits and
  its holds, which say nothing about the service, and it depends on the load of the nodes.
- **Counted attempts once the limit is passed**, as Sidekiq Enterprise falls back to ordinary retries. The job would
  then end at the limit plus up to ten attempts with their delays, an end nobody can state.
- **A state of its own** (`Postponed` or `Busy`). Every rule of waiting jobs (the claim, the unique index of a waiting
  job per key, `Keep`, `Replace`, `Merge`, the cancel of a waiting job, the search by key) would have to name two states.
  A state says where a job stands, not why it waits.
- **Holding the queue on every postponement.** The default queue holds jobs that call different services, and a store
  that tenants share holds jobs that may call one service with different accounts.
- **A hold of a service named across queues** (`holdFor: "ai-gateway"`). A new name that no queue, limit or pause
  knows. The queue is already the unit of limits and pauses, and the page tells an application to give the jobs that
  call one service a queue of their own. Revisable if one queue per service proves too coarse.
- **A rate limit on the queue** (so many starts per period, as BullMQ's static limiter and Oban Pro offer). It needs
  the service's budget in advance, and a budget that runs out at a time the service decides is told only by its answer.
  It can be added beside this without changing the answer.
- **A wake-up of the other nodes at the end of a hold.** Some node would need a timer per hold, for at most one
  polling interval.

## References

- [Spec 0092](../../specs/0092-a-job-postponed-by-a-busy-service.md), a job postponed by a busy service, and its
  [plan](../../specs/0092-a-job-postponed-by-a-busy-service.plan.md).
- [Spec 0068](../../specs/0068-durable-jobs.md), durable jobs (FR-028 to FR-032).
- [Spec 0084](../../specs/0084-queue-choice-and-order.md), the queue chosen at enqueue and an order among queues.
- [Postponing a job in other job engines](../research/2026-12-21-postponing-a-job-in-other-job-engines.md).
