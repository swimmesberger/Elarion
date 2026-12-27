---
type: Architecture Decision Record
title: "ADR-0286: An operation names its rate limit, and every transport asks it first"
description: "[RateLimit(\"name\")] on a handler names a policy the host registers. Each transport runs one admission step with the operation's metadata before it reads the arguments, all share one count, and the way in counts the calls of a transport that did not ask. The default counts per node, in the package Elarion.RateLimiting."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T20:30:00Z }
status: stable
---
# ADR-0286: An operation names its rate limit, and every transport asks it first

- Status: Accepted
- Date: 2026-12-27
- Related: [ADR-0246](0246-the-way-in-is-a-registration-of-its-own.md) (the way in),
  [ADR-0220](0220-a-handler-declares-its-request-limit.md) (a fact of the handler that a transport enforces),
  [ADR-0161](0161-the-operation-wire.md), [ADR-0017](0017-dependency-light-core.md) (the default is a package of its own),
  [spec 0137](../../specs/0137-rate-limit-of-an-operation.md)

## Context

Some operations need a limit on how often one caller may call them: one that anybody may call with a short code, one that sends mail,
an expensive export. That an operation is of this kind is known where it is written. How much is too much is known to the host.

An `[Operation]` is offered on every transport. The host can limit HTTP with ASP.NET Core's limiter, for all operations at once or for
one it looks up by name. That limiter does not see the messages of an open connection, sees one address for all MCP tools, and nothing
of an agent in the process. A limit that holds on one way in and not on the others is worse than none, because it looks like one.

It also fails open. An endpoint that names a policy answers every call when the host forgot `UseRateLimiter()`, without an error.

A stage in the handler pipeline would see every call, but late: the arguments are read by then. Transports already ask one question
about the operation before the pipeline, the gate that tells a caller without permission apart from one with a wrong payload.

## Decision

1. **The handler names a policy, `[RateLimit("pairing")]`, and holds no number.** The attribute is in `Elarion.Abstractions` and is
   metadata of the operation. The host registers the policy with a number, a time and, if it wants, a function for the key.
2. **Each transport has an admission step.** It knows the operation and the caller and has not read the arguments. There it asks the
   operation's metadata, with one call that is the same for every transport. The operation wire, the `[HttpEndpoint]` routes, connections,
   MCP and agents do so. The step is the place for later checks that need no arguments.
3. **The way in counts what no transport asked.** The generated way in of a limited operation (`IOperation<,>`) starts with a stage that
   asks the same question, unless the transport did. gRPC, a route written by hand and a transport of the application's own are limited
   that way, and none can leave a hole. That the transport asked is a fact of the scope of the call, written by the admission step.
4. **One count for all transports**, behind the seam `IOperationRateLimiter` in Abstractions. The default is the package
   `Elarion.RateLimiting` on the limiter of the platform, `System.Threading.RateLimiting`, the one ASP.NET Core's middleware uses. A
   host with a limited operation and no such package does not start, as with `[Resilient]`.
5. **Each node counts for itself.** The purpose is to stop abuse and mistakes, and one to ten nodes multiply the limit by that much at
   most. A host that needs one count for all gives the policy a limiter that has it: any `RateLimiter` of the platform is accepted, and
   packages that count in Redis exist. Replacing the seam as a whole stays possible.
6. **The caller is the user or device, else the address.** Each transport puts the address of its caller into the context of the call, a
   connection the one it was opened from. Where there is none, anonymous callers count together: too strict instead of open.
7. **A new error kind, `RateLimited`**, because every transport answers it now and a handler may as well. HTTP says `429`, gRPC
   `RESOURCE_EXHAUSTED`. No kind that exists says "nothing was wrong, come back later".

## Consequences

- The author of an operation writes one line and thinks of no transport. A new transport is limited before it does anything for it, and
  better once it asks early.
- ASP.NET Core's limiter is not involved, so its middleware is not needed and cannot be forgotten. A host that has it keeps it, for floods
  and for what is no operation. Both count.
- An HTTP call is refused in the endpoint, after the host's authentication, and before the body, the database and the handler. A flood
  has to be stopped earlier, by the host's limiter or a proxy.
- A call the authorization would refuse counts, which is what is wanted for guessing a code. Refused calls are not audited; a metric
  counts them.
- Behind a proxy every anonymous caller has the proxy's address, unless the host reads the forwarded headers first. The page says so.
- `ErrorKind` has one more member. The mappings of all transports, the client generator and a device client get it, and an application
  that lists all kinds in a `switch` sees it.
- A window starts with the caller's first call, so twice the number can pass around the end of one. That is accepted for a limit
  against abuse.

## Alternatives considered

- **Only a stage in the pipeline.** Simplest, and without a hole. Over HTTP it refuses after the body was read. It stays as the second
  half of this decision.
- **Only the admission step.** Nothing in the pipeline, but a transport that does not know the step is open, and the application can write
  one.
- **ASP.NET Core's limiter for HTTP, and something else for the rest.** The best known tool where it works. A caller would have one count
  per transport, the host two registrations, and a forgotten middleware would open the most used way in. The library under both is the
  same.
- **HTTP only, and a build error for an operation with a limit that is offered elsewhere.** The first draft of the spec. It is honest, but it
  makes the author give up transports for a reason that is none of the operation's.
- **The count in PostgreSQL as the default.** One count for all nodes, for a write per call and a table. A limit against abuse does not
  need it, and the seam takes it when somebody does.
- **`AppError.RetryAfter` as the refusal.** The closest existing error. It tells the worker that runs a job or a queue message to run it
  again later, without counting an attempt, and reaches a caller over a transport as an internal error on purpose. A refusal is for the
  caller and needs a status and a code of its own, so it cannot say this; `RateLimited` holds no queue and costs a job an attempt.
- **The numbers in the attribute.** How often one may call depends on the deployment, on the test and on the day.
- **Counting through `HybridCache` or `IDistributedCache`.** Many implementations exist. Both can read, write and remove a value, and
  neither can add one and answer the new number in one step. Calls that arrive together would all read the same number and all pass.
- **A limit on calls at the same time.** It has to be released when the call ends, on every transport, streams included.
