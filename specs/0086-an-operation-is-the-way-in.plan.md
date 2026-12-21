---
type: Plan
title: "Plan 0086: an operation is the way in"
description: "How spec 0086 is built: the rename first and alone, then one predicate in the generators that asks whether a handler carries [Operation], a guard on every handler that does not, an authorization decorator that evaluates only resource rules inside an application call, transports that leave the application call they were started in, and event delivery that begins one; in six slices that each stay green."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T18:00:00Z }
status: stable
---
# Plan 0086: an operation is the way in

Builds [spec 0086](0086-an-operation-is-the-way-in.md). The decision and its alternatives are in
[ADR-0245](../docs/decisions/0245-a-handler-is-code-an-operation-is-the-way-in.md). The plan was written from the
source of the durable-work pull request (#317) and builds on it: `[ApplicationOnly]`, `ELAUTH017` and `ELAUTH018`
exist only there. Type names in this plan are today's unless a slice says otherwise.

## What changes

| Part | Where |
|---|---|
| `OperationAttribute`, `OperationTransports` with `None`, `McpToolAttribute`, `HandlerScopeAttribute`; `HandlerAttribute`, `HandlerTransports`, `McpHandlerAttribute` and `ApplicationOnlyAttribute` deleted | `Elarion.Abstractions` |
| the transport-facing types renamed (spec FR-036) | `Elarion.Abstractions/Dispatch`, `Elarion`, `Elarion.Grpc` |
| `OperationDefaults.IsOperation(type)` replaces `IsApplicationOnly`; `TakesImplicitRequirement` asks for an operation | `Elarion.Generators/OperationDefaults.cs`, the one rule the registration, the stream registration, the schema's client metadata, the catalog and the manifest read |
| the guard on every handler that is no operation; the authorization decorator on operations and on any handler with `[RequireResource]`; `ELAUTH019`; `ELAUTH017` and `ELAUTH018` deleted; `ELJOB005` narrowed; `[Job]` beside `[Operation]` allowed; `ELRPC002` an error | `HandlerRegistrationGenerator.WayIn.cs` (was `.ApplicationOnly.cs`), `.Discovery.cs`, `.Emit.cs`, `.Jobs.cs` |
| `[HttpEndpoint]` and the stream registration require `[Operation]` | the HTTP endpoint generator, `StreamHandlerRegistrationGenerator.cs` |
| inside an application call, only the resource rules are evaluated; a stream operation opens an application call after it admitted | `Elarion/Pipeline/AuthorizationDecorator.cs`, `HandlerAuthorizationRequirements.cs`, `StreamAuthorizationDecorator.cs` |
| the refusal names both ways out; a second guard without the `Result` constraint that throws | `Elarion/Pipeline/ApplicationCallGuardDecorator.cs` (`ApplicationCallGuardDecorator`, `ApplicationCallThrowingGuardDecorator`), replacing `ApplicationOnlyDecorator.cs`; `StreamApplicationCallDecorator.cs` (`StreamApplicationCallGuardDecorator`) |
| a way to leave an application call, used by the dispatcher and the invokers | `Elarion.Abstractions/Pipeline/ApplicationCall.cs` (choice 15), `HandlerDispatcher`, `HandlerInvoker`, `ConnectionHandlerInvoker`, the gRPC invokers, `RpcToolInvoker`, the generated routes, `ElarionHttpResults` |
| the generated consumer delegate begins the application call, for the handler form and the method form; a consumer's pipeline no longer does | `EventConsumerRegistrationGenerator.cs`, `HandlerRegistrationGenerator.Discovery.cs` (`runsAsApplicationCall`) |
| an operation that answers a file, and a stream operation, are left out of the transports that route by name; `ELRPC005` only for a `Transports` argument that names one | `RpcMethodEmission`, `McpMetadataEmission`, the connection routes, the agent tools |
| a send as the application on the test scope | `Elarion.Testing.Sql/ElarionTestScope.cs` |
| every sample, template and fixture: the new names, `[Operation]` on the handlers with only a route and on the mapped stream handlers, `[ApplicationOnly]` gone; grants files and schema snapshots regenerated | `samples/`, `templates/`, `tests/Elarion.Tests.Fixtures` |

## Choices

1. **The rename is the first slice and changes no behaviour.** It is mechanical and large, so it goes alone: a
   reviewer then reads the behaviour slices without it. The generators know only the new names from that slice on.
2. **Nothing is kept for the transition** (`AGENTS.md`, "Remove, do not deprecate"). No obsolete type, no warning for a
   check that is gone, no option that brings the old checks back. The changelog has a section for the release with a
   table of old and new names and a list of the changes that do not fail the build, in the order of ADR-0245's
   consequences. The four obsolete stubs that exist today (`ScheduledJobAttribute` and the three
   `ElarionReplacedEntry…` extension classes) are not this spec's; the review of the pull request lists them.
3. **One predicate, in `OperationDefaults`.** A handler is an operation when it carries `[Operation]`. The permission a
   pipeline enforces stays the permission the catalog lists and the schema exports, because all of them ask it.
4. **The guard sits in the authorization slot.** A handler that is no operation and has `[RequireResource]` gets the
   guard outside and the authorization decorator inside it, with the resource bindings only.
5. **How the decorator asks for resource rules only.** Inside an application call it passes requirements that hold the
   resource requirements and nothing else, and marks them (`AuthorizationRequirements.InProcess`), so
   `ClaimsAuthorizer` skips the global rules and the ceiling. An authorizer of the host's own that ignores the mark
   evaluates what it is given, which is only the resources: it can refuse more than the default, never less. Calling
   `IResourceAuthorizer` from the decorator was the alternative; it would take the decision away from a replaced
   `IAuthorizer`.
6. **A handler without requirements keeps its fast path.** An operation reached inside an application call, with no
   resource rule, goes straight to the inner handler, as `!requirements.HasAny` does today.
7. **How a transport leaves an application call.** `ApplicationCall` gets a second scope that clears the mark for the
   call it wraps (`ApplicationCall.Leave()`). The dispatcher and the invokers open it before they resolve the chain, so
   the chain's decorator sees a caller. Outside an application call it writes nothing, so a request that arrives on a
   transport pays a read of the `AsyncLocal`; only a dispatch started inside one pays a write and its restore. The flag
   lives in `Elarion.Abstractions`, because the dispatcher's routes and the operation gates sit there and the actor cell
   references only the contracts; choice 15 makes it the public type. As built in slice 3: the routes of
   `OperationDispatcher.Map` and `MapDelegate` (every dispatch by name: the operation wire, JSON-RPC, MCP, a connection
   by name, an agent's tool call), `OperationGates.EvaluateAsync`, `OperationInvoker` (and through it gRPC and a
   per-message connection call), `StreamOperationInvoker` with every `MoveNextAsync` and the final dispose of its
   enumerator (gRPC streams, connection streams, `ElarionHttpResults.ToStreamResult`), the per-connection path of
   `ConnectionOperationInvoker`, the generated HTTP routes and the session endpoint.
8. **The throwing guard.** The guard needs `IResultFailureFactory<TResponse>`. A handler whose response is not a
   `Result` gets a second decorator without the constraint, which throws `InvalidOperationException` with the
   handler's name and the same two ways out.
9. **Event delivery.** The generated delegate of a consumer wraps the call in `ApplicationCall.Begin()`. This also
   settles the method form, which is no handler and has no pipeline to mark the call. The actor relay's delegate does the
   same, and the actor cell marks its whole activation, since its loop starts on an empty execution context (choice 17)
   and is in no application call of its own.
10. **"May" and "can" for `Transports`.** The generator reads whether `Transports` was written. An operation that
    answers a file, or a stream operation, with no `Transports` argument is left out of the transports that route by
    name; with an argument that names one it is `ELRPC005`.
11. **As built in slice 4.** The guard reads `ApplicationCall.IsActive` and nothing else: no authorizer, provider or
    setting. A stream handler that is no operation is refused before its stream starts, as a failed `Result`, like any
    other refusal of a stream operation. Every admitted operation opens the application call around its inner handler
    (`AuthorizationDecorator` on both paths; `ApplicationCallDecorator` only on an anonymous operation, the only
    operation without the authorization decorator); a stream operation opens it for its start, the enumerator's
    creation, every `MoveNextAsync` and the final dispose, and closes it between them. `[Operation]` sets
    `Inherited = false`, so the predicate reads the attribute on the class itself, which is what the registration did
    already; a requirement or a route inherited by a handler that is no operation is `ELAUTH019`. `[Operation]` on an
    event consumer builds and makes it an operation with its permission; nothing refuses it yet. `[Job]` beside
    `[Operation]` stays refused in this slice, as `ELJOB005` with the message that a caller would reach the job; slice 5
    allows it (choice 12). `ELMCP003` also reports `[McpTool]` on an operation that MCP cannot carry (a
    streamed file, a stream). Two host endpoints that resolved a handler by type, the WebPush endpoints and the DAV
    sources, leave the application call like a transport (they serve a caller over HTTP), so their handlers must be
    operations: a CalDAV or CardDAV source handler is `[Operation(Transports = OperationTransports.None)]`.
12. **As built in slice 5.** The decorators branch on `ApplicationCall.IsActive` themselves: outside an application
    call they resolve and pass every requirement as before; inside one they pass
    `HandlerAuthorizationRequirements.InProcess` (the resolved `[RequireResource]` ids, nothing else, `InProcess = true`)
    when the handler has resource bindings, and go straight to the inner handler without one; the stream decorator does
    the same and starts its stream through `ApplicationCallStream` on both paths. Two readers of the mark that choice 5
    did not name changed with it. `HandlerAuthorizationRequirements.Resolve` no longer reads it: only the decorators'
    caller path and the operation gate call it, and the gate always runs as a caller (`OperationGates` leaves the
    application call), so the operation permission is always part of what it resolves. `ClaimsAuthorizer` skips the
    global rules and the ceiling by `requirements.InProcess`, not by `ApplicationCall.IsActive`: requirements without the
    mark are a caller's wherever they are evaluated (a client-event subscription is one), and the decision is a function
    of what the authorizer is given. `ELJOB005` keeps `[Idempotent]` and reports `[RequireResource]`, carried or
    inherited, also on a job that is an operation; a requirement of who may call on a job's handler without
    `[Operation]` is `ELAUTH019` like on any handler that is no operation, so `CallerStatement` lost its
    `skipRequirements` switch and `OperationDefaults.IsJob` went with it. None of the framework's own code registers an
    `IGlobalAuthorizationRule` or an `IAuthorizationPolicy`, so no built-in rule lost a protection on in-process calls;
    the ceiling still cuts `IPermissionChecker` in handler code, through `CeilingPermissionChecker`.
13. **As built in slice 6: `[AllowAnonymous]` beside `[RequireResource]` is a build error** (`ELAUTH020`, spec FR-040).
    `HandlerRegistrationGenerator.CheckAnonymousResourceRule` reads both attributes through the base types, on an operation
    only (on a handler that is no operation `[AllowAnonymous]` is `ELAUTH019` already), and the unary and the stream
    registration both call it. It reports at the `[RequireResource]` the handler declares, else its `[AllowAnonymous]`,
    else the handler. Revisable: evaluating the rule on an anonymous operation was rejected because it answers
    `unauthorized` without a user, which would make "everyone" mean "signed-in owners" without a word.
14. **After-commit work runs as the application** (spec FR-019, revisable). `AfterCommitWork.Enqueue` reads
    `ApplicationCall.IsActive` and wraps the work of code inside an application call in one, so the work runs as the
    code that enqueued it ran: a handler's work as the application, a nested handler's too (it joins the outermost
    queue with the mark it was enqueued under), and work enqueued outside one, by a decorator in the outer slot, as it
    was. A dispatch by name or `OperationInvoker` from the work leaves the call as from any other code. Rejected:
    leaving it to the work (`ApplicationCall.Begin()` inside it, what slice 6 documented), a trap that fails at run
    time, in code that runs after the answer is decided; and beginning the call around the whole queue in the
    after-commit stage, which would run work an outer-slot decorator queued for a call it answered without the
    operation (a cache) as the application for a caller nobody admitted. The cost is one delegate per item enqueued
    inside an application call; the queue's element type stays a `Func`, so the workflow runner that drains the same
    queue needed no change.

15. **`ApplicationCall` is a public contract of `Elarion.Abstractions`** (ADR-0245, point 13, revisable). One static
    type in `Elarion.Abstractions.Pipeline` holds the `AsyncLocal<bool>`, `Begin()`, `Leave()`, `IsActive` and the
    `Scope`; the internal `ApplicationCallMark` and the type of the same name in `Elarion.Pipeline` are gone, and so are
    the `InternalsVisibleTo` grants to `Elarion.Actors`, `Elarion.WebDav` and `Elarion.WebPush.AspNetCore`, which read
    no other internal of the contracts (the build without them is clean). Rejected: the friend grants, which ADR-0034
    keeps for the reference implementation and which a custom transport outside the repository cannot get; and moving
    the dispatcher and the gates to `Elarion`, which makes three packages take the core for one flag. The mark's
    behaviour across a suspension is tested under runtime async, which the `net11.0` build of `Elarion.Tests` and of
    the packages compiles with (`MethodImplAttributes.Async`, no state machine): an operation that begins the call and
    suspends leaves its starter outside it, an invocation that leaves the call and suspends leaves its starter inside
    it, and a stream step likewise (`ApplicationCallContractTests`).

16. **A streamed file's content runs as the code that created it** (spec FR-041, revisable). `ElarionStreamedFile`
    reads `ApplicationCall.IsActive` when it is created and keeps it in a private field that a `with` copy carries;
    `WriteToAsync` runs the writer, and `OpenAsync` the open, inside `ApplicationCall.Begin()` when it was set, the shape
    of choice 14. It sits in the file, not in the HTTP result, so a test or a module API that writes the file in process
    gets the same answer, and the writers of the format packages, which build on `FromWriter`, need no change. A content
    stream and an owner are I/O objects and are not wrapped. The other delegates an operation can hand the framework
    were read for the same shape: after-commit work (choice 14) and the stream of a stream operation
    (`ApplicationCallStream`, choice 11) already run as the application; `IHandlerCache`'s factory and
    `IResiliencePipelineRunner`'s action run inside the call that passed them; `UploadPolicy.Authorize`, the TUS and
    blob endpoints' delegates and `MapElarionStream`'s subscribe belong to the host and serve a caller, not to an
    operation. Rejected: beginning the call in `ElarionStreamedFileHttpResult`, which would run a file that an
    outer-slot decorator answered for a refused caller as the application.
17. **Application code the framework runs by itself runs as the application** (spec FR-042, revisable). Each site begins
    the call around the application's delegate itself, always, so it does not inherit the mark of whoever created the
    component or added to it: the buffers' `_flush`, `_publish` and the staged flusher's loop
    (`src/Elarion/Buffering/`), `ClientEventSubscriptionLifecycle.DispatchAsync`, the three notifications of
    `ClientConnectionRegistry`, `SessionHandler.BuildSectionsAsync`, `SeedAsync`, `CodeMigrationStep` and
    `RequiredDataStep`. The timers and the loop these start (the buffer's interval, a key's window, the linger, the
    flusher's `Task.Run`) are created through `OwnFlow.Start` (`src/Shared/OwnFlow/`, compiled into `Elarion` and
    `Elarion.ClientEvents`), which suppresses the flow of the execution context as
    `Elarion.Jobs` does, so neither the mark nor an activity, a tenant or an after-commit queue of the creator reaches
    them. The actor cell already began the call for its whole activation, but its loop started on the execution context
    of the code that reached the actor first and kept it until the actor passivated, so that code's activity, culture,
    tenant schedule and durable object call reached every later turn; it starts the loop through `OwnFlow.Start` too
    (compiled into `Elarion.Actors`) and keeps entering the module code and beginning the call. The TCP outbound
    writer's drainer, started by whichever sender finds the queue without a writer, frames and writes the frames of the
    senders queued behind it with the framer, which an application may write, so it starts through `OwnFlow.Start` as
    well (compiled into `Elarion.Connections.Tcp`). Read for the same shape and left as they are: the node timers, the
    job worker, workflows and durable objects (they begin it already; the job worker's lease renewal starts once, on the
    hosted service's start, like its claim loop); the outbox and the in-memory bus (the generated delivery delegate
    begins it); `ModuleHostedService` and an application's own `IElarionCommand` (an entry point of the application's
    own, which begins the call itself, as the hosted service of `ApplicationCall`'s example does; the framework's
    `db seed` runs the seeds through `SeedAsync`); `ISqlHintListener` (a synchronous notification on the listening
    connection's reads, which cannot send a handler); the agent run's expiry, the tenant directory's refresh and the
    periodic purge services (framework code that runs no application delegate; the refresh is one read of the catalog
    on the node's data source, outside any SQL session). Rejected: capturing the creator's mark, as for after-commit
    work (choice 14), since a buffer created at start-up and one created inside an operation would then run the same
    delegate differently; and leaving it to the delegate, the trap choice 14 rejected.
18. **A protocol refuses a source handler that is no operation at start** (spec FR-043, revisable). The DAV start check
    (`DavSourceHandlerValidator`, which already fails the start for a source without a handler) and
    `MapElarionWebPush` (which already fails for a missing handler) read the `HandlerMetadata` the generated
    registration adds, keyed by the request type, and `[Operation]` on the handler type it names, through
    `HandlerWayIn` (`src/Shared/WayIn/`, compiled into `Elarion.WebDav` and `Elarion.WebPush.AspNetCore`). Reading an
    attribute of a type the registration roots with `typeof` is what `HandlerMetadata.GetAttribute` already does for
    the decorators' `AppliesTo`: no scan, nothing the trimmer removes, AOT-safe. A handler registered by hand has no
    metadata and is not checked; it has no guard either, so the protocol reaches it. Rejected: resolving the handler
    at start to look for the guard in its pipeline (it needs a scope and the handler's dependencies); a flag on
    `HandlerMetadata` (public surface for one check, which the attribute already answers); a build diagnostic (the
    source's registration and its handler live in different places, often different assemblies).
19. **An event consumer may be an operation** (spec Decisions, FR-020, revisable). Nothing in the generator refuses the
    pair: the consumer's registration attaches the authorization decorator of an operation instead of the guard, and
    the delivery begins the application call before it resolves the consumer, so a delivered event is admitted in
    process and a caller who reaches the consumer by its type is checked. The change is the spec's wording and a test
    of both paths (`EventConsumerRegistrationGeneratorTests`).
20. **An authorization decorator with nothing to decide refuses** (spec FR-044, revisable). The generator never builds
    one, but `AuthorizationDecorator` and `StreamAuthorizationDecorator` are public, and one built by hand on a handler
    without attributes admitted every caller. The check sits on the caller path at run time
    (`AuthorizationRefusal.NothingToDecide`), where the decorator already knows its requirements. Rejected: a check in
    the constructor, which would read the handler's attributes on every resolution, on the request path; failing the
    build, which cannot see a decorator built by hand.

## Slices

Each is one pull request and green on its own.

1. **The names.** `[Operation]`, `OperationTransports`, `[McpTool]`, `[HandlerScope]`, the transport-facing types; the
   old names deleted; samples, templates, fixtures, published pages and the `elarion` skill. No behaviour changes.
   FR-002, FR-033 to FR-037.
2. **`OperationTransports.None` and "carried where it can be".** FR-005, FR-006, FR-008.
3. **Doors and deliveries.** A transport leaves the application call it was started in; event delivery begins one,
   while the consumer's pipeline still does as well. FR-019 for events, FR-024, FR-025; FR-045 came after slice 6
   (choice 15).
4. **A handler without `[Operation]` is no way in.** The predicate; `[Operation]` required beside `[HttpEndpoint]` and
   on a mapped stream handler; the guard on every other handler, the throwing guard, the consumer's pipeline without
   its own mark; a stream operation opens an application call; `ELAUTH019`; `[ApplicationOnly]`, `ELAUTH017` and
   `ELAUTH018` deleted; `ELRPC002` an error; `ELMCP003` for `[McpTool]` on an operation MCP cannot carry; the smaller
   catalog; the test scope's send. FR-001, FR-003, FR-004, FR-007, FR-009 to FR-018, FR-020, FR-028 to FR-030, FR-038,
   FR-047. This is the slice that changes what runs.
5. **Who may call is checked at the entry only.** The decorator's two paths, the mark on the requirements,
   `ELJOB005` narrowed, `[Job]` beside `[Operation]`. FR-021 to FR-023, FR-026, FR-027, FR-031, FR-032, FR-046.
6. **The changelog and the records.** The changelog section (FR-039); the pages that did not move with their slice:
   Authorization, Handlers, Jobs, Workflows, Testing, gRPC, Custom transports, HTTP endpoints, Server streaming, MCP,
   Agents, the attribute and diagnostic references; `GLOSSARY.md` (Operation, Operation permission, Application call;
   "application-only handler" and "HTTP-only endpoint" removed); ADR-0243 and ADR-0218 marked superseded.

## Tests

- **Generator tests** (`tests/Elarion.Tests/Generators`): the predicate for each combination of `[Operation]`,
  `[HttpEndpoint]`, `[Job]`, a consumer and a stream handler; the catalog and the manifest without the permissions of
  handlers that are no operation; `ELAUTH019` for each attribute, declared and inherited; `ELJOB005` in its new extent;
  `ELRPC002` and `ELRPC005` in theirs; the schema without an operation that no name-routing transport carries.
- **Pipeline tests**: a handler that is no operation, outside and inside an application call; the throwing guard; a
  declared requirement at the entry and in process; a resource rule in process, for a caller who may and one who may not,
  and with no user; a global rule counted once; the ceiling in process.
- **One test per way in by type**: gRPC, the connection invoker, `OperationInvoker`, a generated route, a mapped
  stream and an endpoint of the host that resolves the handler, each against an operation and a handler that is none.
- **Doors**: a dispatch by name and a call by type started inside an application call, against a caller without the
  permission; an agent's tool call during its run, with a user who lacks the tool's permission.
- **Event delivery**: a consumer of each form sends an operation that declares a requirement, on the in-memory bus and
  from the outbox.
- **FR-012 and FR-037**: the exported schema and the grants file of the Billing and EdgeTelemetry samples before and
  after, which may differ only by the permissions of handlers that were no operation.
- **The repository's own tests.** Many send a handler by its type with no application call and no `[Handler]`. How
  many was not counted; slice 4 starts with that count, and the test scope's send is written before it so the fixes
  are mechanical.

### Tests by scenario

The tests are named after the requirement they prove (`Spec0086_FR…`); this is the scenario each clause belongs to. A
clause with no test is under "Not verified".

| Scenario | Tests |
|---|---|
| A handler is code: no attribute, no permission | `PermissionCatalogGeneratorTests.Spec0086_FR011_…`, `AuthorizationGeneratorTests.Spec0086_FR001_FR011_FR014_…`, `JobGeneratorTests.Spec0086_FR001_FR011_FR014_…` (no permission, a job's handler); `AuthorizationGeneratorTests.Spec0086_FR020_…` (a consumer); `OperationApplicationCallTests.Spec0086_FR018_…`, `AfterCommitApplicationCallTests`, `ElarionTestFixtureScenarios.Spec0086_FR038_…` (an admitted operation and the application send it) |
| An operation lets callers in | `PermissionCatalogGeneratorTests.Spec0086_FR010_FR012_…`, `ModuleBootstrapperTransportTests.Bootstrapper_InfersOperationName_FromModuleAndHandlerName`, `StreamHandlerRegistrationGeneratorTests.Spec0086_FR002_FR012_…`, `ATransportIsACallersEntryOverHttpTests.Spec0086_FR021_…` |
| A caller cannot reach a handler that is no operation | `NoCallerReachesAHandlerThatIsNoOperationTests` (gRPC, connections, a custom transport, an endpoint of the host, a response that is no `Result`), `ATransportIsACallersEntryOverHttpTests.Spec0086_FR014_…` and `ApplicationCallGuardDecoratorTests` (a mapped stream, the warning, the throw), `EventConsumerRegistrationGeneratorTests.Spec0086_FR020_…` and `.Spec0086_AConsumerThatIsAnOperation_…`, `ElarionTestFixtureScenarios.Spec0086_FR038_…` |
| What an operation says about its callers guards its entry, and only that | `TheApplicationSendsAnyHandlerTests` (a role at the entry, two operations sent in process, a consumer, a stream operation), `InProcessAuthorizationTests` (a policy, a global rule, the ceiling, no user), `AfterCommitApplicationCallTests`, `CalDavSourceTests`, `CardDavSourceTests` and `WebPushEndpointsTests` (`Spec0086_FR043_…`), `StreamedFileApplicationCallTests`, `BufferApplicationCallTests`, `ClientEventObserverApplicationCallTests`, `ClientConnectionRegistryTests.Spec0086_FR042_…`, `SessionHandlerTests.Spec0086_FR042_…`, `MigrationApplicationCallTests`, `ActorActivationFlowTests` (an actor's loop keeps nothing of the code that reached it first), `TcpConnectionLifecycleTests.Spec0086_FR042_…` (the TCP drainer frames without the flow of the sender that started it) |
| A transport is always a caller's entry | `AgentToolCallerTests`, `TransportEntryTests`, `ATransportIsACallersEntryTests`, `ATransportIsACallersEntryOverHttpTests`, `CalDavSourceAuthorizationTests` and `CardDavSourceAuthorizationTests` (`Spec0086_FR024_…`), `ApplicationCallContractTests` |
| A resource rule holds on every call | `TheApplicationSendsAnyHandlerTests.Spec0086_FR026_…` and `.Spec0086_FR027_…` (an event's delivery without a user), `InProcessAuthorizationTests.Spec0086_FR026_…`, `JobGeneratorTests.Spec0068_FR007_Spec0086_FR031_…` (`ELJOB005`), `AuthorizationGeneratorTests.Spec0086_FR040_…` (`ELAUTH020`) |
| An operation is carried where it can be | `ElarionManifestGeneratorTests.Spec0086_FR008_…`, `ModuleBootstrapperTransportTests.Spec0086_FR006_…` and `.Spec0086_FR008_…`, `TheApplicationSendsAnyHandlerTests.Spec0086_FR021_AStreamOperation_…`, `TransportEntryTests.Spec0086_FR024_AStreamEnumerated…`, `AuthorizationGeneratorTests.Spec0086_FR009_FR010_…`, `PermissionCatalogGeneratorTests.Spec0086_FR010_FR012_…` |
| One handler is an operation and a job | `JobGeneratorTests.Spec0086_FR031_FR032_…` and `.Spec0086_FR032_…`, `JobDescriptorEndToEndTests.Spec0086_FR032_…` (the caller checked, the worker's run not asked for `[RequireRole("Admin")]`) |
| A statement about callers needs an operation | `AuthorizationGeneratorTests.Spec0086_FR029_…` and `.Spec0086_FR011_FR028_…`, `HandlerRegistrationGeneratorTests.GenerateRegistration_HandlerScopeWithoutOperation_RegistersThatLifetime`, `ElarionManifestGeneratorTests.Spec0086_FR004_…` (`ELRPC002`) |
| An application upgrades from the changelog | `RemovedNamesTests` (the removed names), `PermissionCatalogGeneratorTests.Spec0086_FR011_…` (the `ElarionPermissions` member is gone) |

The public surface outside the scenarios: `ApplicationCallContractTests` (FR-045),
`InProcessAuthorizationTests.Spec0086_FR022_FR026_InProcess_…` and `PermissionCeilingTests` (FR-046),
`ElarionManifestGeneratorTests.Spec0086_FR008_FR034_McpTool…` (FR-047), `AuthorizationDecoratorTests.Spec0086_FR044_…`.

## Not verified

- Scenario clauses with no test: that a handler that is no operation is absent from the manifest, the grants file, the
  exported schema and the TypeScript `Permissions` (only `ElarionPermissions` and the catalog are tested), and that a
  job or a workflow step that sends it runs it (the job's and the workflow's end-to-end tests need PostgreSQL and are
  not named after the scenario); that an operation's schema entry and client function are what they were, and that an
  operation with `[HttpEndpoint]` is served by its route and the operation wire at once; that a job, a workflow step or
  a node timer sends an operation that requires a role without asking for it (the in-process path is tested through
  `ApplicationCall.Begin()` and an event's delivery, not through the job worker, a workflow or a node timer); that a
  job sending a handler with `[RequireResource]` is answered `unauthorized` (tested through an event's delivery); that
  the changelog entry names everything an upgrade needs (read in review), and that a grant snapshot test names the
  permissions each role lost: the Billing grants file does not change in this stack, because the durable-work branch
  had already left those handlers out with `[ApplicationOnly]`.
- An agent inside a stream operation is tested only through `ApplicationCall.Begin()` around the turn
  (`AgentToolCallerTests`), not through a stream operation that runs an agent.
- The cache tags (resources) of a handler that is no operation (FR-013) have no test at run time; telemetry and the
  audit action do (`TheApplicationSendsAnyHandlerTests.Spec0086_FR013_…`, `AuditPipelineGeneratorTests`).
- FR-012 and FR-037 rest on the committed `rpc-schema.json` files and the Billing sample's `elarion-grants.json`
  staying unchanged through the stack, with no unit test.
- No test backed by PostgreSQL was run for this stack on a developer's machine: the jobs, workflows and durable objects
  end-to-end tests, the PostgreSQL fixtures, and Billing's tests other than its grants. Continuous integration runs
  them.
- Measured at the head of the stack, `HandlerPipelineBenchmarks` (default job, Apple M4 Pro, .NET 11; other work
  loaded the machine to a load average of about 20, so the times are indicative and the allocated bytes exact). Each arm
  is a cached chain, the generated one for its kind without the host slots, which add nothing without a contributor;
  `Decorated` is the same chain without the stage of the authorization slot (33.7 ns, 0 B; 199 ns, 672 B with a
  listener on the handler source). With no listener:
  - an operation that admits its caller without a check (`ApplicationCallDecorator`): 67.7 ns and 192 B, so 34 ns and
    192 B per call more. An `async` pass-through in the same place costs 2.2 ns and 0 B, so beginning and ending the
    application call is about 32 ns and the whole 192 B: two writes of the `AsyncLocal`, each a new execution context.
    With a listener: 247 ns and 920 B, 48 ns and 248 B more;
  - an operation with authorization whose caller is admitted (`AuthorizationDecorator` over `ClaimsAuthorizer`, the
    implicit permission granted to every authenticated caller): 172 ns ± 10 ns and 280 B, 139 ns and 280 B more, of
    which the application call is the 192 B measured above. With a listener: 322 ns and 1008 B;
  - a handler that is no operation, sent inside an application call (`ApplicationCallGuardDecorator`): 35.3 ns and 0 B,
    1.6 ns more. With a listener: 214 ns and 792 B, 15 ns and 120 B more, because the span's `Activity.Current` is
    written into an execution context that already holds the mark; that is the cost of running inside an application
    call, not of the guard's read.

  The first two stages are not new to this stack: at its base the generator already put `ApplicationCallDecorator`
  around an `[AllowAnonymous]` handler, and `AuthorizationDecorator` already began the application call for an admitted
  caller, with the same `AsyncLocal<bool>` (read in the code, not measured at the base). New are the guard, and that
  beginning an application call inside one now writes nothing. The run did not compare the stack with its base.
  Not run: the end-to-end web benchmark (`--filter "*WebEndToEnd*"`, `-- web-load`). It needs no database server
  (SQLite in memory behind Kestrel on loopback), but was out of this measurement's scope.

- Settled in slice 3: a method-form consumer ran inside no application call of its own; an operation it sent was
  refused for want of a user, unless the event was published inside an admitted operation. The host's commands
  (`IElarionCommand`) send no handler. An actor's turn ran inside an application call only when the code that activated
  the actor did. Nothing in the framework that runs a handler for the application reaches it through the dispatcher or
  an invoker: the job runner, the node timers, workflows (`IHandlerSender`), durable object alarms and event delivery
  resolve it themselves. An agent's turn starts inside the run's stream enumeration and carries its user as data
  (`AgentTurn.User`), which `AgentToolInvoker` seeds into the tool call's scope; a test runs a turn inside an
  application call.
- Settled in slice 4: a stream operation refuses a caller with a failed `Result` before its stream starts; a handler
  with `[HttpEndpoint]` that does not answer a `Result` was `ELHTTP001` already, and as an operation it is `ELRPC002`.
- Open: which other attributes are statements about callers and belong in `ELAUTH019`. `[Idempotent]`,
  `[VisibleWith]`, `[RequestPreset]`, `[ClientTag]`, `[HttpApi]` and `[Description]` were not read for this. None of
  them lets a caller in (`[HttpApi]` needs `[HttpEndpoint]`, which is `ELAUTH019`), so on a handler that is no
  operation they are metadata nothing reads, not a way in.
- Settled in slice 1: `HandlerClientMetadata`, `StreamHandlerInvoker` and `StreamHandlerInvocation` are what a
  transport reads and became `OperationClientMetadata`, `StreamOperationInvoker` and `StreamOperationInvocation`;
  `StreamHandlerMetadata` describes the code, like `HandlerMetadata`, and kept its name.
- Open: whether `[Operation]` on an event consumer should build. It builds and makes the consumer an operation with a
  permission (choice 11); nothing refuses it, and no sample or packaged module does it.
- Whether `[RequireResource]` on a handler that only work without a user runs (an event consumer, a workflow step, a
  handler a node timer or a durable object sends) deserves a diagnostic like `ELJOB005`. Slice 5 adds none: a consumer
  could be caught by its request type, the others are ordinary handlers the generator cannot tell apart from one an
  admitted operation sends. They answer `unauthorized` at run time, as before this change.
- Settled in slice 6: `[AllowAnonymous]` beside `[RequireResource]` on an operation attached no authorization decorator,
  so the resource rule was never evaluated, and `ClaimsAuthorizer` would have skipped it as well. No sample, fixture or
  packaged module uses the pair. It is now the build error `ELAUTH020` (choice 13, spec FR-040).
- Settled after slice 6: the cost of the guard on a handler that is sent at a high rate, reasoned in choice 7 as a read
  on the request path, was measured: 1.6 ns and no allocation per send (see the measurement above).
- Settled after slice 6: after-commit work (`IAfterCommit`) runs in `AfterCommitDecorator`, outside the authorization
  decorator, so after the application call an admitted operation opened had ended: a handler that is no operation sent
  from it was refused, and an operation sent from it checked the request's caller. The work now runs as the code that
  enqueued it ran (choice 14). Work is queued only while a handler of the scope runs, and dropped when the outermost
  handler fails, throws or answers no `Result`, when a nested one fails (its share), on a rolled-back preview and on an
  idempotent replay; a refused call answers a failure, so no work of it runs. The one code outside the authorization
  slot that can queue work and still see it run is an application's decorator in the outer slot whose call answers
  a success: one that answers without calling the operation, as a cache would, ran for a caller nobody
  admitted. The other runners of the same queue were already inside an application call: a workflow step's work runs
  in the run's advance (`WorkflowRun.RunAfterCommitAsync`, inside `WorkflowAdvance`'s call), a job's and a durable
  object alarm's in the worker's dispatch, which begins the call around the whole pipeline. A stream handler has no
  after-commit stage, and on host shutdown the stage skips the remaining work and runs nothing. Tests:
  `AfterCommitApplicationCallTests`.
- Settled in slice 4: the registration read `[Operation]` on the class itself, so the attribute now sets
  `Inherited = false` to say the same to reflection.
