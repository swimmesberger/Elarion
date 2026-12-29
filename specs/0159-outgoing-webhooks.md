---
type: Specification
title: "Spec 0159: Outgoing webhooks"
description: "A module declares events for the outside, users register endpoints and choose events, and each endpoint gets every event it chose, signed after Standard Webhooks, with retries, a replay and an end for endpoints that are gone."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Spec 0159: Outgoing webhooks

## Intent

The customers of an application want their own systems to hear what happened in it. Elarion has [integration
events](../docs/capabilities/events/index.mdx) for the inside and [client events](../docs/capabilities/events/client-events.mdx) for open
pages, and nothing for a server of somebody else. After this change a module declares a webhook event and publishes it like a client event.
The package `Elarion.Webhooks` keeps the endpoints users enter, sends each event to those that chose it, signs it, tries again, and shows
what was sent. It calls no address inside the application's own network.

```csharp
// The contract with the outside: only what a customer may know.
[WebhookEvent("invoice.paid", Description = "An invoice was paid in full.")]
[RequirePermission("invoices", Verbs.Read)]                 // asked when somebody chooses the event for an endpoint
public sealed record InvoicePaidWebhook : IWebhookEvent {
    public required Guid InvoiceId { get; init; }
    public required string Number { get; init; }
    public required DateTimeOffset PaidAt { get; init; }
}

[ConsumeEvent]
public sealed class PublishInvoicePaid(IWebhookPublisher webhooks) : IHandler<InvoicePaid> {
    public async ValueTask<Result> HandleAsync(InvoicePaid e, CancellationToken ct) {
        await webhooks.PublishAsync(new InvoicePaidWebhook { InvoiceId = e.InvoiceId, Number = e.Number, PaidAt = e.PaidAt }, ct);
        return Result.Success();
    }
}
```

```http
POST /hooks/acme HTTP/1.1
webhook-id: 0193f2c4-7a31-7c55-9d0e-6b1f4f0a2b11
webhook-timestamp: 1798477200
webhook-signature: v1,K5oZfzN95Z9UVu1EsfQmfVNQhnkZ2pj9o9NDN/H/pI4=

{"type":"invoice.paid","timestamp":"2026-12-28T17:00:00Z","data":{"invoiceId":"…","number":"2026-0117","paidAt":"…"}}
```

## User scenarios

### A customer gets events (P1)

- Given an endpoint that chose `invoice.paid`, when an invoice is paid, then it gets one signed `POST`, and the public libraries of Standard
  Webhooks accept the signature.
- Given one instance that serves several tenants, when an event of one is sent, then the endpoints of the others do not get it.
- Given a command that rolls back, when it published an event, then nobody gets it.
- Given two endpoints of which one is down, when an event is published, then the other gets it once and at once.
- Given an endpoint that is down for a day, when it is back, then it gets the events of that day, each with the id of its first attempt.
- Given a module that adds an event type, when it is deployed, then no endpoint gets it before somebody chooses it.
- Given a module that is switched off, when a user lists the event types, then those of the module are not there, and nothing of it is sent.

### A user manages endpoints (P1)

- Given a user with the permission, when they create an endpoint, then they see its secret once and never again.
- Given a user who may not read invoices, when they choose `invoice.paid`, then it is refused.
- Given an endpoint that gets `invoice.paid`, when a user who may not read invoices changes its URL or its secret, switches it on or
  replays, then it is refused; they can switch it off.
- Given the same user, when they open a delivery of `invoice.paid`, then they see its state and not its body.
- Given two tenants in one instance, when a user of one asks for an endpoint of the other, then there is none.
- Given an endpoint in use, when its secret is changed, then the receiver can check with the old and with the new one for 24 hours.
- Given an endpoint that is off or has a thousand deliveries waiting, when the user sends a test, then they see within seconds what their
  server answered.
- Given an endpoint with deliveries that wait, when the user deletes it, then nothing more is sent to it.

### The URL is no way into the network (P1)

- Given `https://localhost/`, `https://10.0.0.5/` or a name that answers a private address, when a user enters it, then it is refused.
- Given a name that was public when it was entered and answers `127.0.0.1` now, when an event is sent, then no connection is made.
- Given a receiver that answers with a redirect to an internal address, when an event is sent, then the redirect is not followed.
- Given a host whose receivers are in its own network, when it names that network in the configuration, then they are called.
- Given a name of the inner network and one that does not exist, when a user enters each, then both get the same answer.
- Given a receiver that answers with a page, when a user looks at the delivery, then they see the status and nothing of the page.

### One slow or dead endpoint does not disturb the others (P1)

- Given an endpoint that is down with ten thousand deliveries waiting, when an hour passes, then it got twenty calls at most, and no
  delivery used up an attempt while it waited.
- Given twenty endpoints that answer after fourteen seconds, each with a thousand deliveries waiting, when an event is published for another
  one, then that one gets it within fifteen seconds.
- Given a receiver that answers `429` with `Retry-After: 120`, when it does, then the next call comes after two minutes, and the delivery
  used up no attempt.

### An endpoint that is gone comes to an end (P2)

- Given a receiver that answers `410`, when it does, then the endpoint is off, and the application is told.
- Given an endpoint that fails again and again for five days without a success, when the next call fails, then the endpoint is off, and the
  application is told.
- Given an endpoint that gets one event a week, when one failed last week and the next one fails too, then the endpoint stays on.
- Given an endpoint that was switched on again, when the user replays since Monday, then it gets what it missed since then, and nothing it
  already had.

### Somebody asks what was sent (P2)

- Given a customer who misses an event, when an operator looks at the endpoint's deliveries, then they see each with its time, attempts,
  status and next attempt, and can send one again.
- Given a delivery that arrived and is sent again, when the second call fails, then the record still says that it arrived, and a replay of
  the endpoint leaves it out.

## Requirements

### Events

- **FR-001**: `[WebhookEvent(name)]` on a record that implements `IWebhookEvent` MUST declare an event for the outside. The name MUST have
  parts of letters, digits and `_`, separated by dots.
- **FR-002**: The build MUST report a wrong name, a name used twice, a type outside a module, and a type that is also a domain, integration
  or client event.
- **FR-003**: `IWebhookPublisher.PublishAsync` MUST write the event in the caller's transaction, for every endpoint that chose its type.
  Without such an endpoint it MUST write nothing.
- **FR-004**: Where one instance serves several tenants, only the endpoints of the caller's tenant MUST get the event, and only those of no
  tenant for a caller in none.
- **FR-005**: The body MUST be JSON with `type`, `timestamp` and `data`, and the same bytes in every attempt and replay. A body above 64 KB
  MUST be refused at the publish.
- **FR-006**: The events of a module that is switched off MUST NOT be offered or sent. A host whose module publishes webhook events MUST NOT
  start without `Elarion.Webhooks`.

### Endpoints

- **FR-007**: An endpoint MUST have a URL, a description, one or more event types by name, and a state. An event type that is not in the
  catalog MUST be refused, and there MUST NOT be a word for all of them.
- **FR-008**: There MUST be at most 20 endpoints unless the host sets another number, counted for each tenant where one instance serves
  several.
- **FR-009**: Who creates an endpoint, changes it, switches it on, changes its secret or replays MUST meet the requirements on the
  declarations of all its event types. Who switches it off, deletes it or tests it need not. While one of them is not in the catalog any
  more, only a change that takes it off MUST be possible.
- **FR-010**: The secret MUST be made by the server from 32 random bytes, written as `whsec_` and base64, stored encrypted, and answered
  only by the call that made it.
- **FR-011**: After `rotateSecret` each request MUST have a signature with both secrets for 24 hours, the new one first. A second rotation
  MUST end the oldest secret at once.

### Delivery

- **FR-012**: Each request MUST have `webhook-id`, `webhook-timestamp` and `webhook-signature` as Standard Webhooks says for `v1`. The id
  MUST be that of the event, the same in all attempts and replays; the time MUST be that of the attempt.
- **FR-013**: Only a `2xx` within 15 seconds MUST count as success. A redirect MUST NOT be followed.
- **FR-014**: A delivery MUST be tried ten times: at once and after about 5 s, 5 min, 30 min, 2 h, 5 h, 10 h, 14 h, 20 h and 24 h. A `429`
  MUST NOT use up an attempt.
- **FR-015**: An endpoint MUST get one request at a time across all nodes.
- **FR-016**: After no answer, a `5xx` or a `429` the endpoint MUST rest: five seconds at first, then twice as long each time up to five
  minutes, or as long as `Retry-After` says, at most an hour. After a call that took longer than two seconds it MUST rest at least three
  times as long as the call took.
- **FR-017**: While an endpoint rests, none of its deliveries MUST begin or use up an attempt, and no work MUST be done for each of them.
- **FR-018**: Endpoints that are slow or down MUST NOT delay the events of another one by more than fifteen seconds, up to twenty of them,
  nor the messages of other queues at all.
- **FR-019**: `410` MUST switch the endpoint off at once. A failure MUST switch it off when it has failed for five days without a success
  and never longer than two days passed between two failures.
- **FR-020**: Switching off by FR-019 MUST publish `WebhookEndpointDisabled` with the reason, once.
- **FR-021**: The deliveries of an endpoint that is off MUST be recorded as `Skipped` and not sent: a new one at once, one that waits when
  it is due. So MUST one that waits be when the endpoint has given up its event type: who changes the URL afterwards was not asked for the
  requirements of that type (FR-009).
- **FR-022**: A replay MUST send the same id and body. Replaying an endpoint since a time MUST send what is `Failed` or `Skipped` since
  then, and nothing that ever arrived or waits. A replay to an endpoint that is off, and of an event type it gave up, MUST be refused.
- **FR-023**: A delivery that arrived once MUST stay recorded as such, whatever became of a replay. Two replays of it at the same time MUST
  send it once.
- **FR-024**: Deleting an endpoint MUST delete its deliveries and send nothing more. A publish at the same moment MUST NOT fail because of
  it.
- **FR-025**: Events and deliveries MUST be deleted after `KeepDays`, 30 unless set.

### Protection of the network

- **FR-026**: A URL MUST be `https` on port 443, with a name and not an address, without a user, a password or a fragment. A host MAY allow
  other ports, and `http` in Development only.
- **FR-027**: No connection MUST be made to an address that is loopback, private, link-local, shared, multicast, reserved, or one of these
  written as IPv6, unless `AllowedNetworks` names it. When one of the addresses of a name is refused, the request MUST fail.
- **FR-028**: The check MUST hold for the very address the connection uses, in every attempt, and at most one minute before the request.
  Nothing else MUST be called on the way: no redirect, and no URL in the certificate of the server. With a proxy that the host names, the
  proxy decides, and the page MUST say so.
- **FR-029**: The certificate MUST be checked for the name in the URL.
- **FR-030**: The body and headers of the answer MUST NOT be stored, logged or shown. The record MUST name the status, or that there was no
  answer and why: `address`, `connection`, `certificate` or `time`.
- **FR-031**: A name that does not exist and one whose address is refused MUST give a user the same answer, `address`. The log MUST tell
  them apart.
- **FR-032**: A request MUST NOT have a header that the specification or HTTP does not need: no `traceparent`, no cookie, no name of the
  application. Its `User-Agent`, which HTTP asks for and common firewalls insist on, MUST be the same for every application.

### Operations

- **FR-033**: The module `Webhooks` MUST offer `webhooks.eventTypes.list`; `webhooks.endpoints.list`, `.get`, `.create`, `.update`,
  `.enable`, `.disable`, `.delete`, `.rotateSecret`, `.test` and `.replay`; `webhooks.deliveries.list`, `.get` and `.replay`.
- **FR-034**: Each MUST require the permission of its name, with the sets `Webhooks.Read` and `Webhooks.Operate`. Those that change
  something MUST be audited, without the secret, and with the server of the URL and not the rest of it, where many receivers have a secret.
- **FR-035**: A caller in a tenant MUST reach that tenant's endpoints and deliveries only. In a host with tenants a caller in no tenant MUST be
  refused with `webhooks.tenant_required` by every operation but `webhooks.eventTypes.list`, unless they hold the permission
  `webhooks.allTenants`, which is in a set of its own, and MUST then reach those of every tenant; under a store per tenant they MUST be
  refused with it too. A host without tenants MUST NOT ask for it
  ([ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md)).
- **FR-036**: `webhooks.deliveries.get` MUST answer the body only to a caller who meets the requirements of the event type.
- **FR-037**: `webhooks.endpoints.test` MUST send the event `webhook.test` to that endpoint at once and answer its status and the time it
  took. It MUST work when the endpoint is off, rests or has deliveries waiting, and MUST change nothing about it.
- **FR-038**: The package MUST run on PostgreSQL and under Native AOT, in an application without tenants with nothing to set for it, with
  rows per tenant and with a store per tenant, and MUST refuse SQLite at the start with its name.

## Success criteria

- **SC-001**: A module offers a new webhook with one record and one consumer, and no change of the host.
- **SC-002**: Requests are accepted by the C# library of Standard Webhooks without a setting.
- **SC-003**: With twenty endpoints that never answer or answer after fourteen seconds, each with a thousand deliveries waiting, an event
  reaches another one within a second of its commit in the median and within fifteen seconds always.
- **SC-004**: Every address of the test list, more than forty ways to write a place inside the network, is refused when it is entered and
  when it is called.
- **SC-005**: In a test that kills the process at each step, every committed event reaches every endpoint at least once, always under one
  id.

## Out of scope

- Order of the deliveries.
- Signatures with a key pair, and the verification of an endpoint by a challenge.
- Endpoints of one customer or user of the application, which would get only their events. An endpoint belongs to the application, or to a
  tenant where one instance serves several.
- Filters on the content of an event, and changes of the body per endpoint.
- Events for a broker or a chat service.
- The page; the operations it needs are FR-033.

## Decisions

- [ADR-0312](../docs/decisions/0312-an-outgoing-webhook-is-a-declared-event-and-a-message-per-endpoint.md)
- [ADR-0314](../docs/decisions/0314-a-queue-can-hold-one-key.md) for the rest of an endpoint
- [ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md) for a caller in no tenant
