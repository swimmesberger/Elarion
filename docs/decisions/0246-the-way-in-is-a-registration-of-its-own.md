---
type: Architecture Decision Record
title: "ADR-0246: The way in is a registration of its own"
description: "An operation is registered twice, as the handler the application runs and as the way in that checks who may call; a transport resolves the way in and the application resolves the handler, so nothing ambient says who is calling, and ApplicationCall, its guard and every place that begins or leaves it are removed."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T21:40:00Z }
status: stable
---
# ADR-0246: The way in is a registration of its own

- Status: Accepted (2026-12-21)
- Date: 2026-12-20
- Related: [ADR-0245](0245-a-handler-is-code-an-operation-is-the-way-in.md) (what an operation is, and who is checked),
  [ADR-0247](0247-ambient-state-needs-a-reason-no-object-can-meet.md) (the rule this decision is the first use of),
  [ADR-0146](0146-pipeline-stages-and-slots.md) (the order of the handler pipeline),
  [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) (what the contracts package may hold),
  [spec 0088](../../specs/0088-who-calls-is-decided-by-what-code-resolves.md) (what it must do)
- Amends: [ADR-0245](0245-a-handler-is-code-an-operation-is-the-way-in.md), points 6, 7 and 13: how the framework
  knows whether a caller or the application is calling. Who is checked, and for what, stays as ADR-0245 decided, with
  the one exception point 6 below names.

## Context

ADR-0245 decided that who may call is checked where a caller enters, and that the application's own calls are not
asked. It carried the difference in an ambient mark: `ApplicationCall`, an `AsyncLocal<bool>`. A transport leaves the
mark, an operation that admitted its caller sets it, the framework sets it around code it runs for the application,
and a handler without `[Operation]` is refused while it is not set.

Building it showed what the mark costs.

- **Every place must remember.** At the head of the stack the packages leave the mark in 9 files and begin it in 25.
  A transport leaves it: the dispatch by name, the invokers, the gates, the generated routes, the session endpoint,
  the web push endpoints, the CalDAV and CardDAV sources. The framework begins it around the application's code it
  runs: a job's run, a node timer, a workflow, a durable object's alarm, an event's delivery, an actor's activation
  and its event relay, after-commit work.
- **Each forgotten place was found by review, not by the build.** After-commit work ran outside the mark and was
  refused. So were seeds, the flush of a write-behind buffer, client-event and connection observers, session
  contributors and the writer of a streamed file. Each got its own fix and its own rule about whose standing the code
  keeps, and a hosted service the application writes still begins the mark by hand.
- **The mark does not follow the code it describes.** A stream sets it again at every step, because a value set in an
  iterator does not survive a `yield`. A timer or a task inherits it from whichever code created it, so the same flush
  was refused when its buffer was created at start-up and ran unchecked for other callers' items when the buffer was
  created inside an operation.
- **It fails open.** Set where it should not be, the mark lets a caller in unchecked. Review found no such path, but
  what keeps it so is spread over those places, and over how the runtime restores the execution context of an async
  method, which needed a test of its own under runtime async (ADR-0092).
- **It put a runtime type into the contracts package.** A transport that references only `Elarion.Abstractions` must
  be able to leave the mark, so `ApplicationCall` became a public static type there (ADR-0245, point 13).

All of this follows from one fact: a transport and the application resolve the same service,
`IHandler<TRequest, TResponse>`, and the mark exists to tell afterwards which of the two it was. If they resolve
different services, there is nothing to tell.

## Decision

1. **An operation is registered twice.** As `IHandler<TRequest, TResponse>` it is the handler pipeline the application
   runs. As `IOperation<TRequest, TResponse>` it is the **way in**: the same stages in the same order (ADR-0146), with
   the check of who may call in the place authorization has today. A handler without `[Operation]` is registered as a
   handler only. A stream handler has the same pair, `IStreamHandler<TRequest, TItem>` and
   `IStreamOperation<TRequest, TItem>`. The three new types, with `IOperationSender` below, are interfaces in
   `Elarion.Abstractions`.

2. **What code resolves says who is calling.** A transport resolves the way in: the dispatch by name on the operation
   wire, MCP, a connection and for an agent, gRPC, the generated routes, `ElarionHttpResults`, `OperationInvoker`,
   `StreamOperationInvoker`, `ConnectionOperationInvoker`, the web push endpoints and the CalDAV and CardDAV sources.
   The application resolves the handler: `IHandlerSender`, a job's run, a schedule, a node timer, a workflow, a durable
   object, an event's delivery, an actor. `IOperationSender` has the shape of `IHandlerSender` and sends through the
   way in, for code that holds a request and a scope and serves a caller.

3. **Who may call is checked in the way in, and nowhere else.** The operation permission, what the operation declares
   about its callers, the global rules and the permission ceiling are a stage of the way in. The handler's pipeline
   does not have that stage. `[RequireResource]` is in both, as ADR-0245, point 5, decided; the handler's pipeline
   evaluates it with `AuthorizationRequirements.InProcess` set.

4. **A handler that is no operation has no way in.** There is nothing to refuse at run time, because there is nothing
   to resolve. What is known when the host starts is checked then: a route by name, a CalDAV or CardDAV source and a
   web push handler whose handler is no operation stop the host, with a message that names the handler and what to
   write (`[Operation(Transports = OperationTransports.None)]`). `IOperationSender` throws for a request that has no
   operation, and names both remedies.

5. **Nothing begins or leaves an application call.** `ApplicationCall` is removed, with `Begin()`, `Leave()` and
   `IsActive`. So are the guard on a handler that is no operation, the stage that opened an application call for an
   admitted caller, the marking of every step of a stream, and the standing that after-commit work kept. "Application
   call" stays the term for a call made through the handler registration.

6. **Code that sends by itself chooses, and the choice is a type at the call site.** A hosted service, a seed, a
   timer, a buffer's flush, an observer, after-commit work and the writer of a streamed file send through
   `IHandlerSender` and are the application; they have nothing to begin. A route written by hand, and the delegate of
   a delegate route, send through `IOperationSender` when the caller is to be checked. This is the one behaviour that
   changes against ADR-0245 as built, where a send outside any application call counted as a caller's. The build
   warning `ELAUTH021` reports a route handler, a controller, a middleware or a delegate route that takes
   `IHandlerSender` or a handler: it runs the handler as the application, and nobody checks the caller.

7. **A gate is always asked for a caller.** `OperationGates` evaluates as it does today; it has no mark to leave.

8. **A test keeps both ways.** The test scope's `SendAsync` goes through the way in as the test's user, and
   `SendAsApplicationAsync` through the handler (spec 0086, FR-038).

## Consequences

- A new place where the framework runs application code needs nothing, and cannot be forgotten. The fixes for
  after-commit work, seeds, buffers, observers, session contributors and streamed files become the default behaviour,
  and their tests stay as the proof.
- A transport cannot reach a handler that is no operation, whatever code started it: the registration does not exist.
  A handler registered by hand has no way in either, which closes a gap ADR-0245 left open.
- A new transport that resolves `IHandler<,>` by mistake is unchecked. The mistake is a type in the transport's code,
  found by one search, and a test over the host and protocol packages keeps them from resolving a handler.
- A route written by hand that sends through `IHandlerSender` is no longer checked. Before ADR-0245 it was checked as
  the user, and under ADR-0245 as a caller. `ELAUTH021` reports it, and the changelog says what to write.
- A decorator in the Outer slot that sends a handler by itself does so as the application, for a refused caller too.
  As built, work it queued kept the caller's standing.
- An operation has two registrations, and a scope that resolves both builds two pipelines. The stages hold no state
  per handler, so a singleton handler is one instance under both.
- The mark's reads and writes leave every call. The handler pipeline benchmark is run before and after.
- `Elarion.Abstractions` loses a runtime type and gains three interfaces, which is what ADR-0034 asks of it.

## Rejected alternatives

- **Keep the mark** (ADR-0245 as built). The costs are the context of this record.
- **State on the scope**: a scoped service that says whether the scope serves a caller. It changes during the scope's
  life, from caller to admitted. A connection may keep one scope for all its messages, so a value left set would stay
  set for every later message. A singleton's pipeline has no scope to read. It moves the mark; it does not remove it.
- **A context parameter on `HandleAsync`.** Every handler and every decorator of every application would change its
  signature for a fact that one stage reads.
- **The check in front of the pipeline**, as a wrapper around `IHandler<,>`. It would run before tracing, the audit
  outcome observer and the Outer slot, so a refused call would not be traced, audited or seen by the application's
  outer decorators (ADR-0146). The way in is therefore the pipeline built a second time, with the stage in its place.
- **A keyed registration of `IHandler<,>`.** The mechanics are the same, but the type no longer says what a transport
  must resolve, and an event consumer's handler is already keyed by its consumer.
- **An error instead of a warning for `ELAUTH021`.** A route that checks its caller itself, such as a webhook that
  verifies a signature, sends as the application on purpose.
