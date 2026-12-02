---
type: Architecture Decision Record
title: "ADR-0131: A rule names a set of the queried store without holding it"
description: "QuerySets.Of<T>() is a placeholder for the queried store's set that a rule can be composed over statically; EF Core resolves it at query compilation. Via also takes a single reference."
status: stable
---
# ADR-0131: A rule names a set of the queried store without holding it

- Status: Accepted (implemented 2026-12-02)
- Date: 2026-12-02
- Related: [ADR-0095](0095-one-resource-rule-for-list-point-check-and-complement.md) (one resource rule for the list,
  the point check, the complement and the inverse), [ADR-0102](0102-rules-are-expressions-composed-once.md) (the
  query-compilation check this one sits next to)

## Context

A row rule is a value: composed once from `QueryAuthorizers`, kept in a static field, registered as the singleton
`IQueryAuthorizer<T>`, read in both directions. That held until a rule needed another set.
`Via(IQueryable<TOwner> owners, joins, ownerRule)` is the form for an owner a row points at without a navigation (an id
column, a `(kind, id)` pointer), and it takes the owners' set. For Entity Framework Core that is `db.Contacts`, so the
documented way was to compose the rule in a scoped registration. The same holds for a `Rows` or `ForUser` expression
that reads a link table: the lambda captures the context.

In an application whose rules are static, the first such rule changes shape. It becomes a function of the context,
rebuilt per call, and every call site passes the context along; it can no longer be the singleton of its type. The
alternative applications reached for was to write the linked kind as a bare permission ("may read prospects"), which
is correct exactly until that kind gets a row rule of its own, and nothing reports when it does.

A row with one owner behind a reference navigation (`task.Contact`) had no static form either: the navigation form of
`Via` takes a collection.

## Decision

1. **`QuerySets.Of<T>()` and `QuerySets.Unfiltered<T>()`** (`Elarion.Abstractions.Authorization`) return a placeholder
   `IQueryable<T>` that stands for the queried store's set of `T`, with or without the store's query filters. It is one
   instance per type and kind, so a rule yields the same expression tree on every call. It is passed where a set is
   expected (`Via(QuerySets.Of<Contact>(), joins, ownerRule)`) or written inside a rule's expression
   (`QuerySets.Of<Link>().Any(…)`).
2. **The store's provider resolves it.** `QuerySets.Resolve(expression, IQuerySetSource)` replaces every placeholder
   with the set the source answers. `Elarion.EntityFrameworkCore` does this in a query-expression interceptor that
   `UseElarionQuerySets()` adds to the context options: the placeholder becomes the querying context's `Set<T>()`, or
   that set with `IgnoreQueryFilters()`, once per query shape.
3. **Unresolved, it fails by name.** Enumerated by a provider that does not resolve it (LINQ to Objects), the
   placeholder throws with its name and the fix. A context without `UseElarionQuerySets()` fails to translate the query,
   and the untranslatable node EF Core prints carries the same hint.
4. **`Via` takes a single reference**: `Via<TEntity, TOwner>(row => row.Owner, ownerRule)`, filtering
   `row => row.Owner != null && ownerFilter(row.Owner)`. It needs no set.

## Consequences

- A rule over a pointer or a link table is a static value like every other rule; no call site passes a context, and
  `WhereAuthorized`, `WhereNotAuthorized` and `WhereAuthorizedFor` keep their signatures.
- One more line of context configuration, and a query that fails when it is missing. Opt-in like
  `UseElarionRuleCheck()`, because Elarion does not own the application's `AddDbContext` call.
- The placeholder is its own expression node, not a constant holding itself: a queryable whose expression is a constant
  of itself sends EF Core's expression printer into unbounded recursion when the query cannot be translated.
- `QuerySets.Unfiltered<T>()` inherits EF Core's rule that `IgnoreQueryFilters()` lifts the filters of the whole query.
- A rule over placeholders cannot be run against in-memory rows; a unit test passes the rows (`Via(rows, …)`) or
  resolves the query with an `IQuerySetSource` of its own.
- Passing `db.Contacts` directly still works and still ties the rule to that context.

## Rejected alternatives

- **A `Via(joins, ownerRule)` overload without the set.** It covers `Via` only; a `Rows` or `ForUser` expression that
  reads a link table would still capture the context. The placeholder covers both, and `Via` keeps one pointer form.
- **Passing the store to `GetFilter`.** It changes `IQueryAuthorizer<T>` for every implementer and every caller to
  serve the rules that need a set.
- **Resolving the set from the queried `IQueryable`'s provider inside `WhereAuthorized`.** `Elarion.Abstractions` does
  not reference EF Core, and the filter is also composed into queries that never pass through `WhereAuthorized`
  (the complement, the inverse, a predicate handed to another query).
- **Registering the interceptor implicitly.** There is no Elarion call every EF application makes on its context
  options, and a silent default that depends on registration order is worse than a named line.
