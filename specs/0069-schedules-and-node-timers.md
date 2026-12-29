---
type: Specification
title: "Spec 0069: schedules and node timers"
description: "[Schedule] on a job's handler enqueues the job by the clock, once per cluster, with one catch-up run after a downtime and pause, resume and run-now for operators; [NodeTimer] on a method repeats the work of one process in memory on every node; both replace [ScheduledJob]."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T10:10:00Z }
status: stable
---
# Spec 0069: schedules and node timers

## Intent

The published pages on [scheduling](../docs/capabilities/scheduling/index.mdx) and [spec 0068](0068-durable-jobs.md)
are the baseline. `[ScheduledJob]` runs a method by the clock, in memory, and loses the run when the process dies.
After this change the attribute is gone, and a developer answers one question instead: whose work is it? The
application's work is a job, and `[Schedule]` beside `[Job]` starts it by the clock, once per cluster and with
everything a job has. The work of one process, such as refreshing what it holds in memory, is a method with
`[NodeTimer]`, repeated on every node.

```csharp
[Job("invoices.flagOverdue")]
[Schedule(Cron = "0 0 8 * * *", TimeZone = "Europe/Vienna")]
public sealed class FlagOverdue(…) : IHandler<FlagOverdue.Command> { … }

await jobs.EnqueueAsync(new FlagOverdue.Command(), ct);    // the same work, now

[NodeTimer("5m")]
public ValueTask RefreshAsync(CancellationToken ct) { … }
```

## User scenarios

### The application's recurring work runs once and is not lost (P1)

- Given a job scheduled for 8:00 and three nodes, when it is 8:00, then it runs once.
- Given the same job, when its process dies during the run, then it runs again as a job does.
- Given a job scheduled for 8:00, when every node is down from 7:00 to 9:00, then it runs once after the start.
- Given a job scheduled every hour, when every node is down for a day, then it runs once after the start and then every
  hour.
- Given a job scheduled every day, when the application is deployed three times that day, then it still runs once a
  day.

### Renaming a job keeps its schedule (P1)

- Given a paused schedule, when its job is renamed and lists the former name, then it stays paused after the deployment.
- Given a job scheduled every day that ran an hour ago, when it is renamed, then it runs again tomorrow and not at once.
- Given a rolling deployment that renames a job, when its time comes while nodes with both names run, then it runs once.

### Runs of one schedule do not pile up (P1)

- Given a job scheduled every minute whose run takes three minutes, then no two runs overlap, and one starts when the
  one before it ends.
- Given a run that still waits because no worker had room, when the next time comes, then no second run is added, and
  none follows when the waiting one has run.
- Given a scheduled run in progress, when someone enqueues the job by hand, then the second run waits for the first.
- Given a run that waits for its retry, when the next one is due, then the waiting one ends as failed and the next one
  starts.

### One process keeps its own memory up to date (P1)

- Given a method with `[NodeTimer("5m")]` and three nodes, then it runs on each of them, at the start and five minutes
  after each run ended.
- Given a run that throws, then the error is logged and the next run comes five minutes later.
- Given a host without a database, then the timer works.
- Given a singleton whose timer loads a list from a scoped service, when two runs have ended, then every reader in the process gets the
  list of the second run, and each run had a service of its own.

### The build catches the wrong choice (P1)

- Given `[Schedule]` on a handler without `[Job]`, then the build fails and says to add it.
- Given `[Schedule]` on a job whose command needs a value, then the build fails and names the member.
- Given a developer who wants a timer at 8:00 in Vienna, then `[NodeTimer]` offers neither a cron expression nor a time
  zone.

### A developer finds out which one to use (P1)

- Given a developer who needs recurring work, when they open the documentation of jobs, schedules or timers, then the
  first thing they find is the question "with three nodes, once or three times?" with its answer.
- Given the editor's tooltip of either attribute, then it says when to use it and names the other one for the other
  case.
- Given a cron expression passed to `[NodeTimer]`, then the build fails and points to `[Schedule]`.

### An operator stops a schedule without a deployment (P2)

- Given a schedule, when an operator pauses it with a note, then no run starts, also after a restart or a deployment,
  and the note is shown with it.
- Given a paused schedule, when it is resumed, then runs missed during the pause are not caught up.
- Given any schedule, paused or not, when an operator runs it now, then one run starts and the schedule keeps its
  times.

### A run knows how late it is (P2)

- Given a catch-up run, when the handler reads the job context, then it finds the time the run was planned for and can
  decide that it is too late.

## Requirements

### Declaring a schedule

- **FR-001**: `[Schedule]` on the handler of a job MUST enqueue the job's command by the clock, with either `Cron` and
  an optional `TimeZone` or `Every`.
- **FR-002**: The build MUST reject `[Schedule]` on a handler without `[Job]` (`ELJOB008`).
- **FR-003**: The build MUST reject a schedule with both or neither of `Cron` and `Every`, a malformed value, an
  unknown time zone, or an interval under ten seconds (`ELJOB009`).
- **FR-004**: The build MUST reject a schedule whose command cannot be created without a value (`ELJOB010`).
- **FR-005**: `Cron`, `TimeZone`, `Every` and `Enabled` MUST accept a configuration placeholder, and the host MUST
  refuse to start with a configured value that the build would have rejected.
- **FR-006**: A changed configuration value MUST take effect without a restart.

### When it runs

- **FR-007**: An occurrence MUST enqueue the job once across all nodes.
- **FR-008**: Occurrences missed while no node ran MUST lead to one run, whatever their number.
- **FR-009**: A schedule seen for the first time MUST start at the next time of its cron expression, or at once with
  `Every`.
- **FR-010**: `Every` MUST count from the time the schedule last enqueued the job, across restarts and deployments.
- **FR-011**: A local time that the clock change skips MUST run at the next valid time, unless the expression runs
  every hour, and one that the clock change repeats MUST run once.
- **FR-012**: A changed schedule MAY start one run at once when its new time has passed since the last run.

### Overlap

- **FR-013**: A scheduled job without a `[JobKey]` MUST NOT run twice at the same time, however its runs were enqueued.
- **FR-014**: At most one run of a schedule MUST wait. An occurrence that comes due meanwhile MUST NOT add another, then
  or later: the waiting run covers it.
- **FR-015**: An occurrence that comes due while the one before it waits for a retry MUST end that one as failed and
  take its place.

### Reading and operating

- **FR-016**: `IJobContext.PlannedFor` MUST answer the planned time of a scheduled run, for a run that covers several
  occurrences the latest of them, and nothing for a job enqueued otherwise.
- **FR-017**: `ISchedules` MUST list the schedules with their definition, next time, last time, last job and pause.
- **FR-018**: `ISchedules.PauseAsync(name, note)` MUST stop new runs on every node until `ResumeAsync(name)`, and MUST
  leave a run in progress alone.
- **FR-019**: Resuming or enabling a schedule MUST NOT catch up what was missed meanwhile.
- **FR-020**: `ISchedules.RunNowAsync(name)` MUST enqueue the job without changing the schedule.
- **FR-021**: The last twenty succeeded runs of a schedule MUST be kept, and older ones deleted, whatever the retention
  of other jobs.

### Tenants

- **FR-022**: Under a store per tenant a schedule MUST run once in each tenant's store, inside the tenant.
- **FR-023**: `ITenantLoop` MUST refuse to run inside such a job, and say that the job already runs in every tenant.
- **FR-024**: In a host with one database a scheduled job MUST run once, in no tenant, as a scheduled job does today.

### Node timers

- **FR-025**: `[NodeTimer(interval)]` on a method of a service MUST run it on every node, at the start or after its
  `InitialDelay`, and again when the interval has passed since the end of the run before.
- **FR-026**: A timer MUST run in a scope of its own, as an application call, and MUST NOT need a database.
- **FR-027**: A run that throws MUST be logged and MUST NOT stop the timer.
- **FR-028**: The interval, `InitialDelay` and `Enabled` MUST accept a configuration placeholder.
- **FR-029**: The build MUST reject a method that does not return `Task` or `ValueTask`, takes anything but a
  `CancellationToken` and services (FR-039), or is generic, and an interval that cannot be read (`ELJOB011`).
- **FR-030**: Each run of a timer MUST be recorded as a trace span, and failed runs as a metric, by the method's name.
- **FR-039**: The method of a timer MUST be able to take services as parameters, marked with `[FromServices]` or `[FromKeyedServices]`. They
  MUST come from the scope of the run.
- **FR-040**: The build MUST reject a timer of a singleton that is registered only under its interfaces, because the timer would run on
  another instance (`ELJOB011`).

### Composition

- **FR-031**: Tests MUST be able to move the clock and start what became due, and a schedule MUST NOT start by itself
  in a test host.
- **FR-032**: `[ScheduledJob]`, `IJobScheduler`, `IJobSchedulerInspector`, the occurrence coordinator and the package
  `Elarion.Scheduling.PostgreSql` MUST be removed, with no type left behind to name the replacement in the build. The
  changelog MUST name what went and what to write instead, and the published pages MUST show the new form (`[Schedule]`
  and `[NodeTimer]` in the attribute reference) without a section on what was removed (`AGENTS.md`, "Remove, do not
  deprecate").

### Choosing

- **FR-033**: The published documentation MUST have one page on when to use a job, a schedule, a node timer, work
  after the commit and an integration event, and on a workflow once workflows ship, with the questions that decide,
  examples, the signs of a wrong choice, and a pattern for each common case that names the mistake it avoids.
- **FR-034**: The pages on jobs, schedules, node timers and after-commit work, the attribute reference and the
  `elarion` skill MUST link that page before their first example.
- **FR-035**: The API documentation of `[Schedule]` and `[NodeTimer]` MUST each say on how many nodes the work runs,
  whether a run survives a crash, and which attribute serves the other case.
- **FR-036**: `ELJOB011` MUST point to `[Schedule]` when the value is a cron expression, and `ELJOB009` MUST point to
  `[NodeTimer]` and to enqueueing a job when the interval is too short.

### Renaming

- **FR-037**: A schedule MUST keep its pause, its note and the time it was last handled when its job is renamed and
  lists the former name in `Aliases`, also after the former name is removed from the list later.
- **FR-038**: While nodes with the former and the new name run together, an occurrence MUST enqueue the job once, and a
  pause MUST hold on all of them.

## Success criteria

- **SC-001**: A reader can tell from the attribute alone whether recurring work survives a crash and whether it runs on
  one node or all.
- **SC-002**: The Billing sample's overdue job opens no unit of work by hand, and no invoice is announced twice when
  two nodes run.
- **SC-003**: Every recurring job of the sample and the published pages can be written with the two attributes.
- **SC-004**: A test that kills nodes at random over 100 occurrences ends with each occurrence's effect present once.
- **SC-005**: A reader of the guide alone assigns every recurring job of the Billing sample and every example of the
  published pages to the right attribute.

## Out of scope

- Schedules created while the application runs, such as "send my report at 7" per user. The stored schedule allows for
  them; they need a name, a command and an owner that this spec does not define.
- Several schedules on one job, and a schedule that passes arguments.
- A random offset, an end date, a limited number of runs, backfilling a past range, and pausing after a failure.
- A schedule on a workflow: it follows with workflows, by the same rules.
- Recurring work for the whole application in a host with a store per tenant:
  [spec 0070](0070-jobs-across-tenants.md).
- Operations, commands and pages for schedules; they come with those for jobs.
- A replacement for a `[ScheduledJob]` that runs once after the start: a hosted service does that.

## Decisions

- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a durable job is a command handler
  that runs later, and a schedule enqueues it.
