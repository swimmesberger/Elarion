---
type: Plan
title: "Plan for spec 0094: Machine credentials"
description: "How machine credentials are built: the owner, the service accounts, the rotation and the application scope in Elarion.AppPasswords, the second table and version 3 of the stream in Elarion.AppPasswords.PostgreSql, and one options type per scheme, the ways a token arrives and the challenge hook in Elarion.AppPasswords.AspNetCore."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-21T21:00:00Z }
status: draft
---
# Plan for spec 0094: Machine credentials

Builds [spec 0094](0094-machine-credentials.md) as decided in
[ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md). The branch
starts from `main`.

## The model (`Elarion.AppPasswords`)

- **The owner.** `AppPasswordPrincipalKind` (`User = 0`, `ServiceAccount = 1`) and the sealed record `AppPasswordOwner`
  (`Kind`, `Id`) with the factories `User(string)` and `ServiceAccount(Guid)`.
  - `AppPasswordInfo`, `AppPasswordRecord` and `AppPasswordMatch` keep `UserId`, which is what `ICurrentUser.UserId` answers
    for either kind, and gain `PrincipalKind`, a person by default, so an application that builds a match compiles unchanged.
- **Service accounts.** The record `ServiceAccount`, the input `ServiceAccountDetails` (name, description, roles),
  `IServiceAccounts` over the seam `IServiceAccountStore`, and `ServiceAccountErrorCodes`.
- **The replacement.** `AppPasswordInfo`, `AppPasswordRecord` and `AppPasswordMatch` gain `ReplacedAt`; the first two also
  `ReplacedById`, the current app password. `AppPasswordRotateOptions` holds `Overlap` and `ExpiresAt`.
  `AppPasswordIssued.Replaced` is the replaced app password while it still works.
- **Application scopes.** `AppPasswordScopeKind.Other` becomes `Application`, the same value, because a name Elarion does not
  define is what an application scope is. `AppPasswordScope` gains `Name`, `Argument` and `Application(name, argument)`.

## The service and the store seam (`Elarion.AppPasswords`)

- **`IAppPasswords`.** The primary members take an `AppPasswordOwner`; the ones with a `userId` are default interface members
  over them. New: `RotateAsync`, `ListAllAsync(AppPasswordQuery)`, `RevokeAnyAsync`, and
  `VerifyAsync(secret, Func<AppPasswordScope, bool>)`, which the other two forward to. `VerifyAsync` with the kind
  `Application` still answers null: a scheme accepts such a scope by name.
- **`IAppPasswordStore`.** `AppPasswordStoreOutcome` (`Stored`, `LimitReached`, `NotFound`, `AlreadyReplaced`) replaces the
  `bool`.
  - `AddAsync(record, maxPerOwner)`: checks that the service account exists, removes the owner's expired rows, counts the
    ones that are not replaced (FR-004, FR-015).
  - `ReplaceAsync(id, successor, validUntil, maxReplaced)`: one atomic step. A null `validUntil` deletes the old one and those
    pointing at it (FR-012); otherwise these get `replaced_by_id` of the successor, and the old one its `replaced_at` and the
    earlier of its expiry and `validUntil` (FR-011, FR-014).
  - `ListAsync(owner)`, `ListAllAsync(query)`, `FindAsync(owner, id)`, `RemoveAsync(owner or null, id)`, which also deletes the rows
    that point at `id` (FR-016), `FindByHashAsync`, which returns the service account with the record, and `TouchAsync`.
- **Verifying.** A record whose kind is a service account is refused when its account is missing or disabled (FR-005): a store
  that forgets to return it refuses, never admits.
- **In memory.** `InMemoryAppPasswordStore` implements both seams over one lock.
- **Options.** `AppPasswordOptions.RotationOverlap`, zero to 365 days. `maxReplaced` is `MaxPerUser` too: an owner holds at
  most as many replaced app passwords as current ones.

## The tables (`Elarion.AppPasswords.PostgreSql`)

- Version 3 of the stream `Elarion.AppPasswords`:
  - `elarion_service_accounts` (`id`, `name`, `description`, `roles text[]`, `created_at`, `disabled_at`), with a unique index on
    `lower(name)`;
  - on `elarion_app_passwords`: `user_id` nullable, `service_account_id` with the cascading foreign key, `replaced_at`,
    `replaced_by_id`, and the check `num_nonnulls(user_id, service_account_id) = 1`. A row from before has a `user_id`, so it
    passes (FR-030). So does a row an adopting application copies in with the published column list.
- The lookup by hash reads the account's row by key on the same session, for a service account's app password only.
- The locks: the user's advisory lock keeps its key, so nodes of two versions exclude each other during an upgrade; a service
  account gets a key of its own. Adding, replacing and removing all take the owner's lock, then `FOR KEY SHARE` on the account,
  then the app-password rows: the order of the cascading delete, so none of them can deadlock with it, and an account is not
  deleted while an app password is added.
- The package references `Npgsql` for `roles text[]`: the SQL tier maps an array for that provider only.

## The schemes (`Elarion.AppPasswords.AspNetCore`)

- **Options.** The abstract `AppPasswordSchemeOptions` holds `Realm`, `Events` and `ForwardWithoutCredentialTo`.
  `AppPasswordAuthenticationOptions` adds `FeedTokenReader`; `ApiTokenAuthenticationOptions` adds `AcceptBasic`,
  `BasicUserName`, `TokenHeaders`, `AcceptApiScope` and `AcceptScope`. The contexts carry the base type.
- **Handlers.** Both derive from one internal handler that verifies, checks the scope, creates the principal, adds the claims
  and writes the challenge. Each keeps only how it reads a credential. The Basic decoder is shared.
- **What a scheme accepts** is `AppPasswordCredentialContext.Accepts(scope)`, which replaces `RequiredKind`. The default
  verifier passes it to `VerifyAsync`, and the handler asks it again for whatever a replaced verifier returned (FR-021).
- **The order of a sign-in.** `BasicUserName` (Basic only, before any lookup), verify, the scope accepted,
  `OnValidateUserName` (Basic only), the application scope's check, the principal, the claims, `OnAuthenticated`.
- **The principal of a service account.** `Match.ServiceAccount` holds the account. The default builds the identity with
  `ClaimsCurrentUserOptions` from the container, or their defaults (FR-007).
- **The ceiling.** `api`: one claim per name, as before. An application scope: one per permission the check named, or one
  `PermissionCeiling.Nothing` claim (FR-028). `PermissionCeiling.Admits` skips that value.
- **The challenge.** `AppPasswordChallenge` (`Scheme`, `Parameters`) renders and quotes; a character outside printable ASCII
  becomes `?`, because Kestrel refuses the header otherwise and the client would get a `500` (FR-024).
- **Failing the start.** `BasicUserName` without `AcceptBasic`, a named header that is no header name or one that carries
  other credentials (`Authorization`, `Cookie`, `Proxy-Authorization`), and a scheme that accepts no scope.

## Tests (`tests/Elarion.Tests`)

- `AppPasswords/ServiceAccountTests`, `AppPasswordRotationTests`, `ApplicationScopeTests`: the service over the in-memory store
  with a fake clock.
- `AppPasswords/MachineCredentialAuthenticationTests`: the ways a token arrives, their defaults, the refusals of FR-021, the
  challenge hook, application scopes and the principal of a service account, over HTTP.
- `AppPasswords/PostgreSqlMachineCredentialTests`: the same rules on PostgreSQL in both hosts, with concurrent rotations and a
  deletion that races a creation.
- `Migrations/AppPasswordMigrationStreamTests`: a table of version 2 with rows keeps them valid.
- `AspNetCore/ApiTokenEndToEndTests`: a service account's token and an application scope at compiled operations.

## Documentation

- `docs/capabilities/app-passwords.mdx`: service accounts, rotating, how a token arrives, the challenge, application scopes.
- `docs/concepts/authorization.mdx` (a ceiling that admits nothing), `docs/reference/configuration.mdx`,
  `docs/reference/packages.mdx`, `docs/capabilities/migrations.mdx`.
- `GLOSSARY.md`: **service account**, **rotation** with **overlap**, **application scope**; the entries app password and API
  token.
- The `elarion` skill, `CHANGELOG.md`, and "Amended by" in ADR-0237.
