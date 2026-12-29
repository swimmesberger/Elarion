---
type: Specification
title: "Spec 0082: operating jobs"
description: "What an operator, a script and a page need to run durable jobs in production: operations to list, retry and cancel jobs, one at a time or by a filter, to pause a queue and to operate schedules; a command that checks the stored jobs before a deployment; progress and stored state for long jobs; and a page built on those operations."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-18T12:00:00Z }
status: stable
---
# Spec 0082: operating jobs

## Intent

[Durable jobs](../docs/capabilities/jobs.mdx) and [schedules](../docs/capabilities/schedules-and-timers.mdx) are the
baseline: an application enqueues a job, follows it by its id (`IJobs.GetAsync`, `CancelAsync`, `RetryAsync`) and
operates a schedule by its name (`ISchedules`). To see which jobs failed last night, or to run every failed mail since
14:00 again, each application writes its own handlers, permissions and page today, and nothing tells a deployment that
the database still holds jobs whose handler the new build no longer has. After this change the host has the Jobs
module: operations for jobs, queues and schedules that a page, a script and an agent call alike, each with a
permission nobody holds until the host grants it. A long job reports its progress and keeps its place across
attempts. A command of the application's command line reports what waits and what the build does not know. A page
built on the operations ships with the module.

```csharp
// The host grants what its operators may do; nothing is granted by default.
elarion.UseAuthorization(grants => grants.Grant("operator", ElarionPermissionSets.Jobs.Operate));

// A long job says how far it is and keeps its place, so a retry goes on where the last attempt stopped.
var cursor = await job.LoadAsync<ExportCursor>(ct) ?? new ExportCursor(0);
foreach (var page in pages.After(cursor.Page)) {
    await ExportAsync(page, ct);
    await job.SaveAsync(new ExportCursor(page.Number), ct);
    await job.ReportAsync(page.Number * 100 / pages.Count, $"page {page.Number} of {pages.Count}", ct);
}
```

```bash
dotnet run -- jobs status      # what waits, what failed, and stored names this build does not know
```

## User scenarios

### An operator runs the failed jobs of an outage again (P1)

The mail server was down from 14:00 to 15:00. An operator lists the failed jobs of that hour and runs them again in
one call.

- **Given** forty jobs `invoices.sendEmail` that failed between 14:00 and 15:00 and five that failed yesterday,
  **when** the operator calls `jobs.list` with the name, the state `Failed` and the hour, **then** the answer holds the
  forty, newest first, a page at a time, each with its id, name, key, queue, state, attempts, times and last error.
- **Given** the same filter, **when** the operator calls `jobs.retryMany`, **then** the forty wait again, the five do
  not, and the answer says how many were retried and how many were not, by reason.
- **Given** one of the forty that a newer job of its key has replaced meanwhile, **when** `jobs.retryMany` runs,
  **then** that job stays as it is, the others are retried, and the answer counts it under its reason.
- **Given** a user without the permission `jobs.retryMany`, **when** they call it, **then** it is refused and no job
  changes.

### An operator looks at one job and stops or restarts it (P1)

- **Given** a job that failed, **when** an operator calls `jobs.get` with its id, **then** the answer holds what
  `jobs.list` shows for it and the job's stored command.
- **Given** a running job, **when** an operator calls `jobs.cancel`, **then** the answer is `StopRequested` and the
  job ends as cancelled once its handler stops.
- **Given** a failed job, **when** an operator calls `jobs.retry`, **then** it waits again, due now.
- **Given** a host with an audit trail, **when** an operator retries or cancels, **then** the trail records who did
  it, the operation and the job or the filter.

### An operator pauses and runs schedules (P1)

- **Given** a host with three schedules, **when** an operator calls `jobs.schedules.list`, **then** the answer holds
  each with its definition, next time, last job and pause.
- **Given** a schedule, **when** an operator calls `jobs.schedules.pause` with a note, **then** no node starts a new
  run of it until `jobs.schedules.resume`, and the list shows the note.
- **Given** a schedule, **when** an operator calls `jobs.schedules.runNow`, **then** its job is enqueued and the
  schedule is unchanged.

### A deployment checks the stored jobs first (P2)

A release removes the handler `reports.build` without leaving an alias. Three such jobs still wait in production.

- **Given** the new build and the production database, **when** the pipeline runs `dotnet run -- jobs status`,
  **then** the output names `reports.build` with the three waiting jobs as a name this build does not know, and the
  exit code is 1.
- **Given** a database whose waiting jobs all have names the build knows, **when** the command runs, **then** it
  lists each queue with its waiting, running, failed and interrupted jobs and its oldest overdue job, and the exit
  code is 0.
- **Given** a database on which the job store's migrations have not run, **when** the command runs, **then** it says
  so in one sentence that names the pending steps, and the exit code is 1.
- **Given** `--json`, **when** the command runs, **then** the same content is one JSON document on the output.

### A long job shows its progress and goes on after a crash (P2)

- **Given** an export job that reports 40 percent and "page 4 of 10", **when** an operator calls `jobs.get` on any
  node, **then** the answer holds 40, the text and the time of the report.
- **Given** a job that saved its state after page 4 and whose process dies in page 5, **when** another node takes the
  job over, **then** `LoadAsync` answers the state of page 4 in the new attempt.
- **Given** a job in the command transaction that saves its state and then fails, **when** it is retried, **then**
  `LoadAsync` answers the state from before the failed attempt.
- **Given** a handler that is called directly and not as a job, **when** it calls `ReportAsync`, `SaveAsync` and
  `LoadAsync`, **then** the first two do nothing and the third answers nothing.
- **Given** a page that follows a job, **when** the job reports progress or ends on another node, **then** the page
  is told within a second, without polling.

### An operator pauses a queue (P2)

The payment provider announces an hour of maintenance.

- **Given** the queue `payments` with waiting jobs, **when** an operator calls `jobs.queues.pause` with a note,
  **then** no node starts a job of the queue, running jobs go on, and enqueues are still accepted.
- **Given** the paused queue, **when** an operator calls `jobs.queues.resume`, **then** its due jobs start.
- **Given** a restart of every node while the queue is paused, **when** the nodes are back, **then** the queue is
  still paused.
- **Given** any host, **when** an operator calls `jobs.queues.list`, **then** the answer holds each queue with its
  waiting and running jobs, its oldest overdue job, its limits and its pause.
- **Given** a host whose tenants share one store, **when** a caller in a tenant pauses or resumes a queue, **then** the
  call is refused and the queue is unchanged, and a caller in no tenant who holds `jobs.allTenants`, or one in the system
  scope, succeeds.

### A sign-in names no tenant (P1)

A support person of the tenant `north` signs in through a directory that sends no tenant for them, or two.

- **Given** a host with tenants, **when** they list the jobs, open one, retry the failed ones or pause a queue, **then** each call
  is refused with `jobs.tenant_required`, nothing changes, and no job of any tenant is answered.
- **Given** an open page of theirs, **when** a job of `south` changes, **then** they are told nothing, and the other topics of the
  same stream go on.
- **Given** a person who works for the whole application and holds `jobs.allTenants`, **when** they make the same calls, **then** they
  see and change the jobs of every tenant.
- **Given** an application without tenants, **when** an operator makes the same calls, **then** they succeed, and no permission more
  is asked for.

### An operator works on a page (P3)

- **Given** an application that mounts the Jobs page, **when** an operator with the permissions opens it, **then**
  they see the jobs with the filter of `jobs.list`, a job's detail with its error and progress, the queues and the
  schedules.
- **Given** an operator who holds only the reading permissions, **when** they open the page, **then** the controls
  that change something are not offered.
- **Given** a filter with forty failed jobs, **when** the operator chooses to retry them all, **then** the page says
  how many jobs the filter holds before it asks to confirm, and shows the counts of the answer afterwards.
- **Given** an open detail of a running job, **when** the job reports progress, **then** the page shows it without a
  reload.

## Requirements

### The module

- **FR-001**: A host that references `Elarion.Jobs`, names a SQL database and names the module `Jobs` in
  `[assembly: OptInModules]` ([spec 0165](0165-operating-workflows.md), FR-007) MUST compose it, with the operations this spec
  names.
- **FR-002**: Every operation of the module MUST require a permission of its own, named as the operation, and no role
  MUST hold one until the host grants it.
- **FR-003**: The module MUST declare the permission sets `read`, with the operations that change nothing, and
  `operate`, with all of them (`ElarionPermissionSets.Jobs.Read`, `ElarionPermissionSets.Jobs.Operate`).
- **FR-004**: A host that does not name the module, or switches it off as one unit, MUST run jobs as before.
- **FR-005**: The operations MUST work on PostgreSQL and on SQLite.
- **FR-006**: An operation that changes something MUST be recorded in the audit trail of a host that has one, with
  the caller, the operation and the job, the queue, the schedule or the filter it named.

### Jobs

- **FR-007**: `jobs.list` MUST answer the jobs that match a filter of name, queue, state, key and a range each of the
  enqueue time and the end time, newest first, a page at a time, without the stored command.
- **FR-008**: `jobs.get` MUST answer one job with what the list shows, its progress and its stored command.
- **FR-009**: `jobs.retry` and `jobs.cancel` MUST do what `IJobs.RetryAsync` and `IJobs.CancelAsync` do and answer
  their outcome.
- **FR-010**: `jobs.retryMany` and `jobs.cancelMany` MUST take the filter of `jobs.list`, refuse an empty filter,
  change each matching job on its own, and answer how many were changed and how many were not, by outcome.
- **FR-011**: A call of `jobs.retryMany` or `jobs.cancelMany` MUST change at most a documented number of jobs and say
  whether more match.
- **FR-012**: The operations for jobs MUST see the jobs `IJobs` sees for the caller: in a tenant that tenant's jobs,
  and in no tenant, for a caller who may (FR-047), the jobs of the store, which under a store per tenant are the jobs across
  tenants.
- **FR-047**: In a host with tenants every operation but `jobs.schedules.list` MUST be refused with `jobs.tenant_required` for a caller
  in no tenant who does not hold the permission `jobs.allTenants`, before it reads or changes anything. The permission MUST be in
  a set of its own, MUST allow no operation by itself, and MUST change nothing for a caller in a tenant. A host without tenants
  and a call in the system scope MUST NOT be asked for it, and `IJobs` and `ISchedules` MUST NOT ask for it.

### Queues

- **FR-013**: `jobs.queues.list` MUST answer every queue a job of the build names, a stored job waits or runs in, or a
  pause names, with its waiting and running jobs, the due time of its oldest overdue job (a waiting job whose due time
  has passed), its limits, and its pause with note and time.
- **FR-014**: `jobs.queues.pause` MUST stop every node from starting a job of the queue until `jobs.queues.resume`,
  across restarts and deployments, and MUST leave running jobs and enqueues alone.
- **FR-015**: A waiting job of a paused queue MUST NOT be named by the worker's warning about overdue jobs.
- **FR-036**: In a store that several tenants share, `jobs.queues.pause` and `jobs.queues.resume` MUST be refused for
  a caller in a tenant, since a queue there holds the jobs of every tenant; under a store per tenant a pause MUST hold
  for the caller's store alone.

### Schedules

- **FR-016**: `jobs.schedules.list`, `jobs.schedules.pause`, `jobs.schedules.resume` and `jobs.schedules.runNow`
  MUST do what `ISchedules` does and answer what it answers.
- **FR-037**: In a store that several tenants share, `jobs.schedules.pause`, `jobs.schedules.resume` and
  `jobs.schedules.runNow` MUST be refused for a caller in a tenant, since a schedule's job there runs in no tenant.

### The command line

- **FR-017**: `jobs status` MUST report, per queue, the waiting, running, failed and interrupted jobs and the oldest
  overdue job, and the schedules with their next time and pause.
- **FR-018**: `jobs status` MUST name every stored job name that the worker of that store does not know, with the
  number of its jobs by state, and every stored schedule it does not know, and MUST exit with 1 when a job of such a
  name waits or runs; a former name that a job declares as an alias is known, and jobs that ended and schedules do
  not change the exit code.
- **FR-019**: `jobs status --json` MUST write the same content as one JSON document.
- **FR-020**: Under a store per tenant `jobs status` MUST cover the tenant catalog and every active tenant's store,
  and `--tenant`, `--all-tenants` and `--catalog` MUST limit it as they do for the database commands.
- **FR-021**: `jobs status` MUST change nothing in the database and start no worker.
- **FR-038**: On a store that lacks a table or a column the command reads, `jobs status` MUST say so in one sentence
  that names the pending steps, exit with 1, and still report the other stores; a pending step that the command does
  not need MUST NOT fail it.

### Progress and state

- **FR-022**: `IJobContext.ReportAsync(percent, text)` MUST store the progress of the running job, so that every node
  answers it, and MUST write to the database at most once in a documented interval however often it is called. The
  latest report MUST be stored at the latest when the attempt ends or fails; while the job's own transaction is open,
  a report MAY wait until then.
- **FR-023**: `IJobContext.SaveAsync(state)` MUST keep one state value for the job across attempts, takeovers and a
  retry by an operator, and `LoadAsync<T>()` MUST answer the latest one that was committed or that the same
  transaction saved, or nothing.
- **FR-024**: In a job that runs in the command transaction, a saved state MUST commit or roll back with the
  attempt's other writes.
- **FR-025**: Outside a job `ReportAsync` and `SaveAsync` MUST do nothing and `LoadAsync` MUST answer nothing.
- **FR-026**: A state over a documented size MUST be refused with an error that names the size and the limit.
- **FR-027**: `JobInfo` MUST carry the latest progress: percent, text and time.
- **FR-039**: A new command for a waiting job under `WhenWaiting.Replace` or `WhenWaiting.Merge` MUST clear the job's
  saved state and progress; `WhenWaiting.Keep`, a retry and a takeover MUST keep them.
- **FR-040**: `jobs.get` MUST answer the saved state beside the stored command; `JobInfo` and `jobs.list` MUST NOT
  carry it.
- **FR-041**: A saved state whose type has no generated JSON metadata MUST be refused with an error that names the
  job and the type.

### Following

- **FR-028**: A change of a job's state and a stored progress MUST send a client event that names the job, on every
  node on PostgreSQL, to subscribers who may read the job.
- **FR-029**: The client event MUST NOT carry the stored command or the job's state value.
- **FR-042**: The client event MUST be per tenant ([spec 0085](0085-client-events-per-tenant.md)): a subscriber in a
  tenant receives the changes of that tenant's jobs only, and a subscriber in no tenant those of every job that
  `jobs.get` would answer it, which is none without the permission of FR-047.
- **FR-043**: The client event MUST NOT carry the job's key or its last error, which the application writes and which
  may hold personal data.
- **FR-044**: When more jobs change within a documented time than a documented number, the module MAY send one
  event that names no job in their place, which tells a subscriber to read again.
- **FR-045**: A host that maps no client-event endpoint and adds no broadcaster across nodes MUST run its jobs as
  before, and a client event that cannot be sent MUST NOT fail a job or an enqueue.

### The page

- **FR-030**: The Jobs module MUST ship a UI module with a route factory, which shows jobs with the filter of
  `jobs.list`, a job's detail, queues and schedules, and calls only the module's operations.
- **FR-031**: The page MUST offer a control only to a user who holds the permission of its operation.
- **FR-032**: Before a change to many jobs the page MUST show how many jobs the change would act on, up to the limit
  of one call, and ask to confirm.
- **FR-046**: `jobs.retryMany` and `jobs.cancelMany` MUST take `countOnly`, which changes nothing and answers how many
  jobs the change would act on, up to the limit of one call, under the same permission.
- **FR-033**: An open job MUST follow the job's client events and show a change without a reload.
- **FR-034**: The page MUST take its texts from labels the application can replace, and carry no brand and no shell
  layout.

### Documentation

- **FR-035**: A published page MUST describe the module, its permissions, the command and the page, and the jobs page
  MUST describe progress and state.

## Success criteria

- **SC-001**: An application gets list, retry, cancel, pause and the schedule controls by granting permissions,
  without writing a handler.
- **SC-002**: After an outage an operator runs the failed jobs of one kind and one time range again in one call, and
  knows from the answer how many were not retried and why.
- **SC-003**: A deployment that would strand waiting jobs fails its check before it rolls out.
- **SC-004**: A job of an hour that dies after fifty minutes goes on from its last saved place, not from the start.
- **SC-005**: A list of 100,000 stored jobs answers its first page as fast as a list of 1,000.
- **SC-006**: A user without a granted permission can read and change nothing through the module.

## Out of scope

- Runs of workflows: following their steps, running again from a step, accepting a change. They come with workflows.
- The log lines of a job, and a job's result value.
- Changing a stored command, moving a job to another queue, priorities, and deleting a job by hand.
- One list over the stores of all tenants. An operator works in one tenant, or on the jobs across tenants.
- Schedules created while the application runs.
- Alerts, notifications and charts over time; the job telemetry is for those.
- Hiding parts of a stored command from an operator who may read the job.
- Following jobs across nodes on SQLite, which has one node.

## Decisions

- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a durable job is a command handler
  that runs later.
- [ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md): an operation requires
  the permission of its name.
- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md): Elarion ships UI components that bind framework
  contracts.
- [ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md): what a person in no tenant
  needs, and why each module has a permission of its own for it.
- The choices this spec makes are in [the plan](0082-operating-jobs.plan.md), under "Decided, and open to change".
