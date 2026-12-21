---
type: Architecture Decision Record
title: "ADR-0237: An API token is an app password cut to the permissions it names"
description: "A person creates an API token as an app password with the api scope, which names the permissions and permission sets it may use and may expire; the token signs in to the application's operations as a Bearer credential on a scheme of its own, and its caller holds a permission only when the user holds it and the token names it, so a token reaches only operations a permission in it admits."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T12:30:00Z }
status: stable
---
# ADR-0237: An API token is an app password cut to the permissions it names

- Status: Accepted
- Date: 2026-12-18
- Amends: [ADR-0111](0111-caldav.md) (an app password with the `api` scope signs in to the application's operations)
- Amended by: [ADR-0256](0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md) (proposed: a service account
  owns API tokens too, a token may arrive over HTTP Basic or in a named header where the host asks for it, and the scheme
  accepts scopes the application defines)
- Related: [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (every operation requires a
  permission by default), [ADR-0217](0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md)
  (permission sets), [spec 0081](../../specs/0081-api-tokens.md)

## Context

A consuming application asked for personal access tokens as a building block: a prefix a secret scanner recognizes,
a hash instead of the secret, the time of last use, an expiry and a scope. It had built such credentials by hand for
its CardDAV server, and API keys for its own API would have been a second copy.

Most of that ships: `Elarion.AppPasswords` (ADR-0111) issues app passwords with a prefix (`elap_`), keeps only a
SHA-256 hash, records the last use, caps the passwords per user, and revokes by deleting the row. What it cannot do is
the part an API key needs:

- **No expiry.** A password lives until the user revokes it.
- **No Bearer.** The scheme reads HTTP Basic and a feed token in the path.
- **No scope for the application's API.** A scope is `dav` or one calendar's feed. ADR-0111 decided that "an app
  password cannot reach `/rpc`", and the glossary says that an app password "never signs in to the application
  itself".

A credential for scripts and integrations raises a question that a calendar password does not: how much may it do?
A token that carries its user's every permission turns a leaked script into a leaked account. GitHub's fine-grained
tokens, GitLab's scoped tokens and OAuth's scopes all answer the same way: the token names what it may do, and its
holder gets the overlap of what the user may do and what the token names.

Elarion already has the vocabulary for what a caller may do: permissions, and permission sets that bundle a module's
permissions for one task (ADR-0217). Every operation requires a permission unless it says otherwise (ADR-0141). Every
permission decision runs through one rule, `IPermissionGrants.Holds`. The default checker uses it, and so do the SQL
tier's gates through `ICurrentUser.HoldsPermission`.

## Decision

1. **An API token is an app password with the `api` scope.**
   - It is not a second credential package. `AppPasswordScope.Api(…)` names the permissions and permission sets the
     token may use, at least one. Its value is `api:` followed by the names, comma-separated, for example
     `api:invoices.read,timeTracking:bookTime`.
   - The scope column grows to 2000 characters.
   - Creating one checks each name against the permission catalog and fails with
     `app_password.unknown_permission` for a name no enabled module declares.
   - Issuing, listing, revoking and the last use work as for every app password. Management stays the application's,
     in its own-account handlers.
2. **Every app password may expire.**
   - `CreateAsync` takes an options record with an optional `ExpiresAt` in the future. The listing shows it.
   - Verification refuses an expired password as it refuses an unknown one.
   - An expired password stays listed until the user revokes it or creates another app password. Creating one
     removes the user's expired passwords first, so they never count toward the cap, and no job is needed.
3. **API tokens arrive as Bearer, on a scheme of their own.**
   - `AddElarionApiTokenAuthentication` adds the scheme `ElarionApiToken`. It reads `Authorization: Bearer …` and
     accepts only the `api` scope. It answers a missing or refused token with `401` and `WWW-Authenticate: Bearer`
     (RFC 6750).
   - The app-password scheme keeps HTTP Basic and the feed path, and never accepts an API token. So an API token
     cannot drive DAV, and a calendar password cannot reach the operations.
   - A host serves API tokens and its browser's sign-in on the same routes by forwarding: the API token scheme
     authenticates a Bearer request and forwards every other request to the browser's scheme.
4. **The caller holds the overlap: a permission ceiling.**
   - A principal may carry a **permission ceiling**: claims of the type `elarion:permission-ceiling` that name
     permissions and permission sets. The API token scheme adds one claim per name in the token's scope.
   - A caller with a ceiling holds a permission only when its user holds it (grants and permission claims, as
     before) and the ceiling names it, directly or through a permission set. Sets expand as they do for grants.
   - The rule lives in `IPermissionGrants.Holds`, so the gate, `[VisibleWith]`, the client snapshot, handler code
     that asks `IPermissionChecker` and the SQL tier's gates all agree.
   - A host's own `IPermissionChecker` is cut to the ceiling as well: it may grant a caller more, never more than the
     ceiling.
   - The ceiling belongs to `Elarion.Abstractions`, not to the app-password package. Any scheme may set one, for
     example a host that maps an OAuth token's scopes.
5. **A token reaches only what a permission in it admits.**
   - A caller with a ceiling passes an operation's gate only when the operation requires at least one permission
     (its own, a declared one or a member's) and the caller holds every permission it requires. Its roles, claims and
     policies then apply as for the user; they can only narrow further.
   - An operation that requires no permission refuses such a caller with `403`. That covers an operation guarded
     only by `[RequireAuthenticated]`, a role, a claim or a policy. Otherwise a token for reading invoices could call
     an own-account operation and create a token for everything.
   - `[AllowAnonymous]` operations stay open to anyone.

## Consequences

- An application gets API keys without a second credential store: the same table, the same prefix scanners know, the
  same last use and cap.
- A leaked token is limited twice: by its user, whose permissions it never exceeds, and by its scope. Once it
  expires, it is refused.
- A user who loses a permission loses it in every token at once, because the overlap is computed on each request.
- An application's own-account operations, such as creating a token, refuse API tokens unless the application guards
  them with a permission it lets tokens name.
- `IPermissionGrants` gains the expansion of a permission set, so that a ceiling can name sets. A default interface
  member that expands to nothing keeps other implementations compiling and refuses rather than admits.
- The app-password table gets a second migration step: `expires_at`, and the wider `scope`.
- The glossary changes. An app password with the `api` scope signs in to the application itself; the new terms are
  **API token** and **Permission ceiling**.
- The scheme registers its description record for the OpenAPI document (ADR-0238): HTTP bearer, opaque. The requirement
  of an operation that requires no permission still lists it, though a token is refused there: the requirement says
  which schemes authenticate a route, not what each caller may do, as it lists no roles.

## Rejected alternatives

- **A separate personal-access-token package.** This is the second copy the feedback warns of, with a second table,
  prefix, hash and last-use throttle.
- **An API token with all of its user's permissions.** It is simpler, but a leaked script becomes a leaked account,
  and every comparable platform moved away from it.
- **A scope of operation names instead of permissions.** Operations are what a client calls, but permissions are what
  the host grants and what `[VisibleWith]` and the SQL gates ask. A ceiling of operations would not narrow those.
- **Roles in the token's scope.** A role is what a person is, not a task (ADR-0217), and the host grants permissions
  to roles, so a role in a scope would re-grant everything the role holds.
- **Letting role-, claim- and policy-only operations through.** None of them can be cut to the ceiling, so an API
  token would reach every such operation of its user.
- **Bearer on the app-password scheme.** The DAV routes require that scheme, so an API token would authenticate there
  too. Keeping a scheme per credential kind keeps each route group's credentials what the group asks for.
- **A job that deletes expired passwords.** Removing them when the user creates the next one costs one statement in a
  transaction that runs anyway.
