---
type: Concept
title: "Durable work: jobs, workflows and durable objects on the application's database"
description: "Proposed direction: a command handler that can run later as a durable job, written in the caller's unit of work and finished in its own, and a workflow whose steps are such handlers; the decisions, what was rejected, what nineteen other projects and nine consuming applications contributed, and the order to build it in."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T18:00:00Z }
status: draft
stale_after: 2027-06-30
---

# Durable work: jobs, workflows and durable objects on the application's database

Elarion has no released durable one-off job and no workflow. Its scheduler loses a one-off job with the process, and the
published advice is to publish an outbox event instead. This page is the plan for both and for what is built from the
same parts. The job store is being built; nothing else on this page exists yet.

Jobs and schedules are decided in [ADR-0221](decisions/0221-a-durable-job-is-a-command-that-runs-later.md) and specified
in [spec 0068](../specs/0068-durable-jobs.md) and [spec 0069](../specs/0069-schedules-and-node-timers.md) (both
approved), which win over sections 3 and 4 where they say more. [ADR-0224](decisions/0224-tenancy-builds-on-jobs.md) and
[spec 0070](../specs/0070-jobs-across-tenants.md) decide how tenancy builds on jobs, and
[ADR-0225](decisions/0225-the-job-row-is-the-one-durable-wake-up.md) with
[spec 0073](../specs/0073-durable-primitives.md) the primitives of 3.7. Durable objects (3.7) are proposed in
[ADR-0231](decisions/0231-a-durable-object-is-a-class-whose-calls-are-transactions.md). Workflows (section 5) and
operating (section 6) are still a proposal.

**In one paragraph.** A **job** is an ordinary command handler that runs later. Enqueueing it writes a row in the
caller's unit of work, so it exists exactly when the caller's data does. When the handler runs in a transaction,
the same commit that stores its data marks the job done. A **workflow** is a plain C# method that calls such
handlers as named steps, sleeps, and waits for signals; it suspends to a row and goes on from its recorded steps.
One worker, one table of due work, the application's own PostgreSQL or SQLite, and no service beside the
application.

```csharp
// Enqueue: in the same transaction as the invoice, or not at all.
await jobs.EnqueueAsync(new SendInvoiceEmail.Command { InvoiceId = invoice.Id }, ct);

[Job("invoices.sendEmail")]
[NoTransaction]                                  // talks to a mail server: hold no transaction meanwhile
public sealed class SendInvoiceEmail(ISqlSession db, IInvoiceEmailSender email) : IHandler<SendInvoiceEmail.Command> {
    public sealed record Command : ICommand { public required Guid InvoiceId { get; init; } }
    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) { … }
}
```

## 1. Where Elarion stands

| Need | Today |
|---|---|
| Recurring work, once per cluster | `[ScheduledJob]` with claims: once, but a run is lost when its process dies, and missed when all nodes are down |
| React to a fact after the commit | Integration event, outbox, inbox. Sound; stays |
| "Do this once, soon or on Friday" | `IJobScheduler`, in memory: lost on a restart, known to one node only |
| Work of minutes or hours | nothing; the outbox delivers one group at a time per node, under a two-minute lease for the whole batch |
| Several steps over days | nothing |

[ADR-0025](decisions/0025-distributed-scheduler-coordination.md) planned durable one-offs on top of the outbox, and
named when to give that up: when volume, run time or per-job behaviour outgrow the shared pipeline.
[What consuming applications built](research/2026-12-16-durable-work-in-consuming-applications.md) says that this is
the normal case. Of nine applications, one has an outbox and three run on SQLite. Three mark interrupted runs as failed
at every start, one polls up to ten seconds for its own commit, and one keeps "back up, then deploy" in memory and
says in a comment what is lost. Their runs take minutes to hours.

The tutorial shows the gap too: the flagship invoice mail is enqueued in memory after the commit, with a note that
it can be lost.

## 2. What the others contribute

Each project has a note; this table holds only what decided something here.

| Project | Taken | Left out |
|---|---|---|
| [Laravel for Rust](research/2026-12-16-laravel-rust-durable-work.md) | replayed method with named steps; unique start; early signals; the table of changes in flight | enqueue after the commit, and a wake-up as a second job that a `recover` command must repair |
| [River](research/2026-12-16-river-durable-work.md) | insert *and* complete in the application's transaction; unique index over states | rescue after an hour |
| [Oban](research/2026-12-16-oban-durable-work.md) | a decision table in the docs; retry and cancel as a handler's answer | a graph of jobs as the only workflow |
| [Rails](research/2026-12-16-rails-durable-work.md) | a checkpoint inside one long job; tests that interrupt it | a queue in a separate database |
| [DBOS](research/2026-12-16-dbos-durable-work.md) | the step's record commits with the step's data; notify is only a hint | identity by position; recovery by a configured node id |
| [Absurd](research/2026-12-16-absurd-durable-work.md) | recovery inside the claim, by any worker; signals kept when early | names without any check; a timeout that is forgotten |
| [Temporal](research/2026-12-16-temporal-durable-work.md) | one method is both a job and a step; a broken deploy never fails a run; the schedule as an object of its own; real histories replayed before a deployment; a business key per run | the server, the native library, seven ID policies, six overlap policies, message handlers beside the method |
| [Dapr](research/2026-12-16-dapr-workflow-durable-work.md) | *stalled* as a state with a reason | sidecar, placement, scheduler |
| [Durable Task](research/2026-12-16-durable-task-durable-work.md) | the list of analyzers that replay needs | replay without them |
| [Restate](research/2026-12-16-restate-durable-work.md) | the attempt number as a fence; a test mode that replays at every step | a server; pinning runs to old builds |
| [Inngest](research/2026-12-16-inngest-durable-work.md) | different words for waiting, dropping, replacing | events missed when they are early |
| [Elsa](research/2026-12-16-elsa-durable-work.md) | proof that a library in the process is enough; repair of many runs by a filter; one mechanism to start and to resume | durability as an option; graphs of activity objects; resume links that act on GET |
| [MassTransit](research/2026-12-16-masstransit-durable-work.md) | due time, retry time and delay are one column | outbox and transport in one database; state machine DSL |
| [Wolverine](research/2026-12-16-wolverine-durable-work.md) | one message at a time per instance; the case against replay (section 5) | a leader |
| [NServiceBus](research/2026-12-16-nservicebus-durable-work.md) | one transaction for queue and data; attempts committed with the claim | an open transaction as the lease for long work |
| [Hangfire](research/2026-12-16-hangfire-durable-work.md) | succeeded jobs expire, failed ones stay | type names as identity; a fixed lease |
| [Quartz.NET](research/2026-12-16-quartz-net-durable-work.md) | `Keep` and `Replace` for a duplicate | at most once as the default |
| [TickerQ](research/2026-12-16-tickerq-durable-work.md) | a separate count of lost workers | stopping every old node when a contract changes |
| [Cloudflare](research/2026-12-17-cloudflare-durable-objects-and-workflows.md) | a named object with typed methods, one at a time, and one alarm; the undo registered at its step; waiting costs no slot | an object that lives in one place; a database per object; a wait that throws |

**No library fits as a dependency.** MassTransit 8 loses its support on 2026-12-31 and version 9 is closed and
paid. TickerQ has been commercial since 10.5 and needs a certificate to run. Hangfire stores type names and supports
its paid batches only on storages other than PostgreSQL. Quartz.NET is the closest (Apache-2.0, AOT-capable core,
enqueue in the caller's transaction), but it runs an enqueued job at most once by default and has no workflow. DBOS,
Restate, Inngest and Absurd have no official .NET SDK; Temporal needs a server.

**What nobody offers in .NET**, as far as the notes show: enqueue, the job's data, the job's completion and a
workflow step's record in the application's own commits, under NativeAOT. Elarion gets there cheaply because one SQL
session already is the unit of work.

## 3. Jobs

### 3.1 A job is a command handler

`[Job("name")]` on a handler whose request is an `ICommand` makes it enqueueable. There is no job base class, no
payload type beside the command, and no second pipeline: validation, transaction, telemetry and audit run as they do
for every other caller. The same handler can be an operation, a job and a workflow step. A requirement declared on it
(`[RequirePermission]`) is a build error on a job, because a job has no user.

- **The name is required and is the stored identity.** `Aliases` names former ones. Two jobs with one name, and an
  enqueue of a command whose handler is no `[Job]`, are build errors.
- The command's JSON metadata is generated already, so nothing new is needed for NativeAOT.
- **It runs as an application call**, like a consumer or a scheduled job. The row keeps the tenant, the trace and
  the id of the user who caused it; the last one is for the audit trail and grants nothing.
- The in-memory one-offs go: `IJobScheduler.EnqueueAsync`, `ScheduleAsync` and `IScheduledJob<TPayload>`. Two ways
  to enqueue, of which one forgets, is the trap the applications fell into. Work that may be lost has `IAfterCommit`.

### 3.2 When it commits

| The handler | The job is marked done | So |
|---|---|---|
| runs in the command transaction (the default) | **in that transaction** | its database work takes effect once, crash or not |
| is `[NoTransaction]` | after it returned | it may run again; `IJobContext.JobId` stays the same and is the idempotency key for the remote side |

A handler that waits for another system belongs in the second row, because a transaction must not stay open for the
length of a network call. The worker logs a warning when a transactional job holds its transaction longer than
30 seconds.

### 3.3 Failure

| What happened | What follows |
|---|---|
| An exception, `ErrorKind.Internal`, or the framework's own `concurrency.*` conflict | retried: 10 attempts, 10 seconds doubling to an hour, with jitter. A `[ResiliencePolicy]` replaces that |
| Any other failed `Result` | **failed at once**. "The invoice is already paid" does not change by trying again |
| The handler answers `JobError.RetryAfter(…)` | retried at that time |
| The host shuts down, or the worker died | `OnInterrupted` decides: `Retry` (the default; no attempt is used up, and a job whose worker died three times ends) or `Fail` |

`OnInterrupted = Fail` ends in a state of its own, *interrupted*, and is for work that must not start again unasked: an
encode, a paid generation, a deployment. It replaces the sweep at start that three applications wrote. A job that
was only *queued* always survives.

### 3.4 One at a time, and duplicates

```csharp
[Job("stacks.deploy", Queue = "deployments", WhenWaiting = WhenWaiting.Merge)]
[JobKey("stack", nameof(Command.StackId))]       // never two running jobs with this key, across all nodes
[NoTransaction]
public sealed class DeployStack(…) : IHandler<DeployStack.Command> { … }
```

Both rules stand on the handler, as `[Exclusive]` does, so no caller can forget them.

- **`[JobKey]`** excludes: the claim passes over a job whose key is running, so no worker waits. It is a key across
  jobs, so a backup and a deployment of one stack exclude each other.
- **`WhenWaiting`** says what happens when a job of the same tenant, name and key already *waits*: `Add` (the
  default), `Keep` the waiting one, `Replace` it (with a delay, that is a debounce), or `Merge`. The answer says whether
  a row was created. A job that would wait for its retry while a newer one waits ends as *superseded*, so there are
  never two.
- `[Exclusive]` on the handler still holds for every caller: it waits inside the transaction. The key is the cheaper
  answer for jobs, because a job that cannot run yet is not started.
- **`Queue`** names a lane with a limit per node and a limit across nodes, both changeable while the host runs.
- A key promises exclusion and no order: a job that waits for its retry lets the next one pass. Strict order per key
  comes when an application needs it here; today one has it, in a queue of its own.

### 3.5 Long jobs

`IJobContext` is injected where a handler wants it and does nothing when the handler was called directly:

- `ReportAsync(percent, text)` stores throttled progress and sends a client event, so a page shows it from any node;
- `SaveAsync(state)` and `LoadAsync<T>()` keep a cursor across attempts, written in the handler's transaction when
  there is one;
- cancellation arrives as the token, from any node. `jobs.CancelAsync` answers *cancelled*, *requested* or *too late*.

### 3.6 Schedules, and the work of one process

A schedule is one more thing that enqueues a job. Whether recurring work is durable is never a setting; it follows from
whose work it is.

| Whose work | Written as | So it is |
|---|---|---|
| the application's: reminders, billing, cleaning up rows | `[Job]` and `[Schedule]` on a command handler | durable, once per cluster |
| one process's: refreshing what it holds in memory | `[NodeTimer("5m")]` on a method | in memory, on every node |

```csharp
[Job("invoices.flagOverdue")]
[Schedule(Cron = "0 0 8 * * *", TimeZone = "Europe/Vienna")]
public sealed class FlagOverdue(…) : IHandler<FlagOverdue.Command> { … }
```

The two fit on different things, and only the first knows a cron expression: "8:00 in Vienna" is never the work of one
process. Both replace `[ScheduledJob]`. Of its twelve options four remain, because the rest are rules now: runs of one
schedule never overlap, at most one waits, one run catches up after a downtime, and `Every` counts from the last run.

A schedule is a row of its own, so an operator can pause it or run the job now without a deployment. `[Schedule]` will
stand on a workflow as well, because a run is a job.

### 3.7 What else a job row gives

**The job row is the only thing in Elarion that wakes up later.** A delay, a retry, a schedule, an alarm and a
workflow's sleep are the same due time, found by the same worker. Two small calls come with it
([spec 0073](../specs/0073-durable-primitives.md)):

| Call | For |
|---|---|
| `new JobOptions { OnceKey = "stripe:evt_1" }` | a webhook that arrives twice adds one job |
| `jobs.CancelWaitingAsync<CancelUnpaidOrder.Command>(orderId)` | a deadline that is no longer needed; no id to store |

A **durable object** adds a state ([spec 0074](../specs/0074-durable-objects.md)): a class with a key per instance, typed
methods and one alarm. Each call is a database transaction under the object's lock, so any node can run it, and it commits
together with the command that made it. It differs from an actor, which keeps its state in the memory of one process and
forgets its timers with it. An actor with durable state may later be built on such an object; what that needs first is in
[ADR-0231](decisions/0231-a-durable-object-is-a-class-whose-calls-are-transactions.md).

Jobs are not built on objects, although Cloudflare's order suggests it. An object's storage is its own, so an enqueue
would no longer commit with the caller's data.

## 4. The machine

- **One package, `Elarion.Jobs`**, on the SQL session and with its own migration stream, like the outbox, for
  **PostgreSQL**, with SQLite following from the first version. Contracts live in `Elarion.Abstractions`. A host that
  composes a job without a database refuses to start. Under a store per tenant the worker visits every store (ADR-0164).
- **One due-time column** is delay, retry time and wake-up. A partial index covers waiting rows only.
- **The claim** is one short transaction: return the jobs of dead workers, then take due rows whose name this node
  knows, whose key is free and whose queue has room. It runs under one advisory lock, so limits and keys are exact; a
  unique index on the key of running rows is the second line. At ten nodes one claim at a time is enough.
  "Whose name this node knows" is what makes a rolling deployment safe.
- **The lease belongs to the worker process, not to the job.** A worker has a random id and one row it renews every
  ten seconds; a job names its worker and its attempt number. Every later write checks that attempt, so a worker that
  was given up can finish nothing, and its data rolls back with it.
- **A takeover has two steps.** A sweep that finds a lease expired only marks the worker as suspected; a later sweep
  takes its jobs when the lease was still not renewed. SQLite needs this: it has one writer, so a transaction longer
  than the lease keeps a healthy worker from renewing. Tried for this page with SQLite 3.54.1 and two workers on one
  file: with one step, the waiting sweep got in before the waiting renewal in four of five runs and a live job ran
  twice; with two steps in none of ten, and a dead worker's jobs were still taken over.
- **Wake-up**: at once on the same node after the commit. The others poll every second today. On PostgreSQL a node that
  cannot run the job itself will wake them with `NOTIFY` after the commit
  ([spec 0073](../specs/0073-durable-primitives.md), FR-010); the poll stays for hints that get lost.
- **Retention**: succeeded jobs 7 days, failed and interrupted ones 90.

**Why not a lease per job**, which several of the notes recommend: renewing it updates the row that a transactional
job must update to finish. Tried for this page on PostgreSQL 18.7, a handler under repeatable read or serializable then
failed with "could not serialize access due to concurrent update" and lost its data; with the lease on the worker's row
both succeeded. It is also one write per node and interval instead of one per job. What a lease per job is said to add,
noticing a job that hangs, it does not do when a background timer renews it; a timeout per attempt does.

## 5. Workflows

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

        return await run.StepAsync("deploy", new DeployStack.Command { … },
            undo: _ => new RestoreStack.Command { Archive = backup.Value.Archive });
    }
}

await workflows.StartAsync<SafeDeploy>(new(stackId, "2.4"), key: $"stack:{stackId}", ct);   // in the caller's transaction
await workflows.SignalAsync(SafeDeploy.Approval, $"stack:{stackId}", new Approval(true), ct);
```

**A run is a job.** It is claimed, leased, retried, cancelled and listed like one. Cloudflare's engine comes down to the
same four parts: a row for the run, its recorded steps, one worker at a time and a time to wake up. Two tables come on
top of the job: recorded steps and signals. They are a package of their own, `Elarion.Workflows`, so an application
without workflows has no empty tables.

**Every step is a handler.** `StepAsync` sends a command or a query. There is no step that takes a lambda. That one
rule carries the design:

- the step's record commits **with the step's data**, in the transaction of 3.2. A crash repeats a step only when it
  was `[NoTransaction]`;
- request and answer have generated JSON metadata, a name in the traces and tests of their own;
- **a workflow class takes no dependencies**, so it has nothing to do I/O with. This is how the determinism that replay
  needs is enforced, and not by asking for discipline;
- when the handler is a `[Job]`, the step runs as a job, with its queue, key, retries and progress, and the run sleeps
  meanwhile. Otherwise it runs at once, on the run's worker.

**A run has a business key**, such as the stack or the order, without personal data. `StartAsync` answers *started* or
*already running* with the run that is open; a run that has ended does not stand in the way of a new one. Temporal has
seven policies for the two cases; one answer is enough here, and it makes starting twice harmless.

**A signal is declared once**, on the workflow, with its name and type, and both sides use the declaration. A name
written twice as a string would show its typing error after three days of waiting.

**Waiting costs a row.** `WaitAsync`, `DelayAsync`, `DelayUntilAsync` and a step that runs as a job end the advance;
nothing stays in memory, and a run that waits takes no place in its queue's limit. A signal that comes early is kept. The
timeout of a wait has no default and has to be written down; it is recorded like any answer and returns nothing instead
of throwing. A `DelayUntilAsync` whose time has passed goes on at once. On Cloudflare a wait ends after 24 hours unless
told otherwise, and both cases throw and fail the run.

`SignalAsync` is written in the caller's unit of work and answers *accepted*, *no such run* or *finished*. An approval
page is therefore an ordinary command with its ordinary permission, which also validates and answers, so no second kind
of message is needed. An integration event consumer that starts a run or sends a signal is the link to the rest of the
application. What a run has done and what it waits for, until when, are rows: reading them runs no workflow code.

**Failure is a value.** A step that used up its attempts returns a failed `Result`, so the method decides with an `if`
what follows.

**The undo stands at its step.** `undo:` names the command that takes a step back, made from the step's answer, which is
empty for a step that failed. When the run ends with an error, the undo commands of the steps that succeeded and of the
one that failed run as steps of their own, the last one first. An operator can cancel a run with or without them. An
undo that fails for good stops there and the run ends as *failed, undo incomplete*, because somebody has to look.
Without this, a chain of four steps needs four nested `if`s that all have to be right. It is Cloudflare's `rollback`,
with a command in place of a lambda, so it keeps its own transaction, retries and tests.

**Time comes from the run.** `run.StartedAt` is the same in every replay. Any other clock reading is an answer of a step.

**An answer has at most 1 MB**; a larger result goes into blob storage, and the step returns its
reference.

### Deploying while runs are in flight

A step is found by its **name**. When the method reaches a step that has no record while recorded steps have not been
asked for, the code no longer fits the history, and the run becomes **stalled**, with the step names in the reason. It
is not failed. It goes on when code arrives that fits, or when an operator accepts the change for it.

| Change | Runs in flight |
|---|---|
| Change what a handler does | continue |
| Add a step after everything a run has done | continue |
| Add or rename a step before something a run has done | stall |
| Remove a step that a run has done, with no new step after it | continue |
| Change a step's answer so the stored one does not read | stall |
| Rewrite the flow | new workflow name; keep the old class until its runs have ended |

**`dotnet run -- workflows check` says so before the deployment.** It replays every open run of the database against
the new code, up to the last recorded step, and lists the runs that would stall, with the step. This is safe because a
workflow can do nothing but ask for steps. Temporal offers the replay of recorded histories in tests; here the
histories are in the application's own database, and a pipeline can ask for all of them.

### Why replay, against the good case for not doing it

Wolverine and Elsa store a position instead, and have no determinism rules and no history to fit. The price is the
code: a state machine, or a graph of objects, where C# has `if`, `for` and variables. Two of the notes lean that way.
Replay is chosen because the rule above removes most of its usual cost, because the chains applications need are two or
three steps long, and because a reader understands the method without learning a model. What remains is the table
above.

Cloudflare replays as well, and tried a state machine first and gave it up, because it has to know the code ahead of
time. Its rules for determinism are a page that asks for care; here most of them cannot be broken, and the build finds
the rest.

That rest is: a clock, `Guid.NewGuid`, `Random` or an await that does not come from `run`; a name
used twice, or a constant one in a loop; a constructor with parameters; `using` or `finally` around a step. A run has
at most 1,000 steps and warns at 500.

The last item comes from a spike for this page: a run that suspends is simply never continued. On .NET 11, with and
without runtime async, 2,000 abandoned runs were collected from memory, and a later advance went on without repeating a
step; but their `finally` blocks did not run. **If the analyzers turn out not to be dependable, the fallback is a
stored position over the same tables.**

## 6. Operating and testing

- **A packaged Jobs module**: `jobs.list`, `jobs.get`, `jobs.retry`, `jobs.cancel`, `jobs.pauseQueue` and the same for
  runs, as operations with their own permissions, granted to nobody by default. So an agent, a script and a page use
  one API. The page is a component of the UI packages.
- **Many at once**: retry and cancel take a filter (name, state, time), because after an outage the operation is "run
  every failed mail since 14:00 again". Each job is changed on its own, and the answer says how many were.
- **Following a run**: each recorded step sends a client event, so a page shows the steps as they happen, from any node.
- **Repair of a run**: *run again from step X* deletes the records from that step on and wakes the run; *accept the
  change* lets a stalled run go on with the new code. Both are written to the audit trail.
- **Schedules**: list, pause with a note, resume, run now.
- **On the command line**: `dotnet run -- jobs status` shows what waits, what failed, and stored names that this build
  does not know. A deployment can check that before it starts.
- **Telemetry**: a span per attempt, under the trace that enqueued it; counts and delay per queue.
- **Tests run the real store** (ADR-0154). `host.Jobs.RunDueAsync()` works until nothing is due, `AdvanceAsync(days)`
  moves the clock and runs what that made due, `host.Jobs.Pending<T>()` lists. Workflow tests replay from the start at
  every step, so code that does not replay fails in a test and not after a deployment.

## 7. When to use what

This section is the source text of the published guide, which appears with the feature: the website describes only what
has shipped ([spec 0069](../specs/0069-schedules-and-node-timers.md), FR-033).

### Three questions

1. **What starts the work?** Someone's action, or the clock?
   - An action, and the work must happen: enqueue a **job**. This also holds for "in three days" (a job with a delay)
     and for "as soon as a row is there" (whoever writes the row enqueues the job).
   - An action, and the work may be lost: `IAfterCommit`.
   - The clock: question 2.
2. **With three nodes, should it happen once or three times?**
   - Once: a **job with a `[Schedule]`**. The work belongs to the application.
   - Three times, because each process has its own copy of something: a **`[NodeTimer]`**.
   - Not sure: `[Schedule]`. Running once is right for nearly all recurring work, and a run is not lost.
3. **Does it have several steps, with a wait for days or for a person between them?** Then it is a **workflow**,
   whatever starts it.

The answer does not depend on how many nodes run today. A reminder sent by a timer looks right on one node and goes out
twice on the day a second one starts.

### Schedule or node timer

| | `[Job]` and `[Schedule]` | `[NodeTimer]` |
|---|---|---|
| Whose work | the application's | one process's |
| On three nodes | runs once | runs three times, once on each |
| When | `Cron = "0 0 8 * * *"` or `Every = "5m"` | an interval only, `"5m"` |
| The process dies during a run | it runs again | the run is lost; the timer starts with the next process |
| Every node was down | one run catches up | nothing to catch up |
| Retry, history, cancel, pause, run now | yes | no |
| Needs a database | yes | no |
| Written on | a command handler | a method of a service |

An interval alone does not decide it. Both of these run every five minutes:

```csharp
[Job("sessions.purge")]
[Schedule(Every = "5m")]        // the rows exist once, so one node deletes them
public sealed class PurgeSessions(…) : IHandler<PurgeSessions.Command> { … }

[NodeTimer("5m")]               // every process holds its own copy, so every node reloads it
public ValueTask ReloadPricesAsync(CancellationToken ct) { … }
```

### Examples

| Work | Use | Because |
|---|---|---|
| flag overdue invoices every morning | `[Schedule]` | one set of invoices |
| fetch exchange rates every hour and store them | `[Schedule]` | one table |
| delete old files in the blob store | `[Schedule]` | one store for all nodes |
| delete temporary files on the node's own disk | `[NodeTimer]` | each node has its own disk |
| reload a price list held in memory | `[NodeTimer]` | each process has its own copy |
| ping the connections this process holds | `[NodeTimer]` | no other process can |
| send the invoice mail after the invoice is created | job | an action starts it |
| remind the customer three days after the order | job with a delay | an action starts it, once per order |
| look every five seconds whether a row is waiting | job, enqueued by whoever writes the row | the clock is only a substitute for the action |
| warm a cache once at start | a hosted service | it does not repeat |
| deploy, wait for an approval, then go on | workflow | it waits between steps |

### Signs of the wrong choice

- A `[NodeTimer]` sends a mail, calls another system to change something, or writes rows that every node shares: it
  does so once per node. Make it a job.
- A `[NodeTimer]` begins with a check whether another node has already done the work: that check is what a schedule
  does.
- A `[Schedule]` refreshes a field or an in-memory cache: only the node that happened to run it is up to date.
- A schedule runs every few seconds and usually finds nothing: enqueue a job where the work arises.

### Patterns

One rule is behind all of them: **make each job the size of what should be repeated when it fails.** A job that does one
thing in its own transaction needs no check whether it was already done, because its changes and its end commit
together.

| The work | The pattern | A check of your own? |
|---|---|---|
| many rows, each for itself | one job finds them, one job per row does the work | no |
| something in every tenant, by the clock | a plain `[Schedule]` | no |
| something in every tenant, triggered | a job hands it out with `ITenantJobs.EnqueueInEachAsync` | no |
| one result over all tenants | a job across tenants that reads in a loop and writes once | no |
| a call to another system | pass the job's id along | the other system's |
| a status that moves on: ordered, paid, fulfilled | a column, changed under a condition, and a job for what follows | no |

#### Many rows

```csharp
[Job("invoices.remindOverdue")]
[Schedule(Cron = "0 0 8 * * *", TimeZone = "Europe/Vienna")]
public sealed class RemindOverdue(…) : IHandler<RemindOverdue.Command> {
    // reads the ids of the overdue invoices, then for each:
    //     await jobs.EnqueueAsync(new RemindCustomer.Command(id), ct);
}

[Job("invoices.remindCustomer", WhenWaiting = WhenWaiting.Keep)]
[JobKey("reminder", nameof(Command.InvoiceId))]
public sealed class RemindCustomer(…) : IHandler<RemindCustomer.Command> { … }
```

A row that fails is retried alone, and the others are done. `Keep` with the key stops tomorrow's run from adding a
second job for a row that still waits.

*Instead of* one job that loops over the rows: its one transaction makes every row share the fate of the worst. A loop
that opens a transaction per row fails inside a command handler, which already has one. For many small rows that need no
retry of their own, declare `[NoTransaction]` on the scheduled job and send a command per row.

#### Something in every tenant

Under a store per tenant every schedule already runs once in each tenant. By the clock there is nothing to add:

```csharp
[Job("sessions.purge")]
[Schedule(Cron = "0 0 3 * * *")]      // once in each tenant, each with its own transaction and retries
public sealed class PurgeSessions(ISqlSession sql) : IHandler<PurgeSessions.Command> { … }
```

When something triggers the work, such as a new price list, one job hands it out
([ADR-0224](decisions/0224-tenancy-builds-on-jobs.md)):

```csharp
[Job("prices.recalculateAll")]
[AcrossTenants]                       // tenancy's attribute: once, for the application and in no tenant
[NoTransaction]
public sealed class RecalculateAll(ITenantJobs tenants) : IHandler<RecalculateAll.Command> {
    // await tenants.EnqueueInEachAsync(new RecalculateTenant.Command(priceListId), ct);
}

[Job("prices.recalculateTenant")]
public sealed class RecalculateTenant(ISqlSession sql) : IHandler<RecalculateTenant.Command> { … }
```

When the first job dies half way, it starts again, and the tenants that already have their job get no second one. When a
tenant's job dies, only that tenant runs again.

*Instead of* a loop with `ITenantLoop` that does the work itself: after a crash it starts with the first tenant again,
and every tenant's work needs a check whether it was done. The build warns about it.

*Take care* that the command is the same in every attempt. `new Command(DateTimeOffset.UtcNow)` is a new one each time
and is handed out again; take the time from the command of the first job.

#### One result over all tenants

A report reads every tenant and writes one result. This is what the loop is for: reading twice harms nobody, and the
result is written once at the end, over the one of an earlier attempt. Suppress the warning with that reason.

#### A call to another system

A payment or a mail cannot be rolled back. When the process dies after the call and before the job is marked done, the
call is made again, and no framework can prevent that. Pass `IJobContext.JobId`, which is the same in every attempt, as
the idempotency key, so that the other system recognises the second call. Where it has no such key, decide which is
worse, twice or not at all; for the second declare `OnInterrupted.Fail`, and someone looks at it. Keep such a call in a
job of its own, so nothing else is repeated with it.

#### A status that moves on

An order is ordered, then paid, then fulfilled. Pages list orders by this status, so it is a column, and each move is a
command that names the status it expects:

```csharp
// UPDATE orders SET status = 'Paid' WHERE id = @id AND status = 'Ordered'
var moved = await MarkPaidAsync(command.OrderId, ct);
if (moved == 0) return Result.Success();                                   // paid already, or cancelled meanwhile
await jobs.EnqueueAsync(new FulfilOrder.Command(command.OrderId), ct);     // commits with the status
await jobs.CancelWaitingAsync<CancelUnpaidOrder.Command>(command.OrderId, ct);
return Result.Success();
```

`CancelUnpaidOrder` is a job that the order enqueued with a delay of three days, with the order as its `[JobKey]` and
`WhenWaiting.Replace`. It expects `Ordered` too, so a payment at the last second wins or loses as a whole.

*Instead of* a workflow that holds the status: a list of unpaid orders would have to ask each run. Use a workflow when
the place in the code is what matters and nobody lists by it, as in "back up, wait for the approval, deploy".

### Everything else

| I want to … | Use |
|---|---|
| change several rows together | one command |
| let other modules react to a fact | integration event |
| resume one long loop | job with a cursor |
| do several things, wait for days or a person, undo on failure | workflow |
| list, join or report on it, also when it has a status | a table and commands |
| keep a small value per key with a rule, such as a quota, or give a thing with a key several operations, rules and a moment at which it acts | durable object (3.7) |
| keep live state in memory per key, which may be lost | actor |

The story in one sentence: *write a handler; call it now, later, on a schedule or as a step, and your database
commits the rest.*

## 8. Order of work

1. **Jobs** (3.1 to 3.4 and section 4): both databases, follow, cancel and run again by id, testing, removal of the
   in-memory one-offs. The tutorial's invoice mail and the Billing sample move over; the sample must get shorter. This
   slice alone replaces most of what the applications built.
2. **Schedules and node timers** (3.6), released together with slice 1, so applications rewrite their jobs once.
3. **Once and the waiting job of a key** ([spec 0073](../specs/0073-durable-primitives.md), FR-001 to FR-009), the wake-up
   of other nodes (FR-010 to FR-013), then
   **jobs across tenants** ([spec 0070](../specs/0070-jobs-across-tenants.md)), then the removal of `[ScheduledJob]`.
4. **Operate**: the module with its filters, the command line, progress and cursor (3.5), then the page.
5. **Workflows**: steps with their undo, delays, typed signals, schedules on workflows, the analyzers, the replaying
   test host and `workflows check`. They get a spec of their own first.
6. **Durable objects** (3.7). They need only slice 1 and the first part of slice 3, so they can also come
   before workflows.
7. **Then, on demand**: parallel steps over a list; waiting for the first of several signals; schedules that users
   create; links that lead to a page whose button sends a signal, never a link that acts by itself, because mail
   scanners open links; a module for tasks people claim; strict order per key; encrypted payloads.

Slices 1 and 2 supersede ADR-0025 and amend ADR-0123 (which names the outbox and leased work as the durable ways).
[Leased work rows](decisions/0073-leased-work-rows.md) stay for tables whose rows are the application's own.

## 9. Rejected

- **Durable one-offs on the outbox** (ADR-0025): one slow job delays events, no key, limit, cancel or progress, and no
  SQLite. A job is an instruction to one handler; an event is a fact for any number.
- **Adopting a library or a server**: section 2.
- **A graph of jobs** as the workflow: easy to draw and to run in parallel, but a loop, a branch on an answer or a wait
  needs extra vocabulary.
- **Steps from lambdas**: shorter for a small step, and the door through which I/O, captured services and unnamed types
  come back.
- **Jobs on top of durable objects**, as Cloudflare's order would have it: section 3.7.
- **A second table of timers** for objects or workflows: the job row already wakes up.
- **The same step name counted up in a loop**, as Cloudflare does: the third "send" is then found by its position, and a
  change of the loop moves every answer by one. A step in a loop names its item.
- **Durability as an option** on a job: it looks durable until the restart.
- **A second attribute for recurring jobs** with a store and states of its own, as `[ScheduledJob]` would have stayed.
- **Retrying every failure**: a refused business rule would be refused ten times.

## 10. Open

- **The experiments are small.** The lease was tried with plain SQL on one machine, the suspension with a C# spike.
  Neither ran under load, with several real nodes, or under NativeAOT. Slice 1 starts with both lease tests as real
  tests.
- **Not measured**: the claim under load, and the claim across many tenant stores.
- **Work for the whole application under a store per tenant.** Jobs live in the tenants' stores.
  [ADR-0224](decisions/0224-tenancy-builds-on-jobs.md) keeps a job across tenants in the catalog.
- **Durable objects**: a review ran a model of them with plain SQL, not with Elarion's worker. Whether the class earns
  its place beside the primitives is the question
  [ADR-0231](decisions/0231-a-durable-object-is-a-class-whose-calls-are-transactions.md) asks.
- **Replaying open runs before a deployment** is designed, not tried.
- **The numbers** (attempts, delays, retention, limits) are proposals.
- **The published comparison is out of date.** [Execution semantics](capabilities/scheduling/semantics.mdx) calls
  Quartz.NET's dashboard minimal, its clustering near exactly-once and its jobs reflection-based, calls TickerQ
  reflection-free without its EF Core store, and does not mention TickerQ's licence. The notes found otherwise on each.
  It can be corrected before any of this.
