---
type: Specification
title: "Spec 0139: Identity on the SQL session"
description: "An application keeps its ASP.NET Core Identity accounts on the SQL session, without EF Core: the stores, its own user type and columns, the tables, the takeover of tables EF Core created, the people and principal directories, and host wiring without a DbContext."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:00:00Z }
status: stable
---
# Spec 0139: Identity on the SQL session

## Intent

The baseline is [Identity](../docs/capabilities/identity.mdx) and [the people directory](../docs/capabilities/people-directory.mdx).
An application on the SQL session that wants ASP.NET Core Identity for its accounts has to add EF Core and a `DbContext` for
nothing but the Identity tables: the host wiring asks for one, and only the EF Core stores exist.

After this change such an application keeps its accounts on the session it uses for everything else, with a user type and
columns of its own, and an application that has Identity tables from EF Core keeps them. Nothing changes for an application
that stays on EF Core.

## User scenarios

### A developer adds sign-in to an application without EF Core (P1)

- Given an application on the SQL session, when it registers Identity with the stores of `Elarion.Identity.PostgreSql` and starts,
  then the tables exist and `UserManager`, `RoleManager` and `SignInManager` work.
- Given a signed-up user, when the password is entered wrong as often as the lockout rule allows, then the account is locked, and the
  right password is refused until the lockout ends.
- Given a handler that creates a user and writes a row of its own, when its unit of work rolls back, then neither exists.

### A user has columns of the application (P1)

- Given a user record with a property of its own and a migration that adds the column, when a user is saved through
  `UserManager`, then the column is written, and the application reads the same record in its own queries.

### An application moves from EF Core (P1)

- Given a database whose Identity tables Elarion's EF Core model created, when the application starts on the new stores, then every
  account signs in with its password, and its roles, claims, logins and second factors are there.
- Given the tables of a stock `IdentityDbContext`, when the application starts, then it stops and names the choice; when the
  host chose the takeover, then the tables are renamed with every account in them.

### Two requests change one account (P2)

- Given two requests that read the same user, when both save, then the second gets Identity's concurrency failure, and nothing of its
  change is stored.
- Given two requests that sign up the same name at the same moment, then one of them gets Identity's duplicate name error.

### A module shows and finds people (P2)

- Given a module that asks for names and groups, when the host registers the people directory over the tables, then users are people and
  roles are groups, as on EF Core.
- Given a statement that lists who may see a row, when it uses the principal directory, then it finds the roles and claims the live
  principals have.

## Requirements

- FR-001: An application without EF Core MUST be able to use `UserManager`, `RoleManager` and `SignInManager` for users, roles, claims,
  external logins, stored tokens, lockout, two-factor sign-in with recovery codes, and passkeys, by registering stores that work on
  the SQL session.
- FR-002: The user and the role type MUST be the application's own records, whose additional properties are written and read with the row.
- FR-003: What the stores write MUST commit and roll back with the unit of work of the scope, and without one each change that Identity
  makes in several statements MUST be stored as a whole or not at all.
- FR-004: A change of a user or role that another request changed since it was read MUST answer Identity's `ConcurrencyFailure`, and MUST NOT
  store any part of the change.
- FR-005: A user or role name that another request took in the meantime MUST answer Identity's `DuplicateUserName` or `DuplicateRoleName`, and
  the unit of work MUST stay usable.
- FR-006: The tables MUST be created by a migration stream of their own, with the definitions Elarion's EF Core model produces. Existing
  tables of that model MUST be adopted without copying a row; a table of the same name with other columns or another key type MUST fail the
  migration with a message that names it.
- FR-007: Tables of a stock `IdentityDbContext` MUST stop the migration until the host chooses: to rename them in place, or to leave them
  alone.
- FR-008: The host MUST be able to set the schema and a prefix of the tables, and to use `Guid`, `string`, `int` or `long` ids.
- FR-009: A user or role record that names another table, leaves out a column of Identity or declares its key wrongly MUST be refused at the
  registration, with what to write instead.
- FR-010: The host MUST be able to register the people directory over the tables, with a display name of its choice, and MUST keep a
  directory of its own when it has one.
- FR-011: The host MUST be able to register a principal directory for the SQL tier, whose roles and claims agree with the principal
  Identity builds, those of a role included.
- FR-012: `AddElarionIdentity` MUST be available without a `DbContext`. The registration that takes one MUST behave as before.
- FR-013: An application on the new stores MUST NOT reference EF Core through them, and MUST work when it is published with Native AOT as
  far as Identity itself does.
- FR-014: What the stores do not support MUST fail with a message instead of answering wrongly: LINQ over `UserManager.Users`,
  protected personal data, a database other than PostgreSQL, and a directory over accounts that belong to no tenant.

## Success criteria

- SC-001: An application signs a user up and in without a reference to EF Core.
- SC-002: An application that moves from Elarion's EF Core model changes its registration and its user type, and copies no data.

## Out of scope

- SQLite ([ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md)).
- Accounts of several tenants as rows of one table. An application records which tenants an account may enter in a table of its own.
- Sign-in pages and endpoints. They are the application's, or ASP.NET Core's.
- Passkeys in the EF Core model of `Elarion.EntityFrameworkCore.Identity`.
- Protected personal data.

## Decisions

- [ADR-0288](../docs/decisions/0288-identity-has-stores-on-the-sql-session.md): why the stores implement Identity's interfaces themselves,
  how a change is written, whose the tables are, and how existing tables are taken over.
