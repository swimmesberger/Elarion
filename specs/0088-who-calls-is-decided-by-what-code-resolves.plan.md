---
type: Plan
title: "Plan 0088: who calls is decided by what code resolves"
description: "How spec 0088 is built: the generated registration builds the pipeline a second time as the way in, the transports resolve it, the handler's pipeline loses the check of who may call and its guard, ApplicationCall is deleted, four values become fields of scoped services, and the repository check keeps the list of ambient values closed."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T21:40:00Z }
status: stable
---
# Plan 0088: who calls is decided by what code resolves

Builds [spec 0088](0088-who-calls-is-decided-by-what-code-resolves.md). The decisions are
[ADR-0246](../docs/decisions/0246-the-way-in-is-a-registration-of-its-own.md) and
[ADR-0247](../docs/decisions/0247-ambient-state-needs-a-reason-no-object-can-meet.md). The plan was written from the
head of the stack that builds spec 0086, after its first fix pass (`fc6ecbe6`); type names are that stack's.

## What the code does today

Every transport and every piece of application code resolves `IHandler<TRequest, TResponse>` from the scope. The
generated registration of a handler has one `BuildPipeline(sp)` and one service descriptor for it
(`HandlerRegistrationGenerator.Emit.cs`). The authorization stage reads `ApplicationCall.IsActive` to decide between
checking who may call and checking only the resource rules, and a handler that is no operation gets a guard stage
that refuses while the mark is not set. The packages leave the mark in 9 files and begin it in 25.

## What changes

| Part | Where |
|---|---|
| `IOperation<TRequest, TResponse>`, `IStreamOperation<TRequest, TItem>`, `IOperationSender`; `ApplicationCall` deleted | `Elarion.Abstractions` |
| the route of the dispatch by name resolves the way in and keeps the service type it resolves; the gates lose the mark | `Elarion.Abstractions/Dispatch` (`OperationDispatcher`, `OperationRoute`, `OperationGates`) |
| `BuildPipeline(sp, wayIn)`; a second service descriptor for an operation; the authorization stage is told what it checks; the guard stages are no longer emitted | `Elarion.Generators` (`HandlerRegistrationGenerator.Emit.cs`, `StreamHandlerRegistrationGenerator.cs`) |
| the generated routes, the job runner and the consumer delegate lose `Leave()` and `Begin()`; the routes resolve the way in | `HttpEndpointEmission.Emit.cs`, `HandlerRegistrationGenerator.Jobs.cs`, `EventConsumerRegistrationGenerator.cs` |
| the analyzer for `ELAUTH021` | `Elarion.Generators`, beside `TenantLoopInJobAnalyzer` |
| the adapter that is the way in, the operation sender, the check at start | `Elarion` (`Pipeline/Operation.cs`, `OperationSender.cs`, a start check over the dispatcher's routes) |
| the authorization stages without the mark; the two guards, `ApplicationCallDecorator` and `StreamApplicationCallDecorator` deleted | `Elarion/Pipeline` |
| the invokers resolve the way in | `OperationInvoker`, `StreamOperationInvoker`, `ConnectionOperationInvoker`, the gRPC invokers |
| the framework's own callers of the application lose `Begin()` | `NodeTimerService`, `ActorCell`, `WorkflowAdvance`, `WorkflowScheduleStart`, `DurableObjectRuntime`, `AfterCommitWork`, `WriteBehindBuffer`, `KeyedConflater`, `StagedBatchFlusher`, `ClientEventSubscriptionLifecycle`, `ClientConnectionRegistry`, `SessionHandler`, `ISeedData`, `IRequiredData`, `CodeMigrationStepSource` |
| a streamed file no longer records the standing of the code that created it | `Elarion.Abstractions/ElarionStreamedFile.cs` |
| the transports that call the application's handlers by type resolve the way in; the check at start asks whether the way in is registered, where it reads `[Operation]` from the handler's metadata today | `Elarion.WebPush.AspNetCore`, `Elarion.WebDav`, `src/Shared/WayIn/HandlerWayIn.cs` |
| the after-commit queue, the publish depth and the durable object chain become fields | `AfterCommitWork`, `InMemoryDomainEventBus`, `DurableObjectRuntime` |
| `ITenantLoop` scoped; the job's scope says that a schedule's job runs in a tenant's store; `ScheduleRunInTenant` deleted | `Elarion.Sql.Tenancy`, `Elarion/Jobs`, `Elarion.Jobs` |
| the comment at the two values that stay; the pump's field gets a name of its own, since `OwnFlow` now names the helper that starts a flow that inherits nothing (`src/Shared/OwnFlow`), which stays | `EventDispatchPump`, `ClientConnectionRegistry` |
| the check for ambient state, its tests, and its requirement in spec 0001 | `tools/check_repo.py`, `tools/tests`, `specs/0001-repository-check.md` |
| `SendAsync` through the way in, `SendAsApplicationAsync` through the handler | `Elarion.Testing.Sql/ElarionTestScope.cs` |

## Slices

Each slice builds without warnings and passes the tests that need no database.

0. **The proof first.** The tests through the real transports (the second fix pass of spec 0086) land before any of
   this. They, the tests of spec 0086 and those of its first fix pass say what must still hold afterwards.
1. **The way in exists.** The three interfaces, the adapter, the second registration for an operation and a stream
   operation, and `IOperationSender`. Nothing resolves them yet. Covers FR-001 to FR-005, FR-011.
2. **The transports resolve it.** The dispatch by name, the invokers, the generated routes, `ElarionHttpResults`, the
   gRPC invokers, the web push endpoints, the CalDAV and CardDAV sources and the test scope. The way in's
   authorization stage always checks who may call, and every `Leave()` goes. The handler's pipeline still reads the
   mark, so the stack is whole after this slice. Covers FR-006, FR-009, FR-010, FR-014, FR-023.
3. **The mark goes.** The handler's pipeline keeps only the resource rules, the guards are deleted, every `Begin()`
   goes, `ApplicationCall` is deleted, the check at start and the exception of the operation sender are added. Covers
   FR-007, FR-008, FR-012, FR-013, FR-015 to FR-019.
4. **`ELAUTH021`.** Covers FR-021, FR-022.
5. **Fields.** The after-commit queue, the publish depth, the durable object chain, the tenant loop. Covers FR-024 to
   FR-028 and FR-033.
6. **The repository check**, the two comments and the requirement in spec 0001. Covers FR-030, FR-031.
7. **Records.** The pages (Authorization, Custom transports, Handlers, Testing, Background work, Durable objects,
   Tenant stores, Persistence and transactions), the diagnostics reference, `CHANGELOG.md`, `GLOSSARY.md`, the
   `elarion` skill, the framework pattern rule (its two invariants of the application call become one: a transport
   resolves the way in), spec 0086 (FR-014 to FR-020, FR-024, FR-041, FR-042 and FR-044 point here; FR-043 stays and
   also holds for a handler registered by hand), and a note in ADR-0245 that points 6, 7 and 13 are amended. Covers
   FR-029, FR-032, FR-034.

## Choices, as revisable

1. **The way in is an adapter around a pipeline built a second time.** `sp => new Operation<TRequest, TResponse>(
   BuildPipeline(sp, wayIn: true))`: one small object per resolution. The alternative, the outermost stage implementing
   both interfaces and the factory casting it, allocates nothing but ties the contract to which stage is outermost.
   The benchmark decides whether to revisit.
2. **Stages are not shared between the two registrations.** A scope that resolves both builds two pipelines. The
   built-in stages hold no state per handler (checked: only the per-call wrappers of a stream do), and a singleton
   handler is resolved as one instance by both.
3. **The authorization stage is told what it checks by its constructor**, and is left out of a handler's pipeline
   that has no resource rule. The state "nothing to decide", which the first fix pass made fail closed, cannot be
   built any more.
4. **The check at start reads a service type captured on the route** where the generic arguments are known, and asks
   `IServiceProviderIsService`. No type is closed at run time, so it stays safe for trimming and AOT.
5. **The operation sender throws for a request without an operation.** It is a programming error, not an answer a
   caller should see.
6. **`ELAUTH021` is a warning**, suppressed where a route checks its caller itself.
7. **`HandlerMetadata.Pipeline` lists the stages of the way in for an operation**, which are the handler's plus one.
8. **That a schedule's job runs in a tenant's store is an internal fact of the scope's job run**, not a member of
   `IJobContext`: only the loop across tenants asks.
9. **The ambient-state check reads source text**: the two declarations with their comment, by file. A Roslyn
   analyzer would see more and cost a project.
10. **A test over the sources of the host and protocol packages** fails when one resolves `IHandler<,>` or takes
    `IHandlerSender`, so a new transport cannot pick the wrong registration unseen.

## Tests

- Kept, as the proof: `TransportEntryTests`, `InProcessAuthorizationTests`, `AgentToolCallerTests`, the generator
  tests of spec 0086 and the tests of its two fix passes; `OperationApplicationCallTests` and
  `AfterCommitApplicationCallTests` stay as `HandlerSentByAnOperationTests` and `AfterCommitWorkTests`.
- Deleted with the mark, since what they asserted was the mark itself: `ActorApplicationCallTests` and the tests of a
  buffer's flush, a client-event observer, a connection observer, a session contributor, a migration and a streamed
  file that saw it. The scenario "The application sends a handler and it runs" is proved instead by one test per context
  it names, `Spec0088_TheApplicationSendsAHandlerAndItRuns_From…`: each sends, through `IHandlerSender` and calling
  nothing first, a handler that is no operation, an operation with a permission nobody holds and an operation with a
  resource rule, from the generated pipelines of `OperationEntryTestsModule` (`ApplicationSends`). The contexts without
  a database are in `TheApplicationSendsAHandlerAndItRunsTests` and `NodeTimerTests`; a job, a schedule and a workflow in
  `TheApplicationSendsAHandlerFromDurableWorkTests`, on SQLite and PostgreSQL; a durable object in `DurableObjectTests`,
  on PostgreSQL.
- Changed in what they assert: `ApplicationCallGuardDecoratorTests` and every test that expects the refusal "Missing:
  an operation" at run time. The handler now has no way in: the test asserts that `IOperation` cannot be resolved,
  that the host refuses to start, or that the operation sender throws.
- New: the two registrations and their lifetimes in the generator tests; a refused call seen by tracing, the audit
  outcome observer and an Outer-slot decorator; the operation sender; the check at start for a route by name, a DAV
  source and a web push handler; the analyzer with one case per form of FR-021 and FR-022; the durable object that
  reaches itself through another scope, and the work its method started that calls it later (FR-033); the tool check
  in `tools/tests`.
- The tests that need PostgreSQL (jobs, workflows, durable objects, the tenant loop) run in continuous integration.
- Benchmarks: the handler pipeline benchmark before and after for a call of an operation and a send of a handler,
  and the web end-to-end benchmark, since the request path changes.

## Not verified

What the plan left open, as the build found it:

- **MCP and the agent tools reach an operation only through the dispatcher.** Both call `RpcToolInvoker` over
  `OperationDispatcher` (`ElarionMcpServerTool`, `AgentToolInvoker`), so they resolve the way in through the route; no
  code of theirs resolves a handler.
- **`AsyncResolvedHandler` and `ErrorUnionHandler` carry over unchanged.** For a handler with variant contracts the way
  in wraps an `AsyncResolvedHandler` over a second builder, `BuildWayInAsync`, which builds the pipeline with the check
  of who may call; the edge of a handler with declared errors, `ErrorUnionHandler`, stands outside the way in as it
  stands outside the handler's pipeline, inside the `Operation` adapter. Neither needed a counterpart type.
- **`ConcurrentCalls`.** `SendAsync` resolves the way in, as a caller's request would, and throws for a handler without
  `[Operation]`; `RunAsync` with `IHandlerSender` races the application's own sends. `DbContextEachInTransactionExtensions`
  resolves no handler; it tells the reader to dispatch each item through `IHandlerSender`.
- **`ELAUTH021`** sees a resolve whose receiver is `HttpContext.RequestServices` itself, which covers the delegate of a
  delegate route, an inline middleware, a controller and a filter. It does not follow the request's services once they
  are kept in a variable, a field or a parameter, nor a handler a service the request code calls resolves; the
  diagnostics reference says so.
- **The allocation gate of connection dispatch** (`ConnectionDispatchAllocationTests`) is built from the generated
  registration since the mark went (`LowAllocationTestsModule`), and holds 0 B per message after warm-up, which is the
  number `docs/capabilities/connections/low-allocation.mdx` gives.
- **The cost.** `HandlerPipelineBenchmarks`, without a listener, on one developer machine under other load, so the
  times are indicative and the bytes exact. Before the mark went (after slice 1), and after it went (after slice 3):

  | Call | Before | After |
  | --- | --- | --- |
  | An operation that admits its caller without a check | 67.7 ns, 192 B | 34.5 ns, 0 B |
  | An authorized operation, through the handler | 130 ns, 280 B | 93.3 ns, 88 B |
  | An authorized operation, through the way in | 133 ns, 280 B | 97.8 ns, 88 B |
  | A decorated handler without authorization | 33.7 ns, 0 B | 34.6 ns, 0 B |

  Both operations lose the same 192 B, the two writes of the application call, which also answers SC-005. A call
  through the way in allocates what a call through the handler allocates. Resolving the way in from a scope
  costs one object more than resolving the handler, the 24 B adapter (175 ns and 488 B against 157 ns and 464 B,
  `ResolveWayInScopedAndCall` and `ResolveScopedAndCall`). The end-to-end web benchmark was not run.

Limits the build found, which the published pages state:

- **A reentrant actor's turns share one scope.** `[Reentrant]` turns interleave in the activation's one scope
  (`ActorCell.RunReentrantAsync`), so they share its unit of work, its after-commit work, its publish depth and its
  chain of durable object calls: a second turn that calls a durable object the first turn is inside is refused at once
  instead of waiting. A turn that needs work of its own creates a scope with `IServiceScopeFactory`. The code is
  unchanged.
- **The publish depth is per scope.** The limit of 32 nested domain-event publishes holds within one scope; a cycle
  that creates a new scope at every step is not bounded by it.
- **After-commit work enqueued too late throws.** A task or a timer a handler started and does not wait for can no
  longer enqueue once the handler that owned the queue returned: `Enqueue` throws, where the work used to be lost.
