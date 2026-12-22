---
type: Research note
title: "Durable work in Dapr Workflow"
description: "How Dapr Workflow stores, replays, versions and operates workflows through its sidecar, what that costs to run, and what of it fits a framework that runs on one PostgreSQL."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in Dapr Workflow

Scope: the workflow building block of Dapr and its .NET SDK, read as input for durable workflows and a durable job
queue in Elarion. Other Dapr building blocks appear only where workflows depend on them.

Method: primary sources only, all read on 2026-12-16: the Dapr documentation on its v1.19 branch, the runtime's
release notes and the .NET SDK repository. Each claim carries the key of its source; the keys resolve to the URLs
under Sources. A sentence marked "(inferred)" is a conclusion of this note, not a statement of a source. "Could not
verify" lists what was looked for and not confirmed.

Versions read:

- Dapr runtime: v1.19.3, 2026-12-02, Apache-2.0 [rel]
- Dapr .NET SDK: v1.19.0, 2026-10-22 [sdk-rel]
- Documentation: branch v1.19

## 1. What it is

A workflow engine inside the Dapr sidecar. The application holds the workflow and activity code, connects to the
sidecar over gRPC and receives work items on a stream. The engine is built on Dapr actors (one actor for the
workflow, one for each activity call) [arch] and uses a fork of Microsoft's durabletask-go [dtgo].

What runs beside the application: one sidecar per replica, the placement service that assigns actors to hosts, and
the Scheduler service that holds the reminders [arch]. Scheduler embeds etcd, and running it without high
availability is not recommended for production [sched]. The state store comes on top [arch].

Maintenance: active. 1.19.0 reports up to 40 percent more workflow throughput than 1.18.0, and adds detached and
cross-app workflows [rel-119]. The current and the two previous minor versions are supported [support].

## 2. Programming model

A workflow is a class derived from `Workflow<TInput, TOutput>`, an activity one from `WorkflowActivity<TInput,
TOutput>`. Activities are called by name [authoring].

```csharp
public sealed class OrderWorkflow : Workflow<Order, string> {
    public override async Task<string> RunAsync(WorkflowContext context, Order order) {
        var reservation = await context.CallActivityAsync<string>(nameof(Reserve), order);
        await context.CreateTimer(TimeSpan.FromHours(1), CancellationToken.None);
        try {
            var approved = await context.WaitForExternalEventAsync<bool>("Approval", TimeSpan.FromHours(24));
            return approved ? await context.CallActivityAsync<string>(nameof(Charge), reservation) : "rejected";
        } catch (TaskCanceledException) {
            return "expired";
        }
    }
}
```

The context also offers child and detached workflows, bounded parallel processing, a custom status and
`ContinueAsNew` [authoring].

## 3. Storage and execution

- **Backends.** Any Dapr state store that supports actors; PostgreSQL, MySQL, SQL Server, SQLite, Oracle,
  CockroachDB, MongoDB and Redis are listed for workflows [arch]. The PostgreSQL component has an `actorStateStore`
  option [pg]. PostgreSQL is therefore supported, but never without sidecar, placement and Scheduler (inferred).
- **Event history in a key-value layout.** The keys of an instance are `inbox-NNNNNN`, `history-NNNNNN`,
  `customStatus`, `metadata` and `parent-notify`. A start writes 5 records, an activity 3, a timer 3, an event 3 and
  a child workflow 8 [arch]. The application cannot query this layout in SQL in a useful way (inferred).
- **How work is claimed.** It is not claimed from a table. Placement gives each workflow actor one host, and before
  calling application code the engine creates a one-shot reminder. After a crash the reminder fires again, without a
  limit on the number of times [arch].
- All replicas of an application must register the same workflows and activities [arch].
- There is no global concurrency limit by default. Limits per sidecar and global limits are configurable [conc].
- Since 1.19 the engine sends a worker only the new history events, not the whole history each time [rel-119].
- The documentation says workflows may not suit latency-sensitive workloads [arch].

## 4. Determinism

The rules are those of Durable Task: use `context.CurrentUtcDateTime` and `context.NewGuid()`, no I/O, no `Task.Run`,
no `ConfigureAwait(false)` [features] [authoring]. Enforcement is thin:

- **Analyzers** check that the input and output types of calls match (DAPR1303, DAPR1304) and reject constructor
  injection in workflows (DAPR1305) [analyzers]. No shipped rule covers the clock, random values or I/O [analyzers].
  The documentation states that a build without warnings does not prove determinism [authoring].
- **Run time.** When the replayed code does not match the recorded sequence, the instance goes to a *stalled* state
  instead of failing, to protect its data [lifecycle].

## 5. Retries, timeouts, heartbeats, cancellation, compensation

- A retry policy has a maximum number of attempts, a first interval, a coefficient, a maximum interval and a total
  timeout. Delays are durable timers. The total timeout does not stop an activity that is running [authoring].
- Activities run at least once [features].
- A failure surfaces as `WorkflowTaskFailedException` with details. Compensation is a hand-written `catch`
  [authoring].
- Terminate also ends child workflows, but not detached ones; suspend and resume exist [net-mgmt] [manage].
- No activity heartbeat appears in the pages read.

## 6. Waiting

- Timers are durable and have no maximum length [features].
- External events are stored in the history and handed out first in, first out per name; an event that arrives early
  waits [features]. A wait with a timeout throws `TaskCanceledException` [authoring]. A workflow can send an event to
  another one [authoring].
- Human approval is an external event with a timeout [patterns]. No query or synchronous update handler was found;
  progress goes through the custom status [authoring].
- A start with the ID of an active instance returns `AlreadyExists`, so a caller-chosen ID makes the start
  idempotent. The documentation strongly recommends a new ID for each execution over reusing a finished one
  [features] [manage].

## 7. Versioning running workflows on deploy

Two mechanisms [versioning] [net-versioning]:

- **Patches.** `if (context.IsPatched("use-sms"))` records in the history which branch an instance took. Running
  instances keep the old branch, new ones take the new one.
- **Named versions.** `OrderWorkflow` and `OrderWorkflowV2` are versions of one workflow, found by a naming strategy
  (numeric suffix by default, or a date). New instances start on the latest, running ones stay on theirs.

When a replica lacks the needed version or patch, the instance becomes `STALLED` with a reason such as
`VERSION_NAME_MISMATCH` and continues when a compatible replica connects [versioning]. A bad rolling deploy thus
pauses work instead of destroying it (inferred). The runtime watches the placement table and moves the instance back
to running [protocol].

## 8. History growth and limits

- Continue-as-new restarts with a fresh history and can keep unprocessed events. Child workflows split a long history
  [features] [authoring].
- One dispatch is limited by the sidecar's `--max-body-size`, 4 MiB by default. When the full history exceeds 95
  percent of it, the instance stalls durably until the limit is raised [payload].
- Moving large values to a binary store is an alpha feature of the .NET SDK [refs].

## 9. Transactions

- **Activity result and application data: not atomic** (inferred). The sidecar writes the workflow state over its own
  connection [arch], so even when both live in one PostgreSQL, two transactions commit. An activity that wrote its
  data and crashed before reporting runs again.
- **Starting inside the application's transaction: no** (inferred). A start is a call to the sidecar [manage]. Dapr's
  transactional outbox covers a state-store transaction together with a published message; its page does not mention
  workflows [outbox]. An application would publish through the outbox and start the workflow from the subscriber,
  with a fixed instance ID (inferred).

## 10. Operating and testing

- The CLI lists instances, shows the history, suspends, resumes, raises events, purges and reruns [manage]. A rerun
  creates a new instance from a chosen activity, timer or child-workflow event of a finished one. Work recorded
  before that event is replayed, not executed; the source instance stays unchanged [features].
- State is kept after completion until it is purged. A retention policy can be set for each terminal status; the
  default keeps everything, and a new policy does not apply to instances that already finished [retention].
- The engine emits OpenTelemetry traces; activity code has no access to the trace context [arch].
- Tests mock the abstract `WorkflowContext`; the documentation asks for a running sidecar to exercise replay
  [authoring]. The package `Dapr.Testcontainers`, an initial release, starts the needed containers [testing].

## 11. NativeAOT, trimming, source generation

- A source generator finds and registers the workflow and activity classes of a project [usage]. Calls remain by name
  (inferred from the examples in [authoring]).
- NativeAOT is an open request [aot]; a comment there reports that workflow serialization fails once reflection is
  disabled. The repository's build properties enable the AOT analysis only behind a switch for the new actors package
  [props].

## 12. What Elarion should take, and what not

All points are inferred.

Take:

- **Stalled as a state of its own.** A version or sequence mismatch is a deployment problem. Pausing the instance
  with a machine-readable reason, and resuming it when fitting code appears, is better than failing it, and it costs
  one status value and one column.
- **Both versioning tools**: a recorded patch for a small change, a new name for a rewrite. They are useful for
  replay; a persisted step cursor still needs the second.
- **Early events are buffered and consumed in order per name**, and a caller-chosen instance ID makes a start
  idempotent.
- **Rerun creates a new instance from a step.** The failed run stays as evidence.
- **Retention per terminal status**, but on by default, unlike here.

Do not take:

- The topology. Sidecar, placement and an etcd-based Scheduler for a workflow in a single-node application is the
  opposite of "the one PostgreSQL the application already runs".
- Actors as the execution base. Ownership through placement replaces a row claim that PostgreSQL does in one
  statement.
- Key-value records as the history format. With plain tables, operators can answer questions in SQL.
- Determinism that is left to the reader: the rules exist, but no analyzer checks them. If Elarion replays code, it
  must ship those analyzers with the first version.
- State that is committed apart from the data. This is the one property Elarion can offer that Dapr cannot.

## Could not verify

- Activity heartbeats, and a way to cancel a running activity: not found in the pages read.
- Time skipping, or replay of a recorded history in tests: not found.
- Behavior of the preview option `WorkflowsFastPath`, which is off by default, under failure.
- The current state of NativeAOT for workflows: the issue is open, but its last update was 2025-02-19.

## Sources

All accessed 2026-12-16.

[rel]: https://github.com/dapr/dapr/releases
[rel-119]: https://github.com/dapr/dapr/releases/tag/v1.19.0
[support]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/operations/support/support-release-policy.md
[sdk-rel]: https://github.com/dapr/dotnet-sdk/releases
[arch]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-architecture.md
[features]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-features-concepts.md
[patterns]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-patterns.md
[manage]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/howto-manage-workflow.md
[versioning]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-versioning.md
[conc]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-concurrency.md
[payload]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-payload-size.md
[retention]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/workflow/workflow-history-retention-policy.md
[outbox]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/developing-applications/building-blocks/state-management/howto-outbox.md
[lifecycle]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/contributing/protocol-reference/workflow-protocol/workflow-protocol-orchestration-lifecycle.md
[net-mgmt]: https://github.com/dapr/docs/blob/v1.19/sdkdocs/dotnet/content/en/dotnet-sdk-docs/dotnet-workflow/dotnet-workflow-management-methods.md
[dtgo]: https://github.com/dapr/durabletask-go
[sched]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/concepts/dapr-services/scheduler.md
[pg]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/reference/components-reference/supported-state-stores/setup-postgresql-v2.md
[protocol]: https://github.com/dapr/docs/blob/v1.19/daprdocs/content/en/contributing/protocol-reference/workflow-protocol/workflow-protocol-versioning.md
[authoring]: https://github.com/dapr/docs/blob/v1.19/sdkdocs/dotnet/content/en/dotnet-sdk-docs/dotnet-workflow/dotnet-workflow-authoring.md
[usage]: https://github.com/dapr/docs/blob/v1.19/sdkdocs/dotnet/content/en/dotnet-sdk-docs/dotnet-workflow/dotnet-workflowclient-usage.md
[net-versioning]: https://github.com/dapr/docs/blob/v1.19/sdkdocs/dotnet/content/en/dotnet-sdk-docs/dotnet-workflow/dotnet-workflow-versioning.md
[refs]: https://github.com/dapr/docs/blob/v1.19/sdkdocs/dotnet/content/en/dotnet-sdk-docs/dotnet-workflow/dotnet-workflow-data-references.md
[testing]: https://github.com/dapr/docs/blob/v1.19/sdkdocs/dotnet/content/en/dotnet-sdk-docs/dotnet-guidance/dotnet-guidance-testcontainers.md
[analyzers]: https://github.com/dapr/dotnet-sdk/blob/v1.19.0/src/Dapr.Workflow.Analyzers/AnalyzerReleases.Shipped.md
[props]: https://github.com/dapr/dotnet-sdk/blob/v1.19.0/Directory.Build.props
[aot]: https://github.com/dapr/dotnet-sdk/issues/1097
