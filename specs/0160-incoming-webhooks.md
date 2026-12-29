---
type: Specification
title: "Spec 0160: Incoming webhooks"
description: "A module declares a receiver and a handler. One endpoint of the host checks the signature over the raw body, takes each delivery once, answers at once, and the handler works from a queue."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Spec 0160: Incoming webhooks

## Intent

Another service calls the application when something happened there: a payment was made, a mail bounced. The page on
[jobs](../docs/capabilities/jobs.mdx) shows how a once-key keeps a repeated call from adding a second job; the route, the signature and the
age of the call are left to the application. After this change a module declares a receiver and writes a handler, and the package
`Elarion.WebhookReceivers.AspNetCore` does the rest: it checks the raw body, stores the delivery once, answers, and the handler works from a
[queue](../docs/capabilities/queues.mdx).

```csharp
[WebhookReceiver("payments")]                               // POST /webhooks/payments, the queue webhooks.payments
public sealed record PaymentWebhook : ReceivedWebhook;      // Id, Type, SentAt, Body: the text as it came

public sealed class BookPayment(ISqlSession db) : IHandler<PaymentWebhook> {
    public async ValueTask<Result> HandleAsync(PaymentWebhook webhook, CancellationToken ct) {
        if (webhook.Type != "payment.succeeded") return Result.Success();
        var payment = JsonSerializer.Deserialize(webhook.Body, PaymentJson.Default.PaymentSucceeded)!;
        // … books the payment under payment.Id, in the transaction that ends the message
        return Result.Success();
    }
}
```

```json
"Elarion": { "WebhookReceivers": { "payments": { "Secrets": ["whsec_…"] } } }
```

## User scenarios

### A module receives a webhook (P1)

- Given a delivery with a valid signature, when it arrives, then the sender gets `200` before the handler runs, and the handler gets the
  body as it was sent.
- Given a delivery that arrives three times, twice of it at the same moment, when it is handled, then the handler ran once.
- Given a handler that fails, when it is tried again and succeeds, then the sender did not have to call again.
- Given a process that dies after the answer, when it is back, then the handler gets the delivery.
- Given a database that is away, when a delivery arrives, then the sender gets `503`, and its next call is taken.
- Given a body above the limit, when it arrives, then the sender gets `413` and the rest is not read.
- Given a module that is switched off, when a delivery for its receiver arrives, then the sender gets `404`.

### Nobody else can send one (P1)

- Given a body that was changed by one character, when it arrives, then it is refused with `401` and nothing is stored.
- Given a valid delivery that somebody recorded, when they send it ten minutes later, then it is refused.
- Given a sender that signs no time and a delivery that somebody recorded, when they send it a month later, then the sender gets `200` and
  the handler does not run.
- Given a wrong signature, an old time and an account that does not exist, when each arrives, then all three get the same answer, and the
  log says which it was.
- Given a receiver without a secret, or without the package that takes its calls, when the host starts, then it is refused with a sentence
  that names what is missing.
- Given two secrets during a rotation, when the sender signs with either, then the delivery is taken.

### Senders with a format of their own (P2)

- Given a sender that signs in its own way, when the application names a scheme for the receiver, then its deliveries are taken in the same
  way.
- Given a test of the application, when it sends a delivery to a receiver, then it goes through the check of the signature like a real one.

### Several accounts with one sender (P2)

- Given an application with two accounts at one payment service, each with a secret, when a delivery arrives at the address of one, then the
  handler learns which, and the secret of the other does not open it.
- Given one instance that serves several tenants, each with an account, when a delivery arrives at the address of one, then its handler runs
  in that tenant, and the secret of the other does not open it.

### Resend tells the mail package (P2)

- Given `Elarion.Mail` with `Receipts` set to `Webhook`, when Resend says that a mail bounced, then that mail is `Bounced`, without code of
  the application.

## Requirements

### The receiver

- **FR-001**: `[WebhookReceiver(name)]` on a record that derives from `ReceivedWebhook` MUST declare a receiver and a queue
  `webhooks.{name}`, whose one handler is the `IHandler<T>` of the record. What a queue offers its handler MUST hold here: transaction,
  `[NoTransaction]`, retries, `[ConsumeQueue]`, `DeadMessage<T>`.
- **FR-002**: The build MUST report a name used twice, a name that is no path segment, a receiver outside a module and one without a
  handler.
- **FR-003**: `app.MapElarion()` MUST map `POST /webhooks/{receiver}` and `POST /webhooks/{receiver}/{account}` for the receivers of the
  composed modules, without another line in the host. A host MUST be able to set another prefix.
- **FR-004**: A host with a receiver in a composed module MUST NOT start without the package or, with the default sources, without a secret
  for it. A secret of Standard Webhooks with fewer than the 24 bytes the standard asks for MUST count as none: it can be guessed.

### The check

- **FR-005**: The signature MUST be checked over the bytes of the body as they arrived, before they are parsed or stored.
- **FR-006**: What the headers alone refuse MUST be refused before the body is read. A body above 1 MB, or the limit of the host, MUST be
  answered `413` without reading the rest.
- **FR-007**: Without a scheme the check MUST be that of Standard Webhooks `v1`, with the headers `webhook-id`, `webhook-timestamp` and
  `webhook-signature`, or with the prefix `svix-` for all three. Every secret and every signature MUST be tried, and compared in constant
  time. A call that brings many signatures MUST NOT cost more than one that brings one.
- **FR-008**: A signed time more than five minutes from now in either direction MUST be refused.
- **FR-009**: `Scheme` of `[WebhookReceiver]` MUST name a class that implements `IWebhookScheme`, which gets the method, the headers, the
  raw body and the secrets, and answers the verified id, type and time, or a refusal. It MUST be able to say that the sender signs no time.
- **FR-010**: A body that is not valid UTF-8 MUST be refused.

### Once

- **FR-011**: A verified delivery MUST be stored in one transaction with the memory of its id. Deliveries with the same id for the same
  receiver and account MUST be answered as the first one and stored once, also when they arrive at the same time on two nodes, and when the
  receiver was renamed in between and its former name is an alias.
- **FR-012**: An id MUST be remembered for 30 days, and for a year when the sender signs no time: there the memory is all that stops a
  recorded delivery.
- **FR-013**: The endpoint MUST NOT call a handler and MUST NOT wait for one.

### The answer

- **FR-014**: The answers MUST be `200` without a body for a stored or repeated delivery, `404` for an unknown receiver, `401` for every
  fault of the signature, the headers, the time or the account, and `503` when it could not be stored or another call with the id is not
  done.
- **FR-015**: No answer MUST say why a delivery was refused. The log MUST say it, without the body, the signature or a secret.
- **FR-016**: The endpoint MUST count what it stored, what was a repetition and what it refused, by receiver and reason, as metrics.

### Accounts and hosts

- **FR-017**: `IWebhookSources` MUST answer the secrets for a receiver and an account, and a host MUST be able to replace it. The default
  MUST read `Elarion:WebhookReceivers:{name}:Secrets` and know no account.
- **FR-018**: Where one instance serves several tenants the sources MUST also answer the tenant, and the delivery MUST be stored and handled
  in that tenant.
- **FR-019**: A test host MUST be able to send a signed delivery to a receiver through the endpoint with one call.
- **FR-020**: The package MUST run on PostgreSQL and under Native AOT, in an application without tenants with nothing to set for it, with
  rows per tenant and with a store per tenant, and MUST refuse SQLite at the start with its name.
- **FR-021**: `Elarion.Mail` MUST declare the receiver `resend` when `Receipts` is `Webhook`, and only then.

## Success criteria

- **SC-001**: An application receives a Standard Webhooks delivery with one record, one handler and one setting.
- **SC-002**: A delivery of 10 KB is answered in under 20 ms in the median on the test machine, whatever the handler does.
- **SC-003**: Of 1,000 deliveries, each sent to two nodes at once, each is handled exactly once.
- **SC-004**: The published page shows a scheme for Stripe and one for GitHub, and a test runs both against the examples these services
  publish. For GitHub the page says what its signature leaves open.

## Out of scope

- Schemes for single services in the package.
- Handling a delivery while the sender waits, and answers with content, such as the challenge some services send at the registration.
- Registering the URL with the sender.
- A list of received deliveries. The [dead messages](../docs/capabilities/operating-jobs.mdx) show what failed.

## Decisions

- [ADR-0313](../docs/decisions/0313-a-received-webhook-is-verified-kept-once-and-handled-from-a-queue.md)
