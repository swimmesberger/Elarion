---
type: Plan
title: "Plan for spec 0107: The holder of an app password"
description: "How the holder is built: the record AppPasswordHolder and its cap in Elarion.AppPasswords, two nullable columns as version 4 of the stream in Elarion.AppPasswords.PostgreSql, and two claims in Elarion.AppPasswords.AspNetCore."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T10:00:00Z }
status: draft
---
# Plan for spec 0107: The holder of an app password

Builds [spec 0107](0107-app-password-holder.md) as decided in
[ADR-0266](../docs/decisions/0266-an-app-password-names-its-holder-beside-its-owner.md).

## The model and the service (`Elarion.AppPasswords`)

- **`AppPasswordHolder`**, a sealed record of `Kind` and `Id` whose constructor validates (FR-002). An internal `TryCreate`
  reads a stored row and the claims without throwing.
- `AppPasswordCreateOptions`, `AppPasswordInfo`, `AppPasswordRecord` and `AppPasswordMatch` gain a nullable `Holder`.
  `AppPasswordRotateOptions` gains nothing: the holder is carried over (FR-008).
- `AppPasswordQuery` gains `Holder` and `HolderKind`.
- `IAppPasswords.RevokeAllAsync(owner, holder)`, with a default overload for a user id, and `RevokeAnyAsync(holder)`. "Any"
  says that no owner is checked, as in `RevokeAnyAsync(id)`.
- **The cap.** `AppPasswordOptions.MaxHeldPerUser`. The service picks the cap by the record's holder and passes it as today.
  The store counts only the owner's rows of the same class, with a holder or without (FR-012). `AppPasswordLimitReachedData`
  keeps its one number: the cap that was reached.
- **The store seam.** `IAppPasswordStore.RemoveHeldAsync(owner or null, holder)` returns the number of deleted rows. The
  documentation of `AddAsync` and `ReplaceAsync` says what is counted.

## The table (`Elarion.AppPasswords.PostgreSql`)

- Version 4 of the stream `Elarion.AppPasswords`: `holder_kind varchar(64)` and `holder_id varchar(256)`, both null or both
  set, and a partial index on the two for FR-009 and FR-011. A row from before has neither (FR-014).
- `RemoveHeldAsync` takes the owner's lock, like every other write. Without an owner it reads the owners of the holder's rows
  and deletes for each in a transaction of its own, so it never waits for one owner's lock while holding another's.
- `FindByHashAsync` answers null for a holder it can not read (FR-007), as it does for a scope.

## The schemes (`Elarion.AppPasswords.AspNetCore`)

- `AppPasswordPrincipals.WithClaims` adds the two claims from the match. `AppPasswordCurrentUserExtensions` reads them.

## Tests (`tests/Elarion.Tests`)

- `AppPasswords/AppPasswordHolderTests`: the rules over the in-memory store.
- `AppPasswords/PostgreSqlAppPasswordHolderTests`: the same rules on PostgreSQL in both hosts.
- `AppPasswords/MachineCredentialAuthenticationTests`: the claims and the unchanged ceiling over HTTP.
- `Migrations/AppPasswordMigrationStreamTests`: a table of version 3 with rows keeps them valid.
- `tests/Elarion.AotHost`: a token with a holder in the native binary.

## Documentation

- `docs/capabilities/app-passwords.mdx`, `docs/reference/configuration.mdx`, `GLOSSARY.md` (**app password holder**, and
  **rotation**), the `elarion` skill, `CHANGELOG.md`, "Amended by" in ADR-0256.
