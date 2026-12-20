---
type: Architecture Decision Record
title: "ADR-0243: A job's handler is application-only"
description: "A [Job] handler, and one marked [ApplicationOnly], takes no implicit permission and is refused outside an application call; the build refuses offering it to callers, so internal steps leave the grants and the TypeScript permissions without leaving a caller unchecked."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-20T14:00:00Z }
status: deprecated
superseded_by: 0245
---
# ADR-0243: A job's handler is application-only

> Superseded: every handler that is no operation is application-only without a marker, a job's handler among them, so
> `[ApplicationOnly]`, `ELAUTH017` and `ELAUTH018` go, and a job's handler may be an operation again
> ([ADR-0245](0245-a-handler-is-code-an-operation-is-the-way-in.md)).

- Status: Superseded by [ADR-0245](0245-a-handler-is-code-an-operation-is-the-way-in.md)
- Date: 2026-12-20
- Related: [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (the implicit permission),
  [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (durable jobs)

## Context

ADR-0141 gives every handler that declares no requirement a permission of its own name, checked when the call does not
run inside an application call. A `[Job]` handler declares none, so it took one too. Building the Billing sample's
examples showed the cost: eight internal steps (`invoicing.scanReceipt`, `invoicing.writeExportPage`,
`invoicing.sendPaymentReminder` and five more) appeared in the grants file, the session's permission catalog and the
TypeScript `Permissions`, where an operator granting roles has to judge permissions no caller ever needs.

Dropping the permission for handlers without a transport looked like the fix, and is not one. gRPC reaches a handler by
its type, and so do the typed connection invoke, a custom transport through `HandlerInvoker` and an endpoint of the host
through `IHandlerSender`. For those callers the implicit permission is the only check. Without it they would run an
internal step unchecked: the default would fail open.

`[Job]` together with `[Handler]` or an `[HttpEndpoint]` was allowed ("a user and a job then run the same code"), and so
was `[Job]` with `[AllowAnonymous]`.

## Decision

1. **A handler is application-only** when it is a `[Job]` handler, or when it or a base class carries the new marker
   `[ApplicationOnly]` (`Elarion.Abstractions.Authorization`). An application-only handler takes no implicit
   permission. It is in no catalog, manifest, grants file, schema or TypeScript `Permissions`.
2. **It runs only inside an application call.** The generator puts a check in the authorization slot that runs the
   handler when `ApplicationCall.IsActive` and refuses it otherwise, with the answer a missing permission gives
   (`forbidden`, through `AuthorizationOptions.ForbiddenMessageFormat` with the requirement `application-only`), a
   warning in `Elarion.Authorization` that names the handler, the denied outcome on the activity and the denial counter.
   The job worker, workflows, durable objects, node timers, actor relays, event consumers and a handler an admitted
   call sends all run inside an application call.
3. **The build refuses what contradicts it.** `ELAUTH017`: an application-only handler offered on a transport
   (`[Handler]` with transports) or a route (`[HttpEndpoint]`). `ELAUTH018`: one that is `[AllowAnonymous]`, declares a
   requirement (on `[ApplicationOnly]`; on a `[Job]` that stays `ELJOB005`), consumes an event, answers something other
   than a `Result`, or is a stream handler.

A user who should start the work gets an operation of their own that enqueues the job or sends the command.

## Consequences

- The grants, catalog and TypeScript of an application list only what a caller can reach.
- A caller that reaches an internal step by type is refused instead of checked against a permission nobody holds.
- Breaking: a `[Job]` that is also a `[Handler]`, an `[HttpEndpoint]` or `[AllowAnonymous]` no longer builds. A test
  that sends a job's command directly is refused; it runs the job with `host.Jobs.RunDueAsync()` or opens
  `ApplicationCall.Begin()`.
- A permission removed from the grants file disappears from a host's roles at the next generation; a host that granted
  it by name in code gets the build error for an unknown permission it already gets for any other.

## Alternatives considered

- **Drop the permission of a handler without a transport, and nothing else.** Rejected: it fails open for gRPC by type,
  the typed connection invoke, a custom transport and the host's own endpoints.
- **Keep the permission but hide it from the catalog.** Rejected: a check nobody can be granted is a refusal with a
  misleading message, and a grant written by hand would still open it.
- **Keep `[Job]` with `[Handler]` under the job's permission.** Rejected: one handler would serve two audiences, and
  its permission would again be one an operator has to judge. A separate operation that enqueues says who may start
  the work.
- **Allow a declared requirement on `[ApplicationOnly]`.** Rejected: no caller from outside the application is ever
  checked against it, so it only misleads.
- **Make the refusal a gate or an option.** Rejected: a weaker default that fails open where it is not registered.
- **Make every handler without a transport application-only.** Rejected for now: it changes handlers that are not jobs
  without their author saying so. The marker lets an author say it; this can be revisited.
