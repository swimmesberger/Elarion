---
type: Specification
title: "Spec 0092: a job postponed by a busy service"
description: "A job whose handler answers AppError.RetryAfter is postponed: it waits for the delay without using up one of its attempts, for at most a time it declares in all (a day by default), and it may hold its queue for that delay so that the queue's other jobs do not call the busy service meanwhile; operators see it as postponed, not as failed, on PostgreSQL and SQLite alike."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T20:00:00Z }
status: stable
---
# Spec 0092: a job postponed by a busy service

## Intent

[Spec 0068](0068-durable-jobs.md) and the published page [Durable jobs](../docs/capabilities/jobs.mdx#failures-and-retries)
are the baseline: a handler that answers `AppError.RetryAfter(delay)` makes its job wait for exactly that delay, and
the attempt counts as failed (FR-030 of spec 0068). That is wrong for the case the answer exists for. A service
that says "busy, come back in thirty seconds" has not found anything wrong with the job, yet a job that calls a
rate-limited service through a long backlog is told so again and again, and after its ten attempts it fails for
good. A batch of a thousand images sent to a shared AI gateway then ends with images failed that were never
wrong. After this change the answer **postpones** the job: it waits for the delay and uses up none of its
attempts. A limit of its own ends a job that has been postponed for too long in all, a day unless the job says
otherwise. The handler can also **hold its queue** for the delay, so that the queue's other jobs do not start
meanwhile, each only to be told the same thing. An operator sees a postponed job as waiting for a busy service,
not as a failure, and sees a held queue as held.

```csharp
[Job("images.describe", Queue = "ai-gateway", MaxPostponed = "3d"), NoTransaction]
public sealed class DescribeImage(IAiGateway gateway) : IHandler<DescribeImage.Command> {
    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var response = await gateway.DescribeAsync(command.ImageId, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return AppError.RetryAfter(response.RetryAfter ?? TimeSpan.FromSeconds(30),
                "The AI gateway is busy.", holdQueue: true);
        // …
        return Result.Success();
    }
}
```

```json
{ "Elarion": { "Jobs": { "Queues": { "ai-gateway": { "AcrossNodes": 4 } } } } }
```

## User scenarios

### A busy service uses up none of a job's attempts (P1)

- Given a job with the default retries whose handler answers `AppError.RetryAfter(30 seconds)` twelve times and then
  succeeds, then the job succeeds, and it waited thirty seconds after each of the twelve answers.
- Given a job that was postponed twenty times, when its handler then throws, then that is its first failed attempt
  and the job waits for its retry by its policy.
- Given a job whose handler answered `RetryAfter`, then while it waits it occupies no worker, no place in its queue's
  limits and not its key, and it can be cancelled, found by its key and kept for, replaced or merged into like every
  waiting job.
- Given a job that waits an hour after `RetryAfter`, when an enqueue under `Keep` asks for a run now, then the job is
  kept and still waits its hour.
- Given a run of a schedule that failed once and was then postponed, when the next time of the schedule comes due, then
  the waiting run covers it.
- Given a handler that answers `RetryAfter(TimeSpan.Zero)`, then the job waits one second.
- Given the same handler called directly, not as a job, then its caller gets an internal error, as before this change.

### A job does not wait for a busy service forever (P1)

- Given a job with the default limit that has been postponed for 23 hours and 58 minutes in all, when its handler
  answers `RetryAfter(5 minutes)`, then the job ends as failed at once, with the error `job.postponed_too_long`, whose
  message names the limit and the reason the handler gave.
- Given a job that declares `MaxPostponed = "3d"`, then it may be postponed for three days in all.
- Given a job that was postponed for ten hours, then ran for five hours and was postponed again, then its postponed
  time is ten hours and that delay, not the fifteen hours since its first postponement.
- Given `[Job("x", MaxPostponed = "soon")]` or a limit that is not more than zero, then the build reports `ELJOB015`.

### One busy answer holds back the queue (P1)

- Given a thousand jobs waiting in the queue `ai-gateway`, limited to four across nodes, when one that runs answers
  `RetryAfter(30 seconds, holdQueue: true)`, then no node starts a job of `ai-gateway` for thirty seconds, the three
  others that run go on, and enqueues into the queue are accepted.
- Given a held queue, when another of its jobs answers with a hold of sixty seconds, then the queue is held until the
  later of the two ends; a shorter hold never ends a longer one early.
- Given a held queue, when the hold ends, then its jobs start in the order of their due times, the postponed one among
  them, within about one polling interval on every node.
- Given a held queue, then the jobs of every other queue start as before.
- Given a job that answers `RetryAfter` without `holdQueue`, then the other jobs of its queue go on starting.
- Given a job whose limit is one day, when it answers with a hold of a week, then the queue is held for one day.
- Given a held queue, when an operator resumes it, then the hold ends and its jobs start at once; a paused queue whose
  hold ends stays paused.

### An operator tells a postponed job from a failed one (P1)

- Given a job that waits because its handler answered `RetryAfter`, when an operator lists or reads it, then it is
  `Waiting`, its postponement says that it waits because it was postponed, how often and for how long in all it was
  postponed, its limit and the reason the handler gave; its last error is that of its last failed attempt, or none.
- Given a job that waits for its retry after a failed attempt, then its postponement, if it has one, says that it does
  not wait because of it.
- Given a job that ended because it was postponed for too long, then it is `Failed` with the error
  `job.postponed_too_long`, and `jobs.retryMany` with that job's name and state retries it like any failed job.
- Given a held queue, when an operator calls `jobs.queues.list`, then the queue answers until when it is held and the
  reason the handler gave.
- Given the page of the Jobs module, then the list shows a postponed job as postponed, with the reason, and not as
  failed; the page of one job shows its postponement; the page of the queues shows a held queue with its end.
- Given the host's telemetry, then a postponed attempt is recorded as postponed, without an error status, and not as a
  failed attempt.

### What gives a job fresh time (P2)

- Given a postponed job whose process dies while it runs again, when another worker takes it over, then its postponed
  time is kept.
- Given a job under `Replace` or `Merge` that was postponed for five hours, when an enqueue gives it a new command,
  then it may be postponed for its whole limit again; under `Keep` its postponed time is kept.
- Given a job that failed or was interrupted after postponements, when an operator retries it, then it may be
  postponed for its whole limit again.
- Given a postponed job under `Keep`, `Replace` or `Merge`, when it would wait again while a newer job of its name and
  key waits, then it ends as superseded, and under `Merge` its command is first merged into the newer one.

### SQLite (P2)

- Given the scenarios above on SQLite, then they hold as on PostgreSQL.

### Testing (P2)

- Given a test that runs the due jobs, when a handler answers `RetryAfter`, then the attempt is reported as postponed,
  not as failed, and moving the test's clock past the delay makes the job due; a held queue starts nothing until the
  test's clock passes the hold.

## Requirements

### Postponing

- **FR-001**: A job whose handler answers `AppError.RetryAfter(delay)` MUST wait until the delay has passed, and the
  attempt MUST NOT count as a failed attempt: neither against the job's retries nor in what the job store, the
  operations or the telemetry report as failed.
- **FR-002**: A delay below one second MUST make the job wait one second.
- **FR-003**: A postponed job MUST be a waiting job for every rule that applies to one: it MUST NOT occupy a worker,
  a place in its queue's limits or its key, and cancelling, finding by key, `Keep`, `Replace`, `Merge` and the rule
  of superseded jobs (FR-032 of spec 0068) MUST apply to it as to a job that waits for its retry, with two exceptions
  that follow from FR-001: an enqueue under `Keep` MUST NOT make it due earlier, and the next time of its schedule
  MUST be covered by it, also when it failed before, instead of taking its place (FR-014 and FR-015 of spec 0069).
- **FR-004**: `JobInfo.Attempts` MUST go on counting every start of the job, a postponed one included, as it counts an
  interrupted run.
- **FR-005**: The error a handler answers with `RetryAfter` MUST stay an internal error for a caller that sends the
  command directly, not as a job.
- **FR-006**: The documentation of `AppError.RetryAfter` MUST say that it postpones the job and uses up no attempt,
  and name the limit of FR-007.

### The limit

- **FR-007**: `[Job]` MUST take `MaxPostponed`, a duration such as `"36h"` or `"3d"`, the time a job may be postponed
  for in all; without it the limit MUST be one day.
- **FR-008**: The build MUST report a `MaxPostponed` it cannot read, or one that is not more than zero (`ELJOB015`).
- **FR-009**: A job's postponed time MUST be the sum of the delays it waited after each `RetryAfter`, as FR-002 makes
  them; the time it ran, waited for a retry after a failure, or waited for a place in its queue MUST NOT count.
- **FR-010**: A `RetryAfter` that would make the job's postponed time exceed its limit MUST end the job as failed at
  once, with the error `job.postponed_too_long`, whose message names the limit and the reason the handler gave.
- **FR-011**: A retry by an operator (`IJobs.RetryAsync`, `jobs.retry`, `jobs.retryMany`) and a new command under
  `Replace` or `Merge` MUST give the job a fresh postponed time, as they give it a fresh number of attempts.
- **FR-012**: A takeover after a crash, a run cut off by a shutdown, a failed attempt and an enqueue under `Keep` MUST
  keep the job's postponed time.

### Holding the queue

- **FR-013**: `AppError.RetryAfter(delay, message, holdQueue: true)` MUST postpone the job as FR-001 says and, once
  the end of the attempt commits, MUST stop every node from starting a job of the queue the job waits in, in the job's
  store, until the delay has passed.
- **FR-014**: A hold MUST last no longer than the holding job's `MaxPostponed`, and MUST apply also when the same
  answer ends the job as failed by FR-010.
- **FR-015**: A hold of a queue that is already held MUST end at the later of the two ends.
- **FR-016**: A hold MUST NOT stop a job that runs, MUST NOT refuse an enqueue, and MUST NOT change a job's due time
  or postponed time other than the holding job's.
- **FR-017**: Once a hold has ended, the jobs of the queue SHOULD start within one polling interval, in the order of
  their due times.
- **FR-018**: `jobs.queues.resume` MUST end a queue's hold as well as its pause, under the same permission and the
  same rule for tenants; the end of a hold MUST NOT end a pause.
- **FR-019**: A hold MUST be stored, so that it holds across restarts of every node until it ends.
- **FR-020**: A hold MUST be per store, as a pause is: in a store that several tenants share it holds the jobs of
  every tenant in the queue, and under a store per tenant it holds the queue of one store only.
- **FR-021**: The worker's warning about overdue jobs MUST leave out the jobs of a held queue, as it leaves out those
  of a paused one.
- **FR-022**: A host whose jobs never hold a queue MUST NOT send more statements per claim than before this change.

### What an operator sees

- **FR-023**: `JobInfo` MUST carry a `Postponement` (`JobPostponement`) once the job was postponed since it last got
  a fresh postponed time, with whether the job waits now because of its last postponement (`Waits`), how often it was
  postponed (`Count`), its postponed time (`Total`), its limit as the answering node's build declares it (`Limit`,
  `null` for a job that build does not know) and the reason the handler gave last (`Reason`); and `null` otherwise.
- **FR-024**: A postponement MUST NOT change `JobInfo.LastError`, which MUST stay the error of the job's last failed
  attempt.
- **FR-025**: `jobs.list` and `jobs.get` MUST answer the postponement of each job, and `jobs.queues.list` MUST answer
  for each queue until when it is held (`heldUntil`) and the reason of its hold (`holdReason`), both empty when it is
  not held.
- **FR-026**: The client event `jobs.changed` MUST say whether a waiting job waits because of a postponement
  (`postponed`).
- **FR-027**: The page of the Jobs module MUST show a postponed job as postponed, with its reason and not as failed,
  in the list and on the page of the job, the job's postponed time beside its limit on the page of the job, and a
  held queue with the end and the reason of its hold on the page of the queues. Every new text MUST be a label under
  `jobs.*`.
- **FR-028**: `jobs status` SHOULD show a held queue with the end of its hold.
- **FR-029**: A postponed attempt MUST be recorded with the outcome `postponed` on
  `elarion.jobs.attempt.duration`, its span MUST NOT have an error status, and it MUST NOT be counted by
  `elarion.jobs.retried`; the attempts that postpone their job MUST be counted by name and queue.
- **FR-030**: The test support MUST report a postponed attempt as postponed, and its run of the due jobs MUST follow
  postponements and holds by the test's clock.

### Composition and documentation

- **FR-031**: Everything above MUST work on PostgreSQL and on SQLite with the same behavior, and under a store per
  tenant.
- **FR-032**: The published page MUST show the batch of the intent: a queue of its own for the jobs that call the
  service, a limit across nodes no higher than what the service allows one caller, `RetryAfter` with `holdQueue`, and
  `MaxPostponed`; and it MUST say that a hold in a store that tenants share holds every tenant's jobs in the queue.
- **FR-033**: The guide [Work that runs later](../docs/concepts/background-work.mdx) MUST say when to postpone, when to
  hold the queue and when to pause it, with a sign of the wrong choice for each.

## Success criteria

- **SC-001**: A batch of a thousand jobs that call a service which refuses every call for six hours, saying when to
  come back, ends with every job succeeded once the service answers again, and none failed.
- **SC-002**: While such a service refuses, it receives no more calls in each of its delays than the queue has places
  across nodes, however many jobs wait.
- **SC-003**: An operator can tell from the list of a queue's jobs alone how many wait for a busy service and how many
  failed.
- **SC-004**: No job waits for a busy service for longer in all than its limit.
- **SC-005**: An application that never postpones a job starts as many jobs per second as before.

## Out of scope

- A rate limit on a queue (so many starts per period), and a limit shared with code that does not run as a job.
- Holding something narrower or wider than one queue in one store: a key, a tenant, a service named across queues, or
  a queue in every tenant's store at once.
- Holding a queue from outside a job; an operator pauses it.
- A count of postponements as the limit, a limit read from the configuration, and a job that may be postponed without
  any limit.
- Telling the handler how often or how long its job was postponed.
- A filter of `jobs.list` by postponement.
- Reading the delay from an HTTP response; the handler reads the header.
- Waking other nodes when a hold ends.
- Workflow runs: a workflow method that answers an error ends its run as [spec 0083](0083-workflows.md) says; a
  workflow step that runs as a job is postponed like any job.

## Decisions

- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a durable job is a command that
  runs later; failures, retries, queues.
- [ADR-0252](../docs/decisions/0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md): a
  postponed job uses up no attempt, waits a limited time in all, and may hold its queue.
- The choices of how it is built are in the [plan](0092-a-job-postponed-by-a-busy-service.plan.md).
