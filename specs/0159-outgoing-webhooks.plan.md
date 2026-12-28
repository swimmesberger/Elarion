---
type: Plan
title: "Plan 0159: outgoing webhooks"
description: "How spec 0159 is built: a generated catalog of event types, three tables, one message per delivery, an HTTP client that connects only to checked addresses, the module, the tests and the slices."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:30:00Z }
status: draft
---
# Plan 0159: outgoing webhooks

The plan for [spec 0159](0159-outgoing-webhooks.md). The decisions and the rejected alternatives are in
[ADR-0312](../docs/decisions/0312-an-outgoing-webhook-is-a-declared-event-and-a-message-per-endpoint.md).

## Slices

Before them the queue learns to hold a key, slice 0 of [plan 0158](0158-mail.plan.md).

1. **The protected client** (FR-013 and FR-026 to FR-032): an internal folder of the package with its tests. It is the part that must be
   right, so it is reviewed alone.
2. **Events and delivery** (FR-001 to FR-006, FR-010 to FR-012, FR-014 to FR-021, FR-024, FR-025, FR-038): contract, generator, tables with
   the secrets, publish, delivery, the rest and the end of an endpoint. Endpoints are made by the tests through an internal class, which the
   operations of slice 3 then call.
3. **The module** (FR-007 to FR-009, FR-022, FR-023, FR-033 to FR-037), the published page, a webhook in the Billing sample. The page of the
   module comes from the work on operator pages. A release has 2 and 3: without the operations nobody can enter an endpoint.

## Contract, `Elarion.Abstractions.Webhooks`

`IWebhookEvent`, `WebhookEventAttribute`, `IWebhookPublisher`, `WebhookEventType` (name, description, module, requirements, type) and the
integration event `WebhookEndpointDisabled`. `IWebhookPublisher` has `[UsesCapability(ElarionCapability.Webhooks)]`, number 27. It answers
no result, as the other publishers do not: a type that is not declared and a body that is too large are mistakes of the module and throw.
The size is checked before anybody asks for the event, so that it does not fail for the first time with the first customer.
`WebhookErrorCodes` is in the package, whose operations are the only ones that answer them.

A `[WebhookEvent]` is a contract with people nobody can ask to change. ADR-0315, proposed at the same time, judges it as the answer of an
HTTP API: removing or renaming an event or a member is a break, adding a member is none. Whichever of the two comes second adds the block
`webhooks` to the recorded contracts.

## Generator

`WebhookEventRegistrationGenerator` beside `ClientEventRegistrationGenerator`, whose reading of `[RequirePermission]`, `[RequireRole]` and
`[RequirePolicy]` it shares. It writes `Add{Module}WebhookEvents` into the module's default services. A webhook event is a new root in
`JsonMetadataPlanner.RootsOf`.

| Diagnostic | When |
| --- | --- |
| `ELWHK001` (error) | The name has not the form of FR-001 or is `webhook.test`, the record has no `[WebhookEvent]` or cannot be named by the registration, or it has a requirement nobody can ask when an event is chosen (`[RequireResource]`, `[AllowAnonymous]`) |
| `ELWHK002` (error) | Two event types of a compilation have one name; across assemblies the host refuses to start |
| `ELWHK003` (warning) | The type is outside every module |
| `ELWHK004` (error) | The type is also a domain, integration or client event |

## Package, `Elarion.Webhooks`

References `Elarion.Queues`, `Elarion.Sql.PostgreSql`, `Elarion.Migrations`. No ASP.NET Core. Migration stream `Elarion.Webhooks`, in the
tenant's store.

- `elarion_webhook_endpoints`: `id`, `tenant_id`, `url`, `description`, `event_types text[]`, `secret`, `previous_secret`, `previous_until`,
  `state`, `state_reason`, `state_at`, `failing_since`, `last_failure_at`, `failures`, `last_success_at`, `created_at`, `version`. GIN index
  on `event_types`. `failures` counts the calls in a row that found the server away, which is what a rest gets longer by.
- `elarion_webhook_events`: `id`, `tenant_id`, `type`, `body text`, `trace_id`, `created_at`. The body is written and sent, and never read
  into a type again.
- `elarion_webhook_deliveries`: `id`, `event_id`, `endpoint_id`, `tenant_id`, `state` (`Waiting`, `Delivered`, `Failed`, `Skipped`),
  `attempts`, `last_attempt_at`, `last_status`, `last_problem`, `last_duration_ms`, `delivered_at`, `replays`, `created_at`, `ended_at`.
  Unique per event and endpoint; index by endpoint and id for the list. No foreign key to the endpoint: a publish beside a delete would fail
  the transaction of the business (FR-024).

Secrets are `ProtectedValue`, with the purpose `elarion.webhooks.secret/{endpoint id}`.

**Publish.** One statement reads the endpoints with the type, and with the tenant of the scope, where none is a value like another
(`coalesce(tenant_id, '')`). None: done. Otherwise the event, the deliveries (`Skipped` for an endpoint that is off) and the messages are
written with one multi-row statement each.

**`webhooks.deliver`.** A layer on `IQueueStore`: the key is the endpoint, without an order (`ExclusiveKeys`); `MaxAttempts = 10`,
`RetryDelay` by FR-014 with up to 10 % more, `KeepDead = false`, `OwnPlaces = 16` (`MaxConcurrentDeliveries`), no `MaxPostponed`. An
endpoint that only answers `429` is switched off after five days. A run:

1. One query reads delivery, event and endpoint. No delivery or no endpoint: done, and what is left of it is deleted. The endpoint is off or
   has given up the event type: `Skipped`. The event type is not in the catalog of this node: it comes again in five minutes while the event
   is younger than an hour, since another node may have the new version already, and is `Skipped` after that.
2. Sign and send. The answer's headers are read, its body is not; the connection is closed when there is one.
3. One transaction writes the delivery and the endpoint, holds the key when the endpoint has to rest, and ends the message. A failure
   answers an error that uses up the attempt; `429` answers `RetryAfter`. For both `WaitsAgainAsync` writes the endpoint and the hold.

**The rest** is a hold of the key (`IQueueControl.HoldKeyAsync`, [ADR-0314](../docs/decisions/0314-a-queue-can-hold-one-key.md)): the larger
of 5 s × 2^failures up to 5 min, `Retry-After` up to an hour, and three times the call when that took more than two seconds, also after a
success. So a slow endpoint has a place for a quarter of the time at most, and twenty of them have five of the sixteen places on average.
All of them may begin at once and fill the places for one call, which is where the fifteen seconds of FR-018 come from.

**The end of an endpoint.** A failure or a `429` sets `failing_since` when it is null or when `last_failure_at` is more than two days old,
then `last_failure_at`. A success clears both and `failures`. Off when `failing_since` is five days old. The longest wait between two
attempts of one delivery is 26.4 hours, so a dead endpoint with a single event a day gets there, and one that failed once last week does
not. Switching off is an `UPDATE … WHERE state = 'Enabled'` that also publishes, so it happens once.

`EndedAsync` writes `Failed` for a delivery whose worker died, or leaves it `Delivered` when it has `delivered_at`.

**Replay** is one `UPDATE … WHERE state IN ('Failed', 'Skipped', 'Delivered')` that sets `Waiting`, `attempts = 0` and `replays + 1`, and
enqueues a message with the same id for the rows it changed. The queue has deleted the old one by then, and a second replay finds `Waiting`.
Replaying since a time asks for `delivered_at IS NULL` as well, takes a thousand at a time and answers how many are left. A replay that
fails for good goes back to `Delivered` when `delivered_at` is set.

**Delete** removes the endpoint and its deliveries in one transaction. A message without its delivery ends in step 1. A delivery that a
publish wrote at the same moment is removed there, or by the upkeep.

**The client.** `SocketsHttpHandler` with a `ConnectCallback`: resolve; map IPv4 in IPv6; refuse if any address is in a refused network and
in no allowed one; connect to the checked addresses in turn. `AllowAutoRedirect` and `UseCookies` off, `ActivityHeadersPropagator = null`,
`UseProxy` only with `Elarion:Webhooks:Proxy`, `PooledConnectionLifetime` 55 seconds, which counts from the end of the handshake,
`ConnectTimeout` five seconds, `MaxResponseHeadersLength` 16 KB, `MaxResponseDrainSize` 0, HTTP/1.1 exactly: a connection of HTTP/3 does not
go through the callback, and HTTP/2 brings nothing at one call at a time. The addresses have four seconds together, each its share, so one
that is silent leaves time for the next. `User-Agent` is `Webhooks/1.0`: the bot checks of common firewalls refuse a request without one.
With a proxy the callback would get the proxy's address, which is usually private, and the names are resolved by the proxy; so the handler
for a proxy has no callback, and checks only the URL. `AllowedPorts` is 443 unless set. The networks are a table in code:

- IPv4: `0/8`, `10/8`, `100.64/10`, `127/8`, `168.63.129.16` (public by its number, and the platform of Azure from inside), `169.254/16`,
  `172.16/12`, `192.0.0/24`, `192.0.2/24`, `192.88.99/24`, `192.168/16`, `198.18/15`, `198.51.100/24`, `203.0.113/24`, `224/4`, `240/4`.
- IPv6: only `2000::/3` is allowed at all, without `2001::/23`, `2001:db8::/32`, `2002::/16` and `3fff::/20`. `64:ff9b::/96` lies outside
  and is refused with the rest.

**What an independent review of the client found,** each with a test since:

- .NET fetches the issuer that a certificate names, before it trusts the certificate and past the callback and the proxy. Whoever made the
  certificate chose the URL, so it was a `GET` to any `http` address of the inner network. `SslOptions.CertificateChainPolicy` has
  `DisableCertificateDownloads` and `NoCheck` for the revocation, whose URLs are in the certificate as well. A server that does not send its
  intermediate certificate gets `certificate`. The test needs Linux: on macOS the system builds the chain in a process of its own and still
  made one call.
- The messages of .NET quote what a server wrote and the address of the proxy with its password. The log gets the messages of the guard, of
  the socket and of TLS, and of everything else only the kind.
- A name may answer a thousand addresses. All are checked, and four are tried.
- `getaddrinfo` does not end with its token. The call ends in time, and the thread is busy until the resolver gives up, so the number of
  deliveries at a time (`MaxConcurrentDeliveries`) is what limits this.
- How long a refused address took is not shown to a user, since the resolver of the network answers faster for its own names.
- `64:ff9b::/96` stays refused, also with a public IPv4 address inside. A host that has IPv6 only and reaches IPv4 through NAT64 names a
  proxy.

The rules are read at the start, not again while the host runs. A URL whose last label is a number is refused by its form, since resolvers
read `127.1` and `0x7f.1` as addresses. The form is checked again before each call.

It is the folder `GuardedHttp`, stays internal and knows nothing of webhooks, so that a second user can move it to a place of its own.

Every transaction changes the endpoint first and its deliveries second, so that none waits for the other. A run that lost its message writes
nothing, which the queue sees to.

**Metrics:** `elarion.webhooks.deliveries` by outcome and `elarion.webhooks.endpoints.disabled` by reason. No URL and no id in a tag. The
log says of a refused address which one it was.

## Module `Webhooks`

The operations of FR-033. It is not opt-in: ADR-0317, decided at the same time, makes a module opt-in when its package does its work without
it, and without these operations there is no endpoint.

**Who may change an endpoint** (FR-009) is one function, `EndpointAccess.RequireAllTypesAsync`, which `create`, `update`, `enable`,
`rotateSecret`, `endpoints.replay` and `deliveries.replay` call with the types the endpoint has and the ones it gets. It asks the
requirements in the catalog, as the subscription to a client event does. A type that is no longer in the catalog refuses all of them but an
`update` that takes it off. A test goes through the operations of the module and fails when one that changes something is on neither list.

`create` and `rotateSecret` answer `Secret`, no other operation has the member, and neither is offered to MCP. `enable` clears the failures
and ends the hold. `test` has no transaction and no message: it signs and sends in the call, with the client of the deliveries, and records
nothing.

**For the page:** a list of endpoints with their state and last success, a form with the event types the caller may choose, the secret shown
once with a button to copy it, the deliveries of an endpoint with "send again", and "send what was missed since". A delivery has a record
page and links by its trace id.

## Tests

- **The client:** the forty and more addresses of SC-004 as a theory (short forms, octal, hexadecimal, IPv4 in IPv6, 6to4, NAT64, a name
  with a public and a private address), a resolver that changes its answer between check and call, a redirect to loopback, a wrong
  certificate, a proxy that is set in the environment and must not be used, a proxy the host names on a private address, another port, the
  headers of a request inside an activity, an answer that never ends. The resolver is a seam of the client for this.
- **The format:** the published vector, and the C# library of Standard Webhooks as the receiver, a package of the tests only.
- **Tenants:** the whole suite runs without tenants, as most applications do; in addition rows per tenant and a store per tenant; an event
  of A with endpoints in A, B and none.
- **Load:** SC-003 with endpoints that hang and endpoints that are slow, on two nodes. One endpoint that is down with ten thousand
  deliveries: the calls and the claims in an hour are counted.
- **The end of an endpoint:** `410`; five days of failures; a failure, six quiet days and another failure; only `429`. One event each time.
- **Replay:** of a delivery that arrived and now fails; two at the same time; since a time, with one that arrived before.
- **Delete** with deliveries that wait, during a call, and between the read and the commit of a publish.
- **Access:** each operation as a user without the permission on one of the event types, and as a user of another tenant.
- **Process death** after each step of a run, as in plan 0158.
- **Test:** an endpoint that is off, rests, or has a backlog; nothing of it changed afterwards.
- **The generator:** the output of a module with two events, each diagnostic, the incremental cache test.
- **The Native AOT host** publishes one event to a receiver of its own.

Test support: `ElarionTestFixture.Webhooks` answers the events that were published, by type. Endpoints and calls are not needed for that:
the fixture lets the publisher write each event, also one that no endpoint chose (`IWebhookTestSupport.KeepEveryEvent`), in the transaction
of the caller, so one that is rolled back is not listed.

## Published pages and other files

- New: `docs/capabilities/webhooks.mdx`, "Sending webhooks", with its entry in `meta.json`. Receiving has a page of its own, for a reader
  wants one of the two.
- Changed: `events/index.mdx` and `events/client-events.mdx` (a row in the table of who must see the fact), `protected-columns.mdx`,
  `web-push.mdx` (why its list of hosts stays), `tenant-stores.mdx`, `concepts/cross-module-communication.mdx`,
  `concepts/authorization.mdx`, `reference/packages.mdx`, `reference/configuration.mdx`, `reference/diagnostics.mdx`,
  `reference/attributes.mdx`, `tutorial/background-work.mdx`, `CHANGELOG.md`, the skill `elarion`.
- `AnalyzerReleases.Unshipped.md`, `tests/Elarion.Tests.Fixtures`, `tests/Elarion.AotHost`, `Elarion.slnx`, `GLOSSARY.md`.
