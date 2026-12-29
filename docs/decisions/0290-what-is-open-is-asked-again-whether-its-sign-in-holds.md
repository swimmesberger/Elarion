---
type: Architecture Decision Record
title: "ADR-0290: What is open is asked again whether its sign-in holds"
description: "Each node keeps a list of the connections and streams it holds open with their principals. Sign-in checks, one per kind of credential, say which no longer hold: after a notice, when something opens, and every minute. A notice names an id and never ends anything itself, and a check that fails ends nothing."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T23:30:00Z }
status: stable
---
# ADR-0290: What is open is asked again whether its sign-in holds

- Status: Accepted
- Date: 2026-12-27
- Related: [ADR-0053](0053-bidirectional-client-connections.md) (connections),
  [ADR-0268](0268-the-server-ends-a-connection-with-a-reason-and-a-deadline.md) (the reason `Revoked`),
  [ADR-0244](0244-the-events-client-reads-its-stream-with-fetch.md) (a stream ends when its credential expires),
  [ADR-0269](0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md) (the guard of devices),
  [spec 0141](../../specs/0141-open-connections-end-with-the-sign-in.md)
- Amended by: [ADR-0300](0300-the-nodes-of-a-host-share-one-channel.md) (the notice is a hint of the core, `ISignInRelay` goes)

## Context

Authentication runs when a request arrives. A connection or a stream is one request that lasts, so what is withdrawn later does not reach
it. `Elarion.Devices` solved this for devices with a guard that asks the device's row again. Nothing in the guard but its statement is about
devices. A person who was locked out, a revoked app password and a disabled service account have the same need and no solution, and
most of what people have open is no connection but a stream of client events.

Who knows whether a credential still holds differs: Elarion's tables, ASP.NET Core Identity, or a table of the application.

## Decision

1. **One list per node of what is open, whatever carries it.** Connections and streams enter it with their principal and with how to end
   them. It is no directory: it holds what this node has open and nothing of other nodes, as ADR-0053 wants it.
2. **A sign-in check answers from the data, for many principals at once.** It names those whose sign-in no longer holds. There is one per kind
   of credential, and the application can add its own. One that does not know a principal does not name it, so it stays.
3. **The rule is "would the credential and its account, looked up now, let the same principal in".** It says what ends in each case without a list of events: a changed password
   ends the other browser and not the API token.
4. **A notice says where to look and nothing else.** It names an id, is sent after the commit, may be lost and may be wrong. So nobody can end a
   connection with it whose sign-in holds, and an id that a device and a person share does no harm. The devices' notice was built like this.
   The notice goes out with the commit of whoever wrote the change: with the caller's for the application's own data, and at once for app
   passwords and service accounts, which are written in a transaction of their own.
5. **Asked when it opens, after a notice, and every minute.** The minute covers a lost notice and every change nobody announces, which with
   Identity is all of them. A stream is asked about before it answers, and refused when its sign-in does not hold: a cookie can be accepted
   longer than its account.
6. **A check that fails ends nothing.** Otherwise a database that is away for a moment would end every connection of the application, and all
   clients would come back at once. Whoever was locked out during an outage keeps the connection until the database answers.
7. **The guard of devices is replaced by the general one**, and is its first check.

## Closest existing blocks

- **`DeviceConnectionGuard`** does this for devices. It becomes the general one instead of getting a sibling.
- **`IClientConnectionObserver`** says that a connection opened. It knows no streams and is told nothing about credentials; the general part
  uses it.
- **`IClientEventSubscriptionAuthorizer`** decides once whether somebody may subscribe to a resource. It is about the resource, not about
  the sign-in, and is not asked again.
- **`ISqlHints`** (since ADR-0300 `INodeHints`, in the core, which made the seam of this point unnecessary) carries the notice between nodes. The core knows no database, so it has a seam of its own for it, `ISignInRelay`, which
  `Elarion.Sql` implements on the hints in a few lines. `IClientCallRelay` and the backends of client events are such seams too, for a call that
  waits for its answer and for payloads that reach browsers. Neither can say "ask again about this id".
- **Cookie validation of ASP.NET Core** (`OnValidatePrincipal`, the security stamp validator) asks the same question, for a cookie and when
  a request arrives. It needs a request and cannot reach one that lasts.
- **Role leases and durable objects** keep a fact in the database that times out. What is open lives in a process and dies with it.

## Consequences

- Host and application write nothing for the sign-ins Elarion knows.
- A person who changes the password ends what the current browser has open as well, until it has the new cookie. Clients reconnect.
- With Identity's cookie, a page of somebody who lost a role gets no stream until the cookie has its new roles. Identity renews them at the
  first request after its interval, 30 minutes unless the host sets less. Ordinary requests keep the old roles for as long, as today.
- Opening a stream costs one question more per check.
- With Identity each person who has something open costs a few reads per minute and node. At the size Elarion is made for that is small.
- `Elarion.AppPasswords` depends on `Elarion` and no longer on the contracts alone, because its check is registered there.
- A store of app passwords that an application wrote needs one more read, and its removals must say whose app passwords went.
- A check of the application that names too many throws them out every minute. It is the application's code, and the log names the check.
- Whatever keeps an answer open in future has to enter the list. A test over all of them is what reminds us.

## Alternatives considered

- **Only a method that ends the connections of a user on every node.** Simple, and a lost notice then leaves a connection open for ever. It
  also has to be called at every place that withdraws access, and Identity's own methods do not call it.
- **Only the interval.** No notice and no seam for it. A stolen token that was just revoked would work for up to a minute, although
  devices already have a second.
- **Checking the sign-in at each message or event.** Exact, and a read per message. A stream that only sends would still need its own.
- **A short lifetime for everything that is open**, so that clients sign in again every few minutes. It needs no new part. It breaks
  the conversation of a connection for everybody in order to end a few, and an export would never finish.
- **A version per principal in a table of Elarion's**, raised at each change and compared. One read for all kinds, but a second truth beside
  Identity's and the application's own, which is wrong whenever somebody changes the first one directly.
- **Ending when the check fails.** Safer for one locked-out person, and an outage for everybody else.
- **Connections first, streams later.** Less work now. Most people have a stream and no connection, so the common case would stay open.
