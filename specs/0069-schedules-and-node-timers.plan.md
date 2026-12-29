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

**What a node keeps, and what a poll costs.** Each node keeps a copy of the store's schedule rows. It reads them at its
first poll and patches the copy with what its own claims wrote. A poll in which no time is due by the copy sends no
statement for schedules, so an idle claim is as cheap as before; a test counts the reads. When a time is due by the
copy, the node reads all rows once, outside a transaction, and makes a claim only if something must be written. Inside
the claim the step reads that schedule's rows again, locked, and decides again. A node therefore learns of a pause, a
resume or a rename made elsewhere at its next due time, which is the only moment it matters. One due time costs up to
one read per node and one claim in the cluster.

**Decided while building it.**

- `handled_until` is the time the step handled the schedule, not the planned time. `Every` therefore counts from when
  the schedule last enqueued (FR-010) and drifts by up to one polling interval per run.
- `ResumeAsync` moves `handled_until` to now when it is older. Without that, a time that passed while no node polled
  would run at once after the resume (FR-019).
- `RunNowAsync` makes its job the schedule's `last_job_id`, so a time that comes due while that run waits is covered by
  it (FR-014). It writes no planned time and leaves `handled_until` alone (FR-020).
- A run that is overtaken ends as failed with the code `job.overtaken` (FR-015). The step writes that end itself; no
  job telemetry is emitted for it.
- A schedule that throws while it is handled, for example in creating its command, is left alone by that node for a
  minute, so it does not turn every poll into a claim. The other schedules of the claim go on.
- A row that another transaction holds, such as an operator's pause that is not committed, is waited for within the
  claim's short lock timeout and then left for the next claim, as a held job is (plan 0068).
- The descriptor carries the schedule as the public record `JobSchedule`, with a delegate that creates the command.
- `ITenantLoop` learns that it runs inside a schedule's job from an ambient value the worker sets, not from
  `IJobContext`: a run started with `RunNowAsync` has no planned time, and the job context shows nothing else of the
  schedule. Core grants `Elarion.Sql.Tenancy` its internals for that.
- `fixture.Jobs.AdvanceAsync` needs a clock it can move, so `Elarion.Testing.Sql` references
  `Microsoft.Extensions.TimeProvider.Testing`, and the host under test registers a `FakeTimeProvider`.
- `ELJOB009` does not check the time zone when the compiler runs on .NET Framework, which knows Windows zone names
  only. The host's start check catches an unknown zone then.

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
- A node follows up to four renames in a row. When the chain is longer, loops, or ends at a row that is missing, the
  node does nothing for that schedule: it resets no row, and a pause or a resume through `ISchedules` on that node fails
  with an error. Only a node that knows the name a row forwards to resets it.
- While the last run still goes on under the other name's key, the node reads the rows once per poll, without a claim,
  until that run has ended.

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
- `ELSG004` to `ELSG009` are retired. `ScheduledJobAttribute` is deleted with the scheduler: a replaced API is removed,
  not kept as an obsolete type for its message (`AGENTS.md`, "Remove, do not deprecate"). The changelog's table names both
  replacements; the attribute reference shows `[Schedule]` and `[NodeTimer]` and no section on what was removed.

## Node timers (FR-025 to FR-030)

One hosted service in core starts one loop per timer: scope, application call, run, wait on `TimeProvider`. A changed
placeholder ends the wait early, through the variable source the scheduler uses now. No queue, no concurrency limit and
no inspector. `ElarionCapability.Scheduling` goes; the service is registered when a composed module has a timer.

**Decided while building it.**

- A timer is named by the full name of its type and its method. The build fixes that set, so the metric's tag stays
  bounded, and classes of the same name in two modules do not collide.
- The generator emits a `NodeTimerDescriptor` per method through a module hook of its own, `AddNodeTimers`, so timers
  sit behind the module's switch. The composition adds the hosted service when a descriptor is registered. There is no
  public call that registers it; a host that does not go through the composition has no timers.
- The spans and the failure counter are instruments of their own, source and meter `Elarion.NodeTimers`, apart from
  those of jobs and of the scheduler that goes.
- The host refuses to start with a configured value that cannot be used. A value that turns unusable while the host
  runs is logged once, and the timer keeps its last values; stopping it would end a refresh without a word.
- A timer that is switched off keeps its loop and runs nothing. Switched on again, it runs as soon as its interval has
  passed since its last run, which is usually at once and suits a cache that went stale meanwhile.
- An interval only has to be above zero. A timer has no lower bound as a schedule has, because it costs no claim.
- `ELJOB011` also rejects a method that generated code cannot call, and a timer whose class is in no module, because
  nothing would run it. The scheduler only warned about the second (`ELSG010`).
- The composition document lists the timers since the removal (`nodeTimers`). No sample uses one: none has work a
  process repeats for itself, and none was invented for the sake of an example; the published pages show one.

**Added later: services (FR-039, FR-040, ADR-0324).** The example on the pages did not work: nothing had run it, and each run filled a
scoped instance that nobody read. The generator passes marked parameters from the `provider` that `InvokeAsync` already gets, with
`InjectedService`, which actors and durable objects use too. `ServiceContractResolver` says whether the container knows the class as itself.
The example is now `PriceListCache` in `Elarion.Tests.Fixtures/Timers`, built with the generators as an application's code is, and
`NodeTimerTests` runs it twice.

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

**Decided while removing.**

- `ScheduledJobAttribute` was first kept as an obsolete type whose error named both replacements. It is deleted: an old
  use reports an unknown attribute, and the changelog's table says what to write for each former setting.
- `ElarionCapability.Scheduling` goes, and the members after it keep their numbers. A module's generated registration
  holds the values as compiled constants, so a module built against an earlier version would otherwise report another
  capability on a newer host. A test pins the values.
- `[Resilient]` applies to classes only. Only the scheduler read it on a method, and there it would now do nothing
  without a word.
- The duration parser moved from the removed `ScheduledJobSchedule` to the internal `Elarion.Scheduling.Durations`,
  with the same rules and error text.
- The composition document stays format 1. `jobs` changed its meaning from the scheduled methods to every durable
  job, and `schedules` and `nodeTimers` are new. A reader of the old `jobs` saw the names of recurring work only; no
  reader in the repository depends on that.
- The Billing sample's overdue job is one job, not a job per row: it changes all rows in one statement and publishes
  its events in the same transaction, so there is no loop to split. It lost `[Resilient]` (a job retries as a later
  run) and its `Enabled` placeholder (the module switch already gates it).
- No migration drops `elarion_scheduler_claims`; the changelog says it can be dropped.

## Documentation (FR-033 to FR-036)

`docs/concepts/background-work.mdx`, "Work that runs later", takes over section 7 of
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

Pull request 1 tried the step inside the claim, the rolling deployment and the clock mapping; `ScheduleStoreTests` and
`ScheduleClockTests` hold them. Still open after it:

- The cost of a claim that handles a schedule is not measured. A due schedule adds a savepoint, a read and two to four
  writes under the claim's lock.
- A refused start with a bad configured value is tested on the check the worker calls, not on a whole host.
- A scheduled run that a `Keep`, `Replace` or `Merge` rule folds into a job that already waits has no test of its own.
- A schedule that is switched off by configuration is handled only by a node that polls meanwhile. With every node
  down for the whole time it was off, the first poll after it is switched on again finds the time due and runs once.
