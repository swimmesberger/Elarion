---
type: Specification
title: "Spec 0137: A rate limit on an operation"
description: "An operation names a rate limit policy with [RateLimit(\"pairing\")] and the host says how much it allows. Every transport asks before it reads the arguments, all of them share one count, and a transport that does not ask cannot get around it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T20:30:00Z }
status: stable
---
# Spec 0137: A rate limit on an operation

## Intent

The baseline is [the operation wire](../docs/capabilities/transports/operations.mdx): a host adds a rate limit to all operations at
once. To limit one operation, such as one that anybody may call with a short code or one that sends mail, the host has to look it
up by its name, away from the handler and broken by a rename. The same operation is also offered over connections, MCP and to
agents, where that limit does not count. After this change the handler names a **rate limit policy** and the host says what the policy
allows. Every transport asks the policy before it reads the arguments of a call, and all transports share one count.

```csharp
[Operation("devices.pair")]
[AllowAnonymous]
[RateLimit("pairing")]
public sealed class PairDevice : IHandler<PairDevice.Command, Result<PairDevice.Response>> { … }

// The host, with the package Elarion.RateLimiting.
builder.Services.AddElarionRateLimit("pairing", permits: 10, window: TimeSpan.FromMinutes(1));
```

## User scenarios

### An operation is limited where it is declared (P1)

- Given an operation with `[RateLimit("pairing")]` and a policy of 10 calls per minute, when one caller calls it an eleventh time
  within the minute, then the call is refused with the code `rate_limited` and the time to wait, and the handler did not run.
- Given the same, when another caller calls it, then the call is answered.
- Given the same, when the caller calls an operation without the attribute, then that call is answered.
- Given two operations that name the same policy, when a caller calls both, then the calls count together. Given two that name
  different policies, then they count apart.

### The limit holds on every way in (P1)

- Given a limited operation, when a caller uses up the limit over HTTP and then calls it over a connection, as an MCP tool, through an
  agent or by gRPC, then each of these calls is refused too.
- Given a handler with `[HttpEndpoint]` as well, when a caller uses up the limit on one of its two addresses, then the other refuses the
  caller too.
- Given a route written by hand or a transport of the application's own that calls the operation, when the caller is over the limit,
  then the call is refused, although that transport knows nothing of limits.
- Given any of these ways in, when one call is made, then it counts once.

### The host decides how it counts (P2)

- Given a policy with only a number and a time, when a signed-in user calls from two addresses, then the calls count together.
- Given the same, when two anonymous callers call from two addresses, then they count apart.
- Given a policy with a function of the host that names what counts together, when calls arrive, then they count by its answer.
- Given a policy with a limiter of the host that counts in Redis, when a caller uses up the limit on one node, then the other nodes refuse
  the caller too.
- Given a policy that an operation names and the host does not register, when the host starts, then the start fails and names the policy
  and the operation.

### A client knows what to do (P2)

- Given a generated client, when a call is refused by the limit, then the error has the kind `rate_limited`, the declared code
  `rate_limited` and the time to wait as typed data, and the client's check for a retry says that the call can be sent again.
- Given a handler that counts something itself, such as mails to one address, when it refuses, then it can give the same answer.

## Requirements

### The declaration

- **FR-001**: `[RateLimit("name")]` on a handler MUST name the rate limit policy of the operation. It MUST be usable in a module
  without a reference to a web framework or to the package that counts.
- **FR-002**: An empty name MUST be a build error (`ELRATE001`).
- **FR-003**: `[RateLimit]` on a handler that is no operation MUST be the build error for a statement about callers (`ELAUTH019`).
- **FR-004**: The attribute MUST work on an operation that answers a stream or a file. The start of the answer counts as one call,
  however long it is.

### The policy

- **FR-005**: `AddElarionRateLimit(name, permits, window)` of the package `Elarion.RateLimiting` MUST register a policy that lets one
  caller in at most `permits` times in each window of that length.
- **FR-006**: The caller MUST be the signed-in user or device, and for everybody else the network address, where an IPv6 address counts
  by its first 64 bits. Anonymous callers of a transport that knows no address MUST count together.
- **FR-007**: The policy MUST take a function of the host that gets the operation, the user and the address of a call and answers the
  key to count by.
- **FR-008**: Calls of all operations that name one policy MUST count together per key, on every transport. Two policies MUST NOT share a
  count, even when their keys are equal.
- **FR-009**: A second registration of a name, and a number or a time that is not positive, MUST fail.
- **FR-010**: The host MUST NOT start when an operation it composes names a policy it did not register, or when nothing that counts is
  registered. The message MUST name the policy, the operation and what to add. An operation of a module that is switched off does not
  count.
- **FR-011**: A policy MUST take a limiter of the host, any `RateLimiter` of the platform, so that an existing one that counts for all nodes
  can be used. The key it gets MUST contain the policy's name. A limiter of calls at the same time MUST be refused when it can be told
  apart, because a call holds nothing until its end.
- **FR-023**: What counts MUST be replaceable as a whole without changing an operation.

### Where it is asked

- **FR-012**: The operation wire, the `[HttpEndpoint]` routes, connections, MCP and agents MUST ask the policy before they read the
  arguments of the call. The HTTP transports MUST ask before they read the request body.
- **FR-013**: Every other way in to an operation (gRPC, a route written by hand, a transport of the application's own) MUST be refused over
  the limit as well, before anything of the handler runs.
- **FR-014**: One call MUST count once, whichever transport it comes through.
- **FR-015**: The limit MUST come before the handler's authorization and validation, so a call they refuse counts too. It MUST NOT appear in
  the audit trail.
- **FR-016**: A call that the application makes itself, from a job, a consumer or another handler, MUST NOT count.
- **FR-017**: In a batch of calls each call MUST count for itself.

### The refusal

- **FR-018**: There MUST be an error kind for a call that came too often, with the code `rate_limited` and the time to wait as
  `RateLimitedData`, in whole seconds, rounded up. A handler MUST be able to answer it too, and a job whose handler does MUST be
  tried again.
- **FR-019**: Every transport MUST answer it in its own terms: `429` with `Retry-After` over HTTP, the status for an exhausted resource
  over gRPC, an error code of its own in JSON-RPC, and an MCP tool result that says when to try again.
- **FR-020**: The code MUST be in the error contract of an operation with the attribute, and so in the schema, in the generated client and
  in the OpenAPI document. The generated client MUST know the kind and take it as one a retry can clear.
- **FR-021**: An operation without the attribute MUST NOT change: not its registration, its schema or its answers.
- **FR-022**: Refused and admitted calls SHOULD be counted in the metrics by policy and operation, never by caller.

## Success criteria

- **SC-001**: A module states which of its operations are limited, and a host sets one with one line that names no operation.
- **SC-002**: Renaming an operation does not lose its limit.
- **SC-003**: No way in to a limited operation answers a caller over the limit.
- **SC-004**: An operation without a limit is as fast as before, and the check of one with a limit costs less than a thousandth of a
  millisecond.

## Out of scope

- A count for all nodes of Elarion's own. A policy with a number and a time counts on each node for itself, so three nodes allow up to
  three times the limit. A host that needs one count brings a limiter that has it (FR-011).
- A limit by a value of the request, such as the mail address of a password reset. It is asked before the arguments are read, so the
  handler does that and answers with FR-018.
- Numbers in the attribute, a limit for a whole module, and more than one policy on an operation.
- A limit on how many calls run at the same time, and a queue for calls that wait.
- Protection against a flood. The host's limiter in front of all requests, or a proxy, does that before anything of Elarion runs, and
  counts beside this one.
- The address of the [device protocol](../docs/capabilities/devices.mdx), which the host limits as before. The operations a device calls
  there have their own limits.

## Decisions

- [ADR-0286](../docs/decisions/0286-an-operation-names-its-rate-limit-and-every-transport-asks-it-first.md): an operation names its rate
  limit policy, and every transport asks it first.
