---
type: Specification
title: "Spec 0138: Resource filters on the SQL tier"
description: "[SqlResourceFilter<TRecord>] declares which rows of a [SqlRecord] a caller may see or change; the list query splices the rule as a predicate and [RequireResource] asks the same rule about one record."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:30:00Z }
status: draft
---
# Spec 0138: Resource filters on the SQL tier

## Intent

The baseline is [Resource authorization](../docs/concepts/resource-authorization.mdx): on EF Core, `[ResourceFilter<T>]`
declares one resource rule, and the list query and the point check of `[RequireResource]` both read it. An application on
`Elarion.Sql` has no such declaration. It writes the predicate by hand, writes an `IResourceAuthorizer` beside it, and keeps
the two in step. After this change it declares the rule on a partial class, `[SqlResourceFilter<Contact>]`, splices the
generated predicate into its statement, and the point check asks the same rule without a registration of its own.

## User scenarios

### A list shows the rows of its caller (P1)

Given a filter on `Contact` with an owner property, sharing and a bypass permission, and a list that splices
`ContactAccess.Allows(user, ResourceOperation.Read)`:

- When the owner of a contact lists, then the contact is in the list.
- When a contact is shared for reading with a user, or with a role the caller is in, then it is in that caller's list, and not
  in the list of the rows the caller may update.
- When the caller holds the bypass permission or is in the bypass role, then every contact is in the list.
- When the caller is not signed in, then the list is empty, whatever its user id, roles and claims say.
- When the caller's id is not a value of the owner column's type, then the caller owns nothing, and a share with one of its
  roles still applies.

### A scope holds for everyone (P1)

Given the same filter with a tenant property:

- When a caller without the tenant claim lists, or with one that is not a value of the column's type, then the list is empty.
- When a caller who holds the bypass permission lists, then it sees every contact of its own tenant and none of another's.

### The point check agrees with the list (P1)

Given `[RequireResource(typeof(Contact), …)]` on an operation:

- When any caller asks for any contact, then the check passes exactly when the contact is in the list of the same operation.
- When the id names no contact, or is no value of the key's type, then the check denies, also for a caller who sees everything.
- When the module that declares the filter is turned off, then the check denies.

### A rule the properties do not express (P1)

Given `Allow = [nameof(GroupMembers)]`, a static method that answers a predicate:

- When the predicate holds for a row, then the row is visible besides the owner's and the shared ones.
- When the method answers `SqlRows.None`, then it adds nothing. When it answers `SqlRows.All`, then the caller sees every row
  of its scope.

Given `Require = [nameof(NotArchived)]`:

- When its predicate does not hold for a row, then nobody sees the row, a holder of the bypass permission included.

### The hidden rows (P2)

- When a statement splices `ContactAccess.Denies(user, operation)`, then it reads exactly the rows `Allows` leaves out, a row
  whose owner is NULL included.

### A mistake is a build error (P2)

- When the filter names a property the record does not map, a column of another type, a method of another shape, no rule at
  all, or sharing without the package that keeps the shares, then the build reports `ELSQL080` and says which.

## Requirements

- FR-001: `[SqlResourceFilter<TRecord>]` on a partial class MUST add `Allows(user, operation, alias)` and
  `Denies(user, operation, alias)`, each answering a `SqlStatement` that is a complete predicate in every case.
- FR-002: A row MUST be allowed when it meets every scope (`TenantProperty`, `Require`) and at least one grant
  (`OwnerProperty`, `Shared`, `Allow`); a filter without a grant MUST allow every row of its scope.
- FR-003: A caller who is not authenticated MUST be allowed nothing, before any method of the application runs.
- FR-004: A tenant claim that is missing, empty or not a value of the column's type MUST allow nothing. A user id that is
  empty or not a value of the owner column's type MUST grant no ownership.
- FR-005: `BypassPermission` and `BypassRole` MUST lift the grants and MUST NOT lift a scope.
- FR-006: `Shared` MUST match a share with the caller's user id or one of its roles, for the operation asked, in the table
  `IResourceGrantStore` writes. The resource type MUST default to the one `[RequireResource]` uses.
- FR-007: Every value taken from the caller MUST reach the database as a parameter. An alias that is not a plain identifier
  MUST be refused.
- FR-008: The operation MUST be an argument of every call; there is no default.
- FR-009: The bootstrapper MUST register the point check of a filter with its module, and MUST leave a check the
  application registered in place. `Register = false` MUST leave it out, and two registered filters for one record MUST be
  reported as `ELMOD007`.
- FR-010: The point check MUST read on the scope's SQL session, by the rule the list uses, and MUST apply the current tenant
  of a `[SqlTenantScoped]` record.
- FR-011: `Denies` MUST answer the complement of `Allows` for every row, NULL included.
- FR-012: The columns MUST be named with the table or the alias, so that a joined table or a subquery cannot capture them.
- FR-013: A declaration the generator cannot complete MUST be the error `ELSQL080`.
- FR-014: No package of the SQL tier MUST reference EF Core for this.
- FR-015: `Shared` MUST work on PostgreSQL. The other rules SHOULD work on SQLite.

## Success criteria

- SC-001: An application on the SQL session has no hand-written `IResourceAuthorizer` for a record with a filter.
- SC-002: A change to the rule is a change in one place.

## Out of scope

- "Who may see this record": the principals of a row
  ([ADR-0287](../docs/decisions/0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md) says why).
- Translating `IQueryAuthorizer<T>` or its expressions to SQL.
- Attaching the filter to a statement by itself. As on EF Core, a list applies the filter because its handler writes it.
- A filter in a declared query (`[SqlQuery]`), whose text is fixed at build time.

## Decisions

- [ADR-0287](../docs/decisions/0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md): the shape of the filter, its
  registration, and what was left out.
