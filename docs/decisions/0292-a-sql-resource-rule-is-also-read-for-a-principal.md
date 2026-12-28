---
type: Architecture Decision Record
title: "ADR-0292: A SQL resource rule is also read for a principal"
description: "A [ResourceFilter<T>] over a [SqlRecord] also gives a predicate over a row and a candidate's id, AllowsPrincipal, which a statement splices to list who may access the row. Roles and claims come from ISqlPrincipalDirectory. A filter with a tenant claim or further members has no such method, so an incomplete answer does not compile."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T12:45:00Z }
status: stable
---
# ADR-0292: A SQL resource rule is also read for a principal

- Status: Accepted
- Date: 2026-12-28
- Amends: [ADR-0287](0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md), "'Who may see this record' is not answered on
  the SQL tier"
- Related: [ADR-0095](0095-one-resource-rule-for-list-point-check-and-complement.md) (the inverse on EF Core),
  [ADR-0217](0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md) (who holds a permission),
  [ADR-0288](0288-identity-has-stores-on-the-sql-session.md) (`ISqlPrincipalDirectory`),
  [spec 0143](../../specs/0143-principals-of-a-row-on-the-sql-session.md)

## Context

ADR-0287 left one question of ADR-0095 open on the SQL tier: which principals may access a row. It named two obstacles. The
roles and claims of all principals were not available in SQL; `ISqlPrincipalDirectory<TKey>` has them now. And a method named
in `Allow` or `Require` answers for the live caller only. A filter without such methods has no obstacle left, and the
application that needs its readers writes the owner, the shares and the bypass a second time.

## Decision

**A predicate, not a query.** The filter class gets `AllowsPrincipal(principals, "u.id", operation, alias)`: the rule over a row
and a candidate that the application's statement both reads. It is spliced as `Allows` is. The statement says who is a
candidate and which rows are asked about, so a join, a page, a name column and the condition on the tenant column of a
`[SqlTenantScoped]` record stay where the reader of the statement sees them.

**`DeniesPrincipal` is the exact complement,** `NULL` included, as `Denies` is to `Allows`. "Who may access all of these rows" is
`NOT EXISTS` over it.

**Complete, or not there.** A filter with a `TenantProperty`, or with members in `Allow` or `Require`, does not get the two
methods. ADR-0095 refuses an incomplete answer at run time and needed an analyzer (`ELAUTH011`) to say so earlier. The
generator knows the whole declaration, so here the call does not compile.

**The candidate is named, not passed as SQL.** The predicate has subqueries, and a bare `id` inside one would be taken by the
subquery's own table: the answer would be wrong and look right. So the id is a text of the form `table.column`, and the names
the predicate uses itself (`elarion_…`) are refused. The same holds for the alias of `Allows` since this decision.

**A share keeps one definition.** `ResourceGrantSql.SharedWithPrincipal` and `SharedWith` are one statement with the
principal's part exchanged.

**Roles are compared one by one, without an array.** The number of roles that give the bypass is fixed by the host's grants, so
the text is stable, and the rules without shares work on SQLite.

## Consequences

- An application lists the readers of a record by the rule its list uses. The directory has to agree with the principal the
  host builds, as on EF Core.
- The cost grows with the candidates: each one the owner and bypass do not settle probes the shares and its own roles by index.
  10,000 accounts and 100,000 shares took about 200 ms on PostgreSQL 18 on a busy laptop. A statement that names a team or a
  department as candidates pays for those alone.
- `NOT EXISTS` over an empty selection admits every candidate, where `WhereAuthorizedForAll` admits nobody. The statement is the
  application's, so the page says to answer an empty selection before asking.
- Adding an `Allow` to a filter breaks the build of a statement that lists its principals. That is intended: the answer would
  leave out whom the new grant admits.
- A filter that shares a membership table through `Allow` still has no answer to this question. If applications need it, a
  member could be written over a principal's id instead of the caller, and serve both directions.

## Rejected alternatives

- **A method that runs the query and answers the ids.** It would have to take the candidates, the rows, paging and the columns to
  return, which is the statement again with fewer possibilities.
- **Writing the methods always, and throwing.** The mistake would appear with the first call instead of the build.
- **An answer that leaves the caller-only parts out.** Refused by ADR-0095, for the same reason.
- **Comparing the tenant claim with the column as text.** The forward rule parses the claim, so `7` and `07` are one tenant to it
  and two to the comparison. Tenancy belongs to `[SqlTenantScoped]`, and such a filter names no tenant.
- **Translating the EF Core relation.** It is an expression, which the tier does not translate.
