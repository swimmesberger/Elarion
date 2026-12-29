---
type: Review
title: "Review of the durable-work pull request, December 2026"
description: "A review of the API design and the composition of pull request #317 (durable jobs, schedules, workflows, durable objects, client events per tenant): what to keep, twelve points to change with where each one starts, two corrections of the review's first version, and what it did not verify. Nothing here is decided except where an ADR is named."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T16:00:00Z }
status: draft
stale_after: 2027-06-30
---

# Review of the durable-work pull request, December 2026

This page records the answer to a question asked of a coding agent on 2026-12-20 about pull request
[#317](https://github.com/swimmesberger/Elarion/pull/317): is the API design sound, how does it compose with the rest
of the framework, is `[ApplicationOnly]` a good idea, and what would be done differently if everything it touches could
change?

It is an opinion, kept so that the points can be picked up later. Nothing on it is decided. A point that is taken up
becomes an ADR, and a spec where it changes behaviour. Point 1 has both already.

**Basis.** The review read the eleven ADRs the pull request adds, the new contracts in `Elarion.Abstractions` (`Jobs`,
`Workflows`, `DurableObjects`, `Authorization`, `ClientEvents`), the generator and the decorator of application-only
handlers, the authorization pipeline, and the Billing and EdgeTelemetry samples, at commit `828f8553`. It built and
ran nothing. Each point ends with **To pick it up**: where the work starts, what it breaks and how large it is (small:
a day; medium: a few days; large: a slice plan of its own).

## What stays

- **The job row is the one durable wake-up**
  ([ADR-0225](decisions/0225-the-job-row-is-the-one-durable-wake-up.md)). A delay, a retry, a schedule, an alarm and a
  workflow's wait are all a due time in one store, found by one worker, seen by one operator page. Everything else in
  the pull request is easier to judge because of it.
- **Nobody chooses "durable"** ([ADR-0221](decisions/0221-a-durable-job-is-a-command-that-runs-later.md)). `[Job]`,
  `[Schedule]` and `[NodeTimer]` each compile only on their own kind, and `[ScheduledJob]` is removed and not kept
  beside them.
- **A job is a command handler.** No base class, no payload type, the handler's whole pipeline, and the job marked
  done in the handler's own transaction.
- **Decisions that rest on an experiment**: the lease on the worker and not on the job, the takeover in two steps,
  `NOTIFY` after the commit, the alarm that moves without rewriting the job.
- **Workflow steps are handlers and nothing else.** The step's writes and its record commit in one transaction, which
  a step written as a lambda could not give.
- **`[Job]` implies application-only**, and a user who should start work gets an operation that enqueues it.

## 1. Permissions belong to operations, not to handlers

**Observed.** ADR-0141 gives every handler the permission of its operation name, offered to callers or not, because a
handler can be reached by its type. `[ApplicationOnly]`
([ADR-0243](decisions/0243-a-job-handler-is-application-only.md)) is the opt-out for the handlers no caller reaches.
In the Billing sample that is 11 of 25 handlers: seven jobs, three event consumers and one step a job sends.

**Why change.** The marker stands on the safe and common case. A handler whose author forgets it gets its permission
back, silently. There are three kinds of handler (operation, not offered but with a permission, application-only), and
ADR-0243 rejects the simpler rule only "for now", so the attribute is public API with a planned end. Two further rules
come from the same root: a requirement on a job is a build error (`ELJOB005`), and durable work cannot send an
operation that declares its permission, though it can send one that relies on the default.

**Change.** One declaration lets a caller in: `[Operation]`, the name ADR-0218 proposes for `[Handler]`, also on a
handler with a route and on a stream handler. Every other handler is code the application runs, with no permission and
no marker. What an operation says about its callers is checked where a caller enters and never on a call the
application makes; `[RequireResource]` holds on every call.

**To pick it up.** Decided: [ADR-0245](decisions/0245-a-handler-is-code-an-operation-is-the-way-in.md) is accepted,
and [spec 0086](../specs/0086-an-operation-is-the-way-in.md) with its
[plan](../specs/0086-an-operation-is-the-way-in.plan.md) approved (2026-12-20). The ADR was written as if nothing
existed: it takes the rename of ADR-0218 over and removes the old names without stubs (point 12). It is built on top of
the pull request's branch, in the six slices of the plan, the rename first and alone. Breaking for every application.

**Done (2026-12-20).** Built in the six slices of spec 0086: `[Operation]` is the one way in, `[ApplicationOnly]` is
gone, a handler without `[Operation]` has no permission and is refused outside an application call, `ELJOB005` keeps
only `[RequireResource]` and `[Idempotent]`, and durable work can send any operation without a resource rule. The
changelog names every change. Open: the points the plan's "Not verified" list keeps open, among them whether after-commit
work should run inside the application call of the operation that queued it.

## 2. Declare on the thing, not at the call site

**Observed.** ADR-0221 rejects a key that each enqueue passes: "one caller that forgets the key runs two deployments of
one stack. They are properties of the work." The pull request does not apply that to two things of the same kind.

- **A workflow's key** is an argument of every call: `StartAsync<TWorkflow, TInput>(input, key)`,
  `SignalAsync(signal, key, value)`, `FindAsync<TWorkflow>(key)`, `CancelAsync<TWorkflow>(key, undo)`
  (`src/Elarion.Abstractions/Workflows/IWorkflows.cs`). The sample needs a helper so its two call sites agree:
  `InvoiceDunning.KeyOf(invoiceId)`, used in `OverdueReminderJob.cs` to start and in `RecordPayment.cs` to signal.
- **Whether subscribers in no tenant are told** is decided at each publish of a per-tenant topic
  ([ADR-0240](decisions/0240-a-client-event-topic-can-be-cut-per-tenant.md), point 4). For the Jobs module it is a
  fixed property of the topic, and `ClientEventFeed.AudienceOf` carries a `NoTenant` flag with every change to say so
  (`src/Elarion.Jobs/ClientEventFeed.cs`).

**Why change.** A key built by hand in two places is the mistake ADR-0221 names. A publish that forgets the second
scope loses the operators without an error.

**Change.** The workflow declares its key from its input, as `[JobKey]` does from the command, and `StartAsync` takes
no key. `[PerTenant]` gets a property that says the topic also reaches subscribers in no tenant, and one publish for a
tenant then reaches both.

**To pick it up.** Two separate changes. The workflow key is a breaking change of `IWorkflows` and needs an amendment
of [ADR-0241](decisions/0241-a-workflow-run-is-a-job-that-replays-its-recorded-steps.md) and of spec 0083 (FR-005,
FR-020): decide first whether a signal is addressed by the key's value or by the input's member, and how a workflow
whose key is not in its input says so. Medium. The per-tenant property is small and additive: ADR-0240 rejected the
delivery "by default" and did not consider it as a declaration; it amends spec 0085.

## 3. Four ways to address the same kind of thing

**Observed.** Each durable thing is addressed differently, and three of the four lose a check the compiler could make.

| Thing | Addressed by | What is not checked |
|---|---|---|
| A job | its command type: `EnqueueAsync(command)`, `CancelWaitingAsync<TCommand>(key)` | the key's type, against three overloads (`string`, `Guid`, `long`) |
| A workflow | two type arguments and a text: `StartAsync<InvoiceDunning, InvoiceDunning.Input>(input, key)` | that the key is the one the signal will use |
| A durable object | a generated interface and a key: `objects.Get<IClientDunning>(clientId)` | the key's type: a wrong one compiles and throws (`DurableObjectRuntime.cs`, "has a key of type") |
| A signal | a static instance and the workflow's key: `SignalAsync(InvoiceDunning.Paid, key, value)` | that the signal belongs to the workflow of that key |

**Why change.** Every one of them already has a generator that knows the types. The job's form is the good one: the
request identifies the work.

**Change.** Let the input identify the workflow, as a command identifies its job: `StartAsync(new
InvoiceDunning.Input(id))`, one workflow per input type. Let the generator that writes a durable object's interface
write a typed way to get it as well, so the key's type is the declared one. A signal is declared on its workflow and
sent to it, so the pair is checked.

**To pick it up.** Start with the durable object, which is additive: the generator emits a typed accessor beside
`IClientDunning` (an extension on `IDurableObjects`, or a factory to inject), and `Get<TInterface>` with its three
overloads stays for a key the build cannot see. Small. The workflow's start goes with point 2. The signal needs a
design: where the generator would find the workflow of a `Signal<T>` field.

## 4. Eight overloads of `StepAsync`

**Observed.** `IWorkflowRun.StepAsync` has eight overloads, three of them held apart with
`[OverloadResolutionPriority(-1)]` and one with `-2` (`src/Elarion.Abstractions/Workflows/IWorkflowRun.cs`). They are
the product of three choices: a request with or without the `IRequest<TSelf, TResponse>` marker, a plain `ICommand`
or a request with an answer, and with or without an undo.

**Why change.** An overload set that needs resolution priorities is fragile under a new C# version or one more
overload, and its error messages name the wrong overload. The undo is the factor that doubles the set.

**Change.** Take the undo out of the argument list: `await run.Step("reserve", command).UndoWith(answer => new
Release.Command(answer.Id))`, a value that is awaited. Then decide whether a step needs the form without the marker at
all; commands and queries in this framework carry it.

**To pick it up.** Check first that an awaited builder passes `ELWF008`, which lets a workflow method await nothing
but its run. Medium; breaking for workflows with an undo; amends spec 0083.

## 5. Durable objects: a level of stability before a fifth choice

**Observed.** [ADR-0231](decisions/0231-a-durable-object-is-a-class-whose-calls-are-transactions.md) says of itself:
"The survey of nine applications does not show this as a common need. Objects rest on the maintainers' judgement." The
page of choices now has five rows (table, durable object, actor, job, workflow), and each class of the Billing sample
needs paragraphs that say why it is not one of the others (`ClientDunning.cs`, `InvoiceDunning.cs`). The name is
Cloudflare's, whose object lives on one node and keeps its memory; this one does neither, as the ADR says. One
durable object in the EdgeTelemetry sample brought the job store, the Jobs module's operations and their permissions.
The sample's native binary grew from 26 to 36 MB in this pull request (its notes); how much of that is the module is
not known.

**What speaks for it.** The moving countdown is real and jobs cannot do it cheaply: the ADR measured that rewriting a
job's due time on every event grew the index of due jobs from 8 kB to 3.3 MB in seven seconds. `DeviceSilence` in the
EdgeTelemetry sample is exactly that case. The ADR also considered and rejected the smaller forms (durable state as a
primitive, only the primitives of ADR-0225).

**Change.** Ship it marked as not yet stable, and say so on its published page, until an application uses it. That is
point 1 of the [framework review](framework-review-2026-12.md): a stability level for each battery. Reconsider the
name before 1.0. Removing it is not proposed.

**To pick it up.** Small, and no code: a decision on what "not yet stable" means for a package (a suffix, a note, an
analyzer warning), which the framework review asked for first.

## 6. `Elarion.Jobs` carries more than the job store

**Observed.** The package holds the store, the worker, the Jobs module with its operations, the client event
`jobs.changed` and the operator page's UI package. It references `Elarion.ClientEvents`
(`src/Elarion.Jobs/Elarion.Jobs.csproj`), and `Elarion.Workflows` and `Elarion.DurableObjects` reference it. A host
that references any of the three composes the module's operations; it switches them off with
`[assembly: SwitchableModules("Jobs")]` and `Modules:Jobs:Enabled` (`Operations/JobsModule.cs`). `dotnet pack` needs
the npm side built first, so `ci.yml` and `publish.yml` changed their order.

**Why change.** A host that wanted one alarm gets operations that can retry and cancel every job. They are behind
permissions nobody holds until granted, but `GrantAll` grants them. The operations are opt-out, where MCP tools are
opt-in ([ADR-0234](decisions/0234-mcp-serves-the-operations-the-host-chooses.md)).

**Change.** Make the module opt-in: the host names it, as it names the MCP tools. A second package would do the same
and cuts against the direction of fewer packages, so it is not proposed.

**To pick it up.** Find how a packaged module is composed on reference
([ADR-0152](decisions/0152-one-composition-entry-and-generation-on-reference.md)) and whether "referenced but not
composed" exists as a state today. If it does, small; if not, it is a change to the composition entry and needs an
ADR. Measure what the Jobs module adds to the native binary before deciding.

**Done (2026-12-28).** The state did not exist, so it became a decision
([ADR-0317](decisions/0317-a-battery-s-operator-module-is-opt-in.md)): `Jobs`, `Workflows`, `Devices`, `DeviceUpdates`, `Settings`,
`AuditTrail` and `Mail` serve nothing until the host names them in `[assembly: OptInModules]`. The operations on runs left the Jobs module for one of
their own. What the module added to a native binary was not measured. The UI package's files are still copied for a host that does not name the
module, and the export of the schema says so.

## 7. The claim's ceiling: say it where an application reads it

**Correction.** The first version of this review said the claim was not measured. It is. Plan 0068 measured it with
the real worker: one database starts 1,800 to 1,950 jobs per second, however many nodes there are, and a claim costs
about 2.7 ms ([plan 0068](../specs/0068-durable-jobs.plan.md), "What the figures say").
[ADR-0232](decisions/0232-an-integration-event-is-delivered-as-one-job-per-consumer.md), point 10, already makes a
cheaper claim the condition for delivering events as jobs. That caution was already there.

**Observed.** What remains is stale text and two cases without a figure.

- ADR-0221 still says of the serial claim "how much it carries is not measured yet", and
  [Durable work](durable-work.md), section 10, lists "the claim under load" as not measured.
- Not measured: the claim across many tenant stores (plan 0068, "Open for the build"), and the cost of the new index of
  jobs by state on the claim path (the pull request's notes).
- A workflow's advance is a claim, an alarm is a job, and a step that is a job is one more. The ceiling is shared by
  all of them.

**Change.** Put the figure and what shares it on the published Jobs page, and correct the two stale sentences.

**To pick it up.** Small, documentation only, plus the two measurements when the benchmark's load mode has a
PostgreSQL to run on.

**Done (2026-12-20).** The two stale sentences are corrected, and the Jobs page states the figure and what shares it
("What it is not"). The two measurements are open.

## 8. Replay: the price is stated; keep it visible

**Observed.** A workflow replays its method from the start on every advance
([ADR-0241](decisions/0241-a-workflow-run-is-a-job-that-replays-its-recorded-steps.md)). The price is seven diagnostics
(`ELWF007` to `ELWF013`), a method that is abandoned on a task that never completes, no `try … finally`, `using` or
`lock` around a step, runs that stall when the code no longer fits their record, a `workflows check` in the deployment
and an operation to accept a change. The record is matched in order, so inserting a step before what open runs have
done stalls them. Inngest and Absurd match a step by its name only and tolerate that, by the research notes on
them ([Inngest](research/2026-12-16-inngest-durable-work.md), [Absurd](research/2026-12-16-absurd-durable-work.md)).

**Correction.** The first version of this review asked the guide to send readers to "a job that enqueues a job" first.
It does: [Work that runs later](concepts/background-work.mdx), "Workflow or a job that enqueues a job", says "stay
with jobs when each step only enqueues the next" and names the price.

**Change.** None proposed. Matching in order is the safer of the two rules and the stall is its honest consequence.
Worth a decision later, with figures from an application: how often a deployment stalls runs, and whether "matched by
name, order not checked" should be a choice per workflow.

**To pick it up.** Nothing to do now. Revisit with the first application that has open runs across a deployment.

## 9. `IJobContext` says one thing three ways

**Observed.** `IJobContext` has `IsJob`, a nullable `JobId` and an `Id` that throws outside a job
(`src/Elarion.Abstractions/Jobs/IJobContext.cs`). The nullable form exists because a handler could serve a user and a
job; ADR-0243 ended that, and ADR-0245 would bring it back. The context is also ambient: `WriteExportPage`, a handler
the export job sends, saves the outer job's cursor with `job.SaveAsync` in its own transaction. That is the point of
the sample, and nothing on `WriteExportPage` says that it works only when a job sends it.

**Why change.** Three members for "which job am I in" is one too many whichever way point 1 goes. A handler that
depends on running inside a job should be able to say so, so that sending it elsewhere fails with a reason.

**Change.** Decide with point 1: if a job's handler can be an operation again, keep `JobId` nullable and drop `IsJob`
(it is `JobId is not null`); if not, drop the nullable form. Let a handler that needs a job fail by name when there is
none, which `Id` already does.

**To pick it up.** After ADR-0245 is decided. Small; breaking for whichever member goes.

## 10. The application call is one ambient boolean

**Observed.** `ApplicationCall.IsActive` is an `AsyncLocal<bool>` (`src/Elarion/Pipeline/ApplicationCall.cs`). With
ADR-0243, and more so with ADR-0245, it is the only fact between a caller and a handler that has no permission.

- It flows with the execution context, so whatever is started inside an application call inherits it: a task, a timer,
  a receive loop. No transport clears it where a caller enters.
- It cannot tell an anonymous caller that was admitted from no caller at all. ADR-0245 leaves resource rules refused for
  work without a user for that reason.
- `Begin()` is public and has no owner: a hosted service and a test call it the same way.

**Why change.** A dispatch that is started inside an application call runs its callers as the application, and the
agents show how close that is. An agent's turn is started by `AgentRuns.Start` while the stream handler `RunAgent` is
being served, and its tool calls go through `HandlerDispatcher` as the turn's user (`AgentToolInvoker`). They are
checked today only because a stream handler's authorization begins no application call
(`StreamAuthorizationDecorator`). A unary handler that started the same turn would let the agent call every operation
that relies on its operation permission, whatever the user may do.

**Change.** Two steps, each useful alone. The test scope sends as the application, so tests stop calling `Begin()`
(spec 0086, FR-038). A transport is always a caller's entry: the dispatcher and the invokers leave the application
call they were started in (ADR-0245, point 7; spec 0086, FR-024 and FR-025). A third idea, a call that knows whether a
caller entered so that work without a user passes a resource rule, is rejected in ADR-0245: the point check would pass
where the list filter matches nothing. Work that runs on behalf of a user is the feature for that.

**To pick it up.** Both steps are in the plan of spec 0086 (slices 3 and 4). The second is worth doing even if the
rest waits: start with the test of an agent's tool call made while a unary operation is being served. Small alone.

**Done (2026-12-20).** Both steps: the test scope sends as the application (`SendAsApplicationAsync`), and every
transport, the operation gates and the framework's invokers leave the application call they were started in
(`ApplicationCall.Leave()`, which a custom transport uses too); the default authorizer decides the global rules and the
ceiling by the mark on the requirements it is given, not by the ambient flag. Open: the call is still one ambient
boolean that a task started inside it inherits, `Begin()` still has no owner, and after-commit work runs after the
operation's application call has ended.

## 11. Pages that no longer agree

Small, and best done before the pull request merges.

- **ADR-0243 changes ADR-0221 without saying so.** ADR-0221, point 1, still says a job's handler "may have" `[Handler]`
  and a route, and its consequences say "one handler serves a user, a job and, later, a workflow step". ADR-0243 lists
  ADR-0221 as related, not as amended. (ADR-0245 restores the sentence.)
- **ADR-0231** is headed "Accepted (2026-12-19; not built yet)". The pull request builds it and publishes its page.
- **ADR-0241**, point 1, says the stalled run comes "in a later pull request; until then the advance is retried". It
  is in this one.
- **`GLOSSARY.md`** still marks as "(proposed)" what the pull request ships: durable object, alarm, undo, signal,
  stalled run. Its entry for the application call names "a scheduled job", a term the same glossary now says to avoid.
- **ADR-0221 and `durable-work.md`** on the claim: point 7.
- **The pull request's description** says of workflows that schedules, telemetry and the published page "are still to
  come" and describes all three as done in the next sentence.

**Done (2026-12-20).** ADR-0231's header, ADR-0241's point 1 and the five "(proposed)" marks in the glossary are
corrected, and ADR-0245 supersedes ADR-0243, which settles the first item. Open: the glossary's entry for the
application call, which spec 0086 rewrites, and the pull request's description.

## 12. Remove, do not deprecate

**Observed.** Four types exist only to fail a build with a hint: `ScheduledJobAttribute`, marked
`[Obsolete(…, error: true)]` in this pull request, and the three `ElarionReplacedEntry…` extension classes in `Elarion`
and `Elarion.AspNetCore`, which are older. ADR-0218, point 5, proposed three more for one release.

**Why change.** The maintainer's rule, given with this review: a replaced API is removed. A person or a coding agent
migrates from the changelog and the published page, and a stub is machinery kept for a hint. The rule is in
`AGENTS.md` now ("Remove, do not deprecate").

**Change.** Delete the four types, and check that the changelog names each removed call and what to write instead.

**To pick it up.** Small. `ScheduledJobAttribute` belongs to the pull request; the three hosting stubs are a change of
their own. ADR-0245 follows the rule already (its point 11).

**Done (2026-12-20).** `ScheduledJobAttribute` is deleted, and spec 0069's FR-032 no longer asks the build to name the
replacement. Open: the three hosting stubs.

## How this relates to pages that already exist

- [Framework review, December 2026](framework-review-2026-12.md): point 5 here is its point 1 (a stability level per
  battery) applied to one package, and point 6 here is its point 7 (module switches) seen from a packaged module.
- [Durable work](durable-work.md) is the proposal the pull request builds. This page judges the build, not the
  proposal, and agrees with its order: jobs first, workflows on top, objects last.
- [ADR-0218](decisions/0218-the-handler-attribute-becomes-operation.md) (superseded) proposed to rename `[Handler]` to
  `[Operation]`. ADR-0245 takes the rename over, makes its sentence "a handler with neither is called in process only"
  a rule the pipeline enforces, and goes further: a route no longer lets a caller in without `[Operation]`.
- [ADR-0232](decisions/0232-an-integration-event-is-delivered-as-one-job-per-consumer.md) (the direction) is the next
  user of the claim; point 7.

## Not verified

- Nothing was built or run. Every statement about behaviour was read from source or from an ADR.
- The operator page, the UI package and the TypeScript client were not read.
- The store's SQL (the claim, the takeover, the once-keys) was not read; the review relies on the ADRs' evidence.
- Point 6: how a packaged module is composed on reference, and what the Jobs module adds to a native binary.
- Point 10: the agent's case was read, not run. Whether a connection's receive loop or another dispatch can start
  inside an application call was not checked.
- For ADR-0245: whether a method-form consumer runs inside an application call today, whether the host's commands send
  handlers, and how many of the repository's tests send a handler by its type with no application call. The plan of
  spec 0086 lists them.
- The count of 11 of 25 handlers in the Billing sample was taken from the attributes of each class in
  `Billing.Application` that implements `IHandler<>`, not from the generated catalog.
- The specs were read in part: 0074 and 0083 by search, the others by their ADRs.

## Sources

- Pull request [#317](https://github.com/swimmesberger/Elarion/pull/317) at `828f8553`, its description and notes.
- The ADRs it adds: 0221, 0222, 0224, 0225, 0231, 0232, 0239, 0240, 0241, 0243, 0244, in [decisions/](decisions/index.md);
  and [ADR-0141](decisions/0141-an-operation-requires-its-own-permission-by-default.md) and
  [ADR-0218](decisions/0218-the-handler-attribute-becomes-operation.md), which it builds on.
- `src/Elarion.Abstractions/Jobs`, `Workflows`, `DurableObjects`, `Authorization/ApplicationOnlyAttribute.cs`,
  `ClientEvents/PerTenantAttribute.cs`.
- `src/Elarion/Pipeline/ApplicationCall.cs`, `ApplicationOnlyDecorator.cs`, `AuthorizationDecorator.cs`,
  `HandlerAuthorizationRequirements.cs`; `src/Elarion/Authorization/ClaimsAuthorizer.cs`; `src/Elarion/HandlerInvoker.cs`,
  `ConnectionHandlerInvoker.cs`.
- `src/Elarion.Generators/OperationDefaults.cs`, `HandlerRegistrationGenerator.ApplicationOnly.cs`, `.Discovery.cs`,
  `.Emit.cs`, `StreamHandlerRegistrationGenerator.cs`, `EventConsumerRegistrationGenerator.cs`.
- `src/Elarion.Agents/AgentToolInvoker.cs`, `AgentRuns.cs`, `Operations/AgentsModule.cs` (`RunAgent`);
  `src/Elarion/Pipeline/StreamAuthorizationDecorator.cs`.
- `src/Elarion.Jobs/Operations/JobsModule.cs`, `ClientEventFeed.cs`, `Elarion.Jobs.csproj`;
  `src/Elarion.DurableObjects/DurableObjectRuntime.cs`.
- The Billing sample: `Workflows/InvoiceDunning.cs`, `Objects/ClientDunning.cs`, `Exports/ExportInvoices.cs`,
  `Exports/WriteExportPage.cs`, `Jobs/OverdueReminderJob.cs`, `Receipts/ScanReceipt.cs`, `Handlers/RecordPayment.cs`
  under `samples/Billing/Billing.Application/Modules/Invoicing/`; the EdgeTelemetry sample: `Objects/DeviceSilence.cs`,
  `Handlers/ExportReadingHistory.cs`, `Program.cs`.
- [Authorization](concepts/authorization.mdx), [Work that runs later](concepts/background-work.mdx),
  [Server streaming](capabilities/transports/server-streaming.mdx), [plan 0068](../specs/0068-durable-jobs.plan.md).
