---
type: Research note
title: "Durable work in Elsa Workflows 3"
description: "How Elsa Workflows 3 persists activity graphs with bookmarks instead of replaying code, what its defaults do and do not make durable, and what of it fits a framework that runs on one PostgreSQL."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in Elsa Workflows 3

Scope: Elsa Workflows 3 as a library in a .NET application, read as input for durable workflows and a durable job
queue in Elarion. Elsa runs inside the application and, unlike Durable Task, Dapr and Temporal, does not replay code.
The designer and the server image are covered only where they shape the engine.

Method: primary sources only, all read on 2026-12-16: the documentation repository and the source at tag 3.11.1. Each
claim carries the key of its source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a
conclusion of this note, not a statement of a source. "Could not verify" lists what was looked for and not confirmed.

Versions read:

- Elsa Core: 3.11.1, 2026-12-10, MIT [rel] [license]
- Documentation: branch `main`; its pages describe releases 3.8.0 to 3.9.0, so a claim from a page may trail the
  source

## 1. What it is

A workflow engine as a set of NuGet packages for `net8.0`, `net9.0` and `net10.0` [props], hosted in an ASP.NET Core
application. Nothing else has to run: a database is enough [hosting]. Elsa Studio is an optional web application for
design and operation [readme]. More than one node also needs a shared lock provider and a durable scheduler, see
section 3.

Maintenance: active, with 3.11.0 and 3.11.1 three days apart [rel]. The README points to community and professional
support [readme]. The roadmap lists compensation and saga support as not done [roadmap].

## 2. Programming model

A workflow is a graph of activity objects. It is built in C#, loaded from JSON or drawn in the designer [exec]
[readme]. The C# code runs once to build the graph, not when an instance runs [clr] (inferred).

```csharp
public class OrderWorkflow : WorkflowBase {
    protected override void Build(IWorkflowBuilder builder) {
        builder.Root = new Sequence {
            Activities = {
                new Inline(async context => await ReserveAsync(context)),
                new Delay(TimeSpan.FromHours(1)),
                new Event("Approval"),
                new Inline(async context => await ChargeAsync(context))
            }
        };
    }
}
```

The shape follows the documented example [long]; `Inline` and `Event` are activities of the library [inline] [event].
Branches and loops are activities as well (`If`, `Fork`, `While`), and values pass between activities through
workflow variables, not through C# locals [act-ref] (inferred).

## 3. Storage and execution

- **Backends.** EF Core for SQL Server, PostgreSQL, MySQL, SQLite and Oracle, as well as MongoDB and Dapper
  [persistence]. PostgreSQL works from .NET without another server.
- **A state snapshot, not a history.** The persisted state of an instance holds its status, bookmarks, activity
  contexts, scheduled activities, completion callbacks, incidents, input, output and properties [state]. A journal is
  written next to it for people to read [journal]; the engine does not execute from it (inferred).
- **Bookmarks.** An activity that has to wait creates a bookmark with a name, a payload and a hash, and the instance
  suspends. A matching stimulus finds the bookmark and resumes the instance at that activity. A stimulus without a
  match goes to a bookmark queue that is tried again [exec].
- **Commit points.** Without a configured strategy the state is written once, when the run ends or suspends [runner]
  [scheduler]. Strategies commit before or after each activity or at an interval; registering one does not make it
  the default [perf]. Without one, a crash in the middle of a run loses the record of the steps already done
  (inferred).
- **One commit, several stores.** A commit writes bookmarks, activity log, workflow log, variables and the instance
  [commit]. With EF Core these writes share a transaction only when `UseWorkflowCommitTransaction` is set; it is off
  by default [ef-feature]. That option wraps them in a `TransactionScope` [ef-tx]. The newer shell feature for SQL
  Server always registers it [sql-shell].
- **Claims.** Work is not claimed from a table. The distributed runtime takes a lock named after the instance, runs
  it and releases the lock [dist]. The lock provider defaults to files under `App_Data/locks` and the key-value store
  to memory, so a cluster must configure both [coord].
- **Recovery.** A running instance updates a heartbeat. A single-node task restarts instances that still count as
  executing and were not updated for 5 minutes (the default) [options] [restart].

## 4. Determinism

There are no determinism rules, because no user code is replayed (inferred from [exec]). Activity code may read the
clock or call a service. The price is paid elsewhere: control flow has to be expressed as activities, and the graph
with its activity IDs must still fit the stored state when an instance resumes (inferred).

## 5. Retries, timeouts, heartbeats, cancellation, compensation

- **Retry** is a resilience strategy built on Polly. An activity opts in through a strategy ID, and the HTTP module
  brings a strategy of its own [resilience]. The retries run inside the activity's execution, so they are not durable
  delays (inferred).
- **Failure.** The default incident strategy puts the instance into the faulted state; the alternative continues with
  the other branches [incidents] [inc-config]. An operator can retry a faulted activity [alter].
- **Restart repeats work.** Instances restart from the last commit, so activities must be idempotent; the patterns
  guide says so and describes receipts and idempotency keys [patterns].
- **Cancel** works on an instance or on one running activity [alter].
- **Compensation** is not built in: the guide proposes a branch or a second workflow [patterns], and a native design
  is an open experiment [comp].

## 6. Waiting

- **Start and resume are two roles of one activity.** A timer, a cron expression, an event or an HTTP endpoint starts a
  new instance when it is marked as a trigger, and resumes a waiting one in the middle of a flow; `Delay` only resumes
  [timers] [long].
- **Timers.** `Delay`, `Timer`, `StartAt` and `Cron` become schedules. The default scheduler lives in memory
  [timers]. At startup it rebuilds its schedules from the stored bookmarks and triggers [sched-start], which makes it
  adequate for one node. For several nodes the documentation points to Quartz, which has a clustered PostgreSQL store
  [quartz].
- **Events.** `Event` waits for a named event, and custom activities create their own bookmarks [event] [long].
- **Human approval** has two forms: a resume URL for a bookmark, protected by a token [long], and a user-task module
  with claim, assignment and completion through Studio or an API [user-tasks]. The resume endpoint takes GET and POST,
  and the link is created with a lifetime [long]. A user task has an assignee or candidate users and groups, a due
  date, a priority, a form reference and named outcomes; every change carries the revision the caller saw, and the
  store is in memory unless a persistence package is added [user-tasks].

## 7. Versioning running workflows on deploy

- Definitions are stored rows with a definition ID, a version, and the flags latest and published. Publishing a new
  version leaves older ones unchanged, and a running instance stays on its version [lifecycle]. The client loads the
  graph by the version ID stored in the instance [client].
- Moving an instance is an explicit operation, an *alteration*: migrate to a version, change a variable, schedule or
  cancel an activity [alter].
- **Workflows written in C# are weaker here.** The version is a number in the builder, 1 unless set, and the
  definition is registered under the type name and that number [clr] [builder]. The stored row refers back to the CLR
  type [clr]. When the code changes and the number does not, running instances meet a changed graph (inferred). Two
  versions of one C# workflow need two classes with the same definition ID (inferred).

## 8. History growth and limits

- The state does not grow with the number of finished steps in the way an event history does, so nothing like
  continue-as-new is needed (inferred). It grows with the contexts of open activities and with the variables
  (inferred). No documented limit was found.
- The journal grows until a retention policy removes it, see section 10.

## 9. Transactions

- **Activity result and application data: not atomic by default.** Elsa's stores use their own `DbContext` types
  [ef-feature], and the state is committed after the activity has run [invoker]. The optional `TransactionScope`
  spans Elsa's own writes [ef-tx], not the activity's (inferred).
- **Starting inside the application's transaction: no.** The dispatch outbox is off by default and covers dispatches
  made from inside a workflow; other starts go through the background dispatcher [outbox]. Even there the
  documentation says it is not one atomic transaction: the item and the owner's state are saved separately, and the
  processor sends an item only after it has seen its ID in the committed state. Delivery is at least once. An item is
  dropped after 10 attempts; there is no dead-letter store [outbox].

## 10. Operating and testing

- Studio and the API show instances, journal, activity executions, variables and incidents [journal]. Retry, migrate
  and the other alterations are available there for single instances and in bulk [alter].
- Retention is an extension that deletes nothing until a policy is added [retention].
- The engine has an `ActivitySource` and a `Meter` named `Elsa.Workflows`, with spans for workflows and activities
  [tracing].
- `ActivityTestFixture` tests one activity, `WorkflowTestFixture` runs a whole workflow in process [testing]. No
  virtual clock was found in the testing guide.

## 11. NativeAOT, trimming, source generation

- The trim analyzer is switched on, but the IL2026, IL2070 and related warnings are suppressed for the whole
  repository [build-props], and the core serializers are marked as needing unreferenced code [serializer]. Elsa is
  not usable with NativeAOT as it stands (inferred).
- No source generator and no issue that asks for AOT was found.

## 12. What Elarion should take, and what not

All points are inferred.

Take:

- **Proof that a library is enough.** Elsa runs durable workflows in the application's process on PostgreSQL.
- **Persisted position instead of replay.** No determinism rules, no history limit, no analyzer that must never miss
  a case. For Elarion this argues for an explicit state machine or a list of named steps, where each step is a
  handler.
- **The bookmark as the one waiting concept.** Timer, event and approval are all "a row with a name and a key that
  resumes the instance". In PostgreSQL that is one table with a due time and an index on name and key. A stimulus
  that arrives early must be kept.
- **Alterations as the operator's vocabulary**: retry a step, migrate, change a variable, cancel.
- **The version ID stored on the instance.**
- **Repair in bulk.** An alteration plan selects instances by a filter and changes each in a job of its own [alter].
  After an outage, "retry every failed mail since 14:00" is the operation an operator needs.
- **One mechanism to start and to resume.** In Elarion a consumer, a schedule or a command calls `StartAsync` or
  `SignalAsync`; no trigger type is needed.

Do not take:

- **Durability as an option.** In-memory scheduler and key-value store, file locks, one commit at the end of a run
  and an outbox that is off: each default is documented, and together they mean that a host can look durable without
  being it. In Elarion the commit after each step must be the only behavior.
- **A marker-gated outbox.** It exists because stores may be separate. Elarion has one database and can insert the
  next step in the transaction that completes the last one.
- **A lock held while the workflow runs.** A lease on the row survives a lost connection and needs no lock provider.
- **Graphs of activity objects as the C# model.** Variables and branches lose the compiler's help, and serialization
  by reflection blocks NativeAOT.
- **A resume link that acts on GET.** Mail scanners open links. A link should lead to a page whose button sends a
  command.
- **User tasks in the engine.** Claim, assignment and due dates are a module of their own, if one is ever needed.
- **Definitions stored in the database, a designer and BPMN.** They serve people who change workflows without a
  deployment, which is not the aim here.

## Could not verify

- The behavior of a running instance when a C# workflow changes without a new version number: read from the source,
  not documented and not tested.
- Whether `UseWorkflowCommitTransaction` works with the PostgreSQL provider in all cases. The repository's own
  experiment covers SQLite, where the ambient transaction is rejected before any write [sqlite-proof].
- A limit on the size of the instance state, and numbers for throughput.
- A durable delay between retries of one activity.

## Sources

All accessed 2026-12-16.

[rel]: https://github.com/elsa-workflows/elsa-core/releases
[license]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/LICENSE
[readme]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/README.md
[roadmap]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/ROADMAP.md
[build-props]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/Directory.Build.props
[props]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/Directory.Build.props
[comp]: https://github.com/elsa-workflows/elsa-core/issues/8930
[sqlite-proof]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/docs/specs/native-compensation/sqlite-transaction-proof.md
[state]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/State/WorkflowState.cs
[runner]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/Services/WorkflowRunner.cs
[scheduler]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/Middleware/Workflows/DefaultActivitySchedulerMiddleware.cs
[invoker]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/Middleware/Activities/DefaultActivityInvokerMiddleware.cs
[builder]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/Builders/WorkflowBuilder.cs
[inline]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/Activities/Inline.cs
[serializer]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Core/Contracts/IWorkflowStateSerializer.cs
[event]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime/Activities/Event.cs
[clr]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime/Providers/ClrWorkflowsProvider.cs
[client]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime/Services/LocalWorkflowClient.cs
[commit]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime/Services/DefaultCommitStateHandler.cs
[options]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime/Options/RuntimeOptions.cs
[restart]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime/Tasks/RestartInterruptedWorkflowsTask.cs
[dist]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Workflows.Runtime.Distributed/Services/DistributedWorkflowClient.cs
[ef-feature]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Persistence.EFCore/Modules/Runtime/WorkflowRuntimePersistenceFeature.cs
[ef-tx]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Persistence.EFCore/Modules/Runtime/EFCoreWorkflowCommitTransaction.cs
[sql-shell]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Persistence.EFCore.SqlServer/ShellFeatures/Runtime/SqlServerWorkflowRuntimePersistenceShellFeature.cs
[sched-start]: https://github.com/elsa-workflows/elsa-core/blob/3.11.1/core/src/modules/Elsa.Scheduling/StartupTasks/CreateSchedulesStartupTask.cs
[hosting]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/onboarding/hosting-elsa-in-existing-app.md
[exec]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/architecture/execution-model.md
[coord]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/architecture/runtime-coordination-storage.md
[outbox]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/architecture/workflow-dispatch-outbox.md
[persistence]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/persistence/README.md
[perf]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/performance/README.md
[patterns]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/patterns/README.md
[resilience]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/extensibility/custom-resilience-strategies.md
[long]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/running-workflows/long-running-workflows.md
[lifecycle]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/running-workflows/workflow-definition-lifecycle.md
[timers]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/running-workflows/timer-and-scheduled-workflows.md
[quartz]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/running-workflows/quartz-scheduling.md
[user-tasks]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/running-workflows/user-tasks.md
[testing]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/testing-debugging.md
[act-ref]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/activities/activity-reference.md
[alter]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/features/alterations/README.md
[journal]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/operate/workflow-state-and-journal.md
[incidents]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/operate/incidents/strategies.md
[inc-config]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/operate/incidents/configuration.md
[tracing]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/operate/distributed-tracing.md
[retention]: https://github.com/elsa-workflows/elsa-gitbook/blob/main/optimize/retention.md
