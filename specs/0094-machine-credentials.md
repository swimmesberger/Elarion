---
type: Specification
title: "Spec 0094: Machine credentials"
description: "Machine clients and command-line tools use app passwords: a service account owns them instead of a person, a rotation keeps the old secret valid for an overlap, an API token arrives as the HTTP Basic password or in a named header as well as over Bearer, the host shapes the 401 challenge, and an application defines scopes of its own."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-21T21:00:00Z }
status: stable
---
# Spec 0094: Machine credentials

## Intent

The baseline is the published page [App passwords](../docs/capabilities/app-passwords.mdx) and
[spec 0081](0081-api-tokens.md). An app password belongs to a person, is replaced by revoking it and creating another,
and reaches the application's operations only as a Bearer token whose scope names permissions.

After this change machine clients and command-line tools can use them too. A **service account** owns app passwords
without being a person, and an administrator lists, disables and revokes. An app password is **rotated**: its successor
works at once and the old secret keeps working for an **overlap**, so a client that still holds it is not cut off. The API
token scheme reads a token the way command-line clients send it, as the password of HTTP Basic or in a header the host
names, and the host decides what the `401` says. An application issues **application scopes** of its own, checked by its own
code, next to `dav`, `calendar-feed:` and `api:`
([ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md)).

## User scenarios

### A build server calls the application as itself (P1)

Given a host with `AddElarionAppPasswords`, `AddElarionApiTokenAuthentication` on its operations, a role
`release-robot` that is granted `releases.publish`, and an administrator's handler over `IServiceAccounts`:

- When the administrator creates the service account `build-server` with the role `release-robot` and an app password for
  it with `AppPasswordScope.Api("releases.publish")`, then the secret is returned once.
- When the build server calls an operation that requires `releases.publish` with that token, then the operation runs,
  `ICurrentUser.UserId` is the service account's id, and `ICurrentUser.IsServiceAccount()` is `true`.
- When a person's token calls the same operation, then `IsServiceAccount()` is `false`.
- When the build server calls an operation that requires `releases.delete`, then the answer is `403`.

### An administrator stops a machine without losing it (P1)

Given that service account with two app passwords:

- When the administrator disables it, then the next request with either app password is answered `401`, and both are still
  listed.
- When the administrator enables it, then both work again.
- When the administrator deletes it, then its app passwords are gone.

### An administrator sees and revokes every app password (P1)

Given app passwords of two people and of one service account:

- When the administrator lists all of them, then each one says who owns it and whether that is a person or a service
  account.
- When the administrator lists those of service accounts only, then the people's are left out.
- When the administrator revokes a person's by its id, then the next request with it is refused.

### A secret is replaced while its clients still run (P1)

Given an app password that a fleet of machines uses:

- When it is rotated, then the new secret works at once and the old one keeps working for 24 hours.
- And the listing shows the old one as replaced, by which app password, until when it works, and when it was last used.
- When the 24 hours have passed, then the old secret is refused.
- When it is rotated with an overlap of zero, then the old secret is refused on the next request.
- When the new one is revoked during the overlap, then the old one is refused as well.

### A command-line client signs in (P1)

Given an API token scheme that accepts HTTP Basic and the header `X-Api-Key`:

- When a client sends `Authorization: Basic` with any user name and the token as the password, then it is signed in.
- When a client sends the token in `X-Api-Key`, then it is signed in.
- When a client sends the password of a calendar app or a feed token either way, then the answer is `401`.
- When the scheme names the user name `token` and the client sends another, then the answer is `401`.

Given an API token scheme with its defaults:

- When a client sends the token over HTTP Basic or in `X-Api-Key`, then the answer is `401`.

### A protocol needs its own challenge (P1)

Given a host whose challenge hook names a token endpoint, a service and a scope:

- When a request without a credential is refused, then the answer is `401` with
  `WWW-Authenticate: Bearer realm="https://example.com/token", service="example.com", scope="repository:web:pull"`.
- When a value holds a quotation mark, then the header still holds one well-formed challenge.

### An application checks a scope of its own (P1)

Given a scheme that accepts the application scope `registry` with a check that parses it:

- When a client sends a token of scope `registry:pull=acme/web`, then the check runs, and the request is signed in when the
  check admits it.
- When the check refuses it, then the answer is `401`.
- When that client calls an operation that requires a permission the check did not name, then the answer is `403`, also when
  the token's owner holds that permission.
- When the token is sent to a scheme that does not accept `registry`, then the answer is `401`.

## Requirements

Service accounts:

- FR-001: `IServiceAccounts` MUST create, update, find, list, disable, enable and delete a service account, which has a
  name, an optional description and the roles it holds.
- FR-002: Creating or renaming a service account to a name another one has, ignoring case, MUST fail with
  `service_account.name_taken`, and an unknown id MUST fail with `service_account.not_found`.
- FR-003: An app password MUST belong to a principal of one kind, a person or a service account. The listing, the match of
  a verification and the claim `elarion:principal_kind` of the signed-in principal MUST say which.
- FR-004: Creating an app password for a service account that does not exist MUST fail with `service_account.not_found` and
  store nothing.
- FR-005: Verification MUST refuse every app password of a disabled service account, from the next request on, and accept
  them again once it is enabled.
- FR-006: Deleting a service account MUST delete its app passwords.
- FR-007: The schemes MUST sign a service account in with its id as `ICurrentUser.UserId`, its name and its roles, without
  code of the host. A host MAY replace how that principal is created.
- FR-008: An API token of a service account MUST hold a permission only when its roles or the host's grants give it and the
  token names it.
- FR-009: `IAppPasswords.ListAllAsync` MUST list the app passwords of every principal, in pages and optionally of one kind,
  and `RevokeAnyAsync` MUST revoke an app password by its id whoever owns it.

Rotation:

- FR-010: `IAppPasswords.RotateAsync` MUST create a successor with the owner, the name and the scope of the app password it
  replaces, and return the successor's secret once. An expired one MAY be rotated while it is listed; nothing overlaps then.
- FR-011: The replaced app password MUST keep verifying until the overlap ends, and never past its own expiry. The overlap
  is `AppPasswords:RotationOverlap`, 24 hours by default; a call MAY give another.
- FR-012: An overlap of zero MUST end the replaced app password, and every one it replaced earlier, at once.
- FR-013: The successor MUST expire when the call says so. Otherwise it MUST get the lifetime the replaced app password was
  created with, and no expiry when that had none.
- FR-014: Rotating an app password that was replaced already MUST fail with `app_password.already_replaced`, and of several
  concurrent rotations of one app password exactly one MUST succeed.
- FR-015: A replaced app password MUST NOT count toward `AppPasswords:MaxPerUser`, and a principal MUST NOT hold more than
  that many replaced ones.
- FR-016: Revoking an app password MUST refuse it from the next request on, together with those it replaced. Revoking a
  replaced one MUST leave its successor valid.
- FR-017: The last use MUST be recorded for each app password on its own, and the listing MUST show for a replaced one when
  and by which it was replaced and until when it works.
- FR-018: A secret MUST start with the prefix the host configures and consist only of `A-Z`, `a-z`, `0-9`, `_` and `-`, so a
  client can put it into a URL path as it is.

How a token arrives:

- FR-019: The API token scheme MUST read a token from the password of HTTP Basic only when the host sets `AcceptBasic`. It
  MUST accept any user name, or only the one `BasicUserName` names.
- FR-020: The API token scheme MUST read a token from a request header only when the host names the header in
  `TokenHeaders`. A request that carries a named header MUST be decided by that header alone.
- FR-021: The API token scheme MUST refuse an app password of scope `dav` or `calendar-feed` however it arrives, and the
  app-password scheme MUST refuse one of scope `api` or of an application scope.
- FR-022: `ForwardWithoutCredentialTo` MUST forward only a request that carries no credential the scheme reads.

The challenge:

- FR-023: `OnChallenge` MUST run for every `401` challenge of both schemes, with the challenges about to be sent and whether
  a credential was refused. The host MUST be able to change, add and remove challenges and to answer the request itself.
- FR-024: A challenge's parameters MUST be sent as quoted strings that stay well-formed whatever text the value holds.
- FR-025: With `AcceptBasic`, the default answer to a missing or refused token MUST offer both Bearer and Basic.

Application scopes:

- FR-026: `AppPasswordScope.Application` MUST create a scope of a name and an optional argument, and refuse the names of
  Elarion's own scopes.
- FR-027: The API token scheme MUST accept an application scope only when the host names it with a check
  (`AcceptScope`), and MUST refuse the request unless the check admits it.
- FR-028: A caller signed in through an application scope MUST hold a permission only when the check names it and its owner
  holds it, and none when the check names none.
- FR-029: A scheme MAY refuse `api` scopes (`AcceptApiScope = false`), so that it serves application scopes only. A scheme
  that accepts no scope at all MUST fail the start.

Existing data:

- FR-030: The migration MUST keep every stored app password valid, as a person's, without a new secret.

## Success criteria

- SC-001: A machine's credential can be replaced without a moment in which neither the old nor the new one works.
- SC-002: No credential reaches a route it could not reach before unless the host asked for it.
- SC-003: Tools that only know a user name and a password, or an API key header, need no change to sign in.

## Out of scope

- Exchanging a signed token of another issuer (a CI system's identity token) for an app password.
- Registries' token endpoints and wire formats. The host builds them on the scheme and the challenge hook.
- A management UI or handlers. Management stays the application's.
- Principal kinds an application defines itself, such as an agent that acts for a person.
- A checksum inside the secret, and showing part of a secret in the listing.
- Caching verifications. Every request reads the store, so revoking and disabling take effect at once.
- Describing Basic and the named headers in the OpenAPI document. The scheme is still listed as HTTP bearer, which it always
  accepts.

## Decisions

- [ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md): service accounts,
  rotation, extraction, the challenge hook and application scopes.
- [ADR-0237](../docs/decisions/0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md): API tokens and the
  permission ceiling, which this amends.
- [ADR-0111](../docs/decisions/0111-caldav.md): app passwords.
