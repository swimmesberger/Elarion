---
type: Architecture Decision Record
title: "ADR-0313: A received webhook is verified, kept once and handled from a queue"
description: "One endpoint checks the signature over the raw body, and one transaction remembers the id in the idempotency store and writes the body as a message of a queue; the answer is sent before any work begins. The work is a handler of the application like every other. Receiving is a package apart from sending."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:30:00Z }
status: stable
---
# ADR-0313: A received webhook is verified, kept once and handled from a queue

- Status: Accepted (2026-12-28), not built yet
- Date: 2026-12-28
- Related: [ADR-0022](0022-inbox-idempotent-event-consumers.md) (the inbox), [ADR-0246](0246-the-way-in-is-a-registration-of-its-own.md)
  (who calls), [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (the queue),
  [ADR-0312](0312-an-outgoing-webhook-is-a-declared-event-and-a-message-per-endpoint.md) (the other direction), [spec
  0160](../../specs/0160-incoming-webhooks.md), [research](../research/2026-12-28-mail-apis-and-webhook-formats.md)

## Context

A payment provider, a mail service or a code host calls the application when something happened. The call has a signature over the bytes of
the body, comes more than once, in any order, and expects an answer within some ten seconds.

Today an application writes a route by hand. It has to read the body before anything parses it, compare in constant time, check the age,
remember the id, and do the work after the answer. It also has to switch off the warning that a route calls a handler without a check
(`ELAUTH021`), because no user is signed in. The usual mistakes are quiet: a body that was parsed and written again does not match, a second
delivery books a payment twice, slow work makes the sender repeat the call.

## Decision

1. **A receiver is a type of message.** `[WebhookReceiver("payments")]` on a record that derives from `ReceivedWebhook` declares it. It has
   the id, the type, the time and the body as the sender wrote it. The work is an `IHandler<PaymentWebhook>`, a handler of a queue like
   every other: transaction, retries, dead messages and telemetry are the queue's.
2. **One endpoint for all receivers:** `app.MapElarion()` maps `POST /webhooks/{receiver}` for those of the composed modules, as it maps the
   routes of the other packages. It verifies, stores and answers. It calls no handler, so nobody without a sign-in reaches one: the handler
   runs in the application, from the queue.
3. **Verified before anything else.** What the headers alone rule out is refused before the body is read. Then the endpoint reads the raw
   bytes, one megabyte at most, and hands them to the receiver's scheme. The default scheme is Standard Webhooks, with the headers
   `webhook-*` or `svix-*`, never a mix of both, and a tolerance of five minutes in both directions.
4. **Other senders are a class of the application.** `IWebhookScheme` takes the request and the secrets and answers the verified id, type
   and time, or nothing. The page shows it for Stripe and GitHub. The rule for its author: the id must be covered by the signature. GitHub
   signs only the body, so there the digest of the body is the id, and the scheme says that there is no signed time. The endpoint checks the
   time itself where there is one.
5. **Taken once by the inbox.** The transaction that writes the message also claims the id in the idempotency store. A second delivery finds
   the claim, writes nothing and is answered as the first. Ids are kept for 30 days, longer than the senders we read of repeat a call by
   themselves and as long as Stripe still lists an event. Without a signed time they are kept for a year, since nothing else stops a
   recorded delivery.
6. **The answer says one thing.** `200` for a delivery that is stored or was stored before. `401` for every fault of signature, time,
   headers or account, with the reason in the log only. `404` for a receiver that is not known. `413` for a body that is too large. When the
   database is away, or another call with the id is not done, `503`, and the sender comes again.
7. **Who sends is answered by one seam.** `IWebhookSources.FindAsync(receiver, account)` answers the secrets. The default reads the secrets
   from the configuration, several for a rotation. An application with several accounts at one sender uses the route
   `POST /webhooks/{receiver}/{account}` and answers from its own rows. Where one instance serves several tenants, the answer also names the
   tenant, and the message is written in it.
8. **A package apart from sending:** `Elarion.WebhookReceivers.AspNetCore`. It has no table and no module. The contract is in
   `Elarion.Abstractions.Webhooks`, beside that of ADR-0312.
9. **The first user is mail.** `Elarion.Mail` declares the receiver `resend` when the host sets its receipts to webhooks, and says at the
   start if the host receives none.
10. **PostgreSQL only,** because the durable idempotency store is.

## Closest existing blocks

- **`[Idempotent]`** on an operation takes a call once and stores its answer. It needs a caller who sends a key and waits for the work. Its
  store is used here; its answer is not needed.
- **`[HttpEndpoint]`** projects an operation onto a route. It binds the body to a type before the handler sees it, and asks who the user is.
  A webhook has bytes and no user.
- **A job with a once-key** is what the page on jobs shows for a webhook today. It takes a delivery once as long as the job is kept, and
  leaves the route, the signature and the age to the application.
- **An outside consumer** (ADR-0291) takes messages out of the application; here somebody brings one in.

## One package or two

Sending and receiving share a signature of ten lines and nothing else. Sending is a module with three tables, a worker and an HTTP client,
without ASP.NET Core. Receiving is a route, without a table. An application that hears from a payment provider would get the tables and
operations of the other half for nothing. The ten lines are a shared source file.

The need for receiving is known twice: a payment provider, which the page on jobs has shown from the start, and the receipts of a mail
service, which `Elarion.Mail` takes this way.

## Consequences

- An application receives webhooks with a record, a handler and a secret in the configuration.
- The sender never waits for the work, and a failure of the work is a dead message, not a call that has to come again.
- The order of arrival says nothing. A handler that needs the present state asks the sender for it, or compares times.
- After 30 days the same id is a new delivery. A handler that must not do its work twice uses a key of the business, such as the id of the
  payment; the page says so first.
- Within the 30 days the sender's button to send again does nothing, also when the message died here. The dead message is the one to send
  again.
- GitHub's format is weaker than the others: a recorded delivery is refused by memory alone, and two deliveries with the same bytes are one.
- The body, with whatever the sender put in it, is in the queue until it is handled. A dead one stays until an operator decides.
- The handler parses the body itself. The sender's JSON is not Elarion's, and a generated type for it would be a guess.
- A flood of calls with headers in order and a wrong signature costs a read of the body each. The host's rate limiter is the place to stop
  it.

## Rejected alternatives

- **Handling within the call.** No queue for a small receiver. A slow handler makes the sender repeat, and a crash after the work and before
  the answer does too.
- **A table of received webhooks.** It would show what came. The queue shows what waits and what is dead, the log what was refused, and the
  sender has a page for the rest.
- **The delivery's id as the id of the message.** No inbox needed, but the queue deletes a finished message, and the second delivery would
  be new again.
- **Schemes for Stripe, GitHub and others in the package.** Each changes by the decision of somebody else. Twenty lines in the application
  can change with it.
- **A handler per event type,** chosen by the type in the body. Each sender has its own names, and most applications want three of fifty. A
  `switch` in the handler does it.
- **A typed body** (`ReceivedWebhook<T>`). The endpoint would parse before it answers, and a body with a surprise would be refused instead
  of kept.
- **`400` with the reason for a wrong signature.** It helps whoever tries signatures.
- **A mapping method of its own** in the host. One more line, and a start check for the host that forgot it.
- **A retention the scheme chooses.** One more thing its author can get wrong; whether there is a signed time says enough.
