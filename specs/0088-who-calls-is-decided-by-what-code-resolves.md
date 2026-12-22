---
type: Specification
title: "Spec 0088: who calls is decided by what code resolves"
description: "An operation is resolved as IOperation by a transport and as IHandler by the application, so nothing has to mark a call as the application's: ApplicationCall and its guard are removed, a handler without [Operation] has no way in at all, code that sends by itself chooses between IOperationSender and IHandlerSender, and four other values leave the execution flow."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T21:40:00Z }
status: stable
---
# Spec 0088: who calls is decided by what code resolves

## Intent

The baseline is [spec 0086](0086-an-operation-is-the-way-in.md) and the published
[Authorization](../docs/concepts/authorization.mdx) and
[Custom transports](../docs/capabilities/transports/custom-transports.mdx) pages. There, whether a caller or the
application is calling is a mark on the execution flow, `ApplicationCall`: a transport leaves it, an operation that
admitted its caller sets it, the framework sets it around the application's code it runs, and code the framework does
not start begins it by hand. A place that forgets to set it refuses the application's own call; a place that forgets
to leave it would let a caller in unchecked.

After this change an operation can be resolved in two ways, and the way says who is calling. A transport resolves the
way in, `IOperation`, which checks who may call. The application resolves the handler, `IHandler`, which does not. A
handler without `[Operation]` has no way in, so no caller can reach it and nothing has to refuse it. A developer who
writes a seed, a hosted service or after-commit work sends a handler and it runs, with nothing to begin. A developer
who writes a route by hand says, by the sender the route takes, whether the caller is checked.

Who is checked, and for what, stays as spec 0086 says, with one exception: a send that code makes by itself, outside
any operation, through `IHandlerSender` is the application's and is no longer treated as a caller's.

The same change takes four other values off the execution flow, as
[ADR-0247](../docs/decisions/0247-ambient-state-needs-a-reason-no-object-can-meet.md) decides, and keeps a new one
from appearing unseen.

## User scenarios

### A caller is checked, whatever code started the transport (P1)

A developer exposes an operation with a permission, and other code of the application dispatches to it by name.

- **Given** an operation with a permission, **when** a caller without it reaches the operation on the operation wire,
  a route, MCP, a connection, gRPC or as an agent's tool, **then** the call is refused as forbidden.
- **Given** the handler of an admitted operation, a job or an actor, **when** it dispatches to another operation
  through a transport, by name or through `OperationInvoker`, **then** the scope's user is checked against that
  operation.
- **Given** a refused call, **when** the application has tracing, an audit outcome observer and a decorator in the
  Outer slot, **then** all three see the refused call, as before this change.

### The application sends a handler and it runs (P1)

A developer writes a handler without `[Operation]` and sends it from the application's own code.

- **Given** a handler without `[Operation]`, **when** an admitted operation's handler, a job, a schedule, a node
  timer, a workflow, a durable object, an event consumer or an actor sends it through `IHandlerSender`, **then** it
  runs.
- **Given** the same handler, **when** a seed, a hosted service, a buffer's flush, a client-event or connection
  observer, a session contributor, after-commit work or the writer of a streamed file sends it, **then** it runs, and
  the code that sends it calls nothing first.
- **Given** an operation with a permission, **when** any of these sends it through `IHandlerSender`, **then** who may
  call is not asked, and a `[RequireResource]` on it is, against the scope's user.

### No caller reaches a handler that is no operation (P1)

A developer forgets `[Operation]` on a handler that a transport is to carry.

- **Given** a route by name mapped to a handler without `[Operation]`, **when** the host starts, **then** it stops
  with a message that names the handler and says what to write.
- **Given** a CalDAV or CardDAV source, or a web push handler, whose handler has no `[Operation]`, **when** the host
  starts, **then** it stops with the same kind of message.
- **Given** a request whose handler has no `[Operation]`, **when** code sends it through `IOperationSender`, **then**
  the send throws and the message names the request, `[Operation]` and `IHandlerSender`.

### A route written by hand says whether its caller is checked (P1)

A developer maps a route by hand, outside the generated routes.

- **Given** a route that sends through `IOperationSender`, **when** a caller without the operation's permission calls
  it, **then** the call is refused as forbidden.
- **Given** a route handler, a controller, a middleware or the delegate of a delegate route that takes
  `IHandlerSender` or a handler, **when** the application is built, **then** the build warns with `ELAUTH021`.
- **Given** a webhook route that verifies its caller itself and suppresses the warning, **when** it sends a handler
  without `[Operation]` through `IHandlerSender`, **then** the handler runs.

### A custom transport resolves the way in (P2)

A developer writes a transport of their own against `Elarion.Abstractions`.

- **Given** a transport that resolves `IOperation` for a request, **when** a caller reaches it, **then** the caller
  is checked, and the transport calls nothing to say that a caller is calling.
- **Given** a stream operation resolved as `IStreamOperation`, **when** a caller is admitted, **then** every step of
  the stream may send a handler without `[Operation]`.

### Values that left the execution flow behave as before (P2)

A developer uses after-commit work, domain events, a durable object and the loop across tenants.

- **Given** a handler that enqueues after-commit work and sends a second handler that fails, **when** the outer
  handler succeeds, **then** the failed handler's work does not run and the rest runs after the commit.
- **Given** a durable object whose method calls the same object again in the scope of the call, **when** it runs,
  **then** the inner call is refused at once with the message that names both objects.
- **Given** a durable object whose method reaches the same object again through a scope of its own, **when** it runs,
  **then** the inner call answers `concurrency.locked` no later than the lock timeout, as a call to a busy object
  does.
- **Given** work that a durable object's method started and does not wait for, **when** it calls the same object
  through a scope of its own, **then** the call waits for the object and runs as any other caller's call does.
- **Given** a schedule's job that runs in a tenant's store, **when** its handler starts the loop across tenants,
  **then** the loop refuses, as spec 0069, FR-023, says.

### A new value on the execution flow is seen (P3)

A contributor adds an `AsyncLocal` to a package.

- **Given** an `AsyncLocal`, a `ThreadLocal` or a `[ThreadStatic]` field under `src/` that is not one of the two
  ADR-0247 keeps, **when** `make check` runs, **then** it fails and names the file and ADR-0247.

### An application upgrades from the changelog (P3)

- **Given** an application that calls `ApplicationCall.Begin()` in a hosted service, **when** its developer reads the
  changelog entry, **then** it says to delete the call.
- **Given** an application with a route written by hand that sends through `IHandlerSender`, **when** its developer
  reads the entry, **then** it says that the route is no longer checked, and what to write.

## Requirements

### Two registrations

- **FR-001**: An operation MUST be resolvable as `IOperation<TRequest, TResponse>` and as
  `IHandler<TRequest, TResponse>`, and a stream operation as `IStreamOperation<TRequest, TItem>` and as
  `IStreamHandler<TRequest, TItem>`.
- **FR-002**: A handler that is no operation MUST NOT be resolvable as `IOperation<TRequest, TResponse>`, and a
  stream handler that is no operation MUST NOT be resolvable as `IStreamOperation<TRequest, TItem>`.
- **FR-003**: `IOperation`, `IStreamOperation` and `IOperationSender` MUST be interfaces of `Elarion.Abstractions`.
- **FR-004**: A call through `IOperation` MUST run every stage a call through `IHandler` runs, in the same order.
- **FR-005**: A call that `IOperation` refuses MUST be seen by tracing, by the audit outcome observer and by the
  decorators of the Outer slot.

### Who may call

- **FR-006**: A call through `IOperation` or `IStreamOperation` MUST evaluate the operation permission, what the
  operation declares about its callers, the global rules and the permission ceiling, as spec 0086, FR-021, says.
- **FR-007**: A call through `IHandler`, `IStreamHandler` or `IHandlerSender` MUST NOT evaluate any of them, wherever
  the call is made.
- **FR-008**: `[RequireResource]` MUST be evaluated on a call through either registration, as spec 0086, FR-026 and
  FR-027, say, and through `IHandler` with `AuthorizationRequirements.InProcess` set.
- **FR-009**: An `[AllowAnonymous]` operation MUST admit every caller through `IOperation`, and so MUST the way in of
  the session endpoint, which answers each caller its own snapshot, an anonymous caller included.

### What a transport resolves

- **FR-010**: The dispatch of an operation by name on the operation wire, MCP, a connection and for an agent, gRPC,
  the generated routes, `ElarionHttpResults`, `OperationInvoker`, `StreamOperationInvoker`,
  `ConnectionOperationInvoker`, the web push endpoints and the CalDAV and CardDAV sources MUST call the operation
  through its way in.
- **FR-011**: `IOperationSender.SendAsync` MUST call an operation through its way in, in the scope it is resolved
  from, with the signatures `IHandlerSender` has.
- **FR-012**: `IOperationSender.SendAsync` MUST throw an `InvalidOperationException` for a request whose handler is no
  operation; the message MUST name the request type, `[Operation]` and `IHandlerSender`.
- **FR-013**: A host MUST refuse to start when a route by name, a CalDAV or CardDAV source or a web push handler is
  mapped to a handler that is no operation; the message MUST name the handler and
  `[Operation(Transports = OperationTransports.None)]`.
- **FR-014**: `OperationGates` MUST evaluate a gate for a caller, whatever code asks.

### What the application sends

- **FR-015**: A handler that is no operation MUST run when it is sent through `IHandlerSender` or resolved as
  `IHandler`, wherever the send is made.
- **FR-016**: A job's run, a schedule, a node timer, a workflow, a durable object, an event's delivery, an actor's
  activation, turn and event relay, after-commit work, a seed, a hosted service, the flush of a write-behind buffer,
  a conflater or a staged batch, a client-event observer, a connection observer, a session contributor and the writer
  of a streamed file MUST be able to send a handler that is no operation without calling anything first.
- **FR-017**: A handler that is an operation and a job MUST be checked when a caller reaches it and MUST NOT be when
  its job runs.

### Removed

- **FR-018**: `ApplicationCall` MUST NOT exist.
- **FR-019**: `ApplicationCallGuardDecorator`, `ApplicationCallThrowingGuardDecorator`,
  `StreamApplicationCallGuardDecorator`, `ApplicationCallDecorator` and `StreamApplicationCallDecorator` MUST NOT
  exist.
- **FR-020**: Nothing on a wire MUST change: an operation's name, its URL, its schema entry and its permission stay.

### What the build reports

- **FR-021**: The build MUST report the warning `ELAUTH021` for a route handler delegate, a controller, a middleware
  and the delegate of a delegate route that takes `IHandlerSender`, `IHandler<TRequest, TResponse>` or
  `IStreamHandler<TRequest, TItem>` as a parameter or resolves one from the request's services.
- **FR-022**: `ELAUTH021` MUST NOT be reported for a handler, a job, an event consumer, an actor, a hosted service or
  a seed.
- **FR-035**: The build MUST refuse `[Operation]` on an event consumer with an error (`ELAUTH022`) at the attribute,
  whose message says to remove it and to write an operation of its own, with a request of its own, that the consumer
  sends through `IHandlerSender`.

### Tests

- **FR-023**: The test scope of `Elarion.Testing.Sql` MUST send through the way in with `SendAsync` and through the
  handler with `SendAsApplicationAsync`.

### Values that leave the execution flow

- **FR-024**: After-commit work MUST behave as its published page says for a scope that serves one flow: work runs
  after the outermost handler of the scope succeeded, the work of a nested handler that failed is discarded, and a
  handler that the work sends is the outermost of its own run.
- **FR-025**: A publish of a domain event nested more than 32 deep in one scope MUST throw, as before this change.
- **FR-026**: A durable object's call to the same object in the scope of the call MUST be refused at once, with the
  message it has before this change.
- **FR-027**: A durable object's call to the same object through another scope MUST answer `concurrency.locked` no
  later than the lock timeout, as a call to a busy object does.
- **FR-028**: `ITenantLoop` MUST be a scoped service, and MUST refuse inside a schedule's job that runs in a tenant's
  store, as spec 0069, FR-023, says.
- **FR-029**: The published pages MUST say that a scope serves one flow at a time, and that code which sends two
  handlers at once gives each its own scope.
- **FR-033**: A call to a durable object from work that a method of that object started and does not wait for, made
  through a scope of its own, MUST be served as any other caller's call is: it waits for the object at most the lock
  timeout, and it is not refused because that method was running when the work started.
- **FR-034**: The published page of durable objects MUST say that a call which comes back to a running object through
  another scope answers `concurrency.locked` after the lock timeout, as one that comes back through an actor does.

### The repository

- **FR-030**: `make check` MUST fail on an `AsyncLocal`, a `ThreadLocal` or a `[ThreadStatic]` field in a file under
  `src/` that is not on the list of the two ADR-0247 keeps, and the failure MUST name the file and ADR-0247.
- **FR-031**: `make check` MUST fail when one of the two is not preceded by a comment that starts with
  `// Ambient state (ADR-0247):`.

### Upgrade

- **FR-032**: The changelog entry MUST name every removed type and what to write instead, and MUST name the three
  behaviours that change without failing the build: a send through `IHandlerSender` outside an operation is the
  application's, `ITenantLoop` is scoped, and a durable object that reaches itself through another scope is answered
  `concurrency.locked` after the lock timeout.

## Success criteria

- **SC-001**: No place in the framework says that a caller or the application is calling: a transport and the
  application's code differ only in what they resolve.
- **SC-002**: A developer who adds code that the framework runs for the application, or a new kind of such code in
  the framework, does nothing to make a handler without `[Operation]` reachable from it.
- **SC-003**: No caller reaches a handler that is no operation, and the reason is that no such way exists, not that a
  check refused.
- **SC-004**: Two values remain on the execution flow in the packages, each with its reason beside it.
- **SC-005**: A call of an operation and a send of a handler are not slower than before the change.

## Out of scope

- Who is checked and for what: spec 0086 holds, apart from the send that code makes by itself.
- Module code: [spec 0089](0089-module-roles-without-a-role-switch.md) removed it with the role switch, so seven
  values were on the execution flow when this spec was started, and five of them go.
- Two flows in one scope: they are not supported, and nothing is added to detect them.
- A handler registered by hand: it has no way in and gets none. The framework's session handler is the one exception:
  it gets the way in of FR-009.
- The in-memory event pump and the connection registry, whose two values stay.

## Decisions

- [ADR-0246](../docs/decisions/0246-the-way-in-is-a-registration-of-its-own.md): the two registrations, and why not a
  mark, a scoped state or a parameter.
- [ADR-0247](../docs/decisions/0247-ambient-state-needs-a-reason-no-object-can-meet.md): the rule for a value on the
  execution flow, the five that go and the two that stay.
- [ADR-0245](../docs/decisions/0245-a-handler-is-code-an-operation-is-the-way-in.md): what an operation is and who
  is checked; its points 6, 7 and 13 are amended.
- An event consumer is no operation (FR-035). No transport can reach one: a consumer is registered keyed by its own
  identity, because many consumers share one event type, so no way in is registered for it, a route by name to it
  reaches nothing and the start check (FR-013) refuses the host. `[Operation]` on a consumer, which spec 0086 allowed,
  therefore promised a caller a way that does not exist; the build refuses it. Rejected: a way in per consumer, which
  collides on the event type; a way in for the only consumer that is an operation, which changes meaning when a second
  consumer of the event appears. Revisable: an application that wants callers to run a consumer's work writes an
  operation with a request of its own, which the consumer sends.
