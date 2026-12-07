---
type: Plan
title: "Plan 0025: the composition entry"
description: "How spec 0025 is built: the builder contract and the composition in core, the package defaults and their manifest key, capability uses, the provider factory and the start check, the generated entry and assembly services, generation on reference, the ASP.NET request half, the removed surface, the samples and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: draft
---
# Plan 0025: the composition entry

How [spec 0025](0025-composition-entry.md) is built. The decision and its rejected alternatives are in
[ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md). Built on 2026-12-07.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Hosting/`: `IElarionBuilder`, `ElarionDatabase` and `ElarionDatabaseKind`, `ElarionCapability` and `ElarionCapabilityUse`, `IElarionPackageDefaults`; `UseElarionAttribute` and every `Generate…Attribute` removed |
| `src/Elarion` | `Hosting/`: `ElarionComposition` (`Compose`, the framework defaults, `RequirePort`, `DeclareExtensionPoint`), `ElarionBuilderExtensions` (`UseInMemory`, `UseAuthorization`, `UseCurrentUser`), `ElarionStartCheck`, `ElarionServiceProviderFactory`, `ElarionPort`; `AddElarionInMemoryStores`; `AddElarionIdempotency` no longer registers in-memory stores; `buildTransitive/Elarion.targets`; `AddElarionHandlerDispatcher` removed |
| `src/Elarion.Generators` | `ElarionBuildProperties` (generation and bootstrapper rules), `HostReferences` (assembly services, package defaults and ports of every reference), `AssemblyServices` (the `ElarionAssemblyServices` class); the bootstrapper emits `Compose` and the entry, its other members internal; module registration emits capability uses; the resilience-policy generator fills the partial method; `ELSG021`–`023` removed; `ELVAL002` an error; `ELPIPE007` reworded |
| package defaults | `ValidationPackageDefaults`, `CachingPackageDefaults`, `PostgreSqlCachingPackageDefaults`, `ResiliencePackageDefaults`, `OutboxPackageDefaults`, `PostgreSqlIdempotencyPackageDefaults`, `PostgreSqlAuditingPackageDefaults`, `PostgreSqlActorsPackageDefaults`, `AspNetCorePackageDefaults`, `McpPackageDefaults`, `OpenApiPackageDefaults` |
| option methods | `UsePostgreSql` (`Elarion.Sql.PostgreSql`), `UseSqlite` (`Elarion.Sql.Sqlite`), `UseDbContext<T>` (`Elarion.EntityFrameworkCore.UnitOfWork`), `UseMcp` (`Elarion.AspNetCore.Mcp`), `UseOpenApi` (`Elarion.AspNetCore.OpenApi`), all in `Microsoft.Extensions.Hosting` |
| `src/Elarion.AspNetCore` | `Hosting/`: `UseElarion`, `MapElarion`, `ElarionEndpointMap`, `IElarionEndpointContributor`; `UseElarionCurrentUser` and `AddElarionCurrentUser` removed |
| `src/Elarion.JsonRpc` | the delegate overloads removed, `AddElarionJsonRpcDispatcher()` parameterless; `JsonRpcTelemetry` names `Elarion.JsonRpc` |
| `src/Elarion.AspNetCore.Mcp` | `AddElarionMcp(metadata, configure)`; references `Elarion.AspNetCore` for the endpoint contributor; the server name defaults to the application's |
| `src/Elarion.Messaging.InMemory` | registers its own in-memory inbox store |
| `samples/*` | every host rewritten to the entry; `samples/Directory.Build.targets` imports the package's targets, because the samples reference the generator as a project; Billing references `Elarion.Idempotency.PostgreSql` |
| `tests/Elarion.Tests` | `Hosting/CompositionEntryTests.cs`, `Hosting/RequiredPortTests.cs`, and the generator tests moved from trigger attributes to build properties |

## The composition

- `Compose` creates the builder, runs the host's `configure`, then the generated `ElarionBootstrapper.Compose`, then
  the framework defaults (each a `TryAdd`, deferring to what a package or the host registered), then registers the
  start check as the first hosted service and the provider factory.
- The generated `Compose` registers, in order: the module switch check, the migration streams, the JSON contexts,
  the modules and their parts (switch-gated, as before), the resource filters, the assembly services of every
  reference and of the host, the handler dispatcher once with the session operation, the session, the MCP metadata,
  the endpoint map, the JSON-RPC capability use per module, the ports of every composed module, and last every
  package default, sorted by type name.
- `Uses(capability)` reads the `ElarionCapabilityUse` instances in the service collection; the framework's
  `Scheduling` use comes from the modules' job descriptors.

## The checks

- `ElarionStartCheck.CompositionGaps` reads the service collection only: the database, the providers of the
  capabilities used (one gap per capability, naming the first handler and the count of the rest), and the required
  ports (ADR-0153). A missing unit of work is the database gap's to say when no database is named.
- `ElarionServiceProviderFactory.CreateServiceProvider` refuses on any gap, then calls the `buildProvider` delegate
  the generated entry passes (`(services, validate) => services.BuildServiceProvider(new ServiceProviderOptions {
  ValidateScopes = validate, ValidateOnBuild = validate })`), with `validate` true in development.
- `ElarionStartCheck.StartAsync` repeats the composition gaps (for a host with another container factory), adds the
  connection-string gap and runs every `CheckAtStart` delegate.

## Generation on reference

- `ElarionBuildProperties.GenerationEnabled` replaces `HasTrigger` in every generator: on unless
  `build_property.ElarionGeneration` is `false`.
- `ElarionBuildProperties.EmitsBootstrapper`: generation on, and `ElarionBootstrapper` is `true`, or it is unset and
  the output kind is an executable and `IsTestProject` is not `true`; skipped when `ElarionComposition` is not in
  the compilation.
- `ELPIPE007` now reads "this assembly gets no bootstrapper, because it is no application assembly".

## Tests

| Scenario | Test |
|---|---|
| One entry, every capability registered | `Hosting/CompositionEntryTests.cs`; the Billing, EdgeTelemetry, LiveQuotes and TimeTracking sample tests |
| `AddElarion` twice, `MapElarion` without `UseElarion` or twice | `Hosting/CompositionEntryTests.cs` |
| Session and OpenAPI anonymous under `RequireAuthorization` | `Hosting/CompositionEntryTests.cs`; Billing's tests |
| A capability without its provider (caching, resilience, idempotency, auditing, feature gate) | `Hosting/CompositionEntryTests.cs`, one test per capability |
| No database, no silent in-memory unit of work | `Hosting/CompositionEntryTests.cs` |
| Authorization without grants | `Hosting/CompositionEntryTests.cs` |
| `ELVAL002` as an error | the validation generator tests |
| The current user under `UseElarion`; a web host that never maps | `Hosting/CompositionEntryTests.cs` |
| `UsePostgreSql(null)` builds and refuses at start | `Hosting/CompositionEntryTests.cs`; Billing's schema export |
| `UseInMemory()` | `Hosting/CompositionEntryTests.cs`; the LiveQuotes and EdgeTelemetry tests |
| Generation and bootstrapper rules | the bootstrapper generator tests, with `build_property.ElarionBootstrapper` and `ElarionGeneration` |
| Kernel services and resilience policies of a reference | the service-registration and resilience-policy generator tests |
| Package defaults after the modules | `Hosting/CompositionEntryTests.cs` |
| `Elarion.JsonRpc` names | the JSON-RPC telemetry tests |

SC-001 is the samples' builds and tests; SC-003 is Billing's `rpc-schema.json` export, unchanged.
