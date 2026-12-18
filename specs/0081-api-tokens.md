---
type: Specification
title: "Spec 0081: API tokens"
description: "A person creates an API token, an app password with the api scope that names the permissions and permission sets it may use and may expire; a script sends it as a Bearer token and runs the application's operations as its user, holding only the permissions both the user and the token have, and reaching only operations a permission in the token admits."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T12:40:00Z }
status: stable
---
# Spec 0081: API tokens

## Intent

The baseline is the published page [App passwords](../docs/capabilities/app-passwords.mdx). App passwords give a
calendar app a credential of its own, never the application's operations.

After this change, an application lets a person create an **API token**: an app password with the `api` scope. The
scope names the permissions and permission sets the token may use, and the token may carry an expiry. A script or an
integration sends the token as a Bearer credential and runs the application's operations as that person. It holds
only what both the person and the token allow, through a **permission ceiling** on its principal, and it reaches only
operations that a permission in the token admits
([ADR-0237](../docs/decisions/0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md)).

## User scenarios

### A person creates an API token and a script uses it (P1)

Given a host with `AddElarionAppPasswords`, `AddElarionApiTokenAuthentication` on its operations, a user whose role is
granted the permission set `timeTracking:bookTime`, and an own-account handler that creates app passwords:

- When the user creates an app password with `AppPasswordScope.Api("timeTracking:bookTime")`, then the secret starts
  with `elap_` and is returned once.
- And the listing shows the token with its scope `api:timeTracking:bookTime`.
- When a script calls an operation that requires a permission of `timeTracking:bookTime`, with
  `Authorization: Bearer {secret}`, then the operation runs, and `ICurrentUser.UserId` is the user's id.

### The token holds no more than it names (P1)

Given that token, and a user who also holds `invoices.read`:

- When the script calls an operation that requires `invoices.read`, then the answer is `403`.
- And `IPermissionChecker.Holds("invoices.read")` is `false` for the script's call.
- And a `[VisibleWith("invoices.read")]` member of an answer is left out.

### The token holds no more than its user (P1)

Given a token that names `invoices.read`, and a user who does not hold it:

- When the script calls an operation that requires `invoices.read`, then the answer is `403`.
- When the user is granted `invoices.read` later, then the same token's next call succeeds, without a new token.

### Operations no permission guards refuse a token (P1)

Given a token that names `invoices.read`:

- When the script calls an operation guarded only by `[RequireAuthenticated]`, then the answer is `403`.
- When the script calls an operation guarded only by `[RequireRole("admin")]`, and the user is an admin, then the
  answer is `403`.
- When the script calls an `[AllowAnonymous]` operation, then it runs.
- When the script calls an operation that requires `invoices.read` and `[RequireRole("clerk")]`, and the user is not
  a clerk, then the answer is `403`.

### An expired or revoked token is refused (P1)

Given a token created with `ExpiresAt` one hour from now:

- When the script calls after that hour has passed, then the answer is `401` with `WWW-Authenticate: Bearer`.
- When the user revokes a token, then the next call with it is answered `401`.

### Each credential stays on its routes (P1)

Given a host that serves its operations with the API token scheme and its DAV routes with the app-password scheme:

- When an API token is sent as Bearer to a DAV route, or as the password of HTTP Basic, then it is refused.
- When a `dav` app password is sent as Bearer to an operation, then the answer is `401`.
- When a browser calls an operation with its session cookie and no Bearer header, then it is signed in as before.

### A name the catalog does not know (P2)

Given a host whose modules declare no permission `invoices.reed`:

- When an app password is created with `AppPasswordScope.Api("invoices.reed")`, then creation fails with
  `app_password.unknown_permission`, naming `invoices.reed`, and nothing is stored.

### Expired passwords make room (P2)

Given a user who holds the maximum number of app passwords, one of them expired:

- When the user creates another app password, then it is created, and the expired one is no longer listed.

### Another scheme sets a ceiling (P2)

Given a host whose own authentication adds `elarion:permission-ceiling` claims to a principal:

- When that caller runs an operation, then it holds the overlap of its user's permissions and the claims, as an API
  token's caller does.

## Requirements

- FR-001: `AppPasswordScope.Api` MUST name at least one permission or permission set. Its value MUST be `api:`
  followed by the names, comma-separated.
- FR-002: Creating an app password with an `api` scope MUST fail with `app_password.unknown_permission` when a name is
  neither a permission nor a permission set of an enabled module.
- FR-003: An app password MAY carry an `ExpiresAt` in the future. Creating one with an `ExpiresAt` in the past MUST
  fail.
- FR-004: Verification MUST refuse an app password whose `ExpiresAt` has passed, whatever its scope.
- FR-005: Creating an app password MUST remove the user's expired app passwords before counting the user's passwords
  against the cap.
- FR-006: The `ElarionApiToken` scheme MUST accept only an app password with the `api` scope, read from
  `Authorization: Bearer`, and MUST answer a missing or refused token with `401` and `WWW-Authenticate: Bearer`.
- FR-007: The app-password scheme MUST NOT accept an app password with the `api` scope.
- FR-008: The API token scheme MUST forward a request without a Bearer credential to the scheme the host names, when
  it names one.
- FR-009: A caller whose principal carries `elarion:permission-ceiling` claims MUST hold a permission only when its
  user holds it and a claim names the permission or a permission set that contains it.
- FR-010: The rule of FR-009 MUST hold for the authorization gate, `[VisibleWith]`, the client snapshot,
  `IPermissionChecker` and `ICurrentUser.HoldsPermission`, including under a host's own `IPermissionChecker`.
- FR-011: A caller with a ceiling MUST be refused with `403` by an operation that requires no permission, unless the
  operation is `[AllowAnonymous]`.
- FR-012: The API token scheme MUST add one `elarion:permission-ceiling` claim for each name in the token's scope.
- FR-013: The API token scheme MUST describe itself for the OpenAPI document (ADR-0238) as HTTP bearer, without a
  format, so a route it authenticates lists it.

## Success criteria

- SC-001: A token never lets its caller do what its user cannot do, nor what its scope does not name.
- SC-002: An application offers API keys without a credential store, a hash or a prefix of its own.

## Out of scope

- OAuth: authorization codes, refresh tokens, clients that request scopes. A host that maps an OAuth token's scopes
  sets the ceiling claims itself.
- Leaving the scheme out of the OpenAPI requirement of an operation that requires no permission (FR-011). The
  requirement says which schemes authenticate a route, not what a caller of each may do there, as for roles.
- A management UI or handlers for tokens. Management stays the application's.
- Rate limits per token.
- A maximum lifetime the host enforces.

## Decisions

- [ADR-0237](../docs/decisions/0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md): API tokens,
  expiry, the scheme, the permission ceiling.
- [ADR-0111](../docs/decisions/0111-caldav.md): app passwords, amended by ADR-0237.
- [ADR-0217](../docs/decisions/0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md):
  permission sets.
