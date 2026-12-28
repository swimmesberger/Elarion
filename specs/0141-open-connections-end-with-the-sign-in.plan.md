---
type: Plan
title: "Plan 0141: Open connections and streams end with their sign-in"
description: "One list per node of what is open and who signed in, asked again by the sign-in checks after a notice, when something opens, and at an interval. The guard of devices becomes the first check."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T23:30:00Z }
status: stable
---
# Plan 0141: Open connections and streams end with their sign-in

Builds [spec 0141](0141-open-connections-end-with-the-sign-in.md) on
[ADR-0290](../docs/decisions/0290-what-is-open-is-asked-again-whether-its-sign-in-holds.md), in two pull requests: the list, the notice,
devices and app passwords first, then Identity.

## What was read first

- `DeviceConnectionGuard` has the whole shape: a hint, a check when a connection opens, all of them every 50 seconds, nothing ended when
  the read fails. Only the statement and `Claimed.Of` are about devices.
- No other code of the packages closes a connection as `Revoked`.
- ASP.NET Core Identity (`UserManager.cs` of the releases 10.0.0 and 11.0.0, which are the same in this): it changes the security stamp for the
  password, the user name, the email address, the phone number, two factors, a removed login and the authenticator key. It does **not** for a
  lockout, a role or a removed passkey. So the check asks for the lockout and the roles itself, and the page names the call for the passkey.
- A cookie is compared with the stamp and gets its roles again every 30 minutes by default (`SecurityStampValidatorOptions.ValidationInterval`).
  Until then a request with the cookie of a person who was locked out is let in, and has the roles it had. A page whose stream was ended would
  open it again and lose it again, over and over. So a stream is asked about before it answers (FR-009).

## Pieces

| Package | What |
| --- | --- |
| `Elarion.Abstractions`, `Identity` | `ISignInCheck`, `ISignIns`; `IOpenSignIns.OpenAsync(ClaimsPrincipal, string)`, which enters it in the list, asks the checks and answers an entry to dispose, or null when the sign-in does not hold, for whatever keeps a caller's answer open. The entry has a token that is cancelled at the end; the text names what is open in the log. `IOpenSignIns.AskAgain(userId)` sends an id at once, for a change that is committed; `ISignInRelay`, which brings an id to the other nodes |
| `Elarion` | `OpenSignIns`, the list of a node and the hosted service that asks; `SignIns`, which hands the id to the relay after the commit (`IAfterCommit`), and `StreamOperationInvoker`, which enters every stream a transport starts; `AddElarionSignInCheck<T>()` |
| `Elarion.Sql` | The relay on `ISqlHints`, channel `elarion_sign_ins`, registered beside the hints of PostgreSQL |
| `Elarion.Connections` | An `IClientConnectionObserver` that tracks a connection when it registers or is promoted, and ends it with `CloseAsync(Revoked)` |
| `Elarion.ClientEvents.AspNetCore` | Joins the token that ends a stream at the expiry of its credential |
| `Elarion.AspNetCore` | The stream results of `ElarionHttpResults` and `MapElarionStream`: end by aborting the response, as a failing stream does today |
| `Elarion.Grpc` | `GrpcStreamOperationInvoker`: `UNAUTHENTICATED` |
| `Elarion.Devices` | `DeviceConnectionGuard` goes; `DeviceSignInCheck` has its statement. The change notice of a device goes to `IOpenSignIns.AskAgain` |
| `Elarion.AppPasswords` | `AppPasswordSignInCheck`, which reads by the ids in `elarion:app_password_id`; `IAppPasswordStore` gets a read of many ids, which brings the service accounts along as the read by hash does, and its removals say whose app passwords went. `RevokeAsync`, `RotateAsync`, `DisableAsync`, `UpdateAsync` and `DeleteAsync` call `IOpenSignIns.AskAgain` |
| `Elarion.AspNetCore` | `IdentitySignInCheck<TUser>`, registered by `AddElarionIdentity`, so that it holds for the EF Core stores and for those on the SQL session |

- **The id in a notice is only where to look.** The checks decide from the data, so an id two kinds of principals share costs a read
  and nothing else (FR-017).
- **Which principals are whose** (FR-012, FR-014). A device by its identity, as today. An app password by its claim, and only when
  `IAppPasswords` verified it: the default verifier marks the match, and the scheme adds the mark as a claim. A person by the
  authentication type that Identity's claims factory gives its identities, for a cookie as well as for an app password whose principal the
  factory made. One that carries the claim of an app password is not compared with the security stamp.
- **A lost role** (FR-014) is a role of the principal that Identity stores and the person no longer has. A role that a claims
  transformation of the application adds is none of Identity's, so it ends nothing. Only `RoleManager<TRole>` knows what Identity stores, so
  the registration takes the role type. Making the principal again with the claims factory and the transformation needs no role type, but a
  transformation may read the request, which a check has not, and would then end everything. A role that was deleted for everybody is
  not noticed.
- **One question per person.** The list groups by check and principal id. The device and app password checks are one statement for all;
  Identity is asked person by person through `UserManager`, because its stores have no read of many, in a scope of its own and spread
  over the interval.
- **A token and not a callback** says that an entry ended. `Dispose` of a registration waits for a callback that runs, so a transport never
  aborts a request that is over and whose context serves another one.
- **After the commit, or at once.** `ISignIns` waits for the commit of the handler that runs. App passwords and service accounts are written in a
  transaction of their own, whatever becomes of the caller's, so their notice goes out at once: after the caller's commit it would be lost
  with a caller that fails. `ISignIns` refuses a unit of work that no handler owns, because nothing would tell it of the commit.
- **Lost roles of a service account** are found by a claim with the roles the account had at the sign-in. Without it, a role the application
  added to the principal would look like one the account lost.
- **The node listens** for notices from the first time something opens, and then looks at everything once.
- **The interval** is 50 seconds, and the timer runs only while something is open.
- **When something opens** (FR-009): it is entered in the list first and asked about after that, so a change that commits later finds it
  there. A stream asks before its answer begins, so it can still say `401`. A connection is asked about once it is registered, as devices are
  today.
- **Tenants** (FR-020): one call per tenant of the principals, read as a request reads it. Elarion's own checks read the catalog.

Nothing is stored, and there is no migration.

## Tests

| Seam | What it shows |
| --- | --- |
| `OpenSignIns` with a check of the test and a fake clock | FR-005, FR-008 to FR-010, FR-019, FR-020, FR-023 |
| One theory over all that stays open (WebSocket, TCP, client events, stream handler, journal stream, ordered stream, gRPC) | FR-001, FR-002, FR-004 |
| `ISignIns` in a unit of work, committed and rolled back | FR-018 |
| Two hosts on one PostgreSQL | FR-007, and FR-008 with the hint suppressed |
| App passwords: each way to end one, a second one of the same person, a verifier of the application | FR-012, FR-013 |
| Identity on its stores: lockout, deletion, role, stamp, own rule, a claims transformation that adds a role, an API token | FR-014, FR-015 |
| The existing tests of the device guard, unchanged | FR-016, FR-017 |
| The generated events client against a stream that ends and answers `401` | The last scenario |
| `Elarion.AotHost` | A revoked token's stream ends in the native binary |

## Documentation

Ending a connection, the device section, client events, streams, app passwords, Identity, current user and proxy identity (what to do
without a store of its own); packages; `CHANGELOG.md`; the skill.
