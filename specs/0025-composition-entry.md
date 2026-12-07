---
type: Specification
title: "Spec 0025: the composition entry"
description: "A host composes Elarion with builder.AddElarion(elarion => …), app.UseElarion() and app.MapElarion(); every capability the composed modules use gets its default; a host with a gap refuses to build or start with a sentence that names it; generation runs in every assembly that references Elarion, and the application executable gets the bootstrapper."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Spec 0025: the composition entry

This spec changes what the published page [Hosting](../docs/capabilities/hosting.mdx) described before it, which is
the baseline: a host that called the generated `services.AddElarion(configuration)`, one registration method per
capability, a `RegisterHandlers` delegate per transport and four or five mapping calls, in an assembly opted in with
`[assembly: GenerateModuleBootstrapper]` and `[assembly: UseElarion]` or a `[Generate…]` trigger. It builds slice C of
[The next generation](../docs/next-gen.md) (decision 7, section 2, and the question on decision 8 in section 6). Why
it is shaped this way, and what was rejected, is in
[ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md).

## Intent

A host names its choices, its database and the options only it can give, and nothing else: every capability a
composed module uses is registered because a module uses it and its package is referenced. A host that lacks
something does not run half-composed. It refuses to build or to start, and says in one sentence per gap which
handler or module needs what, and how to supply it. Nothing touches infrastructure before the first request, so a
build-time tool can build the host without its connection string.

## User scenarios

### A host composes with one entry (P1)

A web host references Elarion, Elarion.AspNetCore, a SQL provider and the packages of the capabilities its modules
use.

- Given the host calls `builder.AddElarion(elarion => elarion.UsePostgreSql(connectionString))`,
  `app.UseElarion()` and `app.MapElarion()`, when it starts, then every module's operations are served on every
  transport the host references, under one route group.
- Given a PostgreSQL host whose module has a handler with an annotated request, and `[Auditable]`, cached,
  `[Resilient]` and `[Idempotent]` handlers, when the host composes, then validation, the audit trail, the handler
  cache, the resilience runtime with the generated policies and the idempotency store are registered without a
  call of their own.
- Given `app.MapElarion().RequireAuthorization()`, when an anonymous caller requests `/session` or the OpenAPI
  document, then the request is not refused for missing authentication.
- Given the host calls `AddElarion` twice, when it composes, then the second call throws.
- Given the host calls `MapElarion` without `UseElarion`, or twice, then the call throws.

### A forgotten registration refuses the host (P1)

One scenario per row of the table of forgotten calls in section 2 of the next-generation plan.

- Given a handler that caches its results, is `[Resilient]` or is idempotent, and a host without that capability's
  provider, when the service provider is built, then it refuses, naming the first handler, its module and the
  package or option that provides it.
- Given a handler that requires a permission and a host that never calls `UseAuthorization`, when it composes, then
  authorization is registered anyway, grants nothing, and the host warns at start; the requirement is never
  skipped.
- Given a command in a host that names no database, when the service provider is built, then it refuses: the host
  names no database; no unit of work that commits nothing is registered in its place.
- Given an `[Auditable]` handler and a host without an audit trail, when the service provider is built, then it
  refuses, naming the handler.
- Given a handler whose request carries DataAnnotations, in an assembly that does not reference
  `Elarion.Validation`, when it is compiled, then `ELVAL002` is an error.
- Given generated `[HttpEndpoint]` routes and a host that calls `app.UseElarion()`, when an authenticated caller
  calls one, then the handler sees that caller as the current user; and given a host that never calls
  `MapElarion`, when it starts with an HTTP server, then it refuses, saying so.
- Given a handler behind a feature gate and a host without a flag service, when the service provider is built,
  then it refuses, naming the handler; a backend-owned flag without a backend keeps its existing start check.

### Nothing touches infrastructure before the first request (P1)

- Given `UsePostgreSql(null)`, when the host is built (the schema export), then it builds without opening a
  connection; when it starts, then it refuses: the database has no connection string.
- Given a host that names neither a database nor `UseInMemory()`, then no in-memory unit of work or idempotency store
  is registered.
- Given `UseInMemory()`, then the in-memory unit of work and idempotency store are registered, and the host starts.

### Generation follows the reference (P1)

- Given an assembly that references Elarion and declares a handler, when it is built, then its registrations are
  generated without an assembly attribute.
- Given an executable that is no test project, when it is built, then it gets the bootstrapper and `AddElarion`.
- Given a test project, or an assembly with `ElarionBootstrapper=false`, when it is built, then it gets no
  bootstrapper; given `ElarionBootstrapper=true` on a library or a test project, then it gets one.
- Given `ElarionGeneration=false`, when the assembly is built, then nothing is generated in it.

### Kernel services and package defaults reach the host (P2)

- Given a referenced assembly with a `[Service]` under no module and a resilience policy, when the host composes,
  then both are registered, never gated by a module switch.
- Given a referenced package that publishes a default, when the host composes, then the default runs after the
  modules and sees which capabilities they use and what the host chose.

### The telemetry names share one prefix (P2)

- Given a host that adds the source and meter `"Elarion.*"`, when a JSON-RPC call is handled, then its activity
  and its metrics are recorded.

## Requirements

- **FR-001**: The bootstrapper MUST emit an `AddElarion` extension method on `IHostApplicationBuilder`, taking an
  optional configuration of an `IElarionBuilder`, as the one call that composes the host's services.
- **FR-002**: A host MUST be able to name its database once, as PostgreSQL, SQLite or in memory; naming a second,
  different database MUST throw.
- **FR-003**: The composition MUST register the default of every capability a composed module uses, from each
  referenced package that publishes one, after the modules, in a deterministic order.
- **FR-004**: The composition MUST call the kernel services and resilience policies of every referenced assembly,
  never gated by a module switch.
- **FR-005**: Building the service provider MUST refuse a host that names no database, a capability a composed
  module uses without its provider, or a required port without exactly one implementation, before the container's
  own validation, with every gap in one message.
- **FR-006**: Starting the host MUST refuse a SQL database without a connection string, and every gap a package's
  start check reports, before any other hosted service starts.
- **FR-007**: No default MUST register an in-memory stand-in for a store as a side effect; only `UseInMemory()`
  registers them.
- **FR-008**: No registration MUST open a connection or touch other infrastructure before the host starts.
- **FR-009**: `app.UseElarion()` MUST add the current-user middleware; `app.MapElarion()` MUST map every Elarion
  route of the host into one route group, with the session and the OpenAPI document anonymous, and MUST throw
  without `UseElarion` or when called twice.
- **FR-010**: The handler dispatcher MUST be built once, inside the composition, and shared by every transport.
- **FR-011**: Generation MUST run in every assembly that references Elarion unless `ElarionGeneration` is `false`.
- **FR-012**: The bootstrapper MUST be emitted in an executable that is no test project, and MUST follow
  `ElarionBootstrapper` when it is set.
- **FR-013**: `ELVAL002` MUST be an error.
- **FR-014**: The MCP server's name MUST default to the application's name.
- **FR-015**: JSON-RPC's activity source and meter MUST be named `Elarion.JsonRpc`.
- **FR-016**: `[assembly: UseElarion]`, every `[Generate…]` trigger, `[assembly: GenerateModuleBootstrapper]`,
  `[GenerateKernelServiceRegistration]`, the generated `Add{Assembly}ResiliencePolicies`, `AddElarionCurrentUser`,
  `UseElarionCurrentUser`, `AddElarionHandlerDispatcher` and the overloads that take a handler-registration delegate
  MUST be removed, with no obsolete alias.

## Success criteria

- **SC-001**: The Billing, EdgeTelemetry, LiveQuotes and TimeTracking hosts compose with one `AddElarion` call, and
  their tests pass; Billing's published schema does not change.
- **SC-002**: Every row of the table of forgotten calls in section 2 of the next-generation plan has a test in which
  the host refuses to build or start, or the build fails.
- **SC-003**: The schema export builds the Billing host without its connection string.

## Out of scope

- The wire: one route per operation and the removal of the JSON-RPC endpoint (slice F).
- Migrations as part of the entry; they stay a host call.
- A container other than the default: such a host loses the build-time refusal and keeps the start-time one.
- Required ports and extension points, which use the composition's check: [spec 0026](0026-required-ports-and-extension-points.md).

## Decisions

- [ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md): the entry, package
  defaults, the checks, the three rules and generation on reference; supersedes
  [ADR-0135](../docs/decisions/0135-the-host-registers-the-kernel-services-with-one-generated-method.md).
- [ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md): the port check run by the composition.
- [ADR-0142](../docs/decisions/0142-the-sql-session-is-the-unit-of-work.md): the unit of work the database option
  registers.
