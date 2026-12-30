---
type: Architecture Decision Record
title: "ADR-0240: A client event topic can be cut per tenant"
description: "A topic declares [PerTenant]; its subscribers get the scope of their tenant, or of no tenant, which the server derives from the request as it derives the user, and a publish that names no tenant is refused; rejected are a subscription authorizer per topic, a tenant as a resource key, and a topic that only works without tenants."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-19T21:00:00Z }
status: stable
---
# ADR-0240: A client event topic can be cut per tenant

- Status: Accepted (2026-12-19)
- Date: 2026-12-19
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (a topic is cut by the store, `[PerStore]`, and asks no permission of its own)
- Amends: [ADR-0043](0043-client-events.md), where it lists the audiences of a publish
- Amended by: [ADR-0326](0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md) (a topic can ask a
  permission of a subscriber in no tenant)
- Related: [ADR-0075](0075-ambient-tenant-scoping.md) (the tenant of a scope),
  [spec 0085](../../specs/0085-client-events-per-tenant.md) (what it must do),
  [spec 0082](../../specs/0082-operating-jobs.md) (following a job, FR-028, the first topic that needs it)

## Context

A client event has three audiences: everyone who may subscribe to the topic (`Global`), one user (`User`), and the
subscribers of a resource key (`Resource`). The topic's permission is checked when a client subscribes. Nothing in
client events knows a tenant.

The Jobs module must tell a page that a job changed, "to subscribers who may read the job" (spec 0082, FR-028). The
rule for reading a job is: a caller in a tenant reads the jobs of its tenant, and a caller in no tenant reads every
job of the store. With the three audiences that exist this cannot be said:

- `Global` with the permission `jobs.get` sends every tenant's job ids, names and progress to every holder of the
  permission in every tenant.
- A resource key `tenant:{id}` with `[AllowAnyResource]` lets a caller in tenant A subscribe to `tenant:B`. The
  attribute says that the key is a routing key and no entitlement.
- A resource key through `IClientEventSubscriptionAuthorizer` would work, but an application has one authorizer. A
  module that registers it takes the application's place or loses its own, and every page would have to send its
  tenant as a parameter.

The same holds for every module with tenant data that wants to tell its pages to query again, so this is not a
problem of jobs.

## Decision

1. **The tenant is a scope of its own, and the server derives it.** `ClientEventScope.Tenant(tenantId)` names the
   subscribers in one tenant, `ClientEventScope.NoTenant` those in none. Neither can be asked for by a client: the
   resolver takes the tenant from the tenant context of the request that opens the stream, as it takes the user for
   `User`.
2. **A topic opts in with `[PerTenant]`.** A subscription to such a topic without a resource resolves to the caller's
   tenant scope (or `NoTenant`) and the caller's user scope. It never resolves to `Global`. A topic without the
   attribute resolves as before.
3. **A publish that names no tenant is refused.** `Global` on a per-tenant topic throws, and so does a tenant scope
   on a topic that is not per tenant. A habit carried over from other topics therefore fails at the first call and
   does not leak or vanish.
4. **Those outside the tenants are told only when the publisher says so.** An event for tenant A reaches the
   subscribers in tenant A. A module whose callers outside the tenants see every tenant's records, as the Jobs
   module's do, publishes for `NoTenant` as well. The registry keeps its exact match of topic and scope.
5. **`[PerTenant]` cannot be combined with `[AllowAnyResource]`.** A routing key that all tenants share would cross
   them. A resource subscription on a per-tenant topic goes through the application's authorizer, which runs in the
   request's scope and can check the tenant itself.
6. **Without multi-tenancy everyone is in no tenant.** A module can declare its topic per tenant and publish for no
   tenant in a host that has none, without asking which kind of host it runs in.

## Consequences

- A module with tenant data publishes in one line and needs neither an authorizer nor a resource key.
- The subscribe-time check stays what ADR-0043 calls it, a projection for the page and not the security boundary:
  the data is read through handlers with their own gates. The tenant scope removes the leak of the hint itself, which
  matters because a hint carries ids and a light payload.
- A module that wants its operators outside the tenants told publishes twice for a tenant's record. On PostgreSQL that
  is two notifications. A module that publishes often has to bound that itself; the Jobs module merges its changes
  (plan 0082).
- `Elarion.ClientEvents` reads the tenant context when one is registered. It takes no dependency on a tenancy
  package: the contract is in `Elarion.Abstractions`.
- The tenant of a stream is fixed when it opens. A page that changes its tenant opens a new stream, as it does when
  the user changes.
- Two more scope kinds are in the wire form of the broadcast across nodes. A node of an older build that receives one
  cannot deliver it, so a rolling deployment loses such events until every node is new. A client event may be lost by
  definition, and no topic of an older build is per tenant.

## Rejected alternatives

- **A subscription authorizer per topic**, declared like a subscription observer. It keeps the tenant in a resource
  key, so every page sends its own tenant, a caller in no tenant needs a wildcard key, and a module must bring an
  authorizer to say what the framework already knows.
- **The tenant in the resource key with `[AllowAnyResource]`.** It is the leak described above with a safer look.
- **A global authorization rule that checks the tenant.** The rule gets no resource at subscribe time, and delivery
  is not an authorization at all: it would have to filter each event for each subscriber.
- **Delivering a tenant's events to subscribers in no tenant by default.** It makes every per-tenant topic visible to
  whoever signs in outside the tenants, which is right for jobs and wrong for a tenant's invoices. The publisher
  knows which it is.
- **Every topic per tenant as soon as the host has tenants.** It changes the audience of topics that exist, among
  them topics whose events belong to no tenant, such as a maintenance notice.
- **Following jobs only in hosts without tenants.** It leaves the requirement unmet exactly where an operator page
  is shared by many customers.
