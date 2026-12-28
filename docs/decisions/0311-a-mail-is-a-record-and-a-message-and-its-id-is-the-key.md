---
type: Architecture Decision Record
title: "ADR-0311: A mail is a record and a message, and its id is the key"
description: "Elarion.Mail writes a mail and a message of the queue with the same id in the caller's transaction; that id is the idempotency key of every attempt. The mail service is an HTTP API in Resend's request shape, its receipts are followed, and a mail whose fate is unknown ends as uncertain and is never sent again under a new key. SMTP is a recipe, not a package."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# ADR-0311: A mail is a record and a message, and its id is the key

- Status: Accepted (2026-12-28), not built yet
- Date: 2026-12-28
- Related: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (the queue),
  [ADR-0206](0206-a-protected-column-holds-a-protected-value-the-application-protects.md) (protected columns),
  [ADR-0205](0205-the-application-s-public-base-url.md) (links in a mail),
  [ADR-0313](0313-a-received-webhook-is-verified-kept-once-and-handled-from-a-queue.md) (Resend's webhooks),
  [ADR-0314](0314-a-queue-can-hold-one-key.md) (the rest of one account), [spec 0158](../../specs/0158-mail.md),
  [research](../research/2026-12-28-mail-apis-and-webhook-formats.md)

## Context

Every application sends mail, and none finds help here. Each writes a sender port, an adapter and a job around it, and each has to answer
the same questions alone: what happens when the command rolls back, when the process dies after the call, when the service says "accepted"
and fails an hour later.

The queue answers the first half. A message is written in the caller's transaction, is tried again, and has an id that is the same in every
attempt. The page on queues shows a mail sender as its example. Three things are left, and they are the difficult ones:

- **A key is only as good as its life.** Resend forgets a key after 24 hours; a relay may keep it for good. An operator who sends a dead
  message again after a weekend sends a second mail, if the first attempt got through and only its answer was lost.
- **The call must be the same each time.** The same key with a changed mail is refused. So what a retry sends cannot be made again from the
  data of the application, which changed meanwhile.
- **"Accepted" is not "sent".** The answer to the call is a receipt. The failure comes later, by polling or by a webhook, and has no message
  in the queue any more that it could fail.

## Decision

1. **A mail is a record and a message with the same id,** as a job is. `IMailer.EnqueueAsync` checks the mail and writes both on the
   caller's SQL session. The record `elarion_mails` holds what is sent and what became of it; the message `mail.send` holds nothing. The
   queue keeps no dead message for it: the record says how it ended, and there is one place to look.
2. **The id is the key.** Every attempt sends it as `Idempotency-Key`, a UUID in its usual form. Nobody can set or change it.
3. **What is sent is fixed at the enqueue,** with the sender and the reply address of that moment. A retry reads the record, never the
   application. The writer of the request is deterministic: the same record gives the same bytes, a field that is not set is left out, and a
   test holds the bytes of a sample, so that an update of Elarion does not change a mail that waits.
4. **Attachments are rows of the mail,** `elarion_mail_attachments`, with their bytes. They commit with the mail, nobody can change them,
   and they go when the mail cannot be sent again. The limits of the stricter service hold for both and are checked at the enqueue: a
   subject of 512 characters, 262,144 bytes of text and HTML, 5 attachments, 10 inline images, 15,000,000 bytes together.
5. **One mail has one recipient.** A mail to three people is three mails, each with its own fate. There is no `cc` and no `bcc`.
6. **A mail can be in doubt.** Before a call, the record says since when a mail may have been taken. A definite answer takes that back, and
   so does a call for which there was no connection. While a mail is in doubt it is tried again only as long as the service remembers the
   key: 23 hours for Resend, without a limit for a relay whose keys never expire. After that, or when its twenty attempts in about three
   days are used up, it ends as **`Uncertain`**, not as `Failed`. The relay looks a key up before it checks the mail. So its refusal also
   says that no earlier call was taken, and a mail in doubt is asked for once more even when its expiry has passed. Only the service itself
   can refuse: a `4xx` without its error in the body, and every `404`, may come from a proxy in between and counts as no answer.
7. **Nothing sends an uncertain mail again,** no retry and no operation. A person who learned what happened settles it, as sent or as not
   sent. `Failed`, `Expired` and `Bounced` are certain, so an operator may send such a mail again, once: as a new mail with a new key,
   linked to the first. A second call answers the mail that exists. The operation asks the service for the receipt before that: the people
   of a relay can settle or send a mail there, too.
8. **A receipt is followed.** The transaction that stores a receipt which is not final sends a second message, `mail.follow`. It asks for
   the receipt, first after ten seconds and at last every six hours, for eight days at most. A receipt that says `uncertain` is followed as
   well, because the relay can still learn what happened. With Resend a host can choose webhooks instead (ADR-0313), and with an API key
   that may only send, webhooks or no receipts at all. A follow-up that ends without news says so on the record. A state only moves forward,
   so the order of the news does not matter.
9. **The states are the sender's knowledge and no more:** `Waiting`, `Accepted` (the service took it), `Sent` (a mail server took it),
   `Delivered` (the recipient's mail server took it; only Resend says so), `Bounced`, `Failed`, `Expired`, `Uncertain`, `Cancelled`,
   `Captured`. No state says that a person saw it. Opens and clicks are not kept.
10. **The application hears about trouble,** by two integration events: `MailUndelivered` for `Bounced`, `Failed`, `Expired` and
    `Uncertain`, and `MailComplained`, which only webhooks can tell: a poll ends with `Delivered`, and a complaint comes later. It asks for
    everything else with `FindAsync`.
11. **What is wrong with the account stops the account, what is wrong with the mail ends the mail.** The account is the key of the messages,
    with one call at a time and a second one for confidential mails. `401`, `429` and a service that does not answer hold that key
    (ADR-0314), so a wrong API key does not fail a thousand mails, and the account of one tenant does not delay another. A hold is logged,
    counted and shown with the mails that wait. A `403` postpones its mail and no other: it can mean the account, but also this recipient or
    this reply address, and one such mail must not stop the rest. Another refusal is `Failed` at once.
12. **The mail service is chosen by one setting,** `Elarion:Mail:Service`: `Resend`, `Relay` or `Capture`. It decides what differs: how long
    a key lives, whether `from` and `expires_at` are sent, and which receipt is final. It is never guessed from the address.
13. **The sender belongs to the account, not to the mail.** `IMailAccounts` answers the service, address, name, key, sender and reply
    address. The default reads the configuration, which is all that an application without tenants needs; one instance that serves several
    tenants replaces it and answers for the current one. A module sets the text and at most `ReplyTo`. The API key is read at the call and
    is in no record. A mail in doubt goes to no other account than the one that may have it. Accounts are told apart by service, address and
    name; without a name a digest of the API key stands for it, so a host that only renews its key sets a name.
14. **Without a service, a host in Development captures.** The mail runs through the same queue and ends as `Captured`; its text is in the
    log and in the operations. Any other host without a service does not start. A test reads what was sent from the same records.
15. **SMTP is not shipped.** `IMailTransport` is public, and the page shows a transport over an SMTP library. It says that its service keeps
    no key, so by point 6 a mail in doubt ends as `Uncertain` after one attempt. No host changes to SMTP by itself.
16. **Identity's mails go through it.** `Elarion.AspNetCore` implements ASP.NET Core Identity's plain `IEmailSender` over `IMailer`. The
    words are Identity's until the application registers its own `IEmailSender<TUser>`. These mails are confidential.
17. **A confidential mail** (`Confidential = true`) is for a link or a code that gives access. Its content is a protected column, no
    operation answers it, and it is deleted once a service took the mail or it ended. It has no files and no unsubscribe URL, which would be
    stored in the clear.
18. **Unsubscribing is the application's.** `Unsubscribe` takes an `https` URL, and the package writes the two headers of the one-click
    method. Who gets which mail is data of the application; the page shows the operation behind the URL.
19. **Templates stay out.** A mail takes a text and an HTML string, whoever made them. Nothing in this design needs to know more.
20. **One package, `Elarion.Mail`,** with the opt-in module `Mail` and its operations. The contract is in `Elarion.Abstractions.Mail`, so a
    module needs no more.
21. **A once-key is about the mail that arrived or still may.** A second enqueue with the key answers the first mail, with its state, while
    that one waits, was sent or is uncertain. A mail that certainly did not arrive frees its key: the corrected address of a customer gets
    the invoice.

## Closest existing blocks

- **The queue** has the transaction, the retries, the expiry, the hold and the stable id, and is used for all of it. It deletes what is
  done, so it cannot say what became of a mail.
- **A job** has a record, a once-key and a page, and comes closest. But a job ends with the call, while a mail goes on. An operator may run
  any failed job again, which is what must not happen to an uncertain mail. And its command would hold 20 MB of base64 in the list everybody
  reads who may see jobs.
- **Web Push** sends one message per device and has no record: a notification that is lost is not looked for. A mail is.
- **Blobs** keep files. They may live in another store that knows nothing of the transaction, and the application can replace or delete one
  between two attempts. A device release keeps its image in its own table for the same reason.

## Why it is a package

Two needs that differ admit it: a link or a code that somebody waits for in front of the screen, and a document, such as an invoice with a
PDF, whose arrival somebody has to prove. ASP.NET Core Identity, which Elarion already integrates, has the first in every application. The
maintainer accepted this as enough on 2026-12-28 (ADR-0307, decided at the same time).

## Consequences

- An application sends a mail with one call and has no sender port, no job and no adapter for it.
- A mail exists exactly when the caller's changes do, and is sent once as far as the service allows. Where nobody can know, the record says
  so.
- `Uncertain` needs a person, who can settle it. It is rare: a call that reached the service without an answer, and then a service that
  stays away, for a day with Resend and for three with a relay.
- Mails are in the database: with three writes more per mail than a bare message, and with personal data that a retention of 30 days ends.
- Each mail costs one or two reads of its receipt, counted against the limit of the service.
- A mail to many people is many mails. A newsletter to 100,000 addresses is not what this is for.
- A host with confidential mails needs a key ring. One with Identity has it.
- Moving a host from one account to another leaves mails that are in doubt uncertain. The others go to the new one.
- One call at a time is some three to ten mails a second. A thousand invoices take minutes, which is also what the services allow.
- `Relay` is an option for whoever runs a service that keeps the rules. The page states them, and the tests' stand-in follows them.

## Rejected alternatives

- **A message without a record,** and dead messages as the operator's view. The thinnest form. The failure that comes after the call has
  nowhere to go, a sent mail leaves no trace, and a dead message can be sent again after its key expired.
- **A job `mail.send`** beside a record for the state. Two records per mail and two pages, of which one offers the retry that must not
  happen.
- **A new key for a retry after a day.** It turns "perhaps not sent" into "perhaps sent twice", without telling anybody.
- **`Uncertain` as a kind of `Failed`.** Every caller would send it again.
- **Every `4xx` as a refusal.** Shorter, and a proxy that answers `404` while the relay restarts would turn "perhaps sent" into "not sent".
- **A once-key that holds for as long as the record,** as with a job. The command that runs again after a bounce would report a success and
  send nothing.
- **Holding the whole queue** for the host's account, and postponing one by one for a tenant's. Two rules, and the second one claims every
  waiting mail for each rest.
- **Several calls at a time per account.** Faster for a batch. An account that does not answer then takes every place of the node.
- **Many mails in one call.** A loop in the caller's transaction does the same.
- **Attachments as references to blobs.** Less data in the table. The bytes could change under the key, and the mail package would need a
  blob store. An application that keeps the file anyway pays for a copy that lives for minutes.
- **Storing the request as sent.** The bytes would surely be the same, but hold the base64 of all attachments again and tie the record to
  one service. A deterministic writer with a test does the same.
- **Resend's .NET SDK** as the client. It asks for `/emails` at the root of the host, so a base address with a path does not work, and it
  would decide the bytes of the request, which have to stay the same. The two calls are small.
- **SMTP as a package.** Many small hosts have only that. But it knows no key and no receipt, so it cannot do what this package promises,
  and it brings a dependency for a part that takes some forty lines. The seam is ready if experience says otherwise.
- **SMTP as a fallback** when the service does not answer. This is the case in which a mail may already be on its way.
- **A package per service.** The services share one request shape; the differences are five facts, not a package.
- **`From` on the mail.** A relay refuses it, so a module that sets it runs in one host and fails in the other.
- **Several recipients.** `last_event` is one per mail. With several, nobody knows who got it.
- **An event per change of state.** One or two entries more per mail for news that nearly nobody needs.
- **An unsubscribe list in the package.** It would know addresses, while the application knows people and the kinds of mail they chose.
- **A mail server for development.** The records and the operations already show each mail.
