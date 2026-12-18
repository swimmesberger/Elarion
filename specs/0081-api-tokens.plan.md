---
type: Plan
title: "Plan for spec 0081: API tokens"
description: "How API tokens are built: the permission ceiling in Elarion.Abstractions and its enforcement in the grants, the checker and the authorizer; the api scope, the expiry and the cleanup in Elarion.AppPasswords and its PostgreSQL store; the Bearer scheme in Elarion.AppPasswords.AspNetCore; and where the tests sit."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T12:50:00Z }
status: draft
---
# Plan for spec 0081: API tokens

Builds [spec 0081](0081-api-tokens.md) as decided in
[ADR-0237](../docs/decisions/0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md). The branch
starts from `main`.

## The permission ceiling (`Elarion.Abstractions`, namespace `Elarion.Abstractions.Authorization`)

- `PermissionCeiling`, a static class:
  - `ClaimType = "elarion:permission-ceiling"`.
  - `Admits(ICurrentUser user, IPermissionGrants? grants, string permission)`. It is true when the caller carries no
    ceiling claim, or when a claim names the permission, or names a permission set whose permissions contain it
    (FR-009). Without grants, sets expand to nothing, so a caller holds less, never more.
- `IPermissionGrants.SetContains(string permissionSet, string permission)`: a default interface member that answers
  `false`. `HostPermissionGrants` answers from the sets it already reads from the catalog.
- `PermissionGrantsExtensions.Holds` adds the ceiling. That covers `ClaimsPermissionChecker` and
  `ClaimsPrincipalCurrentUser.HoldsPermission`, and through them the SQL tier's gates.
- The default `ICurrentUser.HoldsPermission` adds the ceiling as well, without grants.

## Enforcement (`Elarion`, namespace `Elarion.Authorization`)

- **The checker.** `AddElarionAuthorization` moves the registered `IPermissionChecker`, the host's or the default, to a
  keyed registration, and registers `CeilingPermissionChecker` over it as `IPermissionChecker` (FR-010).
  - So a host checker that grants more (the support session on the authorization page) is still cut to the ceiling.
    The gate, `[VisibleWith]`, previews, redaction and handler code all ask the same service.
  - The keyed registration copies the original descriptor: its type, factory or instance. That keeps the container's
    own activation, so the move needs no reflection. A second `AddElarionAuthorization` call finds the keyed
    registration and moves nothing.
  - The start check still sees a host's own checker, because it is detected before the move.
  - `ClaimsAuthorizer` also cuts whichever checker it is given (`CeilingPermissionChecker.Over`), so a checker
    registered after `AddElarionAuthorization` cannot widen the gate.
- **The gate.** `ClaimsAuthorizer.AuthorizeAsync` refuses a caller with a ceiling when the requirements name no
  permission and no member permission, outside an application call (FR-011). `[AllowAnonymous]` returns before that.
  - It runs after the declared requirements, not in the payload-independent gate, which does not see the member
    permissions; the full evaluation always runs.
  - The refusal is `Forbidden("permission ceiling", …)`, logged at debug level like the other refusals.
- **The snapshot.** `SessionHandler.HeldPermissions` lists a permission claim only when the checker holds it, so a
  client under a ceiling sees what the gate answers.

## The `api` scope and the expiry (`Elarion.AppPasswords`)

- **The scope.**
  - `AppPasswordScopeKind.Api = 3`.
  - `AppPasswordScope.Api(params IEnumerable<string> names)` takes permissions and permission-set ids: at least one,
    deduplicated in order. A name holds no comma or whitespace, and at most one colon.
  - `Permissions` returns the names. `TryParse` reads `api:…` back.
  - `AppPasswordScope.MaxLength = 2000` (FR-001).
- **Creating.**
  - A new overload `CreateAsync(userId, name, scope, AppPasswordCreateOptions options, CancellationToken ct = default)`;
    the overload without options forwards to it as a default interface member, so no caller changes. The options bag
    holds `ExpiresAt`, and later additions go there.
  - An `ExpiresAt` at or before now fails with `app_password.invalid_expiry` (FR-003).
  - An `api` scope is checked against the `IPermissionCatalog` the container holds: its `Permissions` and its
    `PermissionSets`. A name in neither fails with `app_password.unknown_permission`; the data names the unknown
    names (FR-002). A host without a catalog knows no name.
- **The models.**
  - `AppPasswordInfo` and `AppPasswordRecord` gain `ExpiresAt`.
  - `AppPasswordMatch` gains `ExpiresAt`, so an `OnAuthenticated` event can warn a client that its token expires soon.
- **Verifying.** `AcceptAsync` refuses a record whose `ExpiresAt` is at or before now (FR-004). The PostgreSQL lookup
  stays by hash.
- **The store seam.** `IAppPasswordStore.TryAddAsync` keeps its signature and removes the user's rows that expired at
  or before the record's `CreatedAt` before it counts (FR-005). A store of the application's own that does not counts
  them, which refuses sooner, never later.
  - The in-memory store and the PostgreSQL store both do it. The PostgreSQL store runs the `DELETE` under the advisory
    lock it already takes, in the same transaction.

## The table (`Elarion.AppPasswords.PostgreSql`)

- Migration version 2 of the stream `Elarion.AppPasswords`:
  - `ALTER TABLE elarion_app_passwords ADD COLUMN IF NOT EXISTS expires_at timestamp with time zone`;
  - `ALTER COLUMN scope TYPE character varying(2000)`.
- The row, the reads and the writes carry `expires_at`.

## The Bearer scheme (`Elarion.AppPasswords.AspNetCore`)

- **Registration.** `AddElarionApiTokenAuthentication(this AuthenticationBuilder, Action<AppPasswordAuthenticationOptions>?)`
  uses the scheme name `ApiTokenAuthenticationDefaults.AuthenticationScheme = "ElarionApiToken"`.
- **The handler.** `ApiTokenAuthenticationHandler` over the same options type as the app-password scheme,
  `AppPasswordAuthenticationOptions`, so the events, their contexts, the principal factory and the options validator are
  shared; the registration sets the realm `API` before the host's configuration.
  - It reads `Authorization: Bearer …` (RFC 6750), with the same length cap as Basic. A request without it gets
    `NoResult`.
  - It runs the events of the app-password scheme: `AppPasswordCredentialKind.Bearer` is new, and the default verifier
    requires `AppPasswordScopeKind.Api` (FR-006). The user-name step is skipped, because Bearer carries no user name.
  - The default principal comes from the same registered principal factory
    (`AddElarionIdentityAppPasswordPrincipals<TUser>()`), so one line serves both schemes.
- **Claims.** It adds the app-password id and scope claims, plus one `PermissionCeiling.ClaimType` claim per name in
  the scope (FR-012).
- **Answers.**
  - A missing token: `401` with `WWW-Authenticate: Bearer realm="…"`.
  - A refused token: `401` with `Bearer realm="…", error="invalid_token"`.
  - Forbidden: `403` without a challenge.
- **The OpenAPI document.** The registration adds `AuthenticationSchemeDescription.Bearer(scheme)` beside the scheme,
  as the app-password scheme adds HTTP Basic (ADR-0238, FR-013). A test in `SecurityOpenApiTests` reads the document of
  a host whose default scheme is the API token forwarding to a cookie.
- **Forwarding.** `AppPasswordAuthenticationOptions.ForwardWithoutCredentialTo` names the scheme that gets every
  request without the scheme's credential, through `ForwardDefaultSelector`, set in a post-configure step unless the
  host set a selector itself (FR-008). Both schemes honor it: no Bearer token for the API token scheme, no Basic
  credential or feed token for the app-password scheme. A scheme that names itself fails the start.
- **The app-password scheme.** It already compares the match's kind with the route's (`Dav` or `CalendarFeed`), so it
  refuses an `api` token (FR-007). A test pins that.

## Tests (`tests/Elarion.Tests`, beside the existing app-password and authorization tests)

- **Scope.**
  - The `Api` scope: its value, parsing back, refusing empty names and bad names, the length cap.
  - Creating: unknown names, a set, a past expiry.
- **Verifying.**
  - An expired password is refused; a fake `TimeProvider` advances the clock.
  - Expired passwords are removed before the cap: in-memory, and on PostgreSQL through the store tests' container.
  - The migration from version 1 keeps the existing rows.
- **The ceiling, unit-level, over `HostPermissionGrants`.**
  - A direct name, a set, a name outside the ceiling, a permission the user lacks.
  - No ceiling claim changes nothing.
  - A replacement checker that grants more is still cut.
- **The authorizer.** A role-only, a claim-only, a policy-only and an `[RequireAuthenticated]`-only operation refuse a
  ceiling caller; `[AllowAnonymous]` admits it.
- **End to end** (`ApiTokenEndToEndTests`), through an application compiled by the real generators
  (`CompiledWebApplication`) whose operations the API token scheme serves, forwarding to a stand-in browser scheme:
  the P1 scenarios, `[VisibleWith]` under a ceiling, and the user's grants changing under a token. A module requires
  no role (ELAUTH015), so the role, claim and policy cases are unit tests of the authorizer, and the session snapshot a
  unit test of `SessionHandler`. The DAV-route refusals are tests of the schemes (`ApiTokenAuthenticationTests`).

## Documentation

- `docs/capabilities/app-passwords.mdx`: a section "API tokens" with the wiring, the scope, the expiry, the scheme,
  what a token reaches, and an own-account handler that creates one.
- `docs/concepts/authorization.mdx`: a section "Permission ceiling".
- `docs/reference/` where the claim type and the error codes are listed.
- ADR-0111 gets "Amended by ADR-0237".
- `GLOSSARY.md`: **API token**, **Permission ceiling**, and the app password entry.
- `CHANGELOG.md`: the new scope, expiry, scheme and ceiling; under Changed, the new `CreateAsync` overload for an
  application's own `IAppPasswords`, the store's cleanup, and the registered checker's type.
