---
type: Plan
title: "Plan 0014: handler defaults"
description: "How spec 0014 is built: the operation's name, resource and kind computed once in the generators, the implicit requirement in the authorization decorator and gate, the grants and the start warning, application calls, the catalog groups and the manifest's kind, the cache and audit defaults, and the test seams."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T12:00:00Z }
status: stable
---
# Plan 0014: handler defaults

How [spec 0014](0014-handler-defaults.md) is built. The decision and its rejected alternatives are in
[ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md). Built on 2026-12-06 in
one change, on the branch `feat/handler-defaults` cut from `feat/next-gen`.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `[RequireAuthenticated]`; the grants on `AuthorizationOptions`; `Queries`/`Commands` on `IPermissionCatalog` and `PermissionCatalogModule`; `IAuditScope.SetResourceId`; `[ElarionAuthorizationDefaults]` removed |
| `src/Elarion` | `ApplicationCall` and `ApplicationCallDecorator`; the operation permission on `AuthorizationDecorator`, `AuthorizationGate` and `StreamAuthorizationDecorator` (through `HandlerAuthorizationRequirements`); `ClaimsPermissionChecker` asks the grants; `PermissionGrantStartupCheck`; the catalog's groups; the audit decorator's default resource; `InMemoryScheduler` runs a job as an application call |
| `src/Elarion.Generators` | `OperationDefaults` (name, resource, kind, whether a handler takes the implicit requirement); the handler, stream and actor generators pass the operation permission or emit `ApplicationCallDecorator`; the cache defaults; `PermissionDiscovery.ResolveOperationPermissions` feeds the catalog and the manifest; the manifest's permission entry carries the kind; the client metadata and the error contract know the implicit requirement |
| `samples/` | Billing's handlers lose their permissions and cache tags; every host gets its grant line; EdgeTelemetry gains a device-key sign-in so its callers are authenticated |

## The operation, computed once

`OperationDefaults` holds the rules every generator shares: the name (`[Handler]` or the module-prefixed inferred
name, the RPC map's rule), the resource (the prefix up to the last dot), the kind (`IQuery` or not), whether the
response can refuse (`IResultFailureFactory<TResponse>`), and `TakesImplicitRequirement`. The resources with
`[Reads]`/`[Writes]` come from `RpcMethodEmission.ReadResources(...).Resolve(name)`, the same resolution the client
uses for invalidation, so cache tags and the client's resources cannot drift.

## Authorization

- The generator decides at compile time. A handler that takes the implicit requirement gets the authorization
  decorator with `operationPermission: "<name>"` and an admission gate with the same name. A handler that declares a
  requirement gets the decorator as before. An `[AllowAnonymous]` handler or an event consumer gets
  `ApplicationCallDecorator` instead, a non-`Result` handler nothing.
- `HandlerAuthorizationRequirements.Resolve` adds the operation permission and the authentication gate to the
  requirements, unless `ApplicationCall.IsActive`. The decorator calls the inner handler directly when nothing is
  left to check, and begins an application call around an admitted call.
- `ApplicationCall` is an `AsyncLocal<bool>` scope. Actor relays are generated with `RunsAsApplicationCall`, and the
  scheduler begins one around each run.
- The grants are data on `AuthorizationOptions`; `ClaimsPermissionChecker` answers
  `IsAuthenticated && (IsGranted || HasClaim)`. `AddElarionAuthorization` records whether a checker was registered
  before it and registers `PermissionGrantStartupCheck` as a hosted service.
- `ELSG013` covers a singleton that takes the implicit requirement, since the check reads the scoped user.

## The catalog

`PermissionDiscovery.ResolveOperationPermissions` resolves the handler candidates against the compilation and
returns a `PermissionGuard` per implicit permission, marked `IsImplicit` (never `ELPERM001`) and with its kind. The
catalog generator merges them with the declared ones, emits `Queries`/`Commands` per module, at the top of
`ElarionPermissions` and on each resource class (skipping a verb that would collide with a group name). The
manifest's permission entry gains an optional fourth field, `q` or `c`, so the catalog of a host built from several
assemblies groups by kind too.

## Cache and audit

`ParseCacheable` falls back to the resources when the attribute names no tag; `ValidateTags` reports `ELCACHE002`
when both are empty. `ParseCacheInvalidation` returns an implicit `CacheInvalidationInfo` for a command that can
refuse and is not cacheable, a singleton or an event consumer. The emitter wraps the implicit decorator in
`sp.GetService<IHandlerCache>() is { } __cache`. `AuditDecorator` passes the operation's resource as the scope's
default type; `AuditScope.SetResourceId` fills the id and keeps that type.

## Tests

| Spec scenarios | Tests |
|---|---|
| A handler that declares nothing requires its operation's permission | `AuthorizationDecoratorTests` (`OperationPermission_*`), `AuthorizationGeneratorTests`, `StreamHandlerRegistrationGeneratorTests`, `ModuleBootstrapperTransportTests` |
| A host grants permissions in one line | `PermissionGrantTests` |
| The catalog lists the operations' permissions | `PermissionCatalogGeneratorTests`, `ElarionManifestGeneratorTests` |
| Calls the application makes are not checked against the caller | `AuthorizationDecoratorTests` (application calls), `AuthorizationGeneratorTests` (event consumers), `InMemorySchedulerTests` |
| The operation's resource is the default for cache and audit | `CacheDefaultsGeneratorTests`, `AuditDecoratorTests` |
| FR-018 | the sample test projects (Billing, LiveQuotes, EdgeTelemetry) |

## Documentation with the code

The published pages Authorization, Caching, Auditing, Decorator pipelines, the TypeScript client and schema
generation pages, the attribute and diagnostic references; `CHANGELOG.md` with a migration note; `GLOSSARY.md`
(operation resource, application call, permission grant); row D of Next generation marked as built, without
decision 11.
