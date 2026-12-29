---
type: Specification
title: "Spec 0085: client events per tenant"
description: "A client event topic can be declared per tenant: a subscriber in a tenant receives only what was published for that tenant, the tenant comes from the request and never from the client, and a publish that names no tenant is refused, so a module with tenant data can tell its pages to query again without telling another tenant."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-19T21:00:00Z }
status: stable
---
# Spec 0085: client events per tenant

## Intent

A [client event](../GLOSSARY.md) tells a page to query again. Today a topic reaches every subscriber who holds its
permission (`ClientEventScope.Global`), one user, or the subscribers of a resource key. None of the three is a tenant:
in a host where tenants share the application, a module that publishes "this record changed" to everyone tells every
tenant that a record of another tenant exists, with whatever the event carries. A module with tenant data therefore
cannot use a client event without building its own scope out of resource keys and an authorizer, and an application
has only one such authorizer.

With this change a topic is declared **per tenant**. A subscriber in a tenant then receives what was published for
that tenant and nothing else, and the tenant is taken from the request that opens the stream, as the user is. The
first topic that needs it is the one that follows a durable job ([spec 0082](0082-operating-jobs.md), FR-028).

```csharp
[ClientEvent("invoices.changed"), PerTenant, RequirePermission("invoices", "read")]
public sealed record InvoiceChanged : IClientEvent {
    public required Guid InvoiceId { get; init; }
}

await events.PublishAsync(new InvoiceChanged { InvoiceId = id }, ClientEventScope.Tenant(tenantId), ct);
```

## User scenarios

### A page of one tenant is told about its tenant's changes only (P1)

Two tenants use the same application, and a user of each has the invoice list open.

- **Given** a per-tenant topic and a subscriber in tenant A, **when** an event is published for tenant A, **then** the
  subscriber receives it.
- **Given** the same subscriber, **when** an event is published for tenant B, **then** the subscriber receives
  nothing, on the node that published and on every other node.
- **Given** a client that tries to subscribe for another tenant, **when** it opens the stream, **then** it has no way
  to say so: the subscription is that of the tenant its request belongs to.
- **Given** a subscriber without the topic's permission, **when** it subscribes, **then** the topic answers as one
  that does not exist, as before this change.

### An operator outside every tenant follows the application (P1)

A host operator signs in outside every tenant and watches work that belongs to no tenant, or to all of them.

- **Given** a per-tenant topic and a subscriber in no tenant, **when** an event is published for no tenant, **then**
  the subscriber receives it.
- **Given** the same subscriber, **when** an event is published for tenant A only, **then** the subscriber receives
  nothing: the publisher decides whether those outside the tenants are told as well.
- **Given** a host without multi-tenancy, **when** a module publishes on a per-tenant topic for no tenant, **then**
  every subscriber with the permission receives it.

### A mistake fails closed (P2)

A developer publishes on a per-tenant topic and forgets the tenant.

- **Given** a per-tenant topic, **when** an event is published to everyone, **then** the publish is refused with an
  error that names the topic and the two scopes it takes.
- **Given** a topic that is not per tenant, **when** an event is published for a tenant, **then** the publish is
  refused, since no subscriber could ever receive it.
- **Given** a contract that is per tenant and also lets any caller name a resource, **when** the application is
  built, **then** the build reports it: a routing key that all tenants share would cross them.

### An event for all tenants asks for a permission (P1)

A module tells the people who work for the whole application about every tenant's records, by publishing for no tenant.

- **Given** a topic that names a permission for it, **when** a person whose sign-in names no tenant opens a stream with that topic
  and another one, **then** the stream opens, the other topic is told, and nothing arrives of the first.
- **Given** a person who holds the permission, **when** they open the same stream, **then** they receive what is published for no tenant.

## Requirements

- **FR-001**: A client event contract MUST be declarable as per tenant with `[PerTenant]`, and a topic registered by
  options with `PerTenant()`.
- **FR-002**: `ClientEventScope.Tenant(tenantId)` MUST name the subscribers of a per-tenant topic who are in that
  tenant, and `ClientEventScope.NoTenant` those who are in none.
- **FR-003**: A subscriber of a per-tenant topic who is in a tenant MUST receive the events published for that tenant,
  for its own user and for a resource it was authorized for, and MUST NOT receive an event published for another
  tenant or for no tenant.
- **FR-004**: A subscriber of a per-tenant topic who is in no tenant MUST receive the events published for no tenant (unless FR-014
  says otherwise), for its own user and for a resource it was authorized for, and MUST NOT receive an event published for a tenant.
- **FR-005**: The tenant of a subscription MUST be the tenant of the request that opens the stream, and MUST hold for
  the life of that stream; no parameter of the subscribe request MUST be able to name a tenant.
- **FR-006**: A publish to `ClientEventScope.Global` on a per-tenant topic MUST be refused with an error that names
  the topic.
- **FR-007**: A publish to a tenant's scope or to `ClientEventScope.NoTenant` on a topic that is not per tenant MUST
  be refused with an error that names the topic.
- **FR-008**: A contract that declares both `[PerTenant]` and `[AllowAnyResource]` MUST be reported by the build, and
  the same pair in the topic options MUST be refused at start.
- **FR-009**: In a host without multi-tenancy every subscriber of a per-tenant topic MUST count as in no tenant.
- **FR-010**: Events of the two new scopes MUST reach subscribers on every node wherever the host broadcasts client
  events across nodes, and interest in them MUST be answered as for the other scopes.
- **FR-011**: A topic that is not per tenant MUST behave as before this change, and a client MUST subscribe to a
  per-tenant topic as to any other.
- **FR-012**: The permission and role requirements of a topic MUST be checked at subscribe time as before, for a
  per-tenant topic too.
- **FR-013**: The published page on client events MUST say when a topic is per tenant, who receives what, that the
  subscribe-time check is not the security boundary, and how to tell those outside the tenants as well.
- **FR-014**: A per-tenant topic MUST be able to name a permission, `[PerTenant(AllTenantsPermission = "…")]` or
  `PerTenant("…")`. In a host with tenants a subscriber in no tenant who does not hold it MUST NOT receive what is published for no
  tenant, and MUST still receive the events for their own user; the subscription MUST NOT be refused for it, unless
  nothing is left to observe. In a tenant, in the system scope and in a host without tenants the permission MUST NOT be asked for.

## Success criteria

- **SC-001**: A module with tenant data tells its pages to query again in one line, without an authorizer and
  without a resource key.
- **SC-002**: No subscriber ever receives an event that was published for another tenant.
- **SC-003**: An application that declares no per-tenant topic notices no change.

## Out of scope

- A resource key that is cut per tenant. A resource subscription on a per-tenant topic is decided by the application's
  subscription authorizer, as before.
- A subscriber outside the tenants who receives every tenant's events without the publisher sending them. The
  publisher sends for no tenant as well when it wants that.
- Several subscription authorizers, or one per topic.
- A stream that changes its tenant while it is open. The page opens a new stream.
- Ordered streams and actor-fed topics: their audience is decided where they are declared.

## Decisions

- [ADR-0043](../docs/decisions/0043-client-events.md): client events.
- [ADR-0240](../docs/decisions/0240-a-client-event-topic-can-be-cut-per-tenant.md): the tenant is a scope the server
  derives; the alternatives that were rejected.
- [ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md): the permission of FR-014, and
  why its lack is silent.
