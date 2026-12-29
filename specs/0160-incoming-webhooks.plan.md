---
type: Plan
title: "Plan 0160: incoming webhooks"
description: "How spec 0160 is built: a receiver is a generated queue consumer, one endpoint verifies and writes the inbox claim and the message in one transaction, no table of its own, and the mail package is the first user."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:30:00Z }
status: draft
---
# Plan 0160: incoming webhooks

The plan for [spec 0160](0160-incoming-webhooks.md). The decisions and the rejected alternatives are in
[ADR-0313](../docs/decisions/0313-a-received-webhook-is-verified-kept-once-and-handled-from-a-queue.md).

## Slices

1. **The receiver** (FR-001 to FR-020): contract, generator, package, test support, published page.
2. **Mail** (FR-021): slice 5 of [plan 0158](0158-mail.plan.md).

## Contract, `Elarion.Abstractions.Webhooks`

- `ReceivedWebhook`, an abstract record: `Id`, `Type`, `SentAt`, `ReceivedAt`, `Account`, `Body`. Its members have defaults and no
  `required`, so that a receiver is one line.
- `WebhookReceiverAttribute(name)` with `Scheme` and `Aliases`.
- `IWebhookScheme.Verify(WebhookRequest, secrets)` answers a `VerifiedWebhook(Id, Type, SentAt)` or `null`. `SentAt` is null when the sender
  signs no time; the endpoint compares every other one with the clock itself, so a scheme cannot forget it. `CheckHeaders(WebhookRequest)`
  answers nothing by default; a scheme that finds its headers missing or their time too old answers the reason, a `WebhookRefusal`, before
  the body is read, and the log has it. `WebhookRequest` has the method, one header by its name (nothing when it is missing or was sent
  twice), `ReceivedAt`, which is now, and `Body` as `ReadOnlyMemory<byte>`. `WebhookSignature.Of(key, content)` is the signature that is
  expected, for schemes of an application, and `MatchesHex` and `MatchesBase64` compare it in constant time. It is an object and not one
  method that hashes and compares, because a scheme calls that for each signature of a header: 600 of them over 1 MB took 215 ms of a
  processor, for anybody who sends them. A scheme is a class with a constructor without parameters: it gets everything with the call, so
  there is nothing to inject.
- `IWebhookSources`, `WebhookSource(Secrets)` with an optional `TenantId`.
- `ElarionCapability.WebhookReceivers`, with the next free number, for a module that declares a receiver.

A received webhook is a message of a queue, so what the work on contracts between releases (ADR-0315) says of stored messages holds for it.
Its members are the framework's and hold the sender's text as it came.

## Generator

`[WebhookReceiver]` is read where `[Queue]` is (`HandlerRegistrationGenerator.Queues.cs`): the type is a queue's message with the name
`webhooks.{name}`, so handler, transaction, JSON root and `DeadMessage<T>` need nothing new. In addition it writes a
`WebhookReceiverDescriptor`: the name, the scheme, and a factory from the parts of a delivery to the record.

| Diagnostic | When |
| --- | --- |
| `ELWHK010` (error) | The name is no path segment of lower-case letters, digits and `-`, or is used twice, or is taken: `deliver`, whose queue is that of the outgoing webhooks, and the options `path` and `maxbodybytes` beside the receivers in the configuration |
| `ELWHK011` (error) | The type does not derive from `ReceivedWebhook`, has `[Queue]` too, or adds a required member |
| `ELWHK012` (error) | `Scheme` is no concrete class with `IWebhookScheme` that can be made without anything |
| `ELWHK013` (warning) | The receiver is outside every module, or no handler takes it |

## Package, `Elarion.WebhookReceivers.AspNetCore`

References `Elarion.AspNetCore`, `Elarion.Queues`, `Elarion.Idempotency.PostgreSql`, which becomes a part of `Elarion.Sql.PostgreSql` when
ADR-0305 is built. No table, no migration, no module.

The package registers an `IElarionEndpointContributor`, as the MCP and OpenAPI packages do, so `app.MapElarion()` maps the routes, and the
start check of `Elarion.AspNetCore` covers a host that forgot it. The prefix is `Elarion:WebhookReceivers:Path`, `/webhooks` unless set.
Each name and each alias has two routes of its own, with an account and without, so an unknown receiver is no route, and a sender's URL
works after a rename. The endpoint is a `RequestDelegate` (ADR-0071), marked as anonymous and left out of the check for cross-origin
requests, which a server does not send. A call:

1. `CheckHeaders`, else `401`. `Content-Length` over the limit: `413`.
2. Sources by receiver and account, on a scope without a tenant. Whether an account exists is nobody's business: one that does not goes on
   with a secret of nobody, so its call is read, checked and refused like one with a wrong signature. Empty secrets are dropped, for anybody
   can sign with one.
3. Read the body into a rented buffer up to the limit. The server's own limit is set to twice that, for it counts the frames of a chunked
   body too.
4. The scheme, then the time. A refusal: `401`, a log entry with the reason, a metric.
5. A scope, in the tenant of the source if it names one, a unit of work, `IIdempotencyStore.TryBeginAsync` with the operation
   `webhooks.receive`, the scope `Global`, the owner `{receiver}/{account}`, the webhook's id, and the behaviour that waits for a concurrent
   one. Once more for each alias, in the order of the names: a webhook that was taken before a rename, or by a node of the former version,
   is then found.
6. `Began`: enqueue with `IQueueStore`, `CompleteAsync` with a retention of 30 days, or 365 without a signed time, commit: `200`. `Replay`:
   nothing, `200`. `InProgress`, which the store answers when the wait for the other call ran out: `503`, and the sender comes again.
7. An exception of the database, or a tenant store that is not there: `503`.

The fingerprint is a constant: a sender that repeats an id with another body repeats it.

The store takes 128 characters for an owner and 256 for a key. A longer owner or id is stored as its SHA-256 digest; an account in the route
is one segment of at most 256 characters.

A scheme that throws is a refusal. The log gets the type and the place of the exception and not its text, which may repeat a part of the
signature.

`StandardWebhooksScheme` reads the three headers of one prefix. The signature is `src/Shared/WebhookSignatures/`, compiled into this package
and into `Elarion.Webhooks`.

Start checks: a receiver without a handler; with the default sources, one without a secret, one without a scheme whose secret is none of
Standard Webhooks, and any receiver under a store per tenant, since the configuration names no tenant. SQLite is refused by the composition,
which finds no `IWebhookReceivers`.

## Mail as the first user

`Elarion.Mail` registers the descriptor `resend` by hand when `Receipts` is `Webhook`, since it depends on a setting. `EnqueueAsync` reads
`type`, `data.email_id` and the reason of a bounce, and stores these alone, since the body has the recipient. The handler calls the rule of
plan 0158 that moves the state. An `email_id` that no mail has can be one whose receipt is not stored yet. A mail is in doubt from before
the call until its answer is stored, so the handler asks whether any mail is since before the webhook arrived: if so it answers `RetryAfter`
one minute, otherwise a success. That ends after 23 hours at the latest, and needs no API key that may read receipts. Plan 0158 has the
details.

## Tests

- **The scheme:** the published vector; both prefixes, and a mix of them; two secrets, two signatures, one unknown version; 5 minutes and
  one second in both directions; a changed byte in body, id and time.
- **Once:** SC-003 with two hosts on one database.
- **Order of things:** a handler that never ends does not delay the answer; a rollback at each step leaves neither claim nor message.
- **Tenants:** the whole suite runs without tenants; in addition rows and stores; the secret of the other tenant; an unknown account.
- **Limits:** a body one byte over, without and with a false `Content-Length`; bytes that are no UTF-8.
- **Fail closed:** each start check; a scheme that throws is a refusal; a scheme that answers an old time and does not say so.
- **The answers:** a wrong signature, an old time, a missing header and an unknown account are the same to the byte, and the first three
  read no more than they need; a claim that another call holds for longer than the wait gives `503`.
- **Long names:** an account of 200 characters, and an id of 1,000.
- **The memory:** the clock moves 29 and 31 days, and 364 and 366 for a scheme without a time.
- **Schemes of the page:** Stripe and GitHub with the examples of their documentation. GitHub's takes the digest of the body as the id and
  answers no time, because its signature covers neither the header with the id nor a time.
- **The Native AOT host** receives one delivery.

- **The time of an answer** (SC-002) is a measurement and no check of every run: `-explicit only -method "*SC002*"`. On a busy laptop the
  median was 6 ms.

Test support: `SendWebhookAsync<PaymentWebhook>(body)` on `ElarionWebTestFixture`, whose `Webhooks` are those the application sent, and on
`HttpClient` for other hosts. It signs with the first secret the sources answer and posts to the mapped route.

## Published pages and other files

- New: `docs/capabilities/receiving-webhooks.mdx`. It says in plain words: the handler works under a key of the business, such as the
  payment's id, since an id is forgotten after 30 days; a dead message is sent again in the application, because the sender's button is
  answered as a repetition; and, for GitHub, that a recorded delivery is stopped by the memory of a year alone and that two deliveries with
  the very same bytes count as one.
- Changed: `jobs.mdx` and `concepts/idempotency.mdx` and `concepts/actors/index.mdx`, whose examples of a webhook link here;
  `concepts/authorization.mdx` (the route that checks its caller itself), `embedded-web-ui.mdx`, `testing.mdx`, `reference/packages.mdx`,
  `reference/configuration.mdx`, `reference/diagnostics.mdx`, `reference/attributes.mdx`, `CHANGELOG.md`, the skill `elarion`.
- `AnalyzerReleases.Unshipped.md`, `tests/Elarion.Tests.Fixtures`, `tests/Elarion.AotHost`, `Elarion.slnx`, `GLOSSARY.md`.
