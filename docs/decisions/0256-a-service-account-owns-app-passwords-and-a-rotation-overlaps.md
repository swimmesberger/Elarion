---
type: Architecture Decision Record
title: "ADR-0256: A service account owns app passwords, and a rotation overlaps"
description: "An app password belongs to a person or to a service account, a principal Elarion stores with its roles and that can be disabled; rotating one keeps the old secret valid for an overlap while a revoke ends it at once; the API token scheme reads HTTP Basic and named headers only when the host asks, hands its 401 challenge to the host, and accepts an application's own scopes under a permission ceiling its check names."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-21T21:00:00Z }
status: stable
---
# ADR-0256: A service account owns app passwords, and a rotation overlaps

- Status: Accepted
- Date: 2026-12-21
- Amends: [ADR-0237](0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md) (decision 3: an API token
  may also arrive over HTTP Basic or in a named header)
- Amended by: [ADR-0266](0266-an-app-password-names-its-holder-beside-its-owner.md) (proposed: a rotation also carries over
  the holder, and app passwords with a holder have a cap of their own)
- Related: [ADR-0111](0111-caldav.md) (app passwords),
  [ADR-0217](0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md) (roles and grants),
  [spec 0094](../../specs/0094-machine-credentials.md)

## Context

An app password (ADR-0111) with the `api` scope (ADR-0237) gives a person's script access to the application's operations.
Machine clients and command-line tools need more, and each application that serves them would build it again:

- **A machine is not a person.** An app password belongs to a user id. A build server therefore uses the token of whoever
  set it up, stops when that person leaves, and shows up under their name. An application can invent a user for it, which
  then appears among its people.
- **Replacing a secret cuts clients off.** Revoke and create leaves a gap between the two, because a secret has to reach
  every place that uses it. So secrets are not replaced.
- **Many tools cannot send Bearer.** Package managers, container clients and `curl` know a user name and a password, or an
  API key in a header of their own.
- **Some protocols prescribe the challenge.** The container registry protocol expects
  `Bearer realm="https://…/token", service="…", scope="…"`; the scheme sends a fixed one.
- **Not every right is a permission.** A token for "read the packages under `acme/`" names a resource pattern. A scope can
  only be `dav`, one feed, or a list of permissions.

## Decision

### 1. A service account is a principal of its own kind, stored by the app-password packages

- `IServiceAccounts` keeps service accounts: an id Elarion assigns, a name unique without regard to case, an optional
  description, the roles it holds, and when it was disabled.
- An app password has exactly one owner, an `AppPasswordOwner`: a person by user id, or a service account by its id. The
  overloads that take a `userId` stay and mean a person.
- **A service account holds roles.** An API token holds what its owner holds and its scope names (ADR-0237). A person's
  roles come from the identity provider or the user store. A service account has neither, so its record is the place. The
  host grants permissions to roles as it does for people, and nothing else about grants changes.
- **The schemes create its principal themselves**, from the stored account: the id as the user id, the name and the roles,
  under the claim types the host's `ICurrentUser` reads. `OnCreatePrincipal` stays the hook for people, and
  `OnCreateServiceAccountPrincipal` replaces the default. A service account exists only because the host created it, so a
  default that signs it in opens nothing.
- Every principal the schemes sign in carries `elarion:principal_kind`, `user` or `service-account`, and
  `ICurrentUser.IsServiceAccount()` reads it.
- **Disabling is checked on each request**, with the lookup of the secret. The app passwords stay and work again when the
  account is enabled. Deleting the account deletes them.
- The table enforces the owner: a nullable `user_id`, a nullable `service_account_id` with a foreign key that cascades, and a
  check that exactly one is set.
- `ListAllAsync` and `RevokeAnyAsync` are the administrator's. Their names say that they check no owner, so a call in an
  own-account handler is visible in review.

### 2. Rotating keeps the old secret for an overlap; revoking does not

- `RotateAsync` creates a **successor** with the same owner, name and scope. The replaced app password keeps verifying for
  the **overlap**: 24 hours by default (`AppPasswords:RotationOverlap`), another per call, never past its own expiry.
- A successor gets the lifetime its predecessor was created with, unless the call names an expiry. A token made for 90 days
  is good for 90 days again. It never silently becomes one without an expiry.
- **All replaced app passwords point at the current one**, not at their direct successor. "This one and everything it
  replaced" is then one condition, however often it was rotated.
- **An overlap of zero ends the old one and all it replaced.** Whoever chooses it assumes a leak, and the leaked secret may be
  the older one.
- **Revoking ends what the app password replaced as well.** To the person who revokes it, the old secret is the same
  credential. Leaving it valid for a day would be a surprise in the unsafe direction. Revoking a replaced one ends only that
  one, which is how an overlap is cut short.
- A replaced app password does not count toward `MaxPerUser`, since a rotation at the cap would otherwise fail. Replaced
  ones have the same cap of their own, so repeated rotations stay bounded.
- Only a current app password can be rotated. Two concurrent rotations of one app password are decided under the lock that
  already guards the cap, and the second one fails.

### 3. A token arrives over Bearer; Basic and named headers are asked for

- `AcceptBasic` reads the token from the password of HTTP Basic. The user name says nothing about who calls, so any is
  accepted, unless `BasicUserName` names one.
- `TokenHeaders` names headers that hold the bare token. A request that carries one is decided by it alone, before
  `Authorization`: a tool sends such a header for one command, on top of the credential it always sends.
- The scope decides, not the way a token arrives. The API token scheme refuses `dav` and `calendar-feed` over every way, and
  the app-password scheme refuses everything else. A verifier the host replaced is checked the same way.
- The two schemes get an options type each over a common base, because these switches mean nothing for the app-password
  scheme, as `FeedTokenReader` means nothing here. The API token scheme is not released yet, so nobody has to change.

### 4. The host shapes the challenge

- `OnChallenge` runs for every `401` of both schemes. It gets the challenges about to be sent as scheme and parameters, not as
  text, and changes, adds or removes them. The scheme writes and quotes them. A protocol's challenge often repeats part of
  the request path, so quoting by hand in each host would be a header injection waiting to happen.
- `Apply()` sends the status and the header early, so the hook can write a body. `HandleResponse()` leaves everything to
  the hook.

### 5. An application scope is accepted by name, with a check, under a ceiling

- `AppPasswordScope.Application("registry", "pull=acme/web")` is a scope whose name and argument belong to the application.
- A scheme accepts it only when the host says `AcceptScope("registry", check)`. The check sees the request and the token and
  answers refused, or accepted with the permissions the scope stands for.
- **Those permissions are the caller's permission ceiling.** Without one, a token for a package pattern would hold every
  permission of its owner on any route the scheme serves. A check that names none gives a ceiling that admits nothing
  (`PermissionCeiling.Nothing`): the caller reaches the application's own endpoints, which read the scope, and no operation
  that requires a permission.
- `AcceptApiScope = false` makes a scheme for application scopes only. An endpoint that checks its own scope then never sees
  an `api` token.

## Consequences

- An application gets machine credentials, their rotation and an off switch without a table of its own.
- An administrator who can edit a service account's roles can grant what those roles hold. The application guards those
  handlers like the ones that assign roles to people.
- Verifying a service account's app password reads two rows instead of one.
- The store seam changes: `IAppPasswordStore` gains the owner, the replacement and the listing of all, and
  `IServiceAccountStore` is new. An application with a store of its own has to follow. One that replaces the credential check
  (`OnVerifyCredential`) does not, but `RequiredKind` becomes `Accepts(scope)`, since a scheme no longer accepts one kind.
- HTTP Basic is an ambient credential once a browser has asked for it. A host that turns it on for routes a browser can reach
  keeps the cross-origin protection on them (ADR-0080).
- `Elarion.AppPasswords.AspNetCore` now references `Elarion`, whose `ClaimsCurrentUserOptions` name the claim types a service
  account's principal needs.

## Rejected alternatives

- **A user with a flag.** Keycloak and GitLab do this, and every place that treats users must then remember the flag. An
  application's user store is also not Elarion's to extend.
- **A principal kind without a stored account**: a free-text owner id with a kind. The host would have to build the account,
  its off switch and its principal, which is the part each application repeats.
- **Permissions on the service account instead of roles.** The token's scope already names permissions. A second list of the
  same names on the account would need the same care in two places, and ADR-0217 grants to roles.
- **An open set of principal kinds.** Nobody needs a third yet, and a kind the framework does not know can neither be
  disabled nor signed in by it.
- **Several secrets per app password**, with the overlap between them. The last use, the expiry and the revoke are per
  secret, so each secret would become a row of its own anyway.
- **Ending the overlap on the first use of the successor.** Several machines often share one secret, and the first one to
  switch would cut off the others.
- **Counting a replaced app password toward the cap**, or ending the oldest overlap to make room. The first makes a rotation
  fail exactly for the owner who uses the cap; the second cuts a client off without anyone asking for it.
- **Accepting Basic and an API key header by default.** Routes that serve both schemes would start to accept credentials
  they refuse today, and ADR-0237 promises that they do not.
- **Falling back to `Authorization` when a named header is refused.** One request would try two credentials, and the caller
  could not tell which one signed it in.
- **A challenge format string** (`Realm` with more placeholders). The scope of a container registry's challenge depends on the
  request, and a string leaves the quoting to the host.
- **Registering application scopes once for the whole application** instead of on the scheme. Which credential a route
  accepts is decided on the scheme everywhere else, and a global list would turn a scope on for every API token scheme.
