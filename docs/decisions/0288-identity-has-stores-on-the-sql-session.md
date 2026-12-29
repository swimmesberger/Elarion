---
type: Architecture Decision Record
title: "ADR-0288: Identity has stores on the SQL session"
description: "Elarion.Identity.PostgreSql implements ASP.NET Core Identity's store interfaces on the SQL session, over the application's own user and role records; a change is held back until its row is written, the tables are the ones Elarion's EF Core model creates and are adopted in place, and AddElarionIdentity no longer needs a DbContext."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:00:00Z }
status: stable
---
# ADR-0288: Identity has stores on the SQL session

- Status: Accepted
- Date: 2026-12-27
- Amended by: [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (Elarion's EF Core model of Identity is removed; its tables are still adopted in place)
- Related: [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (stores on the SQL session),
  [ADR-0143](0143-module-migration-streams.md) (migration streams), [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md)
  (tenant and catalog), [ADR-0204](0204-modules-ask-the-people-directory-for-names-and-groups.md) (people directory),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [spec 0139](../../specs/0139-identity-on-the-sql-session.md)

## Context

`Elarion.Sql` is the main way to data, and ASP.NET Core Identity was the one part of a usual application that still needed EF
Core: Microsoft ships EF Core stores only, and `AddElarionIdentity` asked for a `DbContext`. An application had two data
tiers for the sake of seven tables.

Identity itself does not know EF Core. `UserManager`, `RoleManager` and `SignInManager` work on store interfaces and ask a store
which of them it implements. In .NET 11 those are, for users: the user itself, password, security stamp, e-mail, phone
number, lockout, two-factor, login, claim, role, authentication token, authenticator key, recovery code and passkey, and besides
them the queryable and the protected store.

## Decision

1. **A package of its own, `Elarion.Identity.PostgreSql`.** It references `Elarion.Sql`, `Elarion.Migrations` and
   `Microsoft.Extensions.Identity.Stores`, and neither EF Core nor the ASP.NET Core framework. PostgreSQL only.

2. **The stores implement the interfaces themselves**, not `UserStoreBase` and `RoleStoreBase`. The bases declare the queryable
   members, so `SupportsQueryableUsers` would answer yes for a tier that runs no LINQ. The protected store is not implemented:
   Identity then refuses `ProtectPersonalData` at the first use of the manager, instead of storing data unprotected.

3. **The user and the role are the application's `[SqlRecord]` types**, derived from `IdentityUser<TKey>` and
   `IdentityRole<TKey>`. A property more is a column more, read and written by the generated mapper, and the application's own
   queries use the same record. The stores compose one statement themselves, the update of the whole row at its concurrency stamp.
   For it `ISqlRecord<TSelf>` gains `Table`, `Select` and `MappedColumns`, so that code which knows a record only as a type
   argument can read its table and columns without reflection. The registration compares them with what the stores need and refuses a
   record that does not fit, with the attribute to write.

4. **A change is held back until its row is written.** Identity changes an account in two calls: it tells the store of a claim, a
   role or a token, then asks it to update the user, and that answer says whether the change was made. The store keeps the first
   and writes it after the update has matched the concurrency stamp, in the same transaction: the unit of work's, or one of its own
   when none is open and there is more than one statement. So a stale user changes nothing, as with EF Core, where the change
   tracker does the same. A taken name is told by the violated index, behind a savepoint inside a transaction, so that the unit
   of work goes on.

5. **The tables are the ones `ApplyElarionIdentity` creates**, down to the names of the constraints, plus `user_passkeys` with the JSON
   that EF Core's passkey model writes. The stream `Elarion.Identity` creates each where it is missing. An application on
   Elarion's EF Core model therefore moves by changing its registration. A test compares the two schemas. The step then checks
   the columns and the type of the ids of what it found.

6. **Stock `AspNet*` tables are a choice of the host**, `PostgreSqlIdentityOptions.AspNetTables`. The default refuses, because starting on
   empty tables beside the real accounts looks like a loss of all of them. `Rename` renames tables, columns, constraints and
   indexes in the step's transaction, which copies nothing and takes moments at any size. A node of the old version fails from
   then on, so this one release is not a rolling one.

7. **The tables are in the tenant's set by default**, like the application's own data. `Store = MigrationStore.Catalog` keeps one login for
   several tenants. The two directories refuse the catalog: the people directory answers in the scope's tenant and the catalog knows
   people of all, and no statement on a tenant's store can join the catalog's tables.

8. **`ISqlPrincipalDirectory<TKey>`** is the SQL form of `IPrincipalDirectory<TKey>`: two `SELECT`s to put into a statement, and
   the same grants. The LINQ interface returns `IQueryable`, which this tier cannot.

9. **`AddElarionIdentity<TUser, TRole>()` moves into `Elarion.AspNetCore`**, without a store. `Elarion.AspNetCore.Identity` keeps the overload
   with the `DbContext`, which calls it and adds the EF Core stores. The options keep their namespace. An application on EF Core
   changes nothing, and one on the SQL session does not pull in EF Core. It calls `AddIdentity`, which ASP.NET Core marks with
   `RequiresUnreferencedCode` ("does not currently support trimming or native AOT"), and carries the same mark. A native host registers
   the parts, which are not marked: `AddIdentityCore`, `AddSignInManager`, `AddIdentityCookies` and Elarion's two calls. `Elarion.AotHost`
   runs that registration.

10. **Keys** are `Guid`, `string`, `int` or `long`. The store assigns the first two (version 7), the database the numbers.

## Rejected

- **Deriving from `UserStoreBase`.** It saves about 150 lines of property setters and promises LINQ over the users.
- **A row type of the package, with the application's columns in a table beside it.** Two reads for every user, and Identity's managers
  would hand out a type without the application's columns.
- **Writing a claim at once and undoing it when the update fails.** Without a unit of work there is nothing to undo it with.
- **A table layout of Elarion's own** (`elarion_users`). It would need a copy of every account, and the plain names are what an
  application joins its own tables to.
- **Taking over `AspNet*` tables without asking, or mapping their names.** The first breaks nodes of the old version without
  a warning. The second needs every column named on the application's user type and doubles each statement of the package.
- **A generator that writes the user type.** Two attributes and one overridden property are less to learn than a marker.
- **One package for the host wiring of both tiers.** `Microsoft.AspNetCore.Identity.EntityFrameworkCore` would come with it.

- **Suppressing the trimming warning, or rebuilding `AddIdentity` from its parts inside `AddElarionIdentity`.** Both hide what Microsoft
  says of its own code, and the second drifts from it with each release.

## Consequences

- `UserManager.Users` throws. An application lists and searches users with its own statement over its user record.
- The user of a failed sign-in keeps its count of attempts only if the unit of work commits: a handler that answers a wrong password
  with a failed `Result` rolls the lockout back. The page says so. The EF Core stores behave alike on the same session.
- `ISqlRecord<TSelf>` has three more members. The generator implements them; a hand-written implementation, which nothing
  documents, stops compiling.
- `ApplyElarionIdentity` still maps no passkeys, so an application on EF Core gets that table only when it moves.
- `Microsoft.Extensions.Identity.Stores` is taken at 11.0.1, because 11.0.0 has known vulnerabilities.
