---
type: Architecture Decision Record
title: "ADR-0312: An outgoing webhook is a declared event and a message per endpoint"
description: "Elarion.Webhooks sends events the application declares for the outside, never an internal event, to endpoints that are rows with a protected secret. The event is stored once, and each endpoint gets a delivery: a record and a message with one id, signed after Standard Webhooks. A connection is made only to an address that was checked."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:30:00Z }
status: stable
---
# ADR-0312: An outgoing webhook is a declared event and a message per endpoint

- Status: Accepted (2026-12-28), not built yet
- Date: 2026-12-28
- Related: [ADR-0043](0043-client-events.md) (client events),
  [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (the queue),
  [ADR-0206](0206-a-protected-column-holds-a-protected-value-the-application-protects.md) (protected columns),
  [ADR-0313](0313-a-received-webhook-is-verified-kept-once-and-handled-from-a-queue.md) (the other direction),
  [ADR-0314](0314-a-queue-can-hold-one-key.md) (the rest of an endpoint), [spec 0159](../../specs/0159-outgoing-webhooks.md),
  [research](../research/2026-12-28-mail-apis-and-webhook-formats.md)

## Context

A customer of an application wants to hear in their own system that an invoice was paid. They enter a URL, choose events, and expect a
signed `POST`, retries when their server is down, and a page that shows what was sent.

The queue has the transaction, the retries and the id. What is left is easy to get wrong:

- **What leaves.** An integration event is the inside of the application. Sent as it is, each rename breaks a customer, and each new member
  may tell them something they must not know.
- **Who gets it.** Where one instance serves several tenants, a mistake here gives the data of one to another.
- **Where it goes.** The URL is the user's. A server that calls any URL a user enters can be made to call its own network.
- **What becomes of a server that is gone.** Without an end, its messages are tried for ever.

## Decision

1. **An event for the outside is a type of its own,** as a client event is: a record that implements `IWebhookEvent` with
   `[WebhookEvent("invoice.paid")]`. A consumer of the internal event makes it and calls `IWebhookPublisher.PublishAsync`. A type that is
   also a domain, integration or client event is a build error. The generator collects the declared types of the composed modules; that
   catalog is what an endpoint can choose from.
2. **An event goes to every endpoint of the application that chose it.** Most applications run one instance per tenant and have no tenant in
   them, so there is nothing more to say. Where one instance serves several tenants, it goes to the endpoints of the tenant it was published
   in, and to no others; one that was published in no tenant goes to the endpoints of no tenant. There is no call that names an audience.
3. **An endpoint names each event type it wants.** There is no "all", so a new type reaches nobody who did not choose it. The permissions on
   an event type are asked when somebody chooses it, as a client event asks them at the subscription. They are asked again, for all types of
   the endpoint, of everybody who changes where the events go or what is sent: the URL, the secret, switching on, a replay. Otherwise a
   person who may not read invoices could point an endpoint that gets them at a server of their own.
4. **An endpoint is a row,** `elarion_webhook_endpoints`: URL, event types, state, and a secret in a protected column. The secret is made by
   the server, unique per endpoint, and shown once: when the endpoint is created and when its secret is changed. After a change both secrets
   sign for 24 hours.
5. **The event is stored once, and each endpoint gets a delivery.** The publish writes, in the caller's transaction, the body to
   `elarion_webhook_events`, and per endpoint a record in `elarion_webhook_deliveries` and a message `webhooks.deliver` with the same id.
   When no endpoint wants the event, it writes nothing. The body is sent as it is stored, byte for byte, in every attempt.
6. **The format is Standard Webhooks,** with the `v1` signature. `webhook-id` is the id of the event, so it is the same in each attempt and
   in a replay.
7. **One call at a time per endpoint, in no order, and a rest after trouble.** The endpoint is the key of its messages. After no answer, a
   `5xx` or a `429` the endpoint rests: five seconds, then twice as long each time up to five minutes, or as long as `Retry-After` says.
   After a slow call it rests three times as long as the call took, whatever it answered. The rest is a hold of the key in the queue
   ([ADR-0314](0314-a-queue-can-hold-one-key.md)). So a server that is down gets one call per rest, however much waits for it, its
   deliveries cost nothing meanwhile, and slow servers do not fill the places of the node. The page says that a receiver must not count on
   an order.
8. **Ten attempts in about 75 hours,** on the schedule of the specification, with up to a tenth more at random. Only a `2xx` within 15
   seconds is a success. A `429`, and a delivery whose endpoint rests, uses up no attempt.
9. **An endpoint is switched off** at once by a `410`, and by a failure when it has failed for five days without a success and without a
   pause of more than two days. An endpoint that gets an event a week is not switched off by two bad moments. `WebhookEndpointDisabled`
   tells the application, which tells the owner. While an endpoint is off, its deliveries are recorded as `Skipped` and not sent.
10. **A replay sends the same event again,** one delivery, or everything an endpoint missed since a time. It is a new message for the same
    record, and the record keeps that a delivery arrived once.
11. **A connection goes only to an address that was checked.** The package has an HTTP client of its own that resolves the name, refuses the
    call if any address is not public, and connects to the one it checked, while the name stays in the request and in the check of the
    certificate. It follows no redirect, fetches nothing a certificate names, uses no proxy it was not told of, sends no cookies, and closes
    a connection after a minute, so the check is not older than that. It holds for every attempt. The check when a URL is entered is only
    for a quick answer to the user.
12. **`https` on port 443 only, and no address in place of a name.** A host may allow other ports, named networks for receivers in its own
    (`Elarion:Webhooks:AllowedNetworks`), and `http` in Development only.
13. **What a receiver answers is not kept.** The record has the status and the time, never the body or a header: if a check has a gap after
    all, a user reads nothing through it. A name that does not exist and one that is refused look the same to a user, so nobody can ask
    which names the inner network has.
14. **It is a packaged module,** `Webhooks`, in the package `Elarion.Webhooks`, with operations for endpoints and deliveries. Users manage
    these rows, so every application would write the same operations. The module is not opt-in: without it nobody can enter an endpoint. The
    contract is in `Elarion.Abstractions.Webhooks`.
15. **PostgreSQL only.** On SQLite the host does not start and says why.

## Closest existing blocks

- **Client events** are the model for what leaves and who may choose it. They are hints to a page that is open, lost without harm, and
  signed by nobody.
- **Integration events** have a journal with a position per consumer. A consumer is code that is known at the build. Endpoints are rows that
  come and go, and one that is down for three days would hold the journal's retention.
- **Web Push** is a message per device of a user, to a list of known hosts. Its list is what protects it from a foreign URL; here every host
  must be possible.
- **A mail** (ADR-0311) is also a record and a message with one id. What is common is the pattern of ADR-0275, not code: one goes to one
  service with a key, the other to any server with a signature.
- **Dead messages** show what failed, by queue. A customer needs what their endpoint got, with the successes, and must not see the queue.

## Why it is a package

The need is that of an application whose customers connect systems of their own. This design knows of no second application that asked for
it. The maintainer admitted the package for this one need on 2026-12-28, as ADR-0307, decided at the same time, allows. What speaks for it:
the difficult half is the same for everybody, and a mistake in it opens the inner network of the host.

## Consequences

- A module offers a webhook with a record, an attribute and one line in a consumer. The page of endpoints is the same in every application.
- The body leaves the application only in a shape somebody wrote for the outside.
- Every delivery is a row for 30 days, and each event with its body. An application with a million events a day and ten endpoints needs
  another tool.
- A slow endpoint with many events falls behind: one call at a time with 200 ms each is five a second, and one that takes ten seconds gets a
  call every forty.
- An endpoint keeps its event types when the person who chose them loses the permission. It belongs to the application, not to that person;
  whoever takes the permission away looks at the endpoints as well.
- An endpoint that is dead and gets an event a week stays on. Its deliveries fail one by one, which costs little; the list shows it.
- A host whose receivers are in its own network has to name that network. This is the wanted direction of the mistake.
- A receiver whose name has a public and a private address is refused.
- A host that sends through a proxy gives the check of the address to the proxy. The page says so.
- An endpoint belongs to the application, not to one of its customers: a shop cannot let each buyer register a URL that gets that buyer's
  orders only. An owner on the endpoint and on the publish could be added.

## Evidence

A spike on .NET 11.0.1 (see the [research note](../research/2026-12-28-mail-apis-and-webhook-formats.md)) connected to a chosen address with
the name of the URL in `Host`, SNI and the certificate check, refused `127.0.0.1`, `::1` and `::ffff:127.0.0.1`, and did not follow a
redirect. It gave the published test signature. The set of refused networks, a name whose address changes, and the load were not measured.

## Rejected alternatives

- **Sending integration events as they are,** with a list of allowed types. One attribute less, and the inside becomes a contract with
  customers.
- **Asking for the permission only when a type is chosen.** One check, and the hole described in point 3.
- **Postponing each delivery while the endpoint rests.** It needs nothing new, and an endpoint that is down for a day with ten thousand
  deliveries has each of them claimed and put back for every rest.
- **A message per event that calls all endpoints.** One failure repeats the calls to all others.
- **Only the queue, without a record of a delivery.** An owner could not see what arrived, and nothing could be replayed after a success.
- **Reading a journal per endpoint.** Order and replay for free. One dead endpoint then keeps the journal's partitions, and order means that
  one refused event stops all later ones.
- **Checking the URL when it is entered, and again before the call.** The name can answer another address a moment later; OWASP names this
  case.
- **A list of refused names.** Any name can point to `127.0.0.1`.
- **A separate proxy for outgoing calls,** as the specification advises. The stronger protection, and one more service for an application on
  one server. A host that has one can name it.
- **The guard as a public building block.** Whatever fetches a URL of a user needs it. There is one user today; it is written apart from the
  rest, so a second one can move it.
- **Signatures with a key pair (`v2a`).** Receivers would need no secret. The specification changed its form once already, and few receivers
  read it.
- **A secret that can be shown again.** Convenient, and every read of an endpoint could then show it.
- **Webhooks for the outside as a block without operations.** Each application would write the same operations and the page.
