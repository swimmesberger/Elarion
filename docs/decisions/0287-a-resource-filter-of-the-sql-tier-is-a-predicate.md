---
type: Architecture Decision Record
title: "ADR-0287: A resource filter of the SQL tier is a predicate the statement splices"
description: "One [ResourceFilter<T>] declares a resource rule on both data paths, and the type decides which generator completes it. Over a [SqlRecord] the rule is data that one runtime class makes a SqlStatement predicate of: the list query splices it, the point check runs it for one key and Denies complements it. Further grants and scopes are named members: methods that answer a predicate on the SQL tier, QueryAuthorizers rules on EF Core. The principals of a row are not derived on the SQL tier."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:40:00Z }
status: stable
---
# ADR-0287: A resource filter of the SQL tier is a predicate the statement splices

- Status: Accepted
- Date: 2026-12-27
- Amended by: [ADR-0292](0292-a-sql-resource-rule-is-also-read-for-a-principal.md) (the principals of a row, for a filter
  without a tenant claim and further members)
- Related: [ADR-0095](0095-one-resource-rule-for-list-point-check-and-complement.md) (one rule for the list and the point
  check, on EF Core), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (the grants table on the
  SQL session), [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (which predicates the tier writes),
  [ADR-0190](0190-a-record-of-many-tenants-is-scoped-by-its-tenant-column.md) (rows per tenant),
  [SQL tier](../sql-tier.md), [spec 0138](../../specs/0138-sql-resource-filters.md)

## Context

On EF Core one `IQueryAuthorizer<T>` answers the list and the point check. It is an expression, and the SQL tier translates
no expressions (section 3 of [SQL tier](../sql-tier.md)). So an application on `ISqlSession` wrote the predicate by hand, and
an `IResourceAuthorizer` beside it. Two texts of one rule drift, and the drift is a hole: the list hides a row that the point
check opens. The hand-written predicate also has to remember the anonymous caller, the missing claim and the parentheses
around an `OR`, each time.

## Decision

**One declaration for both data paths.** `[ResourceFilter<T>]` in `Elarion.Abstractions` says what the rule is: every scope
and one grant, a bypass lifts grants and never a scope, an anonymous caller gets nothing. How the rule reaches the database
is an implementation detail behind it, as the store is behind `[RateLimit]`. The type decides: a `[SqlRecord]` is completed
by the SQL generator, any other type by the EF Core generator. An application that moves a type to the other path keeps the
properties of its rule. The constraint `where TEntity : class` and the fixed `IdProperty = "Id"` went, since both belong to
EF Core; without an `IdProperty` a record is named by its `[SqlKey]` and an entity by `Id`.

**The generator writes data, the runtime writes the predicate.** The class gets a `SqlResourceRule<TRecord>` and two methods
that forward to it, `Allows` and `Denies`. What a rule means is code in one place, tested once, and a fix reaches an
application with the package and not with a rebuild of every filter.

**The predicate is always there.** `Allows` answers a `SqlStatement` in every case: `FALSE` for a caller who may access
nothing, `TRUE` for one nothing restricts. There is no `null` that means "unrestricted" and could be spliced as nothing.
`Denies` is `(…) IS NOT TRUE`, so a row for which the rule is NULL is hidden in both.

**The operation is an argument without a default.** ADR-0095 kept `Read` as the default of `WhereAuthorized` and had to warn
about it.

**Columns are always qualified,** with the table or with the alias the statement passes. The share lookup is a correlated
subquery over a table with a column `resource_id`; a record with a key column of that name would otherwise be compared with
itself, and every row would be shared. The alias is spliced as text, so it is checked to be a plain identifier.

**Further grants and scopes are named members.** `Allow` and `Require` name static members of the class, and mean the same on
both paths: a grant more, and a scope that holds for a bypass too, so it cannot be lost in an `OR`. What a member answers is
the language of its data path, the one part of the declaration that is not neutral.

- On the SQL tier it is a method that takes the request (user, operation, qualified columns) and answers a predicate in SQL: a
  membership table, a grant for reading only, visibility through an owner (splice the owner's `Allows` in an `EXISTS`). A
  method that answers `null` throws.
- On EF Core it is a property or field typed `IQueryAuthorizer<T>`, stated with `QueryAuthorizers`. The generated class is
  `AllOf(tenant, Require…, AnyOf(owner or shares or bypass, Allow…))`, composed by `QueryAuthorizers` itself, so the filter and
  "who may see this record" follow the further rules without code of their own. The composition is made at the first
  question, because a static field of the class is set by then and need not be when the class is constructed. A name that is
  no such member is `ELRES006`.

**The point check is the same predicate for one key:** `SELECT EXISTS (… WHERE id = @id AND <Allows>)` on the scope's session.
The module bootstrapper registers it with the module, with `TryAdd`, as the keyed `IResourceAuthorizer` that `[RequireResource]`
finds first. On EF Core the application registers the check itself, because only it knows the `DbContext`; here the session is
the only one there is. For a `[SqlTenantScoped]` record the check adds the session's tenant, as every statement by key does.

**A share has one definition.** `ResourceGrantSql.SharedWith` in `Elarion.Authorization.PostgreSql` is the `EXISTS` that the
filter and the grants-only point check both use. `Elarion.Sql` does not reference that package: the generated code of a filter
with `Shared` does, and `ELSQL080` says so when it is missing.

**"Who may see this record" is not answered on the SQL tier.** On EF Core the inverse reads each building block as a relation between a row and
a principal. Two things for it are missing here. An `Allow` method asks the live caller and answers finished SQL, so it says
nothing about other principals; leaving it out would give an incomplete answer, which ADR-0095 refuses. And a rule as data has
no form yet that is read as a relation over the `SELECT`s of `ISqlPrincipalDirectory` (ADR-0288), which hold the roles and
claims a bypass needs. The users and roles a record is shared with are listed by `IResourceGrantStore.GetGrantsAsync`. The
question can be taken up again for filters without methods.

## Consequences

- One declaration serves the list, the point check and the complement, and an application has no `IResourceAuthorizer` of its
  own for such a record.
- Nothing applies the filter to a list. As on EF Core, a statement that does not name `Allows` returns every row, and a
  test per list is the guard.
- The predicate belongs to a hand-written statement. A declared query (`[SqlQuery]`) has a fixed text and cannot take it.
- An SQL text now differs by caller (owner, bypass, anonymous), so a pooled connection prepares a few texts per list instead of
  one.
- `[RequireResource]` on a record with a filter costs one statement before the handler. A handler that loads the row anyway
  splices `Allows` into that read instead.
- On SQLite everything but `Shared` works; the grants table is a PostgreSQL package, and its array parameter is refused by name.
- `ELMOD007` reports two registered filters of one record too.
- A type cannot have a filter on both paths. A class that is a `[SqlRecord]` and an EF Core entity at once gets the SQL one;
  map a second type to have the other.
- Moving a type to the other path rewrites the members `Allow` and `Require` name. The compiler or `ELRES006` and `ELSQL080`
  report the ones that were not.

## Rejected alternatives

- **An attribute of its own, `[SqlResourceFilter<TRecord>]`.** It was built first. It had the same properties with the same
  meaning, so the rule was declared by naming the data path, and a move to the other one rewrote every declaration. The one
  thing it was for, `Allow` and `Require`, has a counterpart on EF Core.
- **`Allow` and `Require` as a build error on EF Core.** A composed rule would stay a second class and a registration by hand
  there, while the building blocks to answer it exist.
- **A neutral expression language for the further rules.** A lambda read by both tiers is the translation the SQL tier leaves
  out, and a smaller language of our own would grow towards it. A rule that many applications write can become a property of
  the attribute, as the owner and the tenant are.
- **An `IQueryAuthorizer<T>` translated to SQL.** Expression translation is what the tier leaves out.
- **Generating the predicate's text per filter.** Each filter would carry its own copy of the fail-closed rules.
- **An injected filter service.** The rule needs the caller and the operation and holds no state; a static method is called
  where the statement is written, without a constructor parameter.
- **`id IN (SELECT resource_id …)` for shares.** For one key it reads all shares of the caller. The planner turns the `EXISTS`
  into the same semi-join for a list, and probes the primary key for a point check.
- **Applying the filter to every statement over the record,** as `[SqlTenantScoped]` does. Which rows a user may see depends on
  the feature and the operation; a background job has no user at all.
- **Row-level security.** It needs the caller in the database session and hides the rule from the code that states it.
