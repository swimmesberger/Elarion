---
type: Plan
title: "Plan 0092: a job postponed by a busy service"
description: "How spec 0092 is built: the job row gains its postponement beside its failures, the pure function of a run's end learns a postponed end, a table of holds sits beside the pauses and the claim reads it in the statement it already sends, and the operations, the page, the event and the telemetry show what the row holds."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T20:00:00Z }
status: stable
---
# Plan 0092: a job postponed by a busy service

The plan names the choices [spec 0092](0092-a-job-postponed-by-a-busy-service.md) rests on. The decision and its
rejected alternatives are [ADR-0252](../docs/decisions/0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md).
It is one pull request on the branch of the durable work (`feat/durable-work`), because it changes FR-030 of
[spec 0068](0068-durable-jobs.md), which has not reached `main` yet.

## What the store already has

The row of a job counts three things apart (`JobRow`): `attempt`, the starts, which is also the fence of every write
of a running job; `failures`, compared with the job's attempts; `losses`, compared with three. `JobOutcomes.Next` is
the one pure function from a run's end to what the row becomes, and today it reads `JobError.RetryAfter` inside the
branch of a failed run, so a postponement adds one to `failures`. A workflow run's wait (spec 0083, `JobRun.WaitFor`)
already ends an attempt as waiting without a failure. Nothing new is needed to wait; what is new is not to count, to
bound, to show and to hold.

## Decided, and open to change

1. **A postponement is an end of its own.** `RunEnd.Postponed`, chosen by the worker before the failure branch when the
   handler answered an error that `JobError.TryGetRetryAfter` reads, also while the node stops or the attempt's time is
   up, because the service's answer is known; a cancel request still ends the job as cancelled. A pure function of its
   own beside `Next`, `JobOutcomes.Postpone`, takes the error and the limit, which no other end needs. It keeps
   `failures` and `losses`, adds the delay to the postponed time, and answers `Failed` with `job.postponed_too_long`
   when the sum would pass the limit (FR-010). The delay is raised to one second here (FR-002), so the sum and the due
   time agree. A workflow run that answers an error keeps `FailsForGood` (spec 0083, FR-024), which the worker
   applies as before. *Rejected:* a second branch in the worker beside `Next`, which would split the rules
   of one row across two places.
2. **The row gains four columns:** `postponed_count` (integer), `postponed_ms` (bigint, the sum in milliseconds),
   `postponed_reason` (text) and `postponed` (boolean, whether the job waits now because of its last postponement).
   `postponed` is set by a postponed end and cleared by the claim, so the statements of the other ends stay as they
   were; it says something only while the job waits. `JobRow.ToInfo` builds
   `JobInfo.Postponement` from them, with the limit from the answering node's descriptor; the row keeps no limit,
   because it is code (FR-023). `error` is not written by a postponed end (FR-024). *Rejected:* an `interval` column,
   which SQLite does not have; milliseconds read alike on both.
3. **What gives fresh attempts gives fresh postponed time.** The statements that write `failures = 0` today
   (`SqlJobs.RetryAsync`, `ReplaceWaiting`, the merge and `UpdateUnderFormerNameAsync`) also clear the four columns (FR-011).
   Nothing else writes them, so a takeover, a shutdown and `Keep` keep them (FR-012) without code of their own. The
   sum counts the whole delay when it begins, so nothing but a new command or an operator may cut it short: `Keep`
   leaves the due time of a postponed job alone, and the schedule step covers a postponed run instead of overtaking it
   (FR-003). *Rejected:* counting what was waited in the end, which needs a write at the claim and would still let every
   enqueue under `Keep` call the busy service again.
4. **`MaxPostponed` is a string on `[Job]`**, read by the generator as `[ResiliencePolicy]` and `[Schedule(Every)]`
   read theirs (a number with `ms`, `s`, `m`, `h` or `d`, or invariant `TimeSpan` text; no configuration placeholder),
   and emitted into `JobDescriptor` as a `TimeSpan`. One day when absent. An unreadable or non-positive value is `ELJOB015`
   (FR-008). *Rejected:* a `TimeSpan` property, which an attribute cannot take; configuration, which is the operator's
   and would let two nodes disagree about when a job fails.
5. **A hold is a row of a table of its own**, `elarion_job_queue_holds (queue, held_until, reason)`, keyed by queue,
   in the job stream and in the catalog stream, created by the next version of each. Every statement of `JobStoreWorker`
   that reads the pauses today (the count of due work, the candidates of a queue, the first due job of each queue and
   the overdue jobs) has a `NOT EXISTS` on them; each gains a second one on the holds with `held_until > now`, on the
   primary key. No statement more (FR-022). *Rejected:* columns on `elarion_job_queue_pauses`, whose `paused_on_utc` is `NOT NULL`: making it nullable
   rebuilds the table on SQLite, and a row would then mean two things.
6. **The hold is written in the transaction that writes the postponed end** (`JobWorker.WriteEndAsync`), as an upsert
   that keeps the later `held_until` (FR-015), capped by the descriptor's limit (FR-014). It commits with the end or
   not at all, so a run that was taken over holds nothing. On PostgreSQL such a transaction takes the claim's lock
   before it writes the hold, so the hold commits between two claims and no claim that began before it starts another
   job after it; and it takes the lock only after it wrote the job's end, which may wait for an application's open
   transaction and would make every claim wait with it (spec 0068, FR-033). The reason is the handler's message.
   Expired rows are harmless and are deleted with the purge of old jobs (`JobStoreWorker.PurgeAsync`).
7. **Resume deletes the hold.** `JobQueues.ResumeAsync` deletes the queue's row in both tables in one transaction,
   without the claim's lock: a claim that still sees the hold starts nothing, and the next one sees it gone. The same `jobs.application_wide` rule applies (FR-018). `ReadAsync` reads the
   holds beside the pauses, one statement more for `jobs.queues.list` and `jobs status`, none for a claim.
8. **No wake-up at the end of a hold.** Every node polls (one second by default), so a hold ends within a polling
   interval (FR-017). A hint at the end would need a timer per hold on some node; revisit if a polling interval proves
   too long.
9. **What the wire says.** `JobPostponement` in Abstractions beside `JobInfo` (`Waits`, `Count`, `Total`, `Limit`,
   `Reason`); `QueueInfo.HeldUntil` and `HoldReason`; `postponed` on `jobs.changed` (`JobChange`), empty like the
   job's other members on an event that names no job, so that a page reads the event of a node of the build before.
   The module's `rpc-schema.json` and the page's types are generated again.
10. **Telemetry.** The attempt's outcome `postponed` (`JobTelemetry.AttemptOutcome`), no error status on its span, a
    counter `elarion.jobs.postponed` by name and queue, and nothing on `elarion.jobs.retried` (FR-029). A job that ends
    by the limit is `failed` on `elarion.jobs.ended`, as any failed job.
11. **The page.** When `postponement.waits`, the badge of the state says "Postponed" instead of "Waiting", and
    `JobsPage` shows the reason below it; the column of the last error stays the last failure's. `JobPage` adds the
    postponement's count, total, limit and reason; the queues page adds the hold and offers Resume for a held queue.
    Labels: `jobs.state.postponed`, `jobs.detail.postponement*`, `jobs.queues.column.hold`, `jobs.queues.heldUntil`.
12. **The published contract changes with the code:** `JobError.RetryAfter` gains `bool holdQueue = false` and its
    documentation (FR-006); `JobRetryAfterData` gains `HoldQueue`; FR-030 of spec 0068 is replaced by this spec and
    FR-032 there names a postponement beside a retry and an interruption, in the same pull request.

## Tests

Named after the spec's requirements (`Spec0092_FR0NN_…`), at the seams the jobs tests already use:

- **`JobOutcomes`**, pure: a postponed end keeps failures and losses, adds the delay, raises a delay below a second,
  fails at the limit with the reason in the message, and is not affected by `failures` of earlier attempts.
- **The store, on PostgreSQL and SQLite** (the jobs fixtures run both): the scenarios of the spec through
  `RunDueAsync` and the test's clock, the resets of FR-011 and FR-012, the superseded rule under `Merge`, a takeover
  of a job that was postponed, a hold that stops starts on two workers, its extension, its cap, its end, its resume,
  and a hold across tenants of one store and under a store per tenant.
- **The existing test** `Spec0068_FR030_RetryAfter_UsesUpAnAttempt_AndSetsTheNextDueTime` becomes
  `Spec0092_FR001_…`: it now asserts the opposite of its name.
- **The generator**: `ELJOB015` for an unreadable and a non-positive limit, the default, and the descriptor's value.
- **The operations and the event**: `jobs.list`, `jobs.get`, `jobs.queues.list` and `jobs.changed` carry the new
  members; `jobs status` prints a hold.
- **The page**: the badge, the reason in the list, the postponed time beside its limit, the hold on the queues page, and the
  event that an operator's retry sends.
- **The claim's cost**: the jobs load benchmark (`tests/Elarion.Benchmarks`) before and after, with no hold, for
  SC-005. Measured on 2026-12-21 with `jobs-load --arms Jobs --nodes 1,3 --work 0 --count 10000`, four runs of each
  build in turn on a machine that other work loaded, the best run of each, jobs per second before and after:
  transactional 1,461 and 1,385 on one node, 1,777 and 1,763 on three; `[NoTransaction]` 1,553 and 1,500 on one, 1,806
  and 1,819 on three. The runs of one build differed by more than that, and both took 2,000 claims for 10,000 jobs.

## Documentation

- [Durable jobs](../docs/capabilities/jobs.mdx): the row of `RetryAfter` in "Failures and retries", `MaxPostponed`
  in the table of `[Job]`, and a section "When another system is busy" with the batch of the spec's intent.
- [Operating jobs](../docs/capabilities/operating-jobs.mdx): the postponement in the answer of `jobs.list`, the hold
  in `jobs.queues.list`, in "Pausing a queue" and on the page.
- [Work that runs later](../docs/concepts/background-work.mdx): a pattern "A service that says it is busy" beside "A
  call to another system", with its signs of the wrong choice (FR-033).
- [Diagnostics](../docs/reference/diagnostics.mdx): `ELJOB015`. [Telemetry](../docs/capabilities/telemetry.mdx): the
  outcome and the counter, if the page lists the job instruments.
- `CHANGELOG.md`: `RetryAfter` no longer uses up an attempt; `MaxPostponed`, `holdQueue`, the new members.
