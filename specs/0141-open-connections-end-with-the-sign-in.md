---
type: Specification
title: "Spec 0141: Open connections and streams end with their sign-in"
description: "When a person is locked out, an app password is revoked or a service account is disabled, the connections and streams they still have open end on every node, as those of a blocked device do today. An application with accounts of its own adds a check."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T23:30:00Z }
status: stable
---
# Spec 0141: Open connections and streams end with their sign-in

## Intent

The baseline is [Ending a connection](../docs/capabilities/connections/index.mdx) and
[Open connections end](../docs/capabilities/devices.mdx) of devices. A request is checked when it arrives, but a connection or a stream
is checked once and may then stay open for days. For a device Elarion ends it when the device is blocked. For everybody else nothing
does: a person who was locked out goes on receiving client events, and a revoked app password keeps its connection. The application has
to write that itself, for every node. After this change the rule that devices have holds for every sign-in: what is open ends when the
same credential would not be let in again. Elarion knows this for ASP.NET Core Identity, app passwords, service accounts and devices.
An application with accounts of its own says it in one class, a **sign-in check**.

```csharp
// Accounts of the application's own. The three kinds Elarion knows need none of this.
public sealed class AccountCheck(ISqlSession db) : ISignInCheck {
    // Gets the principals of what is open and answers those whose sign-in no longer holds.
    public async ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(
        IReadOnlyList<ClaimsPrincipal> principals, CancellationToken ct) { … }
}

builder.Services.AddElarionSignInCheck<AccountCheck>();

// In the command that closes an account, so that it happens at once and not within a minute.
await signIns.ChangedAsync(command.UserId, ct);              // ISignIns
```

## User scenarios

### What was withdrawn stops at once (P1)

- Given an app password with an open connection on another node, when it is revoked, then the connection ends as `Revoked` within a
  second.
- Given a service account with an open stream of client events, when it is disabled or deleted, then the stream ends within a second, and
  the attempt to open it again is refused. When it only loses a role, then the stream ends and can be opened again without the role.
- Given an app password that was rotated, when its overlap is over, then the connections it opened end within a minute, and those its
  successor opened stay.
- Given a person with two app passwords, when one is revoked, then the connections of the other stay.
- Given a blocked, retired or newly paired device, when it has a connection or a stream open, then that ends as it does today.

### A person is locked out (P1)

- Given a host with ASP.NET Core Identity and a person with an open page, when the person is locked out or deleted, may no longer sign
  in, or loses a role, then the connections and streams of the page end within a minute, without code of the application.
- Given the same, when the command that locks the person out says so with `ChangedAsync`, then they end within a second.
- Given a person who changes the password, when another browser is signed in with the old one, then what that browser has open ends.
- Given the same person's API token, when the password changes, then its connections stay, because the token still signs in.

### The application has accounts of its own (P1)

- Given an application behind an authenticating proxy with a table of its own for closed accounts, when it registers a sign-in check, then
  the connections and streams of a closed account end on every node.
- Given a command that closes an account and fails after `ChangedAsync`, when it is rolled back, then nothing ends.
- Given two checks, when one of them says that a sign-in has ended, then what is open ends, whatever the other says.
- Given a principal that no check knows, when it has a connection open, then the connection stays open as it does today.

### A failure does not throw everybody out (P2)

- Given a node with open connections, when the database does not answer a check, then none of them ends, the failure is logged, and the
  check is asked again within a minute.
- Given a notice between two nodes that is lost, when the person is locked out, then the other node ends the connections within a minute.
- Given a person who is locked out while their connection is being opened, when it is open, then it does not stay open.
- Given a person who was locked out and whose cookie the host still accepts, when the page opens its stream again, then it is answered
  `401` and gets nothing from the stream.

### The client learns why (P2)

- Given a WebSocket, when its sign-in ended, then the client receives the close status `1008` with the reason `revoked`.
- Given an export that a stream handler answers, when the sign-in of its caller ends in the middle, then the client sees a stream that
  failed, and not one that is complete.
- Given a page with the generated events client, when its stream ends because the sign-in did, then the client connects again, is answered
  `401` and does what it does for an expired session.

## Requirements

### What ends

- **FR-001**: When the sign-in behind a connection no longer holds, the connection MUST end with the reason `Revoked`, on every adapter.
- **FR-002**: The same MUST hold for every open answer of a stream: the client events endpoint, the answers of stream handlers and of
  journals over HTTP, ordered streams, and gRPC server streaming.
- **FR-003**: A sign-in holds as long as its credential and its account, looked up now, would still let the same principal in with every role
  it has. Gaining a role or changing a name MUST NOT end anything.
- **FR-004**: An answer of a stream handler, a journal or an ordered stream that ends this way MUST NOT look complete to the client. gRPC
  MUST answer the status for a caller that is not signed in.
- **FR-005**: A connection or stream without a signed-in principal MUST NOT be checked. One that signs in later (promotion) MUST be checked
  from then on.
- **FR-006**: An operation that is being handled when its connection ends keeps the time it has today. Work the caller started before, such
  as a job, MUST NOT end.

### When it ends

- **FR-007**: After a change that Elarion makes itself (FR-012, FR-013) or that the application names (FR-018) has committed, what is open
  MUST end within one second on every node that shares the PostgreSQL database.
- **FR-008**: Without a notice, or when it is lost, it MUST end within 60 seconds.
- **FR-009**: What is opened while the sign-in ends MUST NOT stay open. A stream whose sign-in no longer holds when it is opened MUST be
  refused as a caller who is not signed in is, before anything of it is sent.
- **FR-010**: A check that fails or does not answer MUST NOT end or refuse anything. It MUST be logged and asked again within 60 seconds. The other
  checks MUST still count.

### What Elarion knows

- **FR-011**: These checks MUST be there without code of the application, wherever connections or streams are served.
- **FR-012**: App passwords and API tokens: a revoked, expired or replaced one ends once it is no longer accepted. A credential that
  the application's own verifier accepted MUST NOT be judged by Elarion's store.
- **FR-013**: Service accounts: a disabled or deleted one ends, and one that lost a role the principal has.
- **FR-014**: ASP.NET Core Identity, with `AddElarionIdentity`: a person who is missing, locked out or refused by
  `SignInManager.CanSignInAsync` ends, and one who lost a role that Identity gave them and still stores (one that was deleted for
  everybody cannot be told from a role of the application). For a person who signed in with a cookie, a
  changed security stamp ends the sign-in as well; for one who used an app password it MUST NOT.
- **FR-015**: `AddElarionIdentitySignInCheck<TUser, TRole>()` MUST register the check of FR-014 for a host that sets up Identity itself, and
  MUST take the application's own rule, as `AddElarionIdentityAppPasswordPrincipals<TUser>` does. A host whose Identity has no roles
  leaves out the second type; one that has roles and leaves it out MUST NOT start, because a lost role would end nothing.
- **FR-016**: Devices MUST keep the behavior of [spec 0111](0111-device-identity.md), FR-030 to FR-032, and gain FR-002.
- **FR-017**: Two principals of different kinds that have the same id, such as a device and a person, MUST NOT end each other's connections.

### What the application says

- **FR-018**: `ISignIns.ChangedAsync(userId)` MUST make every node ask the checks again about what that principal has open. In a unit of
  work it MUST take effect with the commit and not at all after a rollback. One that no handler owns tells nobody of its commit, so there the
  call MUST throw and say to make it after the commit. It ends nothing by itself.
- **FR-019**: `AddElarionSignInCheck<T>()` MUST register a sign-in check of the application. Any number can be registered, and one is
  enough to end a sign-in.
- **FR-020**: A check MUST get many principals in one call, so that it can ask with one statement. It runs as the application, in the
  tenant of the principals it gets. A principal it does not name stays.
- **FR-021**: `ISignInCheck` and `ISignIns` MUST be usable in a module without a reference to a web framework or to the connections package.

### Operating it

- **FR-022**: What ends this way MUST be logged with the check that said so and without a credential, and connections and streams SHOULD be
  counted in the metrics by check, never by person.
- **FR-023**: A host without open connections and streams MUST NOT ask any check.
- **FR-024**: Without PostgreSQL, a notice reaches only the node it was given on; FR-008 holds for the others.

## Success criteria

- **SC-001**: An application with one of the sign-ins Elarion knows writes no code for this, and one with accounts of its own writes one
  class.
- **SC-002**: Nobody whose access was withdrawn receives anything over an open connection or stream a minute later, as long as the
  database answers.
- **SC-003**: While nothing opens or changes, each of Elarion's own checks asks once per person every 50 seconds on a node, however many
  pages that person has open. A request that opens nothing costs nothing more.
- **SC-004**: An outage of the database ends no connection.

## Out of scope

- **A permission that a role loses.** Where permissions are granted to roles in Elarion's grants, the next call sees it. Where they are
  claims made at sign-in, as Identity's role claims are, the principal keeps them until it signs in again. The application can end the
  sign-ins of the people concerned by updating their security stamps.
- **The time at which a token or cookie expires**, for a connection. A stream of client events ends then already; whether a connection
  should is its endpoint's decision, as before.
- **Signing out in one browser.** Nothing on the server says which connection belongs to which cookie. "Sign out everywhere" is a changed
  security stamp.
- **Ending connections without a reason in the data.** A client would be let in again at once. `CloseAsync` does that for one connection.
- **Accounts that only another system knows**, such as the proxy or an OpenID Connect provider. The application's check can ask it or a copy.
- **Downloads and uploads.** They end by themselves.

## Decisions

- [ADR-0290](../docs/decisions/0290-what-is-open-is-asked-again-whether-its-sign-in-holds.md): what is open is asked again whether its
  sign-in holds.
