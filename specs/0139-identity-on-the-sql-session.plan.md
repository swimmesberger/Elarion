---
type: Plan
title: "Plan 0139: Identity on the SQL session"
description: "The package, the additions to Elarion.Sql and the host wiring that carry spec 0139, and the test of each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:00:00Z }
status: draft
---
# Plan 0139: Identity on the SQL session

The decisions are in [ADR-0288](../docs/decisions/0288-identity-has-stores-on-the-sql-session.md).

## What changes

- `Elarion.Sql`: `ISqlRecord<TSelf>` gains `Table`, `Select` and `MappedColumns` with `SqlMappedColumn`; `ISqlPrincipalDirectory<TKey>`; the
  savepoint guard of `SqlUniqueStatements` is open to the new package.
- `Elarion.Sql.Generators`: emits `MappedColumns` for a record and for its archived row.
- `Elarion.Identity.PostgreSql` (new): `PostgreSqlUserStore`, `PostgreSqlRoleStore` over `IdentityWrites` (held changes, transaction,
  concurrency), `IdentityTables` (names, key type, the check of the records), `IdentityTablesMigration` (create, take over, verify), the
  two directories, `PostgreSqlIdentityOptions`, the registrations.
- `Elarion.AspNetCore`: `AddElarionIdentity<TUser, TRole>` and `ElarionIdentityOptions`, both from `Elarion.AspNetCore.Identity`, which keeps
  the overload with a `DbContext`.
- `tests/Elarion.AotHost`: a module `Members` on the new stores, called by `aot-smoke.sh`.

## Where it is tested

The integration tests run against PostgreSQL through the managers, not through the stores, except where two requests race.

| Requirement | Test |
|---|---|
| FR-001 | `PostgreSqlIdentityStoreTests.Spec0139_FR001_…` (sign-up, sign-in with its cookie, lockout, roles, claims, logins, tokens, second factor, passkeys) |
| FR-002 | `PostgreSqlIdentityStoreTests.Spec0139_FR002_…` |
| FR-003 | `PostgreSqlIdentityStoreTests.Spec0139_FR003_…`, with and without EF Core in the host |
| FR-004 | `PostgreSqlIdentityStoreTests.Spec0139_FR004_…`, `Spec0139_FR001_ARecoveryCode_IsRedeemedByOneOfTwoRequests` |
| FR-005 | `PostgreSqlIdentityStoreTests.Spec0139_FR005_…`, with and without a unit of work |
| FR-006 | `PostgreSqlIdentityMigrationTests.Spec0139_FR006_…`: the schema compared with EF Core's, a database EF Core wrote |
| FR-007 | `PostgreSqlIdentityMigrationTests.Spec0139_FR007_…`: accounts and a passkey written by the stock EF Core stores |
| FR-008 | `PostgreSqlIdentityMigrationTests.Spec0139_FR008_…` |
| FR-009 | `PostgreSqlIdentityRegistrationTests.Spec0139_FR009_…` |
| FR-010 | `PostgreSqlIdentityPeopleDirectoryTests` (the contract of spec 0053), `PostgreSqlIdentityRegistrationTests.Spec0139_FR010_…` |
| FR-011 | `PostgreSqlIdentityStoreTests.Spec0139_FR011_…`, `PostgreSqlIdentityRegistrationTests.Spec0139_FR011_…` |
| FR-012 | `PostgreSqlIdentityRegistrationTests.Spec0139_FR012_…`, `ElarionIdentityRegistrationTests` |
| FR-013 | `PostgreSqlIdentityRegistrationTests.Spec0139_FR013_…`, `aot-smoke.sh` of `Elarion.AotHost` |
| FR-014 | `PostgreSqlIdentityStoreTests.Spec0139_FR014_…`, `PostgreSqlIdentityRegistrationTests.Spec0139_FR014_…` |
