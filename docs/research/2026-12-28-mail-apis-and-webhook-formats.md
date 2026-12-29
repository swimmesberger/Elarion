---
type: Research note
title: "Mail over HTTP and the format of webhooks: Resend, a relay in its shape, Standard Webhooks"
description: "What Resend's HTTP API and a relay that speaks its request shape have in common and where they differ (key, recipients, sender, receipts, limits), what Standard Webhooks, Svix, Stripe and GitHub say about signatures, retries and disabling, what OWASP says about URLs a user enters, and what a spike on .NET 11 showed; input for ADR-0311, ADR-0312 and ADR-0313."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: draft
---

# Mail over HTTP and the format of webhooks: Resend, a relay in its shape, Standard Webhooks

Scope: input for [ADR-0311](../decisions/0311-a-mail-is-a-record-and-a-message-and-its-id-is-the-key.md) (mail),
[ADR-0312](../decisions/0312-an-outgoing-webhook-is-a-declared-event-and-a-message-per-endpoint.md) (outgoing webhooks) and
[ADR-0313](../decisions/0313-a-received-webhook-is-verified-kept-once-and-handled-from-a-queue.md) (incoming webhooks).

Method: public pages, read by agents on 2026-12-28. Each claim carries the key of its source, which resolves under Sources.
Resend's error page was read without an example of the error body, and Stripe's page partly as a summary. The column "Relay" is what the
owner of a relay that speaks Resend's request shape stated on the same day, compared with its contract, which is not public. Nothing was sent to
either. A sentence marked "(inferred)" is a conclusion of this note.

## Mail

| | Resend | Relay |
| --- | --- | --- |
| Call | `POST /emails`, `GET /emails/{id}`, bearer token, snake_case JSON [resend-send] [resend-get] | The same below a base URL that may have a path |
| `Idempotency-Key` | Optional, 1 to 256 characters, kept for **24 hours** [resend-send] [resend-keys] | **Required**, 1 to 256 printable ASCII characters, **never expires** |
| Same key, same mail | "the same response", and no second mail [resend-keys] | The same receipt |
| Same key, other mail | `409 invalid_idempotent_request`; other names of a `409`, such as `resource_locked`, mean something else [resend-errors] | `409` |
| What is checked first | Not stated | The key, so a known mail gets its receipt even after its expiry |
| Same key at the same time | `409 concurrent_idempotent_requests`; try later [resend-errors] | Not stated |
| `to` | One or several, at most 50; also `cc` and `bcc` [resend-send] | Exactly one; `cc` and `bcc` are refused |
| `from` | Required [resend-send] | Optional; the operator fixes the sender, and another one is refused |
| `headers` | Any [resend-send] | `List-Unsubscribe` and `List-Unsubscribe-Post` only |
| Attachments | `content` in base64 or `path`, `content_type`, `content_id`; 40 MB per mail after base64 [resend-send] | `content` only; 5 files and 10 inline images, 15,000,000 decoded bytes together |
| Text and HTML | No limit on the pages read | 262,144 bytes together |
| Unknown fields | Not stated | Refused by name |
| Subject | No limit on the pages read | 512 characters, no control characters |
| Whole request | No limit on the pages read | 24 MiB |
| Expiry | None on the pages read | `expires_at`, at most seven days ahead, which is also the default |
| Success | The pages show `{"id": …}` and name no status | `202` with a receipt |
| Receipt | `last_event`, one of 12 words from `queued` to `suppressed` [resend-events] | `status`, `last_event`, `failure_code`, `sent_at` |
| What the best state means | `delivered`: the recipient's mail server took it | `providerAccepted`: the relay's own SMTP server took it |
| Later news | Webhooks, or polling [resend-webhooks] | Polling only |
| Can the receipt still change | Not stated | `uncertain` can be settled later, and a receipt can name a mail that was sent in its place |
| Wrong API key | `401` when sending, `400` elsewhere [resend-errors] | `401` |
| `403` | A key that is suspended or not active, a domain that is not verified, or a recipient a test account may not write to [resend-errors] | The account may not send, or this mail may not set its reply address |
| Key that may only send | `401 restricted_api_key` for everything else, so also for a receipt [resend-errors] | None |
| Too many calls | `429`, `retry-after`; 10 calls a second per team by default [resend-rate] | `429`, `Retry-After` |

Four things follow.

- **The key decides what a retry may do.** Resend forgets a key after a day. A mail whose first attempt got no answer, sent again
  after that, can arrive twice. The relay has no such limit.
- **A `202` or an `id` is not the end.** Both services learn later that a mail failed. An application that stops looking after the
  call reports mails as sent that nobody got (inferred).
- **One recipient per mail satisfies both,** and `last_event` belongs to the mail and not to a recipient, so with several
  recipients nobody could say who got it (inferred).
- **A `403` does not say whether the account or the mail is meant** (inferred). Stopping every mail because of one, or failing one because of
  the account, would both be wrong.

Resend's .NET SDK takes another address, but asks for `/emails` from the root of that host, so a path in the address is lost [resend-dotnet].

`List-Unsubscribe` needs `List-Unsubscribe-Post: List-Unsubscribe=One-Click` beside it for bulk mail. The mailbox provider then sends a `POST`
to the URL, and a blank page with `200` or `202` is the answer it expects [resend-unsubscribe].

## Webhooks

**Standard Webhooks** [standard] is a specification for producers. What a delivery consists of:

| Part | Rule |
| --- | --- |
| Body | JSON with `type`, `timestamp`, `data`; best below 20 KB |
| `webhook-id` | The id of the message, the same for every attempt; the receiver uses it to take a message once |
| `webhook-timestamp` | Seconds since 1970 of this attempt |
| `webhook-signature` | One or more signatures with a space between them, so two secrets can hold during a rotation |
| Signature `v1` | base64 of HMAC-SHA256 over `{id}.{timestamp}.{body}`; the secret is `whsec_` and base64 of 24 to 64 bytes, one per endpoint |
| Signature `v2a` | ed25519. It replaces `v1a`, which the specification calls deprecated |
| Success | `2xx`. A redirect is a failure and is not followed |
| `410` | The producer disables the endpoint |
| `429`, `502`, `504` | Slow down; `Retry-After` counts |
| Time to answer | 15 to 30 seconds |
| Attempts | At once, then after 5 s, 5 min, 30 min, 2 h, 5 h, 10 h, 14 h, 20 h and 24 h: ten in about 75 hours |
| Fails for long | Disable the endpoint and tell its owner on another channel |

The specification names no tolerance for the time; its C# library uses five minutes in both directions and reads the `webhook-*`
headers only [standard-csharp].

**Svix** signs in the same way and sends `svix-id`, `svix-timestamp` and `svix-signature` instead [svix-verify]. **Resend's** webhooks
have these headers [resend-verify]. Svix disables an endpoint when all attempts fail for five days. The clock starts only after several failures within 24 hours, with at least 12 hours between the first and the last [svix-retries]. Resend tries eight times
in about 28 hours, and a person can replay a message, delivered ones too [resend-retries]. Its events name the mail in `data.email_id`
[resend-delivered].

**Stripe and GitHub** have formats of their own. GitHub's is `X-Hub-Signature-256: sha256=` with a hex HMAC of the body [github-verify].
The delivery's id is in the header `X-GitHub-Delivery` [github], which that signature does not cover, and no signed part has a time (inferred). GitHub waits 10 seconds
for the answer [github]. Stripe retries for up to three days and lists the events of the last 30 days for a person or a program to work
through [stripe-events].

**A URL a user enters** is a way into the network of the server. OWASP asks to resolve the name, to refuse every address that is not public, to
connect to the very address that was checked while the name stays in `Host`, SNI and certificate check, and to follow no redirect. A
check of the name before the call does not stop a name whose address changes in between [owasp].

## What a spike on .NET 11.0.1 showed

Run on 2026-12-28 on one machine against a server on loopback; the code was thrown away.

- `HMACSHA256` over `{id}.{timestamp}.{body}` gives the specification's published test signature.
- `SocketsHttpHandler.ConnectCallback` gets the name, and may connect to an address it checked. Host header, SNI and the check of the certificate's name
  stay with the name: another name on the same address fails with `AuthenticationException`.
- A pooled connection does not call it again, so what was checked holds for as long as the connection lives.
- `::ffff:127.0.0.1` has to be mapped to IPv4 before it is compared. `Uri` turns `0x7f.1`, `2130706433` and `127.1` into
  `127.0.0.1` and says that the host is an address.
- A refused connection, an unknown name and a server without TLS are `HttpRequestError.ConnectionError`, `.NameResolutionError` and `.SecureConnectionError`. An address that drops the packets gives a `TaskCanceledException` without an `HttpRequestError`, also with a `ConnectTimeout`, and looks like a server that took the request and is silent.
- In all four cases `HttpContent.SerializeToStreamAsync` was not called. With a server that is silent or cuts the connection it was. So this call says whether a request can have left.
- `SocketsHttpHandler` sends `traceparent` when an activity runs, and none with `ActivityHeadersPropagator = null`.
- `MapIdentityApi` takes `IEmailSender<TUser>` from the root provider while it maps. A scoped `IEmailSender` fails there with
  "Cannot resolve … from root provider"; a singleton works. Identity's own `DefaultMessageEmailSender<TUser>` writes its three mails and hands
  them to the plain `IEmailSender`.

## Sources

- [resend-send]: https://resend.com/docs/api-reference/emails/send-email
- [resend-get]: https://resend.com/docs/api-reference/emails/retrieve-email
- [resend-events]: https://resend.com/docs/dashboard/emails/manage-emails
- [resend-errors]: https://resend.com/docs/api-reference/errors
- [resend-rate]: https://resend.com/docs/api-reference/rate-limit
- [resend-keys]: https://resend.com/docs/dashboard/emails/idempotency-keys
- [resend-dotnet]: https://github.com/resend/resend-dotnet/blob/main/src/Resend/ResendClient.cs
- [resend-unsubscribe]: https://resend.com/docs/dashboard/emails/add-unsubscribe-to-transactional-emails
- [resend-webhooks]: https://resend.com/docs/webhooks/introduction
- [resend-delivered]: https://resend.com/docs/webhooks/emails/delivered
- [resend-verify]: https://resend.com/docs/webhooks/verify-webhooks-requests
- [resend-retries]: https://resend.com/docs/webhooks/retries-and-replays
- [standard]: https://github.com/standard-webhooks/standard-webhooks/blob/main/spec/standard-webhooks.md
- [standard-csharp]: https://github.com/standard-webhooks/standard-webhooks/blob/main/libraries/csharp/StandardWebhooks/Webhook.cs
- [svix-verify]: https://docs.svix.com/receiving/verifying-payloads/how-manual
- [svix-retries]: https://docs.svix.com/retries
- [stripe-events]: https://docs.stripe.com/events/manage-webhook-endpoints
- [github]: https://docs.github.com/en/webhooks/using-webhooks/best-practices-for-using-webhooks
- [github-verify]: https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries
- [owasp]: https://cheatsheetseries.owasp.org/cheatsheets/Server_Side_Request_Forgery_Prevention_Cheat_Sheet.html
