---
type: Architecture Decision Record
title: "ADR-0186: The tenant context keeps only a tenant it found"
description: "The scoped TenantContext caches a tenant the resolver found for the rest of the scope, asks the resolver again after an answer of none, and drops what it found when the dispatch-scope rail seeds a different principal into the scope, because an HTTP operation shares its request scope with the application's middleware."
status: stable
---
# ADR-0186: The tenant context keeps only a tenant it found

- Status: Accepted
- Date: 2026-12-09
- Amends: [ADR-0075](0075-ambient-tenant-scoping.md) (the tenant is no longer resolved at most once per scope)
- Related: [ADR-0161](0161-the-operation-wire.md) (the operation wire runs in the request scope),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (`UseElarion()` seeds the request scope)

## Context

`TenantContext`, the default `ITenantContext`, asked its `ITenantResolver` once per scope and cached the answer,
including an answer of none. That was safe while every call ran in a scope of its own that the transport seeded before
anything read it: the JSON-RPC transport created a dispatch scope per call.

The operation wire runs an operation in the HTTP request scope (`HttpContext.RequestServices`), and so do
`[HttpEndpoint]` routes. The application's middleware shares that scope. A middleware ahead of `app.UseElarion()` that
provisions the signed-in user through an EF Core `SaveChangesAsync` makes the tenant save interceptor read the tenant
before `UseElarion()` seeds the principal into `ICurrentUser`, and before the tenant claim exists. The claim resolver
answers none, the context cached it, and every tenant-scoped write of that request failed with
`TenantScopeViolationException: no tenant is in scope` while every handler read a null tenant.

The same scope can also be seeded twice with different principals: a route group that authenticates with its own scheme
calls `SeedElarionCurrentUser()` after `UseElarion()` saw the default scheme's principal, and a connection's dispatch scope
is reused across messages while its identity is promoted. `ClaimsPrincipalCurrentUser` already drops its cached claims and
roles when a different principal is seeded; the tenant context did not.

## Decision

- **A tenant found is cached** for the scope, so every read of a request (the query filter's, the write stamp's, the
  handler's) gets one value and the resolver runs once.
- **None is not cached.** A read that finds no tenant asks the resolver again on the next read. This holds for every
  resolver: the claim resolver before the principal is seeded, a route-value resolver before routing ran, a resolver over
  a header that a middleware adds. `ITenantResolver` documents that it must answer none cheaply; the claim resolver looks
  at `ICurrentUser.IsAuthenticated` first.
- **A different principal starts over.** `AddElarionTenantScoping` registers a dispatch-scope initializer next to the
  current-user one. When the scope is seeded, it hands the captured `ClaimsPrincipal` to the scope's `TenantContext`,
  which drops the tenant it found when the principal is a different instance from the one seeded before. Seeding the same
  instance again keeps it: the operation endpoint seeds the request's principal a second time with its idempotency key.
- An explicit `Scope(tenantId)` and `SystemScope()` are not touched by either rule. A host that registers its own
  `ITenantContext` keeps its own caching; the initializer only talks to the default.

## Consequences

- Middleware ahead of `UseElarion()` may read tenant-scoped state without breaking the operations of its request. Work
  that needs the caller still belongs after `UseElarion()`; the hosting and multi-tenancy pages say that operations share
  the request scope with middleware.
- A request with no tenant asks the resolver on every read of the tenant. For the claim resolver that is a property read;
  a resolver that does real work for an answer of none pays it per read.
- A tenant can change within a scope in one case only, a different principal seeded into it. A `DbContext` that tracked
  another tenant's rows then fails closed in the save interceptor.

## Rejected alternatives

- **Reset on every seeding, whatever the principal.** Simpler, but the operation endpoint seeds the request scope a second
  time for its idempotency key, so the resolver would run again in every idempotent call, and a resolver's answer could
  change between the middleware's read and the handler's for no reason the request gave.
- **Only reset when the principal changes, and keep caching none.** It fixes the claim resolver, but not a resolver whose
  input appears later in the same principal's request (a route value after routing).
- **Seed the scope earlier, before any application middleware.** The framework does not own middleware order, and the
  principal is not known before authentication.
- **A fresh dispatch scope per operation**, as the JSON-RPC transport did. It would hide the middleware's state from the
  handler, the `DbContext` and SQL session included, and the operation wire runs in the request scope so that the request's
  unit of work and current user are the handler's (ADR-0161).
