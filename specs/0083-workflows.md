---
type: Specification
title: "Spec 0083: workflows"
description: "A workflow is a class whose one method sends handlers as named steps, waits for signals and for time, and takes its steps back when it fails; a run survives crashes and deployments because each step's answer is recorded once, and a command says before a deployment which open runs the new code no longer fits."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-18T15:00:00Z }
status: stable
---
# Spec 0083: workflows

## Intent

[Durable jobs](../docs/capabilities/jobs.mdx) are the baseline: one command that runs later and does not get lost. A
process of several commands, such as "back up, wait for an approval, deploy, and restore when the deployment fails",
is written by hand today: a job per step that enqueues the next, a status column that says where the process stands, a
deadline job for the wait and a second chain for taking things back. After this change it is one method. A **workflow**
sends handlers as named **workflow steps**; each step's answer is recorded once, so a **workflow run** goes on after a
crash or a deployment from what it has done. A run waits for a **signal** or for a time without holding a thread or a
place in a queue. A step names its **undo**, and a run that ends with an error takes its steps back, the last one
first. A run whose recorded steps no longer fit the code becomes a **stalled run** instead of a failed one, and a
command reports such runs before the deployment. The design is in [Durable work](../docs/durable-work.md), section 5.

```csharp
[Workflow("stacks.safeDeploy")]
public sealed class SafeDeploy : IWorkflow<SafeDeploy.Input> {
    public static readonly Signal<Approval> Approval = new("approval");
    public sealed record Input(Guid StackId, string Version);

    public async ValueTask<Result> RunAsync(Input input, IWorkflowRun run) {
        var backup = await run.StepAsync("backup", new BackUpStack.Command { StackId = input.StackId });
        if (!backup.IsSuccess) return backup.Error;

        var approval = await run.WaitAsync(Approval, timeout: TimeSpan.FromDays(3));
        if (approval is not { Granted: true }) return AppError.BusinessRule("The deployment was not approved.");

        var deploy = await run.StepAsync("deploy", new DeployStack.Command { StackId = input.StackId, Version = input.Version },
            undo: _ => new RestoreStack.Command { Archive = backup.Value.Archive });
        return deploy.IsSuccess ? Result.Success() : deploy.Error;
    }
}

await workflows.StartAsync<SafeDeploy, SafeDeploy.Input>(new(stackId, "2.4"), key: $"stack:{stackId}", ct);
await workflows.SignalAsync(SafeDeploy.Approval, $"stack:{stackId}", new Approval(true), ct);
```

## User scenarios

### A chain of steps survives a crash (P1)

- **Given** a workflow with the steps `backup` and `deploy`, **when** it is started inside a command that commits,
  **then** a run exists, and when the command rolls back, no run exists.
- **Given** a run whose step `backup` has committed, **when** the process dies before `deploy` and another node takes
  the run over, **then** the handler of `backup` does not run again, the method gets the recorded answer, and `deploy`
  runs.
- **Given** a step whose handler runs in the command transaction, **when** the process dies during the step, **then**
  the step's data and its record are both there or both missing.
- **Given** a step whose handler is a `[Job]`, **when** the run reaches it, **then** the step runs as a job with that
  job's queue, key and retries, and the run takes no place in a queue's limit meanwhile.
- **Given** a run that has ended, **when** its state is read, **then** it is succeeded, failed or cancelled, with the
  error it ended with.

### Starting twice is harmless (P1)

- **Given** an open run of the workflow with the key `stack:7`, **when** the workflow is started again with that key,
  **then** no second run exists and the answer is *already running*, with the open run.
- **Given** a run of that key that has ended, **when** the workflow is started again, **then** a new run starts.
- **Given** two nodes that start the same workflow and key at the same moment, **when** both commit, **then** one run
  exists.

### A run waits for a person (P1)

- **Given** a run that waits for the signal `approval` with a timeout of three days, **when** a command sends the
  signal after one day and commits, **then** the run goes on with the signal's value within the worker's start delay.
- **Given** the same run, **when** nothing arrives in three days, **then** the wait answers nothing and the method
  decides what follows; the run does not fail by itself.
- **Given** a signal that is sent before the run waits for it, **when** the run reaches the wait, **then** it gets
  that signal at once.
- **Given** a signal for a key with no open run, **when** it is sent, **then** the answer is *no such run*, or
  *finished* when the last run of the key has ended, and nothing is kept.
- **Given** a run that sleeps until tomorrow 8:00, **when** every node restarts overnight, **then** it goes on at 8:00.
- **Given** 10,000 runs that wait, **when** a node is looked at, **then** none of them holds memory of the process or
  a place in a queue's limit.

### A failed run takes its steps back (P1)

- **Given** the steps `reserve`, `charge` and `ship`, each with an undo, **when** `ship` fails for good and the method
  returns its error, **then** the undo of `ship`, of `charge` and of `reserve` run in that order, each as a step, and
  the run ends as failed.
- **Given** a step that failed, **when** its undo is made, **then** it is made from an empty answer.
- **Given** an undo that fails for good, **when** the run ends, **then** the remaining undos do not run and the run's
  state says that the undo is incomplete.
- **Given** a step that used up its attempts, **when** the method gets its answer, **then** the answer is a failed
  result and no exception.

### A deployment while runs are in flight (P2)

- **Given** a run that has done `backup`, **when** a new version adds a step after it, **then** the run goes on.
- **Given** a run that has done `backup` and `deploy`, **when** a new version puts a step `check` between them,
  **then** the run becomes stalled with a reason that names `check` and `deploy`, and it is not failed.
- **Given** a stalled run, **when** a version is deployed whose steps fit its record again, **then** the run goes on
  by itself.
- **Given** the new build and the production database, **when** the pipeline runs `dotnet run -- workflows check`,
  **then** it lists every open run that would stall, with the workflow, the key and the step, changes nothing, and
  exits with 1 when there is one.

### The build finds what would break a replay (P2)

- **Given** a workflow whose method reads the system clock, makes a new `Guid`, uses `Random` or awaits something that
  does not come from the run, **when** it is built, **then** the build reports an error at that place.
- **Given** a workflow with two steps of one name, or a step with a constant name inside a loop, **when** it is built,
  **then** the build reports an error.
- **Given** a workflow class with a constructor that takes parameters, **when** it is built, **then** the build reports
  an error.
- **Given** a step inside `using` or `try … finally`, **when** it is built, **then** the build reports an error.

### A developer tests a workflow (P2)

- **Given** a test host, **when** a test starts a workflow and runs what is due, **then** the run advances to its
  first wait and the test reads the steps it has done.
- **Given** a run that waits three days, **when** the test moves the clock by three days, **then** the wait times out.
- **Given** a workflow whose method takes a different path on a replay, **when** the test host runs it, **then** the
  test fails with the step at which the paths differ, also when no crash happened in the test.

### An operator looks at a run and repairs it (P2)

- **Given** a host that composes the Jobs module ([spec 0082](0082-operating-jobs.md)), **when** an operator lists
  the runs of a workflow, **then** each has its key, state, start, and what it waits for until when.
- **Given** a run, **when** an operator gets it, **then** the answer holds its steps in order, each with its name,
  state, times and error, and reading it runs no workflow code.
- **Given** a run that waits, **when** an operator cancels it with undo, **then** the undos of its steps run and the
  run ends as cancelled; cancelled without undo, it ends at once.
- **Given** a run whose step calls another system, **when** the run is cancelled with undo during the call and the step
  still answers, **then** that step is recorded and taken back too, also when it was the run's last one.
- **Given** a run that failed at `deploy`, **when** an operator runs it again from `deploy`, **then** the records from
  `deploy` on are deleted, the run goes on from there, and the audit trail records it.
- **Given** a stalled run, **when** an operator accepts the change, **then** the run goes on with the new code from
  the first step that does not fit, and the audit trail records it.

### A workflow starts by the clock (P3)

- **Given** a workflow with `[Schedule(Cron = "0 0 6 * * 1")]` and an input without required members, **when** Monday
  6:00 comes, **then** one run starts for the whole application (one per tenant's store under a store per tenant, as
  a job's schedule fires in each), and none starts while the last one is open.

### A page follows a run (P3)

- **Given** a page that follows a run, **when** a step of the run ends on another node, **then** the page is told
  within a second, without polling.

## Requirements

### Declaring

- **FR-001**: `[Workflow(name)]` on a class that implements `IWorkflow<TInput>` MUST declare a workflow of that name,
  and the build MUST refuse two workflows of one name and a workflow class with a constructor that takes parameters.
- **FR-002**: A host that references `Elarion.Workflows` MUST advance runs as messages of its queues
  ([spec 0126](0126-queues.md)) in the database of its durable jobs, never two advances of one run at a time, and a
  host without the package MUST have no table of workflows.
- **FR-003**: Workflows MUST work on PostgreSQL and on SQLite.
- **FR-004**: `[Workflow]` MUST take `Aliases`, and a run stored under a former name MUST go on with the class.

### Starting

- **FR-005**: `IWorkflows.StartAsync<TWorkflow, TInput>(input, key)` MUST store the run in the caller's unit of work when
  there is one, so that the run exists exactly when the caller's data does.
- **FR-006**: A start whose workflow and key have an open run MUST add no run and answer *already running* with that
  run; otherwise it MUST answer *started*. This MUST hold for starts on several nodes at the same moment.
- **FR-007**: A run MUST belong to the tenant it was started in, run its steps in that tenant, and be visible to
  `IWorkflows` as a job is to `IJobs`.

### Steps

- **FR-008**: `IWorkflowRun.StepAsync(name, request)` MUST send a command or a query through its handler's whole
  pipeline and answer the handler's result.
- **FR-009**: A step's answer MUST be recorded once, and a later advance of the run MUST get the recorded answer
  without running the handler again.
- **FR-010**: The record of a step whose handler runs in the command transaction MUST commit with the handler's
  writes.
- **FR-011**: A step whose handler declares `[NoTransaction]` MUST run at least once, with the same step id in every
  attempt, readable from `IJobContext`.
- **FR-012**: A step whose handler is a `[Job]` MUST run as that job, with its queue, key, limits and retries, and
  the run MUST go on when the job has ended.
- **FR-013**: A step that failed for good MUST answer a failed result to the method and MUST NOT throw.
- **FR-014**: A step MUST be found by its name; two steps of one name in one run MUST fail the run with an error that
  names the step.
- **FR-015**: A recorded answer over 1 MB MUST be refused with an error that names the step, the size and the limit.
- **FR-016**: A run MUST be refused its step number 1,001 with an error that says so, and MUST log a warning at 500.

### Waiting

- **FR-017**: `Signal<T>` declared on a workflow MUST be the one declaration of the signal's name and type that the
  waiting and the sending side use.
- **FR-018**: `IWorkflowRun.WaitAsync(signal, timeout)` MUST answer the signal's value, or nothing when the timeout
  passed, and the timeout MUST be given.
- **FR-019**: A signal sent to an open run before it waits for it MUST be kept and answered by the next wait for that
  signal, in the order sent.
- **FR-020**: `IWorkflows.SignalAsync(signal, key, value)` MUST be written in the caller's unit of work when there is
  one and answer *accepted*, *no such run* or *finished*.
- **FR-021**: `DelayAsync` and `DelayUntilAsync` MUST let the run go on at the time, across restarts; a time that has
  passed MUST let it go on at once.
- **FR-022**: A run that waits for a signal, a time or a step that runs as a job MUST hold no memory of a process and
  no place in a queue's limit.
- **FR-023**: `IWorkflowRun.StartedAt` MUST answer the same time in every advance of a run.

### Ending and undo

- **FR-024**: A run MUST end as succeeded when the method returns a success, as failed when it returns an error, and
  as cancelled when it was cancelled; a state MUST also say whether an undo is incomplete, for a failed and a
  cancelled run alike.
- **FR-025**: `StepAsync` MUST take an `undo` that makes a command from the step's answer, which is empty for a step
  that failed.
- **FR-026**: When a run ends with an error, the undo commands of the steps that succeeded and of the one that failed
  MUST run as steps of their own, the last step's first. A cancel with undo MUST run the same set. A broken workflow
  rule and a replay that differs from the record run no undo, as an exception runs none.
- **FR-027**: An undo that failed for good MUST stop the remaining undos and end the run as failed with an incomplete
  undo.
- **FR-028**: `IWorkflows.CancelAsync(run, undo)` MUST end a waiting run at once, ask a running step to stop, and
  run the undos when asked to, in an advance of their own that is due at once. An advance that reaches its own end
  before it sees the cancel MUST keep that end. The answer MUST be a value that says which of these happened. A step whose
  handler succeeds or fails for good after the request MUST have its record, so that its undo runs, and the run MUST go no
  further than that step, whether or not the handler was told of the request. A step whose handler stops when it is asked
  to has no record.
- **FR-029**: An exception from the method MUST retry the advance, ten attempts in all with growing delays, and MUST
  NOT run an undo. The last attempt, and a run whose workers died in it again and again, MUST end the run as failed.

### Deploying

- **FR-030**: A run whose method reaches a step that has no record while a recorded step has not been asked for MUST
  become stalled, with the step names in its reason, and MUST NOT fail or run an undo. A stalled run MUST stay open,
  as a state of its own beside the end states of FR-024.
- **FR-031**: A recorded answer that the code can no longer read MUST stall the run.
- **FR-032**: A stalled run MUST go on by itself when a node runs code that fits its record.
- **FR-033**: `workflows check` MUST replay every open run of the database against the build, up to its last recorded
  step, list the runs that would stall with workflow, key and step, change nothing, send no step, and exit with 1 when
  it lists one. It MUST also list, with their own cause, the runs that would fail because their input no longer
  reads.
- **FR-034**: `workflows check` MUST also name stored workflow names the build does not know, and take `--json` and,
  under a store per tenant, `--tenant` and `--all-tenants`, as `jobs status` does; workflows keep no catalog store,
  so it takes no `--catalog`.

### What the build checks

- **FR-035**: The build MUST report an error for a workflow method that reads a clock, makes a new `Guid`, uses
  `Random`, or awaits a task that does not come from its `IWorkflowRun`.
- **FR-036**: The build MUST report an error for two steps of one constant name in a workflow, also on branches that
  exclude each other, and for a step with a constant name inside a loop.
- **FR-037**: The build MUST report an error for a step, wait or delay inside `using`, the `try` or `catch` block of
  a `try … finally`, or `lock`. A `try … catch` without `finally` MUST be allowed.
- **FR-038**: The build MUST report an error for a step whose request is declared in the workflow's own project and
  has no handler there. A request from a referenced assembly is not checked: a module's handlers live in its
  implementation or parts, which the workflow's project does not reference.
- **FR-039**: Each of these diagnostics MUST have an id of the series `ELWF` and a page entry in the diagnostics
  reference.

### Testing

- **FR-040**: The test host MUST advance runs with `host.Workflows.RunDueAsync()` and `AdvanceAsync()`, which run the
  jobs of their steps too, and answer a run with its steps.
- **FR-041**: The test host MUST replay a run from its start at every advance and fail the test when the method asks
  for steps that differ from the record, naming the step.

### Operating

- **FR-042**: With the module `Workflows` composed, which a host names
  ([spec 0165](0165-operating-workflows.md), FR-008), the operations `workflows.runs.list`, `workflows.runs.get`,
  `workflows.runs.cancel`, `workflows.runs.retryFrom`, `workflows.runs.acceptChange` and `workflows.runs.signal` MUST
  exist, each with a permission of its own that nobody holds until the host grants it.
- **FR-043**: `workflows.runs.get` MUST answer the run's steps, what it waits for and until when, from stored rows,
  without running workflow code.
- **FR-044**: `workflows.runs.retryFrom` MUST delete the records from the named step on, undo records included, and
  let the run go on; `workflows.runs.acceptChange` MUST let a stalled run go on from its first step that does not
  fit, deleting the records from there on, so the recorded steps after it run again.
- **FR-045**: The operations that change a run MUST be recorded in the audit trail of a host that has one.
- **FR-046**: A step of a run that starts or ends MUST send a client event that names the run and the step, without
  the request or the answer. A run that starts, ends, stalls or no longer does, fails an advance that is tried again or
  waits again after one, is let go on by a repair, is asked to cancel or gets a signal MUST send one that names the run and
  its state.

### Schedules

- **FR-047**: `[Schedule]` on a workflow whose input needs no value MUST start a run by the rules of a schedule on a
  job, with the schedule's name (`{workflow}.schedule`) as the run's key, and the build MUST refuse it on a workflow
  whose input needs a value.

### Telemetry and documentation

- **FR-048**: Each advance and each step MUST be a span under the trace that started the run, and runs MUST be
  counted by workflow and outcome.
- **FR-049**: A published page MUST describe workflows, with the table of changes that runs in flight survive, and
  the guide [Work that runs later](../docs/concepts/background-work.mdx) MUST say when a workflow is the right choice
  and when a job that enqueues a job is enough.
- **FR-050**: An ended run MUST be deleted with its steps, their jobs and its signals after its retention:
  `Elarion:Workflows:SucceededRetention` (7 days) for a succeeded or cancelled run, `FailedRetention` (90 days) for a
  failed one. An open run MUST stay.

## Success criteria

- **SC-001**: A process of four steps with an approval and a way back is one method of about twenty lines, with no
  status column and no job that enqueues the next.
- **SC-002**: Killing the process at any point of a run never runs a transactional step twice and never loses one.
- **SC-003**: A run that waits a week costs rows only; 10,000 waiting runs do not slow a node's other work.
- **SC-004**: A deployment that would stall open runs is reported by the pipeline before it rolls out.
- **SC-005**: A workflow that would not replay fails its first test, not its first crash in production.
- **SC-006**: An operator sees for every open run what it has done and what it waits for, without reading code.

## Out of scope

- Steps from a lambda: a step is a handler.
- Parallel steps over a list, and waiting for the first of several signals.
- A workflow that starts another workflow as a step; a step's handler can start one.
- A run's result value beside success or failure.
- A workflow across tenants (`[AcrossTenants]`), and schedules created while the application runs.
- Queries against a running workflow's variables: what a run has done is in its steps.
- Changing a recorded answer by hand, and migrating open runs to a rewritten flow; a rewritten flow gets a new name.
- A page for runs; it follows the page of [spec 0082](0082-operating-jobs.md).
- Links in a mail that send a signal by being opened.
- Encrypting recorded answers.

## Decisions

- [Durable work](../docs/durable-work.md), section 5: the design, and why replay was chosen over a stored position.
- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md): a run
  goes on by a message of a queue, and uses jobs through their public API.
- An ADR for workflows is written with the first pull request: replay with handler-only steps, the stalled run, and
  the stored position as the fallback when the analyzers prove not dependable.
- The choices this spec makes are in [the plan](0083-workflows.plan.md).
