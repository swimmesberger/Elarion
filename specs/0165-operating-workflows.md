---
type: Specification
title: "Spec 0165: operating workflows, and modules a host opts into"
description: "What an operator needs to see why a workflow run does not go on and to let it go on: runs with their steps, waits, jobs and errors, a retry that repeats nothing that succeeded, a look at what a repair repeats before it does, repairs of many runs at once, the workflows of the application with their signals, and a page. The operations become a module of their own, and the modules that operate a battery are composed only where the host names them."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Spec 0165: operating workflows, and modules a host opts into

## Intent

[Workflows](../docs/capabilities/workflows.mdx) and [operating jobs](../docs/capabilities/operating-jobs.mdx) are the
baseline: six operations list, read, cancel and repair workflow runs, and they are a part of the Jobs module, which every
host gets that references jobs, workflows or durable objects. There is no page for runs, and the operations leave
questions open: which workflows exist and which signals they take, why an open run does not move, what a repair would
repeat, and how to let two hundred runs go on that one deployment stalled. A run that failed because its code threw can
be repaired only by repeating a step that succeeded. After this change a host names the modules with which its people
operate it, and has none of them without that line. Workflows are such a module, with permissions apart from those for
jobs. An operator finds a run, sees what it waits for or what went wrong, sees what a repair would repeat, and lets one
run or all runs of a deployment go on.

```csharp
// What this application's operators get. Without the line, jobs, workflows and devices work and nobody can operate them.
[assembly: OptInModules("Jobs", "Workflows", "Devices")]

elarion.UseAuthorization(grants => grants
    .Grant("support", ElarionPermissionSets.Workflows.Read)
    .Grant("operator", ElarionPermissionSets.Workflows.Operate, ElarionPermissionSets.Jobs.Operate));
```

## User scenarios

### A host chooses what its people can operate (P1)

- **Given** a host that references `Elarion.DurableObjects`, and so `Elarion.Jobs`, and names no module, **when** it is
  built and started, **then** its alarms run, and its schema, its permissions and its client events hold nothing of the
  module `Jobs`.
- **Given** the same host, **when** it names `Jobs`, **then** it has the operations, the permission sets and the page
  of the module.
- **Given** a host that names `Jbos`, **when** it is built, **then** the build fails, says that no referenced package has
  such a module and lists those that exist.
- **Given** a host that grants `ElarionPermissionSets.Jobs.Operate` without naming `Jobs`, **when** it is built, **then**
  the build fails at that line.
- **Given** a host with a module of its own called `Settings` that references `Elarion.Settings` and names no module of it,
  **when** it is built, **then** the names do not collide.
- **Given** any host, **when** somebody reads the description of its composition, **then** it lists the modules the host
  could name and does not.

### An operator finds out why a run does not go on (P1)

- **Given** a run that waits for the signal `approved` until Friday, **when** an operator opens it, **then** they see its
  steps in order, each with its state, time and answer, and that it waits for `approved` until Friday.
- **Given** a run whose step runs as a job that fails and is tried again, **when** the operator opens it, **then** they see
  the job, its attempts and its last error, and reach the job's page.
- **Given** an open run whose code throws and that is tried again, **when** the operator lists the open runs, **then** the
  run is marked as in trouble, with the error, the number of attempts and the time of the next.
- **Given** a signal that arrived before the run waits for it, **when** the operator opens the run, **then** they see that
  the signal is kept.
- **Given** a customer's order number that is the run's key, **when** the operator enters it, **then** they find the run.

### A failed run goes on without repeating what succeeded (P1)

The step `charge` succeeded, and then a bug in the code after it failed the run. The bug is fixed.

- **Given** the failed run, **when** the operator calls `workflows.runs.retry`, **then** the run goes on after `charge`,
  and `charge` is not run again.
- **Given** a run that failed because its last step answered an error, and no step was taken back, **when** the operator
  retries it, **then** that step is run again and the steps before it are not.
- **Given** a failed run whose steps were taken back by their undos, **when** the operator retries it, **then** the call is
  refused and names the first step from which the run can be repeated.
- **Given** a run that waits for a signal, **when** the operator retries it, **then** the call is refused, since nothing
  failed.
- **Given** a failed job that is a step of a run which has recorded the failure, **when** an operator retries the job,
  **then** the call is refused and names the run, because the run would not learn of the new answer.
- **Given** a run that was cancelled while the job of its step ran, and that job, which ended after it, **when** an operator
  retries the job, **then** the call is refused and names the run.

### An operator sees what a repair repeats before it does (P1)

- **Given** a run with the steps `reserve`, `charge` and `ship`, **when** the operator asks for a preview of
  `workflows.runs.retryFrom` at `charge`, **then** the answer names `charge` and `ship` as the steps that run again, and
  nothing has changed.
- **Given** the preview and a run that went on meanwhile, **when** the operator confirms, **then** the call is refused, and
  they see the new state.
- **Given** a run that a deployment stalled at `ship`, **when** the operator opens it, **then** they see the reason, since
  when, and which steps accepting the change repeats.

### Two hundred runs are stalled by one deployment (P2)

- **Given** two hundred stalled runs of `orders.fulfil`, **when** an operator counts with
  `workflows.runs.acceptChangeMany`, **then** the answer says two hundred, and no run changed.
- **Given** the same filter, **when** they call it without counting, **then** each run goes on from its own place, and the
  answer says how many went on and how many did not, by reason.
- **Given** a filter without any part, **when** one of the operations for many runs is called, **then** it is refused.
- **Given** more matches than one call changes, **when** the call returns, **then** the answer says so and where to go on.
- **Given** a call that cancels sixty runs, **when** the caller's connection ends after five, **then** the sixth is not begun,
  and the audit trail names the caller, the filter and the five.

### A deployment runs, with nodes of two builds (P1)

- **Given** a run whose step's job was enqueued by a node of the build before, **when** a node of this build runs the job,
  **then** the run goes on, and a retry of the job is refused as for any other step.
- **Given** a table of a million jobs, **when** the first node of this build changes it, **then** the nodes of the build before
  go on to enqueue and to end jobs, and wait for the change of the table's definition alone.

### Who may do what (P1)

- **Given** a role that holds `jobs:operate` alone, **when** its member cancels a run, **then** the call is refused.
- **Given** a person who holds `workflows:read`, **when** they open the page, **then** they see runs, steps and errors and
  no control that changes one, and a call of any changing operation is refused and changes nothing.
- **Given** a person who holds `workflows:operate` and nothing of the module `Jobs`, **when** they open a run whose step is
  a job, **then** they see the job's state and no link to a page they may not open.
- **Given** a host with an audit trail, **when** an operator repairs, cancels or signals a run, **then** the trail names
  them, the operation and the run, and for many runs the filter and the counts, and no signal's value.

### Tenants (P1)

- **Given** a database that tenants share, **when** an operator in `north` lists runs or changes many, **then** they reach
  the runs of `north` alone, and the id of a run of `south` is answered as not found.
- **Given** the same database, **when** a caller in no tenant who holds `workflows.allTenants`, or one in the system scope, lists
  runs, **then** they see the runs of every tenant, each with its tenant.
- **Given** the same database, **when** a person whose sign-in names no tenant, or two, and who does not hold it calls any operation
  on runs, **then** it is refused with `workflows.tenant_required` and nothing changes.
- **Given** a store per tenant, **when** a caller in no tenant calls any operation on runs, **then** it is refused with
  `workflows.tenant_required`, and the page says that a tenant has to be entered.
- **Given** either of the last two, **when** the caller lists the workflows, **then** they see their names and signals without
  counts.

### An application without runs (P2)

- **Given** a host that names the module and has workflows and no run yet, **when** the page is opened, **then** it lists the
  workflows with their signals and says that none has run.
- **Given** a host that names the module and has no workflow, **when** the page is opened, **then** it says so and links to how
  one is written.
- **Given** a filter for failed runs that none matches, **when** the list is shown, **then** it says that no run failed, and
  names the time after which ended runs are deleted.
- **Given** a run that ended and was deleted after its retention, **when** its address is opened, **then** the page says that
  no run has the id and that ended runs are deleted after that time.

### An operator sends a signal (P2)

- **Given** a run that waits for `approved`, whose value is a record with a decision and a comment, **when** the operator
  opens it, **then** the page offers a form for that record, and sending it lets the run go on.
- **Given** a value the signal's type does not accept, **when** it is sent, **then** the answer names the member that is
  wrong.
- **Given** a signal whose type has no form, **when** it is sent, **then** its value is entered as JSON.

### An operator works on the page (P3)

- **Given** an open page of a run, **when** a step ends on another node, **then** the page shows it without a reload.
- **Given** a workflow with a schedule, **when** it is shown, **then** its schedule is a link to the jobs page where the
  operator may open that.
- **Given** a run, **when** its page is open, **then** it links to its audit entries and to the jobs and entries of its
  trace, for a person who may see them.
- **Given** stored runs of a workflow that this build does not have, **when** the workflows are listed, **then** the name is
  shown as unknown to this build with the number of its open runs.

## Requirements

### Modules a host opts into

- **FR-001**: A module's author MUST be able to declare it opt-in with `[AppModule("Name", OptIn = true)]`, and a host MUST
  compose such a module only when it names it in `[assembly: OptInModules]`.
- **FR-002**: An opt-in module that is not named MUST contribute no operation, client event, permission, permission set,
  serialization metadata or schema entry to the host, and MUST NOT take its name from another module. A copy of its UI
  package MUST be reported as unused and MUST NOT fail the host's build.
- **FR-003**: A name in `OptInModules` that no referenced opt-in module has MUST fail the build with the names that exist.
- **FR-004**: A module that depends on an opt-in module the host does not name MUST fail the build with the name to add.
- **FR-005**: An opt-in module that declares a database schema MUST fail its own build.
- **FR-006**: The description of a host's composition MUST list the opt-in modules it references and does not name.
- **FR-007**: The modules `Jobs`, `Devices` and `DeviceUpdates` MUST be opt-in, and jobs, queues, schedules, devices and
  device updates MUST work without them as they do today with the module switched off.

### The module Workflows

- **FR-008**: `Elarion.Workflows` MUST declare the module `Workflows` as opt-in, with the operations on runs under the names
  they have, and the module `Jobs` MUST NOT declare any permission or operation for runs.
- **FR-009**: A host MUST be able to name `Workflows` without `Jobs` and `Jobs` without `Workflows`.
- **FR-010**: Every operation MUST require the permission of its name; the set `read` MUST hold `workflows.list`,
  `workflows.runs.list` and `workflows.runs.get`, and `operate` every operation of the module.
- **FR-011**: The operations MUST work on PostgreSQL and on SQLite.

### Looking

- **FR-012**: `workflows.list` MUST answer every workflow of the build with its signals and the form of their values, its
  schedule, and the number of its runs that are open, in trouble, stalled and failed; and every other name that stored
  runs have, marked as unknown to the build.
- **FR-013**: `workflows.runs.list` MUST take a filter of workflow, state, key, in trouble, start time, end time and trace
  id, whose parts narrow each other; a filter by trace id MUST name a range of start times of at most 31 days.
- **FR-014**: An item of the list MUST say of a run in trouble its last error, the attempts and the time of the next.
- **FR-015**: `workflows.runs.get` MUST answer beside what it answers today: the trace id, the tenant for a caller in none, the
  job of each step that ran as one, the signals that are kept and not taken yet, and for a stalled run the place where it
  stopped fitting and the steps that accepting the change repeats. A run whose input cannot be read has no such place
  ([spec 0161](0161-stored-work-a-build-cannot-read.md), FR-032), and accepting a change MUST be refused with a reason of its own.
- **FR-016**: A job MUST answer its trace id and, when it is a step of a run, the run; `jobs.list` MUST take a filter by trace
  id, which MUST name a range of enqueue times of at most 31 days.

### Letting runs go on

- **FR-017**: `workflows.runs.retry` MUST let a failed or cancelled run, or an open one in trouble, go on now from its record
  without deleting a step that succeeded, and MUST delete the last record when it is a step that failed, or, in a run that
  ended, a step whose job the run no longer listened to. A repair that repeats a step whose job holds up its ordered key MUST
  skip that job.
- **FR-018**: `workflows.runs.retry` of a run that ended MUST be refused where a step's undo ran, with the name of the first
  step from which `workflows.runs.retryFrom` can repeat the run. An open run in trouble that takes its steps back MUST go on
  taking them back.
- **FR-019**: `workflows.runs.retry`, `workflows.runs.retryFrom` and `workflows.runs.acceptChange` MUST be previewable: a
  preview names the steps that run again and changes nothing, and a confirmed call whose outcome differs is refused.
- **FR-020**: `workflows.runs.retryMany`, `workflows.runs.acceptChangeMany` and `workflows.runs.cancelMany` MUST take the
  filter of the list, refuse an empty one, count without changing when asked to, repair each run on its own, change at most
  a documented number of runs per call, and answer how many changed, how many did not by reason, and where to go on.
- **FR-021**: A retry of a job that ran as a step of a run MUST be refused with the run's id once the run has recorded the
  job's answer or has ended, by the operations for one job and for many, and by `IJobs`.
- **FR-022**: An operation that changes a run MUST be recorded in the audit trail of a host that has one, with the run or
  the filter and the counts, and without the value of a signal. A change of many runs or jobs whose caller goes away MUST
  finish the one it is at, stop, and be recorded with the counts of what it changed.

### Tenants

- **FR-023**: The operations MUST keep the tenant rules they have: in a tenant its runs; on a shared database in the system scope,
  or in no tenant with the permission of FR-029, every run; under a store per tenant refused outside a tenant with
  `workflows.tenant_required`. A preview there is refused as every preview without a database to roll back in, with
  `preview.unsupported`.
- **FR-024**: `workflows.list` outside a tenant MUST answer without counts under a store per tenant and for a caller who is refused by
  FR-029, and MUST NOT be refused.
- **FR-029**: In a host with tenants every operation on runs MUST be refused with `workflows.tenant_required` for a caller in no
  tenant who does not hold the permission `workflows.allTenants`, before it reads or changes anything, and `workflows.changed` MUST
  tell them nothing. The permission MUST be in a set of its own, MUST allow no operation by itself, and MUST change nothing for a
  caller in a tenant. A host without tenants MUST NOT ask for it, and `IWorkflows` MUST NOT ask for it.

### The page

- **FR-025**: The module MUST ship a UI package with a page of the workflows and their runs, a run with its steps, waits,
  jobs, errors and stall, the changes the person may make, and a form for each signal.
- **FR-026**: The page MUST follow a run that is open without a reload, and MUST show a preview before a change that repeats a
  step.
- **FR-027**: The page MUST offer only what the caller may do, and MUST say what an empty list means and how long ended runs
  are kept.

### While a deployment runs

- **FR-028**: A job that a node of an earlier build enqueued for a run's step MUST be that run's, as one of this build is, and
  the change of the job table MUST NOT rewrite the jobs that are there.

## Success criteria

- **SC-001**: A host that references jobs, workflows, devices, settings and the audit trail and names no module of them has
  the operations, permissions and client events it declares itself and no other.
- **SC-002**: An operator who is given an order number finds its run and says what it waits for in under a minute.
- **SC-003**: Two hundred runs that one deployment stalled go on after one decision of an operator.
- **SC-004**: No repair repeats a step that succeeded without having named it first.

## Out of scope

- Starting a run from the page. Its input is the application's, and so is the operation that starts it.
- Editing a recorded answer, or skipping a step.
- A drawing of a workflow. Its method is code, and only the steps a run has taken are known.
- Operations across the stores of all tenants at once.
- Reading a run's history before a repair. The repair deletes the records from its place on, as today.

## Decisions

- [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md): opt-in modules, a module per battery, and
  what operator modules and their pages share.
- [ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md): what a person in no tenant
  needs, and why each module has a permission of its own for it.
