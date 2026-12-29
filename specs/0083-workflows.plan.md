---
type: Plan
title: "Plan 0083: workflows"
description: "How spec 0083 is built: a run is a job row plus two tables for recorded steps and signals in a package of its own, the method is replayed against the record at every advance, and the work is cut into stacked pull requests; with the choices the spec makes and what has to be tried first."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-18T15:00:00Z }
status: stable
---
# Plan 0083: workflows

It names the choices the spec rests on, what has to be tried before the design is trusted, and
the order of the work.

## Decided, and open to change

1. **Replay, not a stored position.** The method runs again from its start at every advance and gets recorded answers
   for the steps it has done ([Durable work](../docs/durable-work.md), "Why replay"). The fallback, when the analyzers
   of FR-035 to FR-037 prove not dependable, is a stored position over the same tables. The ADR of the first pull
   request records both.
2. **A run is a job row.** Claim, lease, retry, cancel, tenant and retention are the job's. A waiting run is a job
   that is not due, or due at its timeout. No second table of timers.
3. **A package of its own, `Elarion.Workflows`,** with a migration stream of its own for the two tables, so a host
   without workflows has no empty tables (FR-002). It references `Elarion.Jobs`.
4. **SQLite is supported** because the job store is and the two tables need nothing PostgreSQL-only (FR-003). If a
   pull request finds otherwise, SQLite is refused by name instead of weakening PostgreSQL.
5. **One open run per workflow and key; a start answers the open run** (FR-006). No policies for the two cases.
6. **A wait has no default timeout** and answers nothing when it passes (FR-018).
7. **An exception from the method is a bug, not a business failure:** the advance is retried and no undo runs
   (FR-029). A failure the method wants to act on is a failed result of a step.
8. **Operating runs is a module `Workflows` of its own**, opt-in, with its own permission sets (FR-042). It shipped as a
   part of the Jobs module, so that one grant covered jobs and runs; [spec 0165](0165-operating-workflows.md) and
   [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md) replaced that: a host could not have one
   without the other, and who may retry a job could repair a run.
9. **`workflows.runs.signal` exists as an operation** for an operator. An application's own approval is still its own
   command with its own permission, which sends the signal.
10. **The limits are proposals:** 1 MB an answer, 1,000 steps a run with a warning at 500 (FR-015, FR-016).
11. **A schedule on a workflow uses the schedule's name as the run's key** (FR-047), so a run that is still open keeps
    the next one from starting, as a schedule's job does. A schedule is named by its job; the workflow's schedule job
    is `{workflow}.schedule`, and that is the key.

## To try before the first pull request is trusted

The design page lists these as open. Each is a test that stays.

- **A run that suspends is never continued.** The spike collected 2,000 abandoned runs from memory on .NET 11, with
  and without runtime async, but their `finally` blocks did not run. That is why FR-037 forbids a step inside
  `using` and `finally`. The same test runs under NativeAOT.
- **Replaying every open run before a deployment** (FR-033) is designed and not tried. It needs the workflow method to
  be callable without a host's services, which the rule "a workflow class takes no dependencies" gives.
- **The cost of an advance.** The claim is the job store's ceiling (plan 0068). A run of three steps is at least three
  advances; the load mode measures a workflow of short steps against the same steps as chained jobs.

## Order: stacked pull requests

1. **Run, steps and replay**: `[Workflow]`, `IWorkflow<TInput>`, `IWorkflows.StartAsync`, `StepAsync` for handlers
   that run at once, the record, the states, the generator, the ADR, the glossary terms without "(proposed)".
   FR-001 to FR-011, FR-013 to FR-016, FR-023, FR-024, FR-029.
2. **Steps that run as jobs.** FR-012.
3. **Waiting**: signals, delays, timeouts. FR-017 to FR-022.
4. **Undo and cancel.** FR-025 to FR-028.
5. **Stalled runs and `workflows check`.** FR-030 to FR-034.
6. **The analyzers.** FR-035 to FR-039. They come this late only in the stack's order; the first pull request already
   refuses a constructor with parameters, and no release happens before this one.
7. **The test host.** FR-040, FR-041. Its replay check is used by the tests of pull requests 1 to 5 as soon as it
   exists, so in practice it is written alongside the first.
8. **Operating, following, schedules, telemetry, the published page and the guide.** FR-042 to FR-049.

Pull requests 2 to 5 need only the first.

## Decided while building pull request 1

The decisions that are hard to reverse are in
[ADR-0241](../docs/decisions/0241-a-workflow-run-is-a-job-that-replays-its-recorded-steps.md): replay over a job row,
two tables, an advance that goes on through its steps, a hold on the job row per step, derived step ids, a partial
unique index for one open run per key, suspension by abandoning the method. Besides:

- **`StartAsync<TWorkflow, TInput>`** takes two type arguments; C# cannot infer the input from the workflow.
- **A step of a command without a value** is a plain `ICommand`: `StepAsync(name, command)` answers `Result`, with no
  `Unit` in the application's code. It runs as the step of `Unit` underneath, so its record stores null and replays
  under either form.
- **JSON metadata** (the open question below, now settled): a step's request is never stored, and its answer type is
  a root of its handler's module, resolved through the host's composed options; a workflow's input becomes a root of
  its module.
- **A start finds an open run stored under a former name,** since aliases are part of the lookup (FR-004).
- **A run's state is its job's:** waiting and running are `Running`, succeeded `Succeeded`, cancelled `Cancelled`,
  every other ended state `Failed`. `Advances` is the job's attempt.
- **Inside a step,** `IJobContext.JobId` is the step id, `ReportAsync` does nothing, and `SaveAsync`/`LoadAsync` throw:
  a run's state is its record.
- **A replay that differs** retried the advance until pull request 5 made it stall the run; on a test drain it fails
  the run with `workflow.replay_differs` and the test host throws.
- **The run key** is 1 to 256 characters, a step name 1 to 128.
- **Under a store per tenant** a run lives in its tenant's store; `StartAsync`, `GetAsync` and `FindAsync` in no
  tenant or the system scope are refused by name, as the job store refuses a tenant's job there. *Instead:* workflow
  tables in the tenant catalog as well, which would need a workflow job claimed in both kinds of store.
- **The trial "a run that suspends is never continued"** stays as two tests, with and without runtime async: the
  abandoned method is collected. NativeAOT did not run; the test project cannot publish it.

## Decided while building pull request 2

- **A step whose handler is a `[Job]` is enqueued, not run.** Its job's id is the step id and its `parent_id` the run;
  the enqueue and a step record in state `Waiting` commit together behind the run's hold, so a replay after a crash
  follows the job and never enqueues it twice. The advance ends and the run waits (`waiting`, due at 9999-01-01).
- **The wake-up is part of the job's end.** A trigger on `elarion_jobs`, filtered in its `WHEN` clause to jobs with a
  parent, makes the waiting run due in the statement that ends the step's job, on every end path: the worker, the
  handler's transaction, a cancel, a supersede, a takeover. A job that ends before the run's waiting end commits is
  caught by that end, which locks the job's row first and makes the run due at once. *Rejected:* each end path waking
  the run itself (easy to miss one), and a hint after commit (lost on a crash).
- **The answer is the job's,** kept in a new `answer` column that the job writes with its end, and copied into the step
  record by the next advance. *Rejected:* the job writing the workflow's table, which would make the job store know
  workflows.
- **A step's job that the key rules answer with another job** enqueues nothing and fails the step with
  `workflow.step_job_taken`: following a job the step does not own would tie the recorded answer to someone else's
  work. A cancelled step job answers `workflow.step_cancelled`, a superseded one `workflow.step_superseded`, a job that
  is gone `workflow.step_job_missing`; a job across tenants is refused as a step (`workflow.step_job_refused`).
- **A run woken by a step's job is found by its own node's next loop** and by other nodes at their next poll; no hint
  crosses nodes for it.
- **Known edges:** a waiting run counts as a waiting job of its queue in `jobs.queues.list`; a step job purged before
  its run read the answer (a run whose queue stayed paused past the job's retention) answers
  `workflow.step_job_missing`. `JobInfo` does not show `parent_id` yet; the operating pull request adds it.

## Decided while building pull request 3

- **A wait and a delay are records** in the step table, numbered in the same sequence as steps: `@signal:{name}#{n}`
  for the n-th wait for a signal in a pass, `@delay#{n}` for a delay. A step's name cannot start with `@`. A wait
  records `waiting` with the time it gives up (`until_on_utc`), `succeeded` with the value, or `timed_out`; a replay
  waits for the recorded instant, never for `now + timeout` again.
- **Signals are kept in a third table,** `elarion_workflow_signals`, first in, first out per run and name; a wait takes
  the oldest and copies its value into its record. ADR-0241 speaks of two tables; signals made it three. A signal of a
  name the run never waits for stays until the run is purged.
- **A signal belongs to one workflow:** the generator lists a workflow's `static readonly` signals, and the instance
  names its workflow, so `SignalAsync(signal, key, value)` needs no workflow type. Its value type is `class`, so a
  timeout answers `null`, and becomes a root of the module's JSON metadata.
- **A sender locks the run's job row `FOR UPDATE`,** inserts the signal and makes a waiting run due, in the caller's
  unit of work. The end of an advance that waits locks the same row and looks for a signal of the name it waits for,
  so a signal racing the end is never lost. The cost: a caller's open transaction holds the run's next step and its
  lease renewal until it commits, which handlers' short transactions keep short. "In the order sent" means the order
  in which senders held that row.
- **Any signal wakes a waiting run,** also one of a name it does not wait for; the extra advance replays and waits
  again. *Instead:* the sender reads what the run waits for, a read more per signal.
- **A signal to a key without a run answers `NoSuchRun`, to an ended run `Finished`;** nothing is kept. A signal can
  also be sent by run id. A signal's value is at most 1 MB.
- **A timeout is required and at least zero;** zero takes a signal already sent or answers nothing. A time past year
  9999 means waiting for the signal alone. A negative timeout or delay throws in the method and retries the advance.

## Decided while building pull request 4

- **An undo is rebuilt on replay, never stored.** Each step that asked for one registers its function as the replay
  answers it; the function runs only when undos run, with the recorded answer or nothing for a failed step. The
  record stays small and the command needs no JSON metadata or type registry. *Rejected:* storing the command, which
  makes an undo survive a change of the method but needs both.
- **Undos are records named `@undo:{step}`,** run last step first through the path of any step: in the advance's
  transaction, at least once for `[NoTransaction]`, or as a job. A replay answers recorded undos, so a crash in the
  middle runs none twice. An undo that failed for good ends the run with `workflow.undo_failed`, naming the undo, the
  undos that did not run and the method's own error, and sets the incomplete-undo flag.
- **Cancel locks in the trigger's order:** first the run's step jobs (a waiting one is cancelled, a running one is
  asked to stop), then the run's job row. A waiting run without undo ends at once (`Cancelled`); with undo it becomes
  due (`Undoing`) and its next advance replays in cancel mode, stops at the first wait or new step, runs the undos and
  ends cancelled. A running advance is asked to stop (`StopRequested`) and notices at its next hold of the run's job,
  which now reads the stop flag; with undo, a fresh advance runs the undos. `AlreadyEnded` and `NotFound` answer the
  rest; a cancel by key finds the latest run of the key.
- **The end of an advance that waits compares the run's cancel mode** with the one the advance began with, under the
  lock of the run's job row, so a cancel that races the end makes the run due at once.
- **Edges:** a cancel during a retry's backoff acts at the next attempt; `IJobs.CancelAsync` on a running run's job
  now ends it at the next hold, not at the next lease renewal; the flags `undoing` and `undo_incomplete` are written
  without the hold, as the records decide the outcome. Columns `cancel_mode`, `undoing`, `undo_incomplete` on the run
  (migration 3 of `Elarion.Workflows`); the step name widens to 134 characters for the prefix.

## Decided while building pull request 5

- **Stalled is a state** (`WorkflowRunState.Stalled`, open), read from an open run job and `stalled_on_utc`, with
  `StalledAt` and `StallReason` on the run. A replay that differs, a method that returns before its record ends, and
  a recorded answer or signal that no longer reads stall the run behind the hold: the reason is written once, a
  warning is logged once, and the run's job waits, not due, with no failure counted and no undo. A cancel, a signal
  or a step job's end still wake it; a replay that stalls again for the same reason changes nothing and logs at
  debug. ADR-0241 says a differing replay is retried; that held until this pull request.
- **A build has an identity:** a hash over the module version ids of the assemblies the build's steps can touch: the
  entry assembly, the workflows, every registered handler and its request and response types with their type
  arguments, leaving out the runtime's own. A stalled run keeps the identity of the build that stalled it. A change
  only in an assembly none of these types live in (a helper library a handler calls) is not a new build; a change to
  any counted assembly is, even in an unrelated module, and costs each stalled run one replay. *Rejected:* an id per process (every restart retries, and nodes of one
  build pass a run back and forth), a hash of the code emitted by the generator (misses a changed answer type), and a
  blind periodic retry.
- **A sweep makes stalled runs due again** on a node whose identity differs and that knows the workflow, at the
  worker's start and then at every purge, through a new upkeep seam of the job worker. During a rolling deploy a node
  of the old build stalls a woken run again with the same reason and stops; the next sweep of a new node tries again.
  The cost is at most one replay per stalled run, per new node, per purge interval. An advance that fits clears the
  stall.
- **`workflows check`** replays every open run in a dry mode that turns every send, enqueue, record, signal and wait
  into a stop and reads answers from the record alone; no handler runs and no unit of work opens. Open runs are read
  in pages of 100, one run's record at a time. It lists runs whose steps differ, whose answers no longer read, whose
  input no longer reads and whose method would fail, names stored workflow names the build does not know, and exits
  with 1 when a run is listed, a run of an unknown name is open, or a store cannot be read; 2 on a usage error. A run
  cancelled with undo is replayed with its undos; one cancelled without is skipped.
- Columns `stalled_on_utc`, `stall_reason`, `stall_build` and a partial index on stalled runs (migration 4 of
  `Elarion.Workflows`).

## Decided while building pull request 6

- **One analyzer, `WorkflowMethodAnalyzer`, ELWF007 to ELWF013.** It starts at each type that implements
  `IWorkflow<TInput>`, reads its `RunAsync`, the lambdas and local functions in it, and every method of the same type
  it reaches, and reports at the type's end; no walk of the whole compilation. Values a replay would not get again
  (007) and awaits that do not come from the run (008) have separate ids, as have a constant name in a loop (010) and
  a name the run refuses (011).
- **What the checks let through, on purpose:** awaiting an extension method on `IWorkflowRun` (reusable step helpers;
  its body is not looked into), a seeded `Random`, a `try … catch` without `finally` (a run that waits leaves its
  method without an exception, and a handler's failure ends the advance without throwing into it), a call inside a
  `finally` block itself, waits and delays in a loop (numbered by the run).
- **What they cannot see,** where the test host's replay check stays the net: a clock or a new id behind a method of
  another type or an extension's body, delegates and reflection, a field initializer of the workflow, the order of a
  hash set, a blocking `.Result`, a helper with a constant step called twice, `using` in a switch section, recursion.
- **FR-038 checks only requests declared in the workflow's project.** A module's handlers live in its implementation
  or parts, which the workflow's project does not reference (ELMOD018 warns when it does), and the manifest lists only
  handlers with a transport; walking a referenced assembly could confirm a handler, never miss one. No request is
  judged while the project declares a generic handler. The repository's test project does not run the analyzer, so
  the solution's build proves no false positive only for the samples; the four test workflows were read.

## Decided while building pull request 8: operating runs

- **The operations are a part of the Jobs module** (`[assembly: ModulePart("Jobs")]` in `Elarion.Workflows`), so they
  exist exactly when both packages are referenced and the Jobs module is composed. A part cannot declare permission
  sets, so `JobsModule` names the six permissions `workflows.runs:*` itself: `jobs:read` holds list and get,
  `jobs:operate` all six. *Cost:* a host with jobs but no workflows sees six permission names it cannot use.
  *Rejected:* a Workflows module of its own (two sets to grant), handlers in `Elarion.Jobs` behind a seam.
- **`get` answers from rows alone,** with the input and each step's answer and error, as `jobs.get` shows the
  command; `list` and the client event never carry them.
- **`retryFrom` and `acceptChange` lock the run's job row** and refuse a run whose advance is running
  (`workflows.run_advancing`) instead of waiting for it. They delete the records from the place on, waits, delays,
  undos and the ended jobs of job steps included, refuse to keep a step whose undo they delete
  (`workflows.step_undone`) or to delete a step whose job is open (`workflows.step_job_open`), clear the stall, and
  make the run due; a failed, interrupted or cancelled run's job is reopened by the statement of `IJobs.RetryAsync`
  (attempt kept, failures reset), only for the latest run of a key. `retryFrom` may name an undo record. A succeeded
  run is not retried.
- **`acceptChange` resumes at the first record that no longer fits,** kept as `stall_position` when the run stalls
  (migration 5 of `Elarion.Workflows`); a run stalled before that migration is refused.
- **`workflows.runs.signal`** reads the value through the signal's generated JSON metadata and refuses one that does
  not read.
- **The client event `workflows.changed`** (per tenant, permission `workflows.runs:get`) names the run, the
  workflow, the step, its position and state, never the key, input, request, answer or error. A step's end is sent
  after its record commits; a rolled-back step announces nothing. A merging feed shared with `jobs.changed` sends at
  most one event per step per quarter second and one "read again" for more than fifty. A change of the run itself is an
  event with `runState` and no step (added for the page of plan 0165): a run ends in a transaction after its last step's,
  and a failed advance or a stall writes no step, so a page told of steps alone would go on showing a run that runs.
- **The changing operations are audited** like the Jobs module's, without a signal's value.
- **The test host** reads a run with its steps through `host.Workflows`.

## Decided while building pull request 8: schedules and telemetry

- **A schedule on a workflow is a job of its own,** `{workflow}.schedule` (aliases `{alias}.schedule`), whose command
  is `WorkflowScheduleCommand<TWorkflow>` and whose handler starts the run with `new TInput()` and the key
  `{workflow}.schedule` in the job's transaction, so the start and the job's end commit together. Every rule of a
  job's schedule comes with it unchanged, and `jobs.schedules.*` operate it. A fire while the run is open answers
  `AlreadyRunning` and the schedule's job succeeds doing nothing. *Rejected:* the schedule on the run's own job, which
  an overtake would fail while it waits. "Needs no value" is the rule of a job's schedule: not abstract, a constructor
  without parameters, no `required` member; ELWF014 refuses the rest, and a workflow name longer than 119 characters
  is refused because `.schedule` must fit a job's name. Under a store per tenant each tenant's store has its schedule
  and its run.
- **Telemetry follows the job store:** source and meter `Elarion.Workflows`. An advance is a span `workflow {name}`,
  the child of its job's attempt span, which is under the trace that started the run; steps, job steps, waits, delays
  and undos are child spans, and a step's job is enqueued under its step's span. A step answered from its record has
  no span. Tags hold the workflow's name, the run id, the step's name, position, kind and outcome, never a key, input,
  request or answer. Counters `elarion.workflows.runs.started`, `runs.ended` (by outcome), `runs.stalled`,
  `advances` and `steps`, by workflow name and outcome, counted when what they count commits; no run id or step name
  in metrics. A run's end is counted through a seam the job store resolves from its host, so an end the job store
  writes is counted too. Nothing allocates when nothing listens. The job store's attempt duration already measures an
  advance, so workflows add no histogram.

## Moved onto the queue and the public API of jobs

[ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 2:
a layer uses only the public API of the layer below. Where the sections above speak of the run's job, this holds now.

- **A run is a row of its own.** `elarion_workflow_runs` holds its state, input, error, times and tenant. What makes it go
  on is a message `{workflow}.advance` in the queue `workflows.advances`, whose key is the run's id: `ExclusiveKeys` keeps
  two advances of a run apart, and one waiting message per run is brought forward by whoever wakes it. *Rejected:* the
  run's row as the queue's row, which is what coupled the packages.
- **The fence is the message** ([ADR-0325](../docs/decisions/0325-a-workflow-advance-is-fenced-by-its-message.md)). An advance
  begins with a read of the run and its records. Each transaction it writes in locks the run's row and asks in the same statement
  whether the message is still its own, and nobody takes the message over before that transaction ends, so an advance that lost its
  lease writes nothing. `advances` is a count that the first of these transactions raises. A cancel and a repair lock the run's
  messages after its row, so no advance begins before they commit. *Replaced:* a number raised in a
  transaction at the start of the advance and compared by the others, which cost a commit per advance.
- **A step's job is enqueued through `IJobStore`,** with the step id as its id and the run as its parent, and its end is
  told to `IJobParentObserver` in the transaction that ends the job: the observer writes the answer into the step's record and
  wakes the run. The trigger, the copy by the next advance and `workflow.step_job_missing` are gone: an ended job's answer
  is in the record already. *Rejected:* the trigger, which was a statement of one package on the table of another.
- **The queue ends what cannot go on.** Ten attempts, or three lost workers, end the run through the message's
  `EndedAsync`, with `workflow.exception` or `workflow.worker_lost`. The queue keeps no dead message; the run's row says it.
- **Upkeep is the package's own:** once an hour each node wakes the stalled runs of other builds and deletes the ended runs
  past their retention (FR-050), with the jobs of their steps through `IJobStore.DeleteEndedAsync`.
- **A request to stop reaches a step in two ways** (FR-028). On the node that runs the advance it cancels the advance's token
  as soon as the cancel commits, on another node with a hint or the next renewal of the lease; and the next lock of the run's row
  reads it. Only a step outside the advance's transaction can be told: a step inside it holds the row, so the cancel waits for it.
  The record of a handler that answered is therefore written without the token, and ends the advance there when the lock
  shows the request. *Rejected:* writing it with the token, which lost the record, and with it the undo, of a step that had
  changed another system; and letting the method go on after the record, which ended a run as succeeded although the
  cancel came during its last step. A failure answered under a cancelled token is recorded only when somebody asked the run
  to stop: a shutdown is no failure of the step, which runs again.
- **An advance's span** is the child of the start's span and links the queue's span, since the message that wakes a run may
  come from another trace.
- **The stream starts anew.** The package was not released, so its migrations are one version.

## Not decided yet

- Whether the input and the signals' values may hold personal data, and what a run's retention then is. A run's key
  must not hold any (design page).
