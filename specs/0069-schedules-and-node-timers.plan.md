---
type: Plan
title: "Plan 0069: schedules and node timers"
description: "How spec 0069 is built: one row per schedule holding the time it is handled up to, a step in the job worker's claim that enqueues what is due, the cron correction for clock changes, a small in-memory timer service, test support, and the removal of the in-memory scheduler and its claims package."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T10:10:00Z }
status: stable
---
# Plan 0069: schedules and node timers

How [spec 0069](0069-schedules-and-node-timers.md) is built, on the decision of
[ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md). It needs the store and the worker of
[plan 0068](0068-durable-jobs.plan.md).

## Contracts

- `Elarion.Abstractions/Jobs`: `ScheduleAttribute` (`Cron`, `TimeZone`, `Every`, `Enabled`), `ISchedules`,
  `ScheduleInfo`, `IJobContext.PlannedFor`.
- `Elarion.Abstractions/Scheduling`: `NodeTimerAttribute(string interval)` (`InitialDelay`, `Enabled`).
  `CronExpression` and the duration parser stay there.

## The store (FR-007 to FR-010, FR-014, FR-018)

`elarion_job_schedules`, step 2 of the `Elarion.Jobs` stream: `name` (key), `handled_until`, `last_job_id`,
`paused_on_utc`, `pause_note`, `renamed_to`. `elarion_jobs` gets `planned_for` and `schedule_name`.

**No next time is stored.** A worker computes it from `handled_until` and its own definition: the next cron time after
it, or the interval added to it. This is what makes a changed schedule and a rolling deployment harmless: nodes with
different code do not overwrite each other's next time. While both versions run, each starts the job at its own times,
so a daily job moved from 8:00 to 9:00 during a deployment can run at both, that day.

**The step runs inside the claim**, under the claim's lock and before it looks for due jobs, so it needs no lock of its
own (FR-007). For each schedule this node knows and whose next time has passed:

1. find the last time that has passed; it becomes `planned_for` (FR-008, FR-016);
2. if `last_job_id` still waits and has never failed, it covers this time too: set its `planned_for` and the schedule's
   `handled_until`, and enqueue nothing. Without the second write the time would stay due and add a run as soon as the
   waiting one starts (FR-014). If it waits for a retry, end it as failed;
3. enqueue through the same code as `IJobs`, so `WhenWaiting` holds, and set `handled_until` to now in the
   same transaction.

The definitions and the rows are held in memory between polls; the step writes only when something is due. A missing
row is inserted with `ON CONFLICT DO NOTHING`, with `handled_until` set to now for a cron schedule and one interval
back for `Every` (FR-009).

While a schedule is paused or disabled the step still moves `handled_until` and enqueues nothing. Resuming therefore
has nothing to catch up (FR-019), and no node has to remember that the schedule was off.

## Renaming (FR-037, FR-038)

The row is looked up by the job's name and then by its former names. When only a former name has a row, the step renames
that row and leaves one under the former name whose `renamed_to` names the new one. A node that still runs the old code
finds the forwarding row and follows it, so both work on one `handled_until` and one pause, and a deployment that is
rolled back keeps its schedule.

- A forwarding row is followed only when the node does not know the name it points to. A new job that takes over a
  former name later therefore starts with a schedule of its own.
- The two names are two default keys, so for a schedule whose last run goes on under the other name the step waits until
  that run has ended.
- `ISchedules` accepts a former name, because an operator's note or script may still hold it.

Rejected: keeping the row under the former name for as long as `Aliases` lists it. It needs no forwarding row, but the
day the alias is removed the pause is lost without a word.

## Key and retention (FR-013, FR-021)

The descriptor of a scheduled job without a `[JobKey]` gets its own name as key. A job with a `[JobKey]` keeps it; its
scheduled runs all carry the key of the default command, so they exclude each other. The purge keeps the last twenty
succeeded rows per `schedule_name`.

## Clock changes (FR-011)

`CronExpression.GetNextOccurrence` skips invalid local times today, so a daily job at 02:30 in Vienna does not run on
the day the clock goes forward. It maps such a time to the first valid instant after the gap, unless the hour field
names every hour; two skipped times map to one instant and so to one run. A repeated local time keeps resolving to one
instant. The change is in the shared type and gets its own tests for Vienna, New York, Lord Howe (30 minutes) and UTC.

## Generators

- `HandlerRegistrationGenerator.Jobs.cs` reads `[Schedule]`, reports `ELJOB008` to `ELJOB010`, and adds the definition
  and a delegate that creates the command to the job's descriptor. `ELJOB010` looks at required members and constructor
  parameters without a default.
- `NodeTimerGenerator` replaces `SchedulerRegistrationGenerator`: it emits a descriptor per method with a direct call,
  and reports `ELJOB011`. Timers are module content like jobs were, behind the module's switch.
- `ELSG004` to `ELSG009` are retired. `ScheduledJobAttribute` stays for one release as an obsolete type that fails the
  build and names both replacements, as replaced hosting calls did (ADR-0152).

## Node timers (FR-025 to FR-030)

One hosted service in core starts one loop per timer: scope, application call, run, wait on `TimeProvider`. A changed
placeholder ends the wait early, through the variable source the scheduler uses now. No queue, no concurrency limit and
no inspector. `ElarionCapability.Scheduling` goes; the service is registered when a composed module has a timer.

## Tenants (FR-022 to FR-024)

The worker already goes through every store, so a schedule row and its jobs are the tenant's. `ITenantLoop` checks the
job context and throws inside a tenant's job: the old pattern would otherwise visit every tenant once per tenant.

## Removal (FR-032)

`InMemoryScheduler`, the types of `Elarion.Abstractions/Scheduling` named in the spec, `SchedulerTelemetry`, the
options, `Elarion.Scheduling.PostgreSql` with its stream. The claims table stays in databases that have it; the
changelog says it can be dropped. The changelog carries the rewrite:

| Today | Afterwards |
|---|---|
| a method on one node per cluster | handler with `[Job]` and `[Schedule]` |
| `Placement = EveryNode` | `[NodeTimer]` |
| `FixedRate`, `FixedDelay` | `Every`, or the timer's interval |
| `Group = "mailbox"` | `[JobKey("mailbox")]` on both jobs |
| `Overlap`, `MisfirePolicy`, `MaxConcurrentRuns` | gone; the rules are fixed |
| polling a table for work every few seconds | a `[Job]` enqueued by whoever writes the row |
| `InitialDelay` alone, once after the start | a hosted service |
| a loop with one transaction per row (`RunEachInTransactionAsync`) | a job per row, or `[NoTransaction]`; see below |
| a loop across tenants (`ITenantLoop`) | nothing, the job runs in each tenant; for the whole application see [spec 0070](0070-jobs-across-tenants.md) |

**Row by row.** `RunEachInTransactionAsync` refuses a context that already has a transaction, and a command handler has
one. Moved over unchanged, such a job throws in every attempt. There are two ways, and the guide shows both:

- **A job per row**, the default advice. The scheduled job reads the ids that are due and enqueues a command for each,
  with `[JobKey]` on the id and `WhenWaiting.Keep`, so tomorrow's run does not add a second job for a row that still
  waits. Each row has its own transaction, retries and error, and it works on the SQL tier, which has no such helper.
- **`[NoTransaction]` on the scheduled job**, for many small rows that need no retry of their own: with EF Core the
  helper works as before, on the SQL tier the handler sends a command per row through `IHandlerSender`.

The helper's documentation and its error text name the scheduled job as the place to call it from; both change.

## Documentation (FR-033 to FR-036)

`docs/concepts/background-work.mdx`, "When to use what", takes over section 7 of
[Durable work](../docs/durable-work.md#7-when-to-use-what), without the workflow rows until workflows ship. It is a
concept page and not a part of the scheduling pages, because the question comes before the feature. Afterwards section
7 keeps a link to it, so there is one copy.

The tooltips, as they will stand in the code:

```csharp
/// <summary>
/// Starts this job by the clock, once for the whole application, however many nodes run. A run survives a crash, and one
/// run catches up after a downtime. To refresh what each process holds in memory, use <see cref="NodeTimerAttribute"/>.
/// </summary>
public sealed class ScheduleAttribute : Attribute;

/// <summary>
/// Repeats this method in memory on every node: with three nodes it runs three times. Nothing is stored, and a run cut
/// off by a crash is lost. For work the application must do once, use <c>[Job]</c> with <see cref="ScheduleAttribute"/>.
/// </summary>
public sealed class NodeTimerAttribute(string interval) : Attribute;
```

## Tests

- `Jobs/ScheduleClockTests`, with a controlled clock and no database: next, missed and planned times, clock changes.
- `Jobs/ScheduleStoreTests`, on PostgreSQL and SQLite: two workers and one occurrence, catch-up, pause and resume, an
  occurrence covered by a waiting run and none after it, a retry overtaken by the next run, a paused schedule renamed,
  two workers with the former and the new name, the alias removed later, a former name taken by another job, two
  definitions at once as in a rolling deployment, the random run of SC-004.
- `Sql/Tenancy/TenantScheduleTests`: once per tenant, and the refusal of `ITenantLoop`.
- `Services/NodeTimerTests`; `Generators/NodeTimerGeneratorTests` and the schedule cases of `JobGeneratorTests`.
- `fixture.Jobs.AdvanceAsync(TimeSpan)` moves the clock, starts due schedules and runs the jobs. `RunDueAsync` leaves
  schedules alone, so a test of one command does not run the application's nightly work (FR-031).

## Order: three stacked pull requests, on top of those of plan 0068

1. **Schedules**: contracts, generator, store step, `ISchedules`, clock changes, test support. FR-001 to FR-024, FR-031,
   FR-037, FR-038.
2. **Node timers.** FR-025 to FR-030.
3. **Removal, Billing, documentation.** FR-032 to FR-036: the page on when to use what; the scheduling pages become
   one page on schedules and timers beside `capabilities/jobs.mdx`; every page, sample, attribute, diagnostic and skill
   text that names `[ScheduledJob]` changes. It comes after
   [spec 0070](0070-jobs-across-tenants.md), because it removes the only way to
   run work for the whole application under a store per tenant.

## Not tested yet

The step inside the claim, the rolling deployment and the clock mapping are designed on paper. `ScheduleStoreTests` and
`ScheduleClockTests` come first in pull request 1.
