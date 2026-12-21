---
type: Specification
title: "Spec 0086: an operation is the way in"
description: "[Operation] replaces [Handler] and becomes the one declaration that lets a caller reach a handler, on a route and on a stream too; a handler without it has no permission and runs only inside an application call; what an operation says about its callers is checked where a caller enters, [RequireResource] on every call; the old names are removed without stubs."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T18:00:00Z }
status: stable
---
# Spec 0086: an operation is the way in

## Intent

The baseline is the published [Authorization](../docs/concepts/authorization.mdx) and
[Handlers](../docs/concepts/handlers.mdx) pages. Today a caller reaches a handler through `[Handler]`, through
`[HttpEndpoint]` alone, through the host's mapping of a stream handler, or by the handler's type, so every handler has
a permission, and a handler that only the application sends has to say so with `[ApplicationOnly]` or be a job. (That
marker, and its diagnostics `ELAUTH017` and `ELAUTH018`, exist only on the durable-work pull request this change is
stacked on and that is released with it; no release shipped them.)

With this change one declaration lets a caller in: `[Operation]`, the new name of `[Handler]`. It is required on a
handler with a route and on a stream handler a caller reaches. A handler without it is code the application runs: it
needs no attribute, has no permission and runs only inside an application call. What an operation says about its
callers is checked where a caller enters and never when the application sends the handler, so a job, a workflow step
and an event consumer can send any operation. `[RequireResource]`, which says which record, holds on every call. The
old names are removed, not deprecated. The reasons and the rejected alternatives are in
[ADR-0245](../docs/decisions/0245-a-handler-is-code-an-operation-is-the-way-in.md).

```csharp
[Operation("invoices.export")]                        // callers with "invoices.export" may do this
public sealed class StartInvoiceExport(IJobs jobs) : IHandler<…> { … }

[Operation, HttpEndpoint("readings/export")]          // answers a file: carried by its route
public sealed class ExportReadingsSpreadsheet(ISqlSession db) : IHandler<…> { … }

[Operation]                                           // a stream operation: the host maps it
public sealed class ExportReadingHistory(ISqlSession db) : IStreamHandler<…> { … }

[Operation(Transports = OperationTransports.None)]    // reached by its type only, through gRPC
public sealed class GetQuote(ISqlSession db) : IHandler<…> { … }

[Job("invoicing.exportInvoices")]                     // the worker runs it: no caller, no permission
public sealed class ExportInvoices(IHandlerSender sender) : IHandler<…> { … }

public sealed class WriteExportPage(ISqlSession db) : IHandler<…> { … }   // the job sends it: nothing to add
```

## User scenarios

### A handler is code: no attribute, no permission (P1)

A developer writes a step that a job sends for each page, a job's handler and an event consumer.

- **Given** a handler without `[Operation]`, **when** the application is built, **then** no permission of its name is
  in `ElarionPermissions`, the permission catalog, the manifest, the grants file, the exported schema or the generated
  TypeScript `Permissions`.
- **Given** such a handler, **when** a job, a workflow step or an operation whose caller was admitted sends it in
  process, **then** it runs, with no attribute on it.
- **Given** a job's handler and an event consumer, **when** the application is built, **then** neither has a
  permission, as before this change.

### An operation lets callers in (P1)

A developer puts `[Operation]` on a handler.

- **Given** a handler with `[Operation("invoices.create")]`, **when** the application is built, **then** it has the
  permission `invoices.create`, a catalog entry, a schema entry and a client function, and the operation wire serves
  it.
- **Given** a handler with `[Operation]` and no name, **when** the application is built, **then** its name is the one
  `[Handler]` inferred before this change.
- **Given** an operation with `[HttpEndpoint]`, **when** the application runs, **then** its route and the operation
  wire both serve it.
- **Given** a handler that carried `[Handler]` before this change, **when** the schema is exported after it, **then**
  its entry is what it was.

### A caller cannot reach a handler that is no operation (P1)

A host maps a gRPC method, a route of its own, a stream or a connection adapter to a handler without `[Operation]`.

- **Given** a handler that is no operation, **when** a caller reaches it by its type through gRPC, a connection
  adapter, a custom transport or an endpoint of the host, **then** the handler does not run, the answer is
  `forbidden`, and a warning names the handler and says how to make it an operation.
- **Given** a stream handler without `[Operation]` that the host maps, **when** a caller requests the stream,
  **then** it is refused in the same way.
- **Given** an event consumer that is no operation, **when** its event is delivered, **then** it runs; **when** a
  caller reaches it by its type from outside an application call, **then** it is refused in the same way.
- **Given** an event consumer with `[Operation]`, **when** its event is delivered, **then** it runs as the application;
  **when** a caller reaches it by its type, **then** the caller is checked as for any operation.
- **Given** a handler that is no operation and whose response is not a `Result`, **when** it is reached outside an
  application call, **then** an exception names the handler.
- **Given** a test, **when** it sends such a handler through the test scope as the application, **then** the handler
  runs; **when** it sends it directly, **then** it is refused.

### What an operation says about its callers guards its entry, and only that (P1)

An operation requires a role. Another operation sends it in process, and so does a workflow.

- **Given** an operation with `[RequireRole("Admin")]` and a caller without the role, **when** the caller calls it,
  **then** the answer is `forbidden`, as before this change.
- **Given** the same operation and a second operation whose caller was admitted, **when** the second sends the first
  in process, **then** the first runs, whatever roles the caller has.
- **Given** the same operation, **when** a job, a workflow step, an event consumer or a node timer sends it, with no
  user in the scope, **then** it runs.
- **Given** an operation with `[RequirePolicy]`, **when** the application sends it, **then** the policy is not
  evaluated.
- **Given** a global rule, **when** a caller enters at an operation that sends two more handlers, **then** the rule
  runs once.
- **Given** a stream operation whose handler sends an operation in process, **when** a caller it admitted is served,
  **then** the inner operation's permission is not asked for.
- **Given** an operation whose handler enqueues after-commit work that sends a handler that is no operation, **when** a
  caller it admitted is served, **then** the handler runs once the operation committed; **when** the caller is refused
  or the operation fails, **then** no work runs.
- **Given** a calendar source, an address-book source or a Web Push endpoint whose handler is no operation, **when**
  the host starts (or maps the Web Push endpoints), **then** it refuses, naming the handler and
  `[Operation(Transports = OperationTransports.None)]`.
- **Given** an operation that answers a streamed file whose writer, or a deferred file whose open, sends a handler that
  is no operation, **when** a caller it admitted is served, **then** the handler runs while the response is written.
- **Given** a write-behind buffer, a conflater, a staged batch flusher, a subscription or connection observer, a
  snapshot contributor, a seed or a code migration whose code sends a handler that is no operation, **when** the
  framework runs that code, **then** the handler runs, whether the thing that runs it was created at start-up or inside
  an operation.

### A transport is always a caller's entry (P1)

An agent runs inside a stream operation and calls operations as tools.

- **Given** an agent whose run is a stream operation that admitted its user, **when** the agent calls an operation the
  user holds no permission for, **then** the tool call answers `forbidden`.
- **Given** code that runs inside an application call, **when** it dispatches an operation by name through the
  operation wire's, MCP's, a connection's or an agent's dispatch, or by type through a framework invoker, **then** who
  may call is checked as for any caller.

### A resource rule holds on every call (P2)

An operation takes a list of ids from its caller and sends a handler with `[RequireResource]` for each.

- **Given** a handler with `[RequireResource]`, operation or not, and an admitted caller who may not touch a record,
  **when** another handler sends it in process with that record's id, **then** it is refused as the attribute declares,
  with `forbidden` or as a record that does not exist.
- **Given** the same handler and a caller who may touch the record, **when** it is sent in process, **then** it runs.
- **Given** the same handler, **when** an event's delivery or a job sends it, with no user in the scope, **then** the
  answer is `unauthorized`, as before this change.
- **Given** a job's handler with `[RequireResource]`, **when** the application is built, **then** the build fails
  with `ELJOB005`.
- **Given** an operation with `[AllowAnonymous]` and `[RequireResource]`, carried or inherited, **when** the application
  is built, **then** the build fails with `ELAUTH020`, which names both attributes and both ways out.

### An operation is carried where it can be (P2)

A developer writes an operation that answers a file, a stream operation, and one that only gRPC should reach.

- **Given** an operation with `[HttpEndpoint]` that answers `ElarionStreamedFile` and sets no `Transports`, **when**
  the application is built, **then** it builds, its route serves it, and the operation wire, MCP, connections and
  agents do not.
- **Given** that operation with `Transports = OperationTransports.Rpc`, **when** the application is built, **then**
  the build fails with `ELRPC005`.
- **Given** a stream handler with `[Operation]`, **when** the host maps it and a caller with its permission requests
  it, **then** the stream is served; **when** a caller without the permission requests it, **then** it is refused.
- **Given** a handler with `[Operation(Transports = OperationTransports.None)]` behind gRPC, **when** a caller with its
  permission calls it, **then** it runs, and the operation wire, MCP, connections and agents do not offer it.
- **Given** a handler that had only `[HttpEndpoint]`, or was reached by its type, before this change, **when** it gets
  `[Operation]`, **then** its permission has the name it had, and the host's grants need no change.

### One handler is an operation and a job (P2)

A user may send a reminder now, and a schedule sends the same reminder later.

- **Given** a handler with `[Job]` and `[Operation]`, **when** the application is built, **then** it builds.
- **Given** that handler, **when** a caller with the operation's permission calls it, **then** it runs at once;
  **when** it is enqueued, **then** the worker runs it later and no permission is asked for.
- **Given** that handler with `[RequireRole("Admin")]`, **when** the worker runs it, **then** the role is not asked for.

### A statement about callers needs an operation (P3)

A developer puts a route or a requirement on a handler without `[Operation]`.

- **Given** a handler without `[Operation]` that carries `[HttpEndpoint]`, `[McpTool]`, `[RequirePermission]`,
  `[RequireRole]` or `[AllowAnonymous]`, **when** the application is built, **then** the build fails with `ELAUTH019`,
  which names the attribute and the two ways out: add `[Operation]`, or remove the attribute.
- **Given** a handler without `[Operation]` that carries `[RequireResource]` or `[HandlerScope]`, **when** the
  application is built, **then** it builds.
- **Given** a handler with `[Operation]` whose response is not a `Result`, **when** the application is built, **then**
  the build fails with `ELRPC002`.

### An application upgrades from the changelog (P3)

A developer, or a coding agent, upgrades an application that uses the old names.

- **Given** an application that uses `[Handler]`, `HandlerTransports` or `[McpHandler]`, **when** it is built,
  **then** the build fails because the name does not exist, and no obsolete type stands in for it.
- **Given** the changelog entry of the release, **when** the developer follows it, **then** it names every removed
  and renamed attribute, type and diagnostic of the last release with what to write instead, and every change that does
  not fail the build, and it names nothing as removed that no release shipped.
- **Given** a host with a grant snapshot test, **when** it upgrades, **then** the test names the permissions each role
  lost, and they are those of handlers no caller could reach.
- **Given** a host that names such a permission through `ElarionPermissions`, **when** it is built, **then** the build
  fails, because the member is gone.

## Requirements

### Declaring an operation

- **FR-001**: A handler or a stream handler MUST be an operation exactly when it carries `[Operation]`.
- **FR-002**: `[Operation]` MUST take an optional name, and MUST infer an omitted name as `[Handler]` does before this
  change.
- **FR-003**: A handler that is no operation MUST need no attribute to be sent in process.
- **FR-004**: `[Operation]` on a handler whose response is not a `Result` MUST be the build error `ELRPC002`.

### Carrying an operation

- **FR-005**: `OperationTransports` MUST have the members `None`, `Rpc`, `Mcp`, `Connection`, `Agent` and `All`, with
  the values `HandlerTransports` has before this change and `None` as zero. `Transports` on `[Operation]` MUST default
  to `All`.
- **FR-006**: The operation wire, MCP, connections and agents MUST offer an operation only when its `Transports`
  include them, and MUST NOT offer a handler that is no operation.
- **FR-007**: `[HttpEndpoint]` on an operation MUST give it the route it gives a handler before this change.
- **FR-008**: An operation that answers `ElarionStreamedFile`, and a stream operation, MUST build without `Transports`
  and MUST NOT be offered by the operation wire, MCP, connections or agents. A `Transports` argument on one of them
  that names such a transport MUST be the build error `ELRPC005`.
- **FR-009**: gRPC, a connection adapter, a custom transport and an endpoint of the host MUST reach an operation by
  its type whatever its `Transports`.

### Permissions

- **FR-010**: An operation that declares nothing about its callers MUST require the operation permission, named like
  the operation.
- **FR-011**: A handler that is no operation MUST NOT have a permission: none in `ElarionPermissions`,
  `IPermissionCatalog`, the manifest, a module's schema export, the grants file, the exported schema or the generated
  TypeScript `Permissions`.
- **FR-012**: The name, the permission, the schema entry, the catalog entry and the generated client of a handler that
  carries `[Handler]` before this change MUST stay as they are. A handler that carries only `[HttpEndpoint]` before,
  and a stream handler, MUST keep their name and permission when they carry `[Operation]`.
- **FR-013**: A handler that is no operation MUST keep its name for telemetry, for the audit action and for its cache
  resources.

### Entering a handler

- **FR-014**: A handler that is no operation and is reached outside an application call MUST NOT run and MUST answer
  `forbidden`, with the configured forbidden message.
- **FR-015**: That refusal MUST write a warning in the category `Elarion.Authorization` that names the handler and both
  ways out, MUST set the denied outcome on the activity and MUST count in the denial counter.
- **FR-016**: A handler that is no operation and whose response is not a `Result` MUST throw an exception that names
  the handler when it is reached outside an application call.
- **FR-017**: A handler reached inside an application call MUST run, subject to FR-026 and FR-027.
- **FR-018**: An operation that admitted its caller, a stream operation included, MUST run as an application call.
- **FR-019**: The framework MUST run a handler for the application inside an application call wherever it does so: the
  job worker, a schedule, a node timer, a workflow, a durable object, an actor's relay, an actor's activation, and the
  delivery of a domain event and of an integration event, for a consumer of either form. It MUST run the after-commit
  work that code enqueued inside an application call inside one too, although the work runs after that call has ended;
  work enqueued outside one runs outside one (FR-041). The application's code that the framework runs by itself, with
  no handler of its own, runs inside one as FR-042 says.
- **FR-020**: An event consumer that is no operation and is reached outside an application call MUST be refused as
  FR-014 says.
- **FR-041**: Code an operation hands the framework to run after its handler returned MUST run as the code that created
  it ran: inside an application call when it was created inside one, outside one otherwise. This holds for after-commit
  work (FR-019), for the writer of `ElarionStreamedFile.FromWriter` and for the open of `ElarionStreamedFile.Deferred`,
  and for a copy of such a file.
- **FR-042**: The framework MUST run inside an application call the application's code that it runs by itself, whoever
  created or touched what runs it: the flush of a `WriteBehindBuffer`, the publish of a `KeyedConflater` and the write
  of a `StagedBatchFlusher`, the callbacks of an `IClientEventSubscriptionObserver` and of an
  `IClientConnectionObserver`, an `IClientSnapshotContributor`, an `ISeedData`, and the check and the run of an
  `ICodeMigration` and of an `IRequiredData`. A timer or a task the framework starts for such code MUST NOT take on the
  execution context of the code that created it. The loop of an actor's activation, which runs the turns of every later
  caller, MUST NOT take on the execution context of the code that reached the actor first either, and the drainer of a
  TCP connection's outbound writer, which frames the messages of the senders queued behind the one that started it,
  MUST NOT take on that sender's. Code that decides admission (an `IResourceAuthorizer`, an `IAuthorizationPolicy`, a
  global rule) and a decorator in a slot outside authorization run before a caller is admitted, outside an application
  call; this requirement does not change them.

### Who may call

- **FR-021**: When a caller reaches an operation, the pipeline MUST evaluate what the operation says about its callers
  (the operation permission, or the declared `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`,
  `[RequireClaim]`, `[RequirePolicy]` and `[RequireAuthenticated]`), the global rules and the permission ceiling, with
  the outcomes they have before this change.
- **FR-022**: When the application sends a handler in process, inside an application call, the pipeline MUST NOT
  evaluate what the handler says about its callers, a global rule or the permission ceiling.
- **FR-023**: An `[AllowAnonymous]` operation MUST admit every caller.
- **FR-046**: When the pipeline asks an `IAuthorizer` about a call the application makes in process, it MUST pass the
  handler's resource rules alone and mark them with `AuthorizationRequirements.InProcess`; the default authorizer MUST
  then run no global rule and no permission ceiling. Requirements without the mark are a caller's wherever they are
  evaluated.
- **FR-044**: An authorization decorator, of a handler or of a stream, that has nothing to decide for a caller (no
  operation permission, no declared requirement, no resource rule, and not anonymous) MUST answer `forbidden` without
  asking the authorizer and without running the handler or starting the stream. Inside an application call it MUST run
  the handler, as FR-022 says.

### A transport is a caller's entry

- **FR-024**: Every place that is a caller's entry MUST evaluate FR-021 for every call, also when it is started inside
  an application call: the dispatch of an operation by name (the operation wire, MCP, a connection and an agent's tool
  call), the operation gates (`OperationGates`), and the framework's calls by type: `OperationInvoker`,
  `StreamOperationInvoker` at the start and at every step, the gRPC invokers, `ConnectionOperationInvoker`, a generated
  route, `ElarionHttpResults.ToStreamResult`, the session endpoint (`MapElarionSession`), the Web Push endpoints and the
  CalDAV and CardDAV sources.
- **FR-043**: The host MUST refuse to start when the handler of a CalDAV or CardDAV source, or one of the handlers the
  Web Push endpoints dispatch to, is registered by the generated registration and is no operation; `MapElarionWebPush`
  MAY refuse it when it maps the endpoints instead. The message MUST name the handler, what serves it, and
  `[Operation(Transports = OperationTransports.None)]`. The check MUST NOT scan assemblies: it reads the handler type
  the generated `HandlerMetadata` names. A handler registered by hand is not checked.
- **FR-045**: `ApplicationCall` MUST be a public contract of `Elarion.Abstractions` (namespace
  `Elarion.Abstractions.Pipeline`), so code that references the contracts only can enter and leave an application call:
  `Begin()` MUST mark the code it wraps as an application call and `Leave()` MUST clear the mark for the code it wraps,
  each until its scope is disposed, which MUST restore the mark it found; `IsActive` MUST tell whether the code runs
  inside one. A mark an asynchronous call begins or clears MUST NOT reach the code that started that call.
- **FR-025**: An agent's tool call MUST be checked against the permissions of the turn's user while the operation that
  runs the agent is being served.

### Which record

- **FR-026**: `[RequireResource]` MUST be evaluated on every call of a handler that declares it, operation or not,
  outside and inside an application call, against the user of the scope, with the answer it gives before this change.
- **FR-027**: Inside an application call, `[RequireResource]` in a scope without an authenticated user MUST answer
  `unauthorized`. A host without a database meets it where an event's delivery sends such a handler, as the delivery
  has no user; a job, a schedule, a node timer, a workflow and a durable object meet it the same way.
- **FR-028**: A handler with `[RequireResource]` and without `[Operation]` MUST build.

### What the build refuses

- **FR-029**: The build MUST report the error `ELAUTH019` for a handler without `[Operation]` that carries, or
  inherits, `[HttpEndpoint]`, `[McpTool]`, `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`,
  `[RequireClaim]`, `[RequirePolicy]`, `[RequireAuthenticated]` or `[AllowAnonymous]`. Its message MUST name the
  attribute and both ways out.
- **FR-030**: The diagnostics `ELAUTH017` and `ELAUTH018` MUST NOT exist. They existed only on the durable-work pull
  request this change is stacked on, and no release shipped them.
- **FR-031**: The build MUST report `ELJOB005` for a job's handler with `[RequireResource]`, and MUST NOT report it for
  a job's handler that is an operation and declares who may call it.
- **FR-032**: A handler with `[Job]` and `[Operation]` MUST build. What it says about its callers MUST apply to the
  callers of the operation, and a run by the worker MUST evaluate none of it.
- **FR-040**: The build MUST report the error `ELAUTH020` for an operation or a stream operation that carries, or
  inherits, both `[AllowAnonymous]` and `[RequireResource]`, at the attribute the handler declares. Its message MUST
  name both attributes and both ways out: remove `[AllowAnonymous]`, or check the record in the handler.
- **FR-047**: `[McpTool]` on an operation that MCP cannot carry, one that answers `ElarionStreamedFile` or a stream
  operation, MUST be the warning `ELMCP003`, as on an operation whose `Transports` exclude MCP.

### Names

- **FR-033**: `[HandlerScope(ServiceScope)]` MUST set the lifetime of any handler, operation or not, under the checks
  `ELSG011` to `ELSG013`. `[Operation]` MUST NOT have a `Scope`.
- **FR-034**: `[McpTool]` MUST name the tool an operation becomes on MCP, as `[McpHandler]` does before this change.
- **FR-035**: `HandlerAttribute`, `HandlerTransports`, `McpHandlerAttribute` and `ApplicationOnlyAttribute` MUST NOT
  exist, and no type marked obsolete MUST stand in for them. `ApplicationOnlyAttribute`, like FR-030's diagnostics,
  never shipped in a release.
- **FR-036**: The twelve public types a transport uses MUST be named for the operation: `OperationDispatcher` (was
  `HandlerDispatcher`), `OperationRoute` (`HandlerRoute`), `OperationClientMetadata`
  (`HandlerClientMetadata`), `IOperationGate` (`IHandlerGate`), `OperationGates` (`HandlerGates`), `OperationInvoker`
  (`HandlerInvoker`), `StreamOperationInvoker` (`StreamHandlerInvoker`), `StreamOperationInvocation<TItem>`
  (`StreamHandlerInvocation<TItem>`), `ConnectionOperationInvoker` (`ConnectionHandlerInvoker`),
  `ConnectionOperationInvokerOptions` (`ConnectionHandlerInvokerOptions`), `GrpcOperationInvoker` (`GrpcHandlerInvoker`)
  and `GrpcStreamOperationInvoker` (`GrpcStreamHandlerInvoker`).
- **FR-037**: Nothing on a wire MUST change for an operation that exists before this change: its name, its URL, its
  entry in the exported schema, its MCP tool name and its generated client function.

### Tests and upgrade

- **FR-038**: The test scope of `Elarion.Testing.Sql` MUST offer a way to send a request as the application, so a
  test of a handler that is no operation opens no application call itself.
- **FR-039**: The changelog entry of the release MUST name every attribute, type and diagnostic of the last release
  that it removes or renames, with what to write instead, and every change of behaviour that does not fail the build.
  It MUST NOT name as removed what no release shipped (`[ApplicationOnly]`, `ELAUTH017`, `ELAUTH018`).

## Success criteria

- **SC-001**: Every way a caller can reach an application is found by looking for one declaration, and the
  permissions an operator can grant are exactly those.
- **SC-002**: A developer who adds a step, a job or an event consumer changes nothing else: no grant, no attribute, no
  entry in a list of permissions.
- **SC-003**: No handler runs for a caller who did not enter through an operation.
- **SC-004**: A job, a workflow, an event consumer and a timer can use every handler that has no resource rule, whatever
  it says about its callers.
- **SC-005**: An application is upgraded from the changelog alone: every removed name fails the build, and what cannot
  fail the build is refused with a message that names the fix or is named first in the changelog.
- **SC-006**: A reader can tell from a name whether a caller can reach what it names.

## Out of scope

- Work that runs on behalf of a user, which would let a job send a handler with a resource rule.
- A default for `Transports` on a module or an assembly.
- The shape of `[HttpEndpoint]` itself: its verb, its template and its binding.
- What a requirement means for a caller who enters: every outcome, message and status stays.
- The requirements of a client event topic, which guard a subscription and not a handler.
- A code fix for the rename.
- How the application call is carried. It stays a fact of the execution context.
- New names for `IHandler`, `IStreamHandler`, `IHandlerSender` and the handler pipeline: they are about the code and
  stay.

## Decisions

- [ADR-0245](../docs/decisions/0245-a-handler-is-code-an-operation-is-the-way-in.md): the decision and its rejected
  alternatives.
- [ADR-0218](../docs/decisions/0218-the-handler-attribute-becomes-operation.md), superseded: the rename, which
  ADR-0245 takes over and extends.
- [ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md): the operation
  permission, which only an operation has from now on, and the application call.
- [ADR-0243](../docs/decisions/0243-a-job-handler-is-application-only.md): `[ApplicationOnly]`, which this change
  removes.
- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a job's handler, which may be an
  operation again.
- [ADR-0219](../docs/decisions/0219-the-first-party-client-covers-http-only-endpoints.md): a handler with a route
  only, which becomes an operation carried by its route.
- [ADR-0234](../docs/decisions/0234-mcp-serves-the-operations-the-host-chooses.md): the tool selection, which keeps
  choosing among the operations whose transports allow it.
- An event consumer may be an operation (FR-020, revisable). `[Operation]` on a handler-form consumer builds: the
  delivery runs it inside an application call, as every consumer, and a caller who reaches it by its type is checked
  against what the operation says about its callers, with its operation permission by default. A consumer is no
  operation unless it says so, so a new consumer still needs no grant (SC-002). Rejected: a build error for the pair
  (an application with a handler it both subscribes and lets a caller send would need two classes for one piece of
  code), and treating the attribute as ignored on a consumer (the operation permission would appear in the catalog and
  then never be checked).
- `[AllowAnonymous]` beside `[RequireResource]` is a build error (FR-040, revisable). FR-023 and FR-026 disagree on the
  pair: an anonymous operation gets no authorization check, so its resource rule was never evaluated, and nothing reported
  it. A resource rule is checked against the user of the scope and answers `unauthorized` without one, so evaluating it
  would silently turn "everyone" into "signed-in owners". Rejected: evaluating the rule on an anonymous operation
  (that silent narrowing), and keeping the rule unevaluated (FR-026 would not hold).
