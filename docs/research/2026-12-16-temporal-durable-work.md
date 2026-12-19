---
type: Research note
title: "Durable work in Temporal"
description: "How the Temporal server and its .NET SDK store, replay, version, limit and operate workflows and standalone jobs, and what of it fits a framework that runs on one PostgreSQL."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in Temporal

Scope: the open-source Temporal server in its self-hosted form and the Temporal .NET SDK, read as input for durable
workflows and a durable job queue in Elarion. Temporal Cloud is out of scope.

Method: primary sources only, read on 2026-12-16: the documentation in its repository, the server repository and the
.NET SDK repository. Section 11a was added on 2026-12-17 from the published documentation. Each claim carries the key
of its source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note,
not a statement of a source. "Could not verify" lists what was looked for and not confirmed.

Versions read:

- Temporal server: v1.32.3, 2026-12-07, MIT [server-rel]
- Temporal .NET SDK: 1.23.0, 2026-12-08, MIT [sdk-rel]
- Documentation: branch `main`

## 1. What it is

A server that owns the state of all workflows, and SDKs whose workers run the application's workflow and activity
code. Both parts are MIT licensed and released actively [server-rel] [sdk-rel].

The smallest documented production setup is one server process that runs all four services, one PostgreSQL server
with two databases (`temporal` and `temporal_visibility`), the Web UI container, and a schema tool that runs as a
one-off job [small]. The documentation is open about what this means: the server is a single point of failure, each
upgrade restarts it, minor versions are upgraded one at a time with the schema first, and there is no paid support
for self-hosting [small]. While the server is down no task is handed out, no timer fires and nothing can be started;
no state is lost [small].

The development server on SQLite is for development and tests. Embedding the server as a library works only from Go
and is not for production [embedded]. A .NET application thus always needs the extra server (inferred).

## 2. Programming model

A workflow is a class with attributes, and an activity is any method with `[Activity]`. Calls are typed through a
lambda expression [sdk].

```csharp
[Workflow]
public class OrderWorkflow {
    private bool? approved;

    [WorkflowRun]
    public async Task<string> RunAsync(Order order) {
        var options = new ActivityOptions { StartToCloseTimeout = TimeSpan.FromMinutes(5) };
        var reservation = await Workflow.ExecuteActivityAsync((OrderActivities a) => a.ReserveAsync(order), options);
        await Workflow.DelayAsync(TimeSpan.FromHours(1));
        if (!await Workflow.WaitConditionAsync(() => approved is not null, TimeSpan.FromHours(24))) return "expired";
        return approved == true
            ? await Workflow.ExecuteActivityAsync((OrderActivities a) => a.ChargeAsync(reservation), options)
            : "rejected";
    }

    [WorkflowSignal]
    public async Task ApproveAsync(bool value) => approved = value;
}
```

**The job queue is a feature of its own.** A standalone activity is one durable activity without a workflow. The
client starts it with an activity ID, a task queue, a timeout and a retry policy; the ID deduplicates submissions,
with separate policies for a running and a closed job. The feature is generally available [standalone]. A step of a
workflow and a job are therefore the same method with the same registration [standalone].

## 3. Storage and execution

- **Backends.** The server stores state in Cassandra, MySQL or PostgreSQL [persistence]. The small setup asks for
  PostgreSQL 12 or later and needs no Elasticsearch [small].
- **Event history.** The state of a workflow is an append-only event history; a worker that does not hold the
  workflow in memory rebuilds it by replaying the history [event].
- **Claiming work.** Workers never touch the database. They long-poll a task queue over RPC, and only when they have
  free capacity. A task goes straight to a waiting poller or is persisted. A task queue has 4 partitions by default
  [queues].
- **Shards.** A fixed number of history shards is spread over the history hosts; each shard owns its transfer and
  timer queues and fences stale owners with a range ID [history-svc]. The number cannot change after the first start;
  the documentation advises 512 [small].

## 4. Determinism

Workflow code must be deterministic. The SDK runs it on its own task scheduler. `Task.Run`, `Task.Delay`,
`ConfigureAwait(false)`, `Task.WhenAny` and similar calls must be avoided or replaced by `Workflow.*` counterparts
[sdk]. Enforcement:

- The README says that .NET has no sandbox and no good way to prevent non-deterministic calls [sdk].
- At run time an event listener catches tasks that start on the wrong scheduler [sdk].
- There is no official analyzer: the request is open since 2025-12-12 [analyzer]. A community package exists
  [sdk-top].
- **A mismatch fails the workflow task, not the workflow.** The instance stays open and the task is retried until the
  code is fixed. Only an `ApplicationFailureException` or a configured exception type fails the workflow [sdk].

## 5. Retries, timeouts, heartbeats, cancellation, compensation

- Activities are retried by default: first after 1 s, coefficient 2.0, at most 100 s apart, without a limit on
  attempts. Workflows are not retried by default [retry].
- Every activity must have a start-to-close or a schedule-to-close timeout. Start-to-close is strongly recommended,
  because it is how the server notices a crashed worker [failures].
- A long activity sends heartbeats, which the SDK throttles. A missed heartbeat timeout fails the attempt early, the
  next attempt can read the details of the last heartbeat, and an activity must heartbeat to receive a cancellation
  [failures] [sdk].
- Cancellation is cooperative and lets the workflow clean up; termination is immediate and does not [cancel].
- Compensation is a pattern, not a feature: the workflow collects compensating activities and runs them in its
  `catch` block [saga].

## 6. Waiting

- Timers are durable [sdk]. `Workflow.WaitConditionAsync` waits until a predicate over the workflow's own fields
  holds, with an optional timeout [sdk].
- **Signals** are asynchronous messages without an answer. **Queries** read state. **Updates** are tracked requests
  with an answer, and a validator can reject one before it enters the history [messages] [net-messages].
- Human approval is a signal or an update together with a timed wait (inferred, as in section 2).

## 7. Versioning running workflows on deploy

- **Patching.** `Workflow.Patched("id")` writes a marker, so old instances keep the old branch. Removing a patch
  takes three deployments: patch, deprecate, delete once no old instance is left [net-versioning].
- **Worker Versioning.** A worker reports a deployment name and a build ID. *Pinned* workflows finish on the build
  they started on; *auto-upgrade* workflows move to the current build and still need patches. New traffic can be
  ramped; a replaced version drains [worker-versioning].
- Pinning needs the old workers to keep running until they have drained [worker-versioning]. With a timer of 30 days
  that is 30 days of two deployments (inferred).
- Mismatch: the workflow task fails and is retried, see section 4.

## 8. History growth and limits

- A history draws a warning at 10,240 events or 10 MB, and the server terminates the workflow at 51,200 events or
  50 MB [defaults] [limits].
- A payload draws a warning at 512 KB and fails at 2 MB; a gRPC message may have 4 MB [defaults].
- 2,000 pending activities, child workflows, signals or cancellations; 10 updates in flight and 2,000 in all
  [limits].
- Continue-as-new keeps the workflow ID and starts a new run with an empty history. The server suggests when to do it
  [can].

## 9. Transactions

- **Activity result and application data: not atomic.** The result counts only once the activity has reported it to
  the server; otherwise the activity runs again, so the documentation recommends idempotent activities [activity].
  The application's commit and the server's commit are always two (inferred).
- **Starting inside the application's transaction: no** (inferred). A start is an RPC to another system. The
  documentation has no page about starting a workflow together with a database commit. An application writes an
  outbox row and starts the workflow from it, with a fixed workflow ID (inferred).

## 10. Operating and testing

- The Web UI comes with the small setup [small]. The CLI can reset a workflow: the run is terminated and a new one
  continues from a chosen event of its history [event] [cli].
- Activities can be paused, unpaused, reset and given other options while they run; this is in public preview
  [operations].
- A retention period for each namespace limits how long closed workflows are kept [namespaces].
- `Temporalio.Extensions.OpenTelemetry` adds traces [sdk-top].
- **Testing is the strongest part.** `WorkflowEnvironment.StartLocalAsync` runs a real development server.
  `StartTimeSkippingAsync` runs a test server that jumps to the next event whenever a test waits for a result; it
  serves one test at a time and does not run on Alpine. `WorkflowReplayer` runs recorded histories through the
  current code and reports non-determinism before a deployment [sdk]. Both servers are downloaded on first use [sdk].

## 11. NativeAOT, trimming, source generation

- The SDK depends on a native Rust library, shipped for Linux, musl, macOS and Windows on x64 and arm64 [sdk].
- The project file has no trim or AOT property [csproj]. The trimming request is open since 2024-06-25; the
  maintainer names P/Invoke and reflection as the obstacles [trimming].
- No source generator was found. Types come from attributes and expression lambdas (inferred from [sdk]).

## 11a. Schedules, IDs and messages

**Schedules** [schedule]

- A schedule is an object with an ID of its own, independent of the workflow executions it starts. Its action names the
  workflow type, the task queue and the arguments. The page calls schedules more flexible and user-friendly than the
  older cron jobs, which are a property of an execution.
- A standalone activity cannot be started by a schedule; a workflow has to call it [standalone-page].
- Overlap policies: `Skip` (the default), `BufferOne`, `BufferAll`, `CancelOther`, `TerminateOther` and `AllowAll`.
- A run that is late by more than the catchup window is not taken. The window is one year by default and ten seconds at
  least.
- An operator can pause and resume with a note, trigger a run at once, and backfill a past range. A schedule can pause
  itself after a failed run. Pausing does not touch a run that has started.
- Time zones are supported and UTC is recommended. A local time that the clock change skips does not run; one that it
  repeats runs twice.
- A started workflow finds its planned time in a search attribute, and the result of the last completed run.

**Workflow IDs** [ids]

- The recommended ID is a business identifier, such as an order number, without personal data.
- *Conflict policy*, when an execution with the ID is open: `Fail` (the default), `Use Existing`, `Terminate Existing`.
- *Reuse policy*, when one has closed: `Allow Duplicate` (the default), `Allow Duplicate Failed Only`, `Reject
  Duplicate`, and `Terminate if Running`. The check covers closed executions only within the retention period.

**Messages** [net-msg-page] [handlers]

- A plain signal needs an open execution. Signal-with-start and update-with-start start one when there is none, and the
  handler can then run before the workflow's main method.
- A workflow can return while handlers still run, which interrupts them. The workflow has to wait for
  `Workflow.AllHandlersFinished`; a warning is logged otherwise.
- Updates are deduplicated by their ID; signals need a key of the application's own.

## 12. What Elarion should take, and what not

All points are inferred.

Take:

- **The single durable job as the base primitive.** Standalone activities came late to Temporal, and the result is
  one handler contract for a job and a workflow step. Elarion can start there: a handler that can be enqueued, and
  workflows that call the same handlers.
- **Two dedupe questions, two answers**: what happens when the ID is running, and what happens when it is closed.
- **A broken deploy must not fail instances.** A mismatch pauses the instance and shows up in monitoring.
- **Retry by default, and a required attempt timeout.** Without the timeout a lost worker is invisible. On PostgreSQL
  the lease on the row plays this part, and the heartbeat is its renewal.
- **Hard limits with a warning well before them**, on history length and payload size.
- **Tests with controllable time and replay of recorded histories.** `TimeProvider` gives the first almost for free.
  The second is needed only when Elarion replays code.
- **A request with validation and an answer** is what an approval endpoint wants. In Elarion the command that sends the
  signal is already one, in a transaction of its own, so a signal is enough.
- **A typed contract for a message.** A signal's name and payload type belong in one declaration that sender and
  workflow share.
- **The schedule as an object of its own**, beside the job it starts, with pause and run-now for operators. Its planned
  time is visible to the run.
- **A business identifier as the run's key**, with one fixed answer instead of seven policies: an open run is returned,
  a closed one does not stand in the way.
- **Replaying real histories before a deployment.** Elarion's workflows can do no I/O outside steps, so the open runs of
  the live database can be replayed without side effects.

Do not take:

- The server. A second highly available system with its own schema upgrades is out of proportion to 1-10 nodes.
- Shards and task-queue partitions. They answer a load this tier does not have, and the shard count is fixed forever.
- Workers pinned to builds. Small deployments replace all nodes in a rolling update; old definitions have to live in
  the new binary.
- A native library, for NativeAOT and for debugging.
- Message handlers that run beside the workflow's method, and the rules they need. Waiting for a signal in the method
  is enough for two or three steps.
- Six overlap policies. One rule, at most one waiting run, covers the surveyed applications.
- The unbounded retry default: a job that fails forever should end in a visible failed state.

## Could not verify

- Whether Worker Versioning as a whole is generally available for self-hosted servers.
- An official statement on starting a workflow atomically with a database commit: none was found.
- Throughput of the one-process setup on one PostgreSQL: no number was found in the pages read.
- NativeAOT: the open issue is about trimming; no statement about AOT as such was found.

## Sources

Accessed 2026-12-16; the five pages on docs.temporal.io on 2026-12-17.

[schedule]: https://docs.temporal.io/schedule
[ids]: https://docs.temporal.io/workflow-execution/workflowid-runid
[net-msg-page]: https://docs.temporal.io/develop/dotnet/workflows/message-passing
[handlers]: https://docs.temporal.io/handling-messages
[standalone-page]: https://docs.temporal.io/standalone-activity
[server-rel]: https://github.com/temporalio/temporal/releases
[history-svc]: https://github.com/temporalio/temporal/blob/main/docs/architecture/history-service.md
[sdk-rel]: https://github.com/temporalio/sdk-dotnet/releases
[sdk]: https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/README.md
[sdk-top]: https://github.com/temporalio/sdk-dotnet/blob/main/README.md
[csproj]: https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Temporalio.csproj
[analyzer]: https://github.com/temporalio/sdk-dotnet/issues/576
[trimming]: https://github.com/temporalio/sdk-dotnet/issues/286
[small]: https://github.com/temporalio/documentation/blob/main/docs/production-deployment/self-hosted-guide/small-deployment.mdx
[embedded]: https://github.com/temporalio/documentation/blob/main/docs/production-deployment/self-hosted-guide/embedded-server.mdx
[defaults]: https://github.com/temporalio/documentation/blob/main/docs/production-deployment/self-hosted-guide/defaults.mdx
[persistence]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/temporal-service/persistence.mdx
[queues]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workers/task-queues.mdx
[event]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workflow/workflow-execution/event.mdx
[limits]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workflow/workflow-execution/limits.mdx
[can]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workflow/workflow-execution/continue-as-new.mdx
[retry]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/retry-policies.mdx
[failures]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/detecting-activity-failures.mdx
[cancel]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workflow/cancellation-and-termination.mdx
[saga]: https://github.com/temporalio/documentation/blob/main/docs/design-patterns/saga-pattern.mdx
[messages]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workflow-message-passing/workflow-message-passing.mdx
[net-messages]: https://github.com/temporalio/documentation/blob/main/docs/develop/dotnet/workflows/message-passing.mdx
[net-versioning]: https://github.com/temporalio/documentation/blob/main/docs/develop/dotnet/workflows/versioning.mdx
[worker-versioning]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/workers/worker-versioning.mdx
[activity]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/activities/activity-definition.mdx
[standalone]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/activities/standalone-activity.mdx
[operations]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/activities/activity-operations/index.mdx
[namespaces]: https://github.com/temporalio/documentation/blob/main/docs/encyclopedia/namespaces/namespaces.mdx
[cli]: https://github.com/temporalio/documentation/blob/main/docs/cli/command-reference/workflow.mdx
