---
type: Architecture Decision Record
title: "ADR-0152: One composition entry, and generation on reference"
description: "A host composes Elarion with builder.AddElarion(elarion => …), app.UseElarion() and app.MapElarion(); the entry registers the default of every capability the composed modules use, refuses to build or start a host with a gap, and generation runs in every assembly that references Elarion, with the bootstrapper in the application's executable."
status: stable
---
# ADR-0152: One composition entry, and generation on reference

- Status: Accepted
- Date: 2026-12-07
- Supersedes: [ADR-0135](0135-the-host-registers-the-kernel-services-with-one-generated-method.md) (the kernel
  services are registered by the composition entry, not by a method the host declares)
- Amended by: [ADR-0306](0306-a-reference-makes-a-default-available-and-a-use-registers-it.md) (a package default registers a store
  when it is used, not when its package is referenced)
- Related: [ADR-0140](0140-the-module-model.md) (the module model, its switches and its manifest),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the SQL session the database option registers),
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (the stores the database option
  brings), [ADR-0146](0146-pipeline-stages-and-slots.md) (the host pipeline contributor),
  [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (authorization by default),
  [ADR-0153](0153-required-ports-and-extension-points.md) (required ports, checked by the same composition),
  [ADR-0018](0018-generated-infrastructure-is-framework-named.md), [ADR-0017](0017-dependency-light-core.md),
  [Next generation](../next-gen.md) (decision 7, slice C, section 6 decision 8),
  [spec 0025](../../specs/0025-composition-entry.md)

## Context

A host composed Elarion with about twenty calls: the generated `services.AddElarion(configuration)` for the
modules, then one call per capability (`AddElarionValidation`, `AddElarionAuthorization`, `AddElarionResilience`
with the generated `Add{Assembly}ResiliencePolicies`, `AddElarionHandlerCaching`, `AddElarionScheduler`,
`AddElarionOutbox`, `AddElarionPostgreSqlAuditing`, `AddElarionPostgreSqlActorSnapshots`, `AddElarionSession`,
`AddElarionHttpJson`, `AddElarionOpenApi`), a delegate built from `ElarionBootstrapper.RegisterHandlers` handed to
every transport (`AddElarionJsonRpc(registerHandlers)`, `AddElarionMcp(metadata, registerHandlers, …)`; the first
registration built the dispatcher), the kernel-service method of ADR-0135, a branch for the build-time schema export,
and four or five calls on the application (`UseElarionCurrentUser`, `MapElarionEndpoints`, `MapElarionJsonRpc`,
`MapElarionMcp`, `MapElarionSession`, `MapOpenApi`). Generation needed `[assembly: UseElarion]` or one of a dozen
`[Generate…]` triggers, and the bootstrapper needed `[assembly: GenerateModuleBootstrapper]`.

The inventory in section 2 of the next-generation plan found that a forgotten call was rarely a clean error: a
missing capability registration failed when the first handler that needed it was resolved, a missing unit of work
was replaced silently by the in-memory one that `AddElarionIdempotency` registered as a side effect, a missing audit
trail left `[Auditable]` handlers unaudited, a missing `Elarion.Validation` package only warned (`ELVAL002`), and a
missing `UseElarionCurrentUser` made every caller anonymous. Two of these fail open.

## Decision

**One entry.** A host composes Elarion with three calls:

```csharp
builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("app"))
    .UseCurrentUser(user => user.UserIdClaimType = "sub")
    .UseAuthorization(grants => grants.GrantAll("admin")));

var app = builder.Build();
app.UseAuthentication();
app.UseElarion();
app.UseAuthorization();
app.MapElarion().RequireAuthorization();
```

- `AddElarion<TBuilder>(this TBuilder builder, Action<IElarionBuilder>? configure = null) where TBuilder :
  IHostApplicationBuilder` is generated, `internal`, in the namespace `Microsoft.Extensions.Hosting`, into the
  application's assembly. It calls `ElarionComposition.Compose(builder, configure, ElarionBootstrapper.Compose,
  buildProvider)`. The host passes the container's `BuildServiceProvider`, because Elarion core references the
  dependency-injection abstractions only.
- `Compose` runs the host's choices first, then the generated composition (every module, every referenced assembly's
  services, every package default), then the framework's own defaults (the handler sender, after-commit work, the
  error-contract monitor, the claims current user, authorization, the idempotency accessor, `TimeProvider`, and the
  scheduler when a module uses it), then registers the checks. A host composes once; a second call throws.
- `IElarionBuilder` (in `Elarion.Abstractions.Hosting`) carries the services, the configuration, the environment,
  the database the host named, `Uses(ElarionCapability)`, one options instance per type, and `CheckAtStart`.
- The options a host can give are extension methods on `IElarionBuilder`, all in the namespace
  `Microsoft.Extensions.Hosting`, so a host needs no `using` for them: `UsePostgreSql`, `UseSqlite`, `UseInMemory`,
  `UseDbContext<T>`, `UseCurrentUser`, `UseAuthorization`, `UseMcp` and `UseOpenApi`. The database is named once; a
  second, different database throws.
- `app.UseElarion()` adds the current-user middleware. `app.MapElarion()` returns one route group with the modules'
  routes, `/rpc` when the host serves JSON-RPC, `/session` (anonymous), and the routes packages contribute through
  `IElarionEndpointContributor` (the MCP endpoint, the OpenAPI document). It throws without `UseElarion` and when it
  is called twice.

**Package defaults.** A package that registers something publishes a type implementing `IElarionPackageDefaults`
(a static abstract `Register(IElarionBuilder)`) under
`[assembly: AssemblyMetadata("Elarion.Manifest.PackageDefaults.v1", "global::Namespace.Type")]`. The generated
composition calls every referenced package's default after the modules, sorted by type name, so a default reads
which capabilities the modules use and what the host chose. A default is idempotent, because a host may still call
the package's own registration method.

**Capability uses.** The module registration emits an `ElarionCapabilityUse` record per handler and capability
(validation, caching, resilience, idempotency, auditing, feature flags, transactions); the bootstrapper adds one per
module for JSON-RPC. `Uses` reads them, and the checks name the first handler that uses a capability without its
provider.

**Checks.** The composition refuses a host with a gap, once, with every gap in one message:

- When the provider is built: `ElarionServiceProviderFactory` reads the service collection before the container's
  own `ValidateOnBuild`, so the message is Elarion's sentence and not the container's first missing service. It
  refuses a host that names no database, a capability a composed module uses without its provider, and a required
  port of a composed module without exactly one implementation (ADR-0153).
- When the host starts, as the first hosted service: a SQL database without a connection string, and the checks
  packages add with `CheckAtStart` (a web host with an `IServer` that never called `MapElarion`). These read the
  built provider and touch no infrastructure.

A host that sets another container factory replaces the provider factory; the start check then says the same at
start.

**Three rules for every default.**

1. *No in-memory stand-in as a side effect.* `AddElarionIdempotency` no longer registers `InMemoryIdempotencyStore`
   or `InMemoryUnitOfWork`; `UseInMemory()` registers them, and a host names it the way it names a database.
   `Elarion.Messaging.InMemory` registers its own in-memory inbox store.
2. *A declared capability is never skipped silently.* A handler that declares one has its provider, or the host
   does not start. `ELVAL002` becomes an error.
3. *Nothing touches infrastructure before the first request.* `UsePostgreSql(null)` builds, so the schema export
   builds the host without the connection string and never connects; such a host refuses to start.

**Kernel services.** The service generator emits a `public static partial class
{RootNamespace}.ElarionAssemblyServices` with `Register(IServiceCollection)` in every assembly that has kernel
services or resilience policies, and announces it under `Elarion.Manifest.AssemblyServices.v1`. The composition
calls it for every referenced assembly, never gated. The resilience-policy generator fills its partial
`AddResiliencePolicies`. This replaces the public `Add{Assembly}ResiliencePolicies` and
`[GenerateKernelServiceRegistration]`; `ELSG021`, `ELSG022` and `ELSG023` are removed.

**The dispatcher** is built once, inside the entry. `RegisterHandlers`, `GetMcpMetadata`,
`GetClientCapabilityManifest` and `MapElarionEndpoints` become `internal` to the bootstrapper (the last emitted only
when `Elarion.AspNetCore` is referenced); `IsModuleEnabled`, `GetAllModuleNames` and `GetAllJsonTypeInfoResolvers`
stay public.

**Removed.** `AddElarionCurrentUser`, `UseElarionCurrentUser`, `AddElarionHandlerDispatcher`,
`AddElarionJsonRpc(registerHandlers)`, `AddElarionJsonRpcDispatcher(delegate)` and
`AddElarionMcp(metadata, registerHandlers, …)`. What remains is `AddElarionMcp(metadata, configure)` and a
parameterless `AddElarionJsonRpcDispatcher()`, which the package defaults call.

**Generation on reference.** `[assembly: UseElarion]`, every `[Generate…]` trigger and
`[assembly: GenerateModuleBootstrapper]` are removed. The generator runs in every assembly that references the
`Elarion` package; `<ElarionGeneration>false</ElarionGeneration>` turns it off for an assembly that references
Elarion for its types only. The bootstrapper goes to an application assembly: an executable (output kind console or
Windows application) that is not a test project (`IsTestProject`). `<ElarionBootstrapper>true|false</…>` overrides
the rule. The package's `buildTransitive/Elarion.targets` makes the three properties visible to the generator
(`CompilerVisibleProperty`). The bootstrapper is skipped when the compilation does not reference
`ElarionComposition`.

This answers the question of section 6 of the next-generation plan on decision 8: a test project gets no
bootstrapper and composes the host it tests; a tool executable that references Elarion gets one unless it sets
`ElarionBootstrapper=false`; a generator test in memory sets `build_property.ElarionBootstrapper=true`.

**Smaller choices.**

- *MCP.* `ServerName` defaults to the environment's `ApplicationName`; `UseMcp` sets it. The server exists when a
  composed module has an MCP operation.
- *Migrations* stay a host call, `AddElarionMigrations()`, registered before `AddElarion` so the migration plan
  starts before the outbox worker (hosted services start in registration order).
- *`UseDbContext<T>`* keeps the provider lambda, `(options, connection) => options.UseNpgsql(connection)`, which
  deviates from section 2 of the next-generation plan: Elarion references no EF Core provider, so the host names it.
  It requires a SQL database named before it.
- *OpenAPI* is served whenever the package is referenced, anonymous, at `/openapi/{documentName}.json`.
- *Telemetry.* JSON-RPC's activity source and meter are renamed from `"JsonRpc"` to `"Elarion.JsonRpc"`, so
  `"Elarion.*"` reaches every source and meter of the framework.

## Consequences

- A host's `Program.cs` holds its choices and nothing else; the Billing sample went from twenty registration calls
  to one entry with six options. Adding a package adds its default; there is no second step to forget.
- Every row of the table in section 2 of the next-generation plan is a refusal at build or start, with a sentence
  that names the handler, the module and the remedy, instead of a failure at the first call or no failure at all.
  The samples found one at once: Billing used idempotent handlers without an idempotency store, and now references
  `Elarion.Idempotency.PostgreSql`.
- An application that relied on the in-memory unit of work or idempotency store arriving as a side effect must
  call `UseInMemory()` or name a database.
- The generated surface shrinks to `AddElarion` and three public queries; the bootstrapper's other members are
  internal, so they no longer leak into a host's API.
- A package that registers something has two jobs: its own `Add…` method for a host that wants it, and its default.
  A default must be idempotent and must read only what the composition knows.
- The composition owns the container's validation through its provider factory. A host with a third-party container
  loses the build-time refusal and keeps the start-time one.
- Breaking for every host, every assembly that used a trigger attribute, and every consumer of the generated
  resilience-policy method or of a removed overload; the changelog lists the old call and its replacement.

## Rejected alternatives

- **Keep a call per capability, and add start checks.** The checks alone would close the fail-open rows, but the
  host would still list twenty calls whose order and presence it must know. The calls carry no choice the host makes.
- **Find packages by scanning the references at run time.** Reflection over loaded assemblies breaks trimming and
  NativeAOT and depends on what happens to be loaded. The generator reads the manifest of each reference at build
  time.
- **An attribute that opts the host in** (`[assembly: GenerateModuleBootstrapper]` kept). An executable that
  references Elarion is a host in every case but two, a test project and a tool, and both have a property.
- **A bootstrapper in test projects by default.** A test project references the host and would emit a second
  bootstrapper and a second `AddElarion` beside the host's; a test composes the host it tests.
- **The container's implementation in core.** `BuildServiceProvider` lives in `Microsoft.Extensions.DependencyInjection`,
  which core does not reference (ADR-0017); the generated entry passes it from the host, which does.
- **Only a start check built on `IServiceProviderIsService`.** It runs after the container's `ValidateOnBuild`, which
  in development throws first with the container's own message about the first missing service. The provider
  factory reads the service collection before that.
