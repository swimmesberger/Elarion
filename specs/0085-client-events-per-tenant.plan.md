---
type: Plan
title: "Plan 0085: client events per tenant"
description: "How spec 0085 is built: two scope kinds that the subscription resolver derives from the tenant context, a flag on the topic that the registration carries, and a check in the publisher; the registry's exact match of topic and scope stays as it is."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-19T21:00:00Z }
status: stable
---
# Plan 0085: client events per tenant

Builds [spec 0085](0085-client-events-per-tenant.md). The decision and its alternatives are in
[ADR-0240](../docs/decisions/0240-a-client-event-topic-can-be-cut-per-tenant.md).

## What changes

| Part | Where |
|---|---|
| `ClientEventScopeKind.Tenant` and `.NoTenant`, `ClientEventScope.Tenant(id)` and `.NoTenant`, `PerTenantAttribute` | `Elarion.Abstractions/ClientEvents` |
| the topic's flag in the registration and the manifest entry; `PerTenant()` on the topic options | `Elarion.ClientEvents` |
| the resolver: for a per-tenant topic, `Tenant(id)` or `NoTenant` in place of `Global`, from the optional `ITenantContext` of the request scope | `Elarion.ClientEvents` (`ClientEventSubscriptionResolver`) |
| the publisher: refuses `Global` on a per-tenant topic, and the two new kinds on any other | `Elarion.ClientEvents` (`ClientEventPublisher`) |
| the wire form of a scope in the broadcast across nodes | `Elarion.ClientEvents.PostgreSql`, if it writes the kind |
| the generator reads `[PerTenant]` and reports it beside `[AllowAnyResource]` | `Elarion.Generators` |

The registry keeps its exact match of topic and scope, so delivery costs what it costs today.

## Choices

1. **A caller in the system scope counts as in no tenant.** A request is not in the system scope; the rule exists
   for a stream opened by the application itself.
2. **The publisher is checked, not only the subscriber.** A publish to everyone on a per-tenant topic would reach
   nobody in a tenant, which looks like a lost event; an exception says what is wrong (FR-006).
3. **`[PerTenant]` beside `[AllowAnyResource]` is refused** (FR-008). Cutting the key per tenant is possible later,
   and until then the pair would be a leak that looks safe.
4. **The tenant id is the string of `ITenantContext.TenantId`,** compared ordinally, as the job store keeps it.

## Tests

- The resolver: a caller in tenant A, in tenant B, in no tenant, in a host without multi-tenancy; a subscribe
  request that carries a tenant-like resource changes nothing.
- The publisher: each refusal, with its message.
- Delivery: two subscribers in two tenants and one in none, three publishes, each received by exactly one.
- Two nodes on PostgreSQL: the same across the broadcast.
- The generator: the flag in the registration, and the diagnostic for the refused pair.
- A topic that is not per tenant: the existing tests stay green unchanged.

## Decided while building

- **The flag is in the registration, not in the topic manifest.** The manifest holds what the schema export needs, and
  no client needs to know that a topic is per tenant (FR-011).
- **The options pair is refused where the topic is added,** at `AddElarionClientEvents`, and again by the catalog for
  a topic built by hand. The generator withholds a refused contract's topic, as it does for `ELCEV002`.
- **Every refusal is an `InvalidOperationException`,** the type the publisher already throws for an unregistered
  contract, and is raised before the event is serialized.
- **The tenant is read once per subscribe,** from the optional `ITenantContext` of the resolver's scope: the request
  scope for a stream, the dispatch scope seeded with the connection's principal for connections. No context, the
  system scope and an empty tenant id all give `NoTenant`. Plan choice 1 is a rationale, not a limit: the resolver
  honours the system scope wherever it meets one.
- **An unresolved tenant is no tenant.** `ITenantContext` cannot tell an operator outside every tenant from a user
  whose tenant the resolver did not find, so such a user receives what is published for `NoTenant`. This is the rule
  the Jobs module's operations already follow for reading, so the event shows nothing the operations would not. The
  page tells a host where every user belongs to a tenant to refuse a request whose tenant is not found.
- **The wire form only adds kinds 3 (`Tenant`) and 4 (`NoTenant`).** A node of an older build, and a new node for a
  kind it does not know, logs a warning and drops that one event; the listener's message says the kind may come from
  a newer build.

## Not decided yet

- Whether a resource key should be cut per tenant by the framework, so that a routing key can be used on a
  per-tenant topic.
