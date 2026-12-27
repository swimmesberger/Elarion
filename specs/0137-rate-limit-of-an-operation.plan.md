---
type: Plan
title: "Plan 0137: A rate limit on an operation"
description: "One call, OperationRoute.AdmitAsync, that every transport makes before it reads the arguments; a stage of the way in that makes it when no transport did; and a package that counts with the platform's limiter."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T20:30:00Z }
status: stable
---
# Plan 0137: A rate limit on an operation

Builds [spec 0137](0137-rate-limit-of-an-operation.md) on
[ADR-0286](../docs/decisions/0286-an-operation-names-its-rate-limit-and-every-transport-asks-it-first.md), in two pull requests.

## What was tried first

Two small programs on .NET 11.

- ASP.NET Core's limiter: an endpoint that names a policy answers `200` to every call when `UseRateLimiter()` is missing, without an
  error or a log. A policy that does not exist is a `500` at the first call. This is why the middleware is not used.
- `System.Threading.RateLimiting` alone, without a web host: 200 calls at once against a limit of 10 let exactly 10 in, for a fixed
  window, a sliding window and a token bucket. A refused call gets the time to wait: the rest of the window from the fixed window, the
  whole window from the sliding one. One check of the fixed window took about 0.1 microseconds on a developer's machine. The default
  is the fixed window, because its time to wait is right.

## How a call is asked

| Way in | Where it is asked | Address of the caller |
| --- | --- | --- |
| The operation wire | `OperationEndpoint.InvokeAsync`, before `ReadRequestAsync` | The request |
| `[HttpEndpoint]` | `ElarionHttpEndpointBinder`, beside `ElarionRequestLimits.Apply` | The request |
| Connections, JSON-RPC | `JsonRpcDispatcher`, after the route is found, before the params are read; per item of a batch | The connection |
| Connections, by name | `ConnectionOperationInvoker`, before `route.InvokeAsync` | The connection |
| MCP, agents | `RpcToolInvoker`, after the route is found and the scope exists, before the arguments are read | None |
| gRPC, streams, `IOperationSender`, a transport of its own | The stage of the way in | What the scope was seeded with |

- `Elarion.Abstractions`: `RateLimitAttribute`; `OperationRoute.RateLimit` beside `MaxRequestBytes`, and
  `OperationRoute.AdmitAsync`, which asks the `IOperationAdmission` of the scope; `IOperationRateLimiter` with
  `ValueTask<AppError?> CountAsync(RateLimitedCall call, CancellationToken ct)`, where the call holds the policy, the operation, the user
  and the address; `CallerAddress`, a value of `DispatchScopeContext`; `ClientConnection.RemoteAddress`; `RateLimitedData`,
  `ErrorCodes.RateLimited`, `ErrorKind.RateLimited`, `AppError.RateLimited(...)`.
- `Elarion`: `OperationAdmission`, scoped, which asks the limiter, counts the metric and notes the request type. `AdmitAsync` of a route
  without a policy answers at once and resolves nothing. `RateLimitDecorator`, first in the way in and outside the audit stage, takes the note away and lets the
  call pass, or asks itself. The note is used once: a connection with one scope for all its messages, and an operation that sends another
  through `IOperationSender` in the same scope, are each asked again.
- `Elarion.Generators`: the attribute takes the way of `[RequestLimits]` through discovery, the manifest of a module in another assembly,
  the route and the `[HttpEndpoint]` mapping. The way in gets the stage, only when the attribute is there. The error contract gets the
  code. `ELRATE001`, `ELAUTH019`. The requirement of a provider, as `[Resilient]` has it, for FR-010.
- `Elarion.RateLimiting`, new, on `System.Threading.RateLimiting`: `AddElarionRateLimit` with a number and a time, and with a function
  `Func<RateLimitedCall, string>`, or with a limiter of the host, `Func<IServiceProvider, string, RateLimiter>`, which gets
  the key; the limiter, whose partitions have the policy's name in the key; the check of the names at the start. Idle partitions go away by themselves.
- The limiter is asked with `AcquireAsync` only: the limiter of the package RedisRateLimiting, the most used one that counts for all
  nodes, refuses every `AttemptAcquire`. It says the time to wait as whole seconds under a name of its own, which is read as well. An
  error of the limiter fails the call; it does not let it pass.
- The network key of an address is what `DeviceRateLimit` does; the code is `CallerAddress.NetworkKey` now and both use it.
- The error kind: `429` and `Retry-After` in `HttpAppErrorMapper` and the Web Push endpoints, `RESOURCE_EXHAUSTED` in gRPC, `-32007` in
  JSON-RPC and in `Elarion.Devices.Client`, `rate_limited` in the telemetry, the generators and the client generator. The text of an MCP
  and agent result says how many seconds to wait. `RetryableError.Is`, which queues, jobs and
  workflows share, takes the kind. The storage of an idempotent operation keeps
  definitive failures only, so it does not keep this one.
- Docs: a page `docs/capabilities/rate-limiting.mdx` (the attribute, the policy, the key, several nodes, a proxy in front, what a flood
  needs), and links from the operation wire, MCP, connections and agents. The pairing example of the devices page gets the attribute.
  Packages, attributes, diagnostics, error codes, the skill, `CHANGELOG.md`.

The MCP library hands the address of the HTTP request to a tool call through ambient state only. Anonymous callers of a limited tool
therefore count together, which FR-006 allows, and the page says it.

Nothing is stored.

## Tests

| Seam | What it shows |
| --- | --- |
| One theory over all ways in, on one host | FR-008, FR-012 to FR-015: the limit used up on one is used up on each; a call counts once; the arguments were not read |
| A transport written in the test | FR-013 |
| The limiter alone, also with one that behaves as the Redis one does | FR-005 to FR-007, FR-009, FR-011, the time to wait |
| A connection with one scope, a batch, a send inside an operation, a job | FR-014, FR-016, FR-017 |
| Start of a host | FR-010, also with the module switched off |
| Each mapper, the client generator | FR-018 to FR-020 |
| Generator snapshots, a module in another assembly, analyzer tests | FR-001 to FR-004, FR-021 |
| `Elarion.AotHost` | One limited operation, refused in the native binary |
| The web benchmark, one request at a time | SC-004 |

The platform's limiter reads the system's clock. One test waits for a short window to end; the others use a
window that does not end while they run.

## Tasks

1. The error kind on every transport, in the schema and in the clients (FR-018 to FR-020). First pull request: useful alone.
2. The attribute, the generator, the admission step and the stage of the way in (FR-001 to FR-004, FR-012 to FR-017, FR-021).
3. The package that counts, and the check at the start (FR-005 to FR-011, FR-022, FR-023).
4. The native host, the benchmark, the docs and the skill. Tasks 2 to 4 are the second pull request.
