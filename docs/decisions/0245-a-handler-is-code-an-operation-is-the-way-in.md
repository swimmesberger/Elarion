---
type: Architecture Decision Record
title: "ADR-0245: A handler is code; an operation is the way in"
description: "[Operation], the new name of [Handler], is the one declaration that lets a caller reach a handler, on a route and on a stream too; only an operation has a permission, who may call is checked where a caller enters, [RequireResource] holds on every call, a transport is always a caller's entry, and [Handler], [ApplicationOnly] and the names around them are removed without stubs."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T18:00:00Z }
status: stable
---
# ADR-0245: A handler is code; an operation is the way in

- Status: Accepted (2026-12-20; amended by [ADR-0246](0246-the-way-in-is-a-registration-of-its-own.md): points 6, 7
  and 13, how the framework knows whether a caller or the application is calling)
- Date: 2026-12-20
- Related: [ADR-0009](0009-authorization-building-blocks.md) (the authorization building blocks),
  [ADR-0161](0161-the-operation-wire.md) (the operation wire),
  [ADR-0234](0234-mcp-serves-the-operations-the-host-chooses.md) (the tool selection),
  [ADR-0237](0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md) (the permission ceiling),
  [spec 0086](../../specs/0086-an-operation-is-the-way-in.md) (what it must do),
  [Review of the durable-work pull request](../durable-work-review-2026-12.md) (where the question came from)
- Amends: [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md), section 2 (which handler takes the
  operation permission) and section 5 (what an in-process call checks);
  [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md), point 1 (a requirement on a job's handler);
  [ADR-0219](0219-the-first-party-client-covers-http-only-endpoints.md) (a handler with a route and no operation
  becomes an operation carried by its route);
  [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) (the application call is a contract of
  `Elarion.Abstractions`, since the dispatcher and the packages that reference the contracts only must enter and leave
  it, point 13)
- Supersedes: [ADR-0243](0243-a-job-handler-is-application-only.md) (`[ApplicationOnly]`) and
  [ADR-0218](0218-the-handler-attribute-becomes-operation.md) (the rename, which was proposed and never accepted)

This record was written as if nothing existed: it asks what the declaration, the check and the names should be, and
then says what that removes. It uses the new names throughout.

## Context

The framework has two words and does not hold them apart. A **handler** is a class that answers a request. An
**operation** is something a caller may do. Today:

- **The attribute that creates an operation is called `[Handler]`**, and it also carries the handler's lifetime
  (ADR-0218 has the full case).
- **A caller can reach a handler in four ways, and one of them is declared nowhere.** `[Handler]` offers it on the
  transports that route by name: the operation wire, MCP, connections and agents. `[HttpEndpoint]` alone offers it
  under a route, as an "HTTP-only endpoint" that is "by definition no operation" (ADR-0218) and still has an
  operation's name and permission (ADR-0219). A stream handler is offered by the host that maps it, with no attribute.
  And gRPC, a connection adapter, a custom transport and an endpoint of the host reach any handler by its type.
- **So the permission had to belong to the handler.** Because any handler can be reached, ADR-0141 gave every handler
  the permission named like its operation, whether it is one or not. Of the 25 handlers of the Billing sample's
  application, 11 are reached by no caller: seven jobs, three event consumers and one step that a job sends.

Three later decisions repair what follows from that:

- **`[ApplicationOnly]` (ADR-0243).** Eight of those handlers appeared in the grants file, the permission catalog and
  the TypeScript `Permissions`. The fix is a marker on the case that is both the common and the safe one. A handler
  whose author forgets it gets the permission back, and nothing reports it.
- **`ELJOB005` (ADR-0221).** A requirement on a job's handler is a build error, because a call the application makes is
  still checked against the requirements the called handler declares, though not against its operation permission
  (ADR-0141, section 5). The same rule reaches further: a workflow step, an event consumer and a node timer can send an
  operation that relies on its operation permission, and are refused by one that names the same permission with
  `[RequirePermission]`.
- **The consumer's own application call.** An event consumer begins the application call in its own pipeline, so a
  caller that reaches a consumer by its type runs it as the application, unchecked. ADR-0243 closed that for jobs only.

ADR-0218 proposes the right name and stops at the name. Its sentence "a handler with neither is called in process
only" is not something the pipeline enforces.

## Decision

**A handler is code the application runs. An operation is what a caller may do. `[Operation]` on a handler declares
one, and nothing else lets a caller in.**

```csharp
[Operation("invoices.export")]                        // callers with "invoices.export" may do this
public sealed class StartInvoiceExport(IJobs jobs) : IHandler<…> { … }

[Operation, HttpEndpoint("readings/export")]          // an operation that answers a file: carried by its route
public sealed class ExportReadingsSpreadsheet(ISqlSession db) : IHandler<…> { … }

[Operation]                                           // a stream operation: the host maps it
public sealed class ExportReadingHistory(ISqlSession db) : IStreamHandler<…> { … }

[Job("invoicing.exportInvoices")]                     // a handler the worker runs: no caller, no permission
public sealed class ExportInvoices(IHandlerSender sender) : IHandler<…> { … }

public sealed class WriteExportPage(ISqlSession db) : IHandler<…> { … }   // a handler the job sends: nothing to add
```

### The declaration

1. **`[Operation]` is the one declaration.** On a handler or a stream handler it makes an operation: a name, inferred
   when omitted, and with the name its permission, its catalog entry, its audit action, its schema entry and its client
   function. A handler without it is no operation. No caller reaches it, it has none of these, and it needs no
   attribute to say so.

2. **How an operation is carried is said on the operation.**
   - `Transports` says which transports that route by name may carry it: `OperationTransports.Rpc`, `Mcp`,
     `Connection`, `Agent`, `All` (the default) and, new, `None`. A host's tool selection still chooses among them
     (ADR-0234).
   - `[HttpEndpoint]` gives it a route.
   - gRPC, a connection adapter, a custom transport and an endpoint of the host carry any operation, by its type.
   - **A transport carries what it can.** An operation that answers a file, and a stream operation, are not carried
     by the transports that route by name, and need no `Transports` to say so. Naming such a transport on them stays
     an error (`ELRPC005`).

3. **A statement about callers needs an operation.** `[HttpEndpoint]`, `[McpTool]`, `[AllowAnonymous]` and the
   requirements of point 4 on a handler without `[Operation]` are a build error (`ELAUTH019`). A route without an
   operation would be a way in with no permission.

### The checks

4. **Who may call is the operation's, and is checked where a caller enters.** An operation requires the permission
   named like it, unless it declares who may call: `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`,
   `[RequireClaim]`, `[RequirePolicy]`, `[RequireAuthenticated]`, or `[AllowAnonymous]`. The global rules and the
   permission ceiling belong to the same check. It runs when a caller reaches the operation, and never when the
   application sends the handler in process.

5. **Which record is the handler's, and holds on every call.** `[RequireResource]` is the list query's filter asked
   about one record, and that filter is in the handler's code, where every call passes it. It stays in the pipeline of
   any handler that declares it, operation or not, and is evaluated against the user of the scope on every call. A
   scope without a user is refused, as the filter would match nothing. So `[AllowAnonymous]` beside `[RequireResource]`
   is a build error (`ELAUTH020`, spec FR-040): an operation that admits everyone gets no authorization check, so the
   rule would never be evaluated, and evaluating it would turn "everyone" into "signed-in owners".

6. **A handler runs only inside an application call, and an operation opens one for the caller it admits.** A handler
   that is no operation and is reached outside one is refused with the answer a missing permission gives
   (`forbidden`), a warning that names the handler and the two ways out, the denied outcome on the activity and the
   denial counter. A handler whose response is not a `Result` cannot carry that answer and throws. Whoever runs a
   handler for the application begins the application call: the job worker, a schedule, a node timer, a workflow, a
   durable object, an actor's relay, an actor's activation, the delivery of an event (in place of the consumer's own
   pipeline), the test scope, and `ApplicationCall.Begin()` in code of the host that serves no caller. Work an operation
   hands the framework to run after its handler returned (its after-commit work, the writer of a streamed file and the
   open of a deferred one) runs as the code that created it ran. Application code the framework runs by itself runs as
   the application whoever created what runs it: the flush of a write-behind buffer, a conflater's publish, a staged
   batch's write, a subscription or connection observer, a session snapshot contributor, a seed, a code migration and
   required data. Code that decides admission and a decorator outside the authorization slot run before a caller is
   admitted, outside one.

   | | A caller reaches it | The application sends it |
   |---|---|---|
   | Operation | who may call, the global rules, the ceiling; then its resource rules | its resource rules |
   | Handler that is no operation | refused | its resource rules |

7. **A transport is always a caller's entry.** The dispatch by name and the framework's calls by type check the
   caller whatever application call they were started in. An agent's tool call is the case: it is dispatched while the
   stream operation that runs the agent is being served. Today that is safe only because a stream handler opens no
   application call; with point 6 it would not be.

8. **An operation can refuse.** `[Operation]` on a handler whose response is not a `Result` is a build error
   (`ELRPC002`, a warning today). A stream operation refuses as it does today.

9. **A handler can be an operation and a job.** `[Job]` beside `[Operation]` builds, as ADR-0221 had it: a caller with
   the permission runs the work now, the worker runs it later, and what the operation says about callers never concerns
   the worker. `ELJOB005` narrows to `[RequireResource]` on a job's handler, whose run has no user.

### The names

10. **What a caller reaches says "operation"; what the application runs says "handler".**

    | Today | Then |
    |---|---|
    | `[Handler]`, `HandlerTransports` | `[Operation]`, `OperationTransports` |
    | `[Handler(Scope = …)]` | `[HandlerScope(…)]`, on any handler |
    | `[McpHandler]` | `[McpTool]` |
    | `HandlerDispatcher`, `HandlerRoute` | `OperationDispatcher`, `OperationRoute` |
    | `HandlerClientMetadata` | `OperationClientMetadata` |
    | `IHandlerGate`, `HandlerGates` | `IOperationGate`, `OperationGates` |
    | `HandlerInvoker`, `StreamHandlerInvoker`, `StreamHandlerInvocation<TItem>` | `OperationInvoker`, `StreamOperationInvoker`, `StreamOperationInvocation<TItem>` |
    | `ConnectionHandlerInvoker`, `ConnectionHandlerInvokerOptions` | `ConnectionOperationInvoker`, `ConnectionOperationInvokerOptions` |
    | `GrpcHandlerInvoker`, `GrpcStreamHandlerInvoker` | `GrpcOperationInvoker`, `GrpcStreamOperationInvoker` |
    | `[ApplicationOnly]`, `ELAUTH017`, `ELAUTH018` (on the durable-work branch only, never released) | gone |
    | "application-only handler", "HTTP-only endpoint" | gone: a handler; an operation carried by its route |

    `IHandler`, `IStreamHandler`, `IHandlerSender`, the handler pipeline, `[HandlerDecorator]`, `[HandlerTelemetry]`,
    `HandlerMetadata` and `StreamHandlerMetadata` keep their names: they are about the code.

11. **Removed, not deprecated.** No old name stays as a type marked obsolete, no warning tells of a check that is gone,
    and no switch brings the old checks back. The changelog names each thing that went and what to write instead, and
    a person or an agent migrates from that (`AGENTS.md`, "Remove, do not deprecate").

12. **Nothing on a wire changes for what is an operation today.** Operation names, inferred ones included, URLs, the
    exported schema, permissions, MCP tool names and the generated client stay as they are. A handler that has only a
    route today, and a stream handler, keep their name and permission when they get `[Operation]`. What disappears are
    the permissions of handlers no caller could reach.

### The application call

13. **The application call is a contract.** `ApplicationCall` (`Begin()`, `Leave()`, `IsActive` and its `Scope`) is one
    public static type in `Elarion.Abstractions`, namespace `Elarion.Abstractions.Pipeline`. The dispatcher and the
    operation gates live there and leave the call; the actor runtime, the DAV sources and the Web Push endpoints
    reference the contracts only and enter or leave it; and a custom transport that references only the contracts must
    be able to leave it (point 7). The mark is one `AsyncLocal<bool>`: a fact of the execution context, not behaviour,
    so it is a contract in the sense of ADR-0034. `Elarion.Abstractions` keeps its internals for `Elarion` and
    `Elarion.Connections`, as before this record.

It ships as one breaking change before 1.0.

## Consequences

- One search finds every way into an application, and the catalog, the grants file and the TypeScript `Permissions`
  list exactly that. A new step, job or consumer adds nothing to them, and no forgotten attribute can.
- There are two kinds of handler, and the words say which: an operation, and a handler.
- Durable work can send any operation, whatever it says about callers. A workflow step no longer has to be a handler
  written for the workflow.
- **Every consuming application breaks at compile time**, at every operation. Most of it is a replacement of text:
  `[Handler` and `HandlerTransports`. By hand: an attribute that sets `Scope` becomes two, a handler with only
  `[HttpEndpoint]` gets `[Operation]` (`ELAUTH019` names it), and `[ApplicationOnly]` is deleted.
- **Changes that do not fail the build** have to come first in the changelog; these three are the largest:
  - A handler that a caller reaches by its type, and a stream handler the host maps, are refused until they carry
    `[Operation]`. The warning names the fix. The name is inferred as before, so grants keep working.
  - **A declared requirement no longer protects a handler on an in-process call.** An application that put
    `[RequireRole("Admin")]` on an inner handler to stop the callers of an outer operation has to put it on the outer
    operation, or check in the handler with `ICurrentUser` or `IPermissionChecker`. This fails open, and no analyzer
    sees it. A policy that decides by the record becomes a resource rule, or a check in the handler.
  - A stream operation opens an application call. What its handler sends in process was checked against the caller
    until now and is not afterwards.
- A handler with a resource rule still cannot be sent by a job, a workflow, a consumer or a timer: they have no user.
  This is today's behaviour. Work that runs on behalf of a user is the feature that would change it, not a skipped
  check.
- A test that sends a handler that is no operation is refused, unless it sends as the application through the test
  scope.
- A handler whose response is not a `Result` throws outside an application call. A hosted service that called one
  without `ApplicationCall.Begin()` worked until now.
- A global rule runs once for a call that enters and never again on a call the application makes.
- A packaged module compiled against the old names has to be rebuilt.
- Older articles, answers and language models will suggest `[Handler]`, and the compiler will say only that it does
  not exist. The changelog, the published pages and the `elarion` skill carry the new form.
- The application call stays the one ambient fact the pipeline reads, and point 7 keeps a transport from inheriting it.
- Three limits follow from the design and are kept:
  - **Code that hands work to an actor or publishes an event leaves its caller behind.** The actor's turn and the
    event's delivery run as the application (point 6), so what they send in process is not checked against the caller
    whose operation started them. The operation that hands the work over is where that caller is checked.
  - **Code that decides admission runs before the caller is admitted, outside an application call**: an
    `IResourceAuthorizer`, an `IAuthorizationPolicy`, a global rule, and a decorator in the Outer slot, which runs for
    every caller, a refused one included. A handler that is no operation, sent from there, is refused; an operation sent
    from there checks the caller.
  - **A handler registered by hand has no pipeline**, so it has neither the guard nor the check of who may call, and
    the start check of the DAV sources and the Web Push endpoints (spec FR-043) cannot see it, since it reads the
    generated `HandlerMetadata`. Whatever reaches such a handler reaches it unchecked.

## Rejected alternatives

- **Rename only** (ADR-0218 as proposed). The names would say "operation" while a permission still belongs to every
  handler and three ways in stay beside the attribute.
- **Keep `[ApplicationOnly]`** (ADR-0243). It marks the safe case, is silent when forgotten, and makes three kinds of
  handler. ADR-0243 itself rejected the default only for now.
- **Let `[HttpEndpoint]` alone make a way in**, as today and in ADR-0218. An operation would then be declared by one
  of two attributes, the permission of a route would belong to something that is no operation, and the ways in would
  take two searches. Of 39 exposed handlers in the samples and templates, two have only a route.
- **Merge the route into `[Operation(Http = …)]`.** A route has a verb, a template and a binding of its own
  (ADR-0218).
- **Require `Transports = None` on an operation that answers a file or a stream.** It is explicit, and it is noise on
  every one of them: the payload already says where it cannot travel.
- **A stream handler without a declaration**, as today. It is the way in that nobody wrote down.
- **Check who may call in the transports instead of the pipeline.** An endpoint of the host that resolves a handler
  directly would run it unchecked.
- **A second service that transports resolve** (`IOperation<,>` beside `IHandler<,>`), with a handler chain that never
  checks. A host endpoint that injects the handler would skip the check silently. With one chain it is checked or
  refused.
- **Trust the application call at a transport.** An agent's tool call would run with the permissions of the
  application the moment the operation that runs the agent opens an application call.
- **Let a declared requirement be what offers a handler by type.** The attribute would get a second meaning, and a
  requirement added "to be safe" would open a handler.
- **Infer the offer from the host's code.** The catalog of a packaged module would depend on a host it cannot see.
- **Keep checking declared requirements on in-process calls** (ADR-0141, section 5). It is the reason for `ELJOB005`
  and for the difference between an operation that relies on its permission and one that names it.
- **Check `[RequireResource]` at the entry only.** An operation that takes ids from its caller and sends another
  handler for each would pass records the caller may not touch.
- **Skip `[RequireResource]` when the application acts without a user.** The point check would then pass where the
  list filter beside it matches nothing, and the application call cannot tell an anonymous caller that was admitted
  from no caller at all.
- **Keep refusing `[Job]` beside an operation.** A permission an author asks for by declaring an operation is not the
  noise ADR-0243 removed.
- **Leave a handler whose response is not a `Result` unguarded.** It is the one handler an endpoint of the host could
  then serve with no check at all.
- **Keep the old names as obsolete types for one release**, as ADR-0218 proposed and `[ScheduledJob]` does, **or warn
  for one release when a skipped requirement would not have been met.** Both are machinery whose only purpose is a
  hint. The changelog carries the migration.
- **Keep `HandlerDispatcher` and `HandlerRoute`** (ADR-0218, point 4), because an application rarely writes them. The
  rule of point 10 decides them, and a transport author reads them first.
- **After 1.0, or both rules for a release.** The first makes the marker and the name permanent. The second means two
  answers to whether a handler has a permission.

- **Friend assemblies for the mark** (an internal flag in `Elarion.Abstractions`, a public face in `Elarion`, and
  `InternalsVisibleTo` for every package that reads it). ADR-0034 calls the grant narrow, for the one reference
  implementation; the list would grow with every package that is a door, and a custom transport outside the repository
  could not leave the call at all.
- **Move the dispatcher and the gates to `Elarion`**, and make the actor runtime, the DAV sources and the Web Push
  endpoints reference it. Three packages that need a contract would take the core's dependencies for one flag, and a
  transport that references the contracts only would still have no way to leave the call.

## References

- [Spec 0086](../../specs/0086-an-operation-is-the-way-in.md) and its
  [plan](../../specs/0086-an-operation-is-the-way-in.plan.md).
- [Review of the durable-work pull request](../durable-work-review-2026-12.md), points 1, 10 and 12.
- [Authorization](../concepts/authorization.mdx), the published page this changes.
