---
type: Architecture Decision Record
title: "ADR-0168: Described pages, and null orders and the reverse on SqlOrderBy"
description: "A paging call's fixed-text statement is described in the schema snapshot as the derived-table read the call runs, without the order, seek and limit a request adds, and a page is checked against the record it reads; SqlOrderBy gains a null order (NULLS FIRST / NULLS LAST, the same on PostgreSQL and SQLite) and an exact reverse; a nullable column still cannot be a keyset sort key."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T10:00:00Z }
status: stable
---
# ADR-0168: Described pages, and null orders and the reverse on SqlOrderBy

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Amends: [ADR-0158](0158-a-page-of-a-hand-written-statement.md) (the paging calls' statements are described),
  [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) (the described calls, and what
  `SqlOrderBy` renders)
- Related: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot and
  `db snapshot`), [The SQL tier as the main path](../sql-tier.md) (2.2, 2.3, 2.7),
  [spec 0031](../../specs/0031-sql-pagination.md), [spec 0032](../../specs/0032-sql-described-queries.md)

## Context

ADR-0158 and ADR-0159 landed side by side and left two gaps between them. The statement a handler passes to
`QueryOffsetPageAsync`, `QueryKeysetPageAsync` or `QueryCountAsync` is the main query of a list, and it was not
described: a column a migration renamed broke the list when it ran, while the same text passed to `QueryAsync` failed
the build. And `SqlOrderBy` rendered a direction only, so a hand-written order over a nullable column put its NULLs at
opposite ends on PostgreSQL (NULL is larger than every value) and SQLite (smaller), and had no reverse, which a page
read backwards needs.

What a paging call runs is not one text. Around the handler's statement it adds an order chosen by the request's sort
from the `SqlSortMap`, a seek whose shape depends on the cursor and on the directions, and a limit, all known only at
run time. The sort map is a runtime value; the generator cannot list every order a request may pick.

## Decision

1. **A paging call's statement is described as the derived-table read the call runs.** The generator adds the three
   paging calls to the described calls. For a fixed-text statement passed to one of them it registers the text the
   session runs before anything a request decides: `SELECT * FROM (\n<statement>\n) AS elarion_page` for
   `QueryOffsetPageAsync` and `QueryKeysetPageAsync`, and `SELECT count(*) FROM (\n<statement>\n) AS elarion_count`
   for `QueryCountAsync`. The runtime builds its statements from the same constants (`SqlPagingExtensions.PagePrefix`,
   `PageSuffix`, `CountPrefix`, `CountSuffix`), and a test holds the generator's copy of them in step. `db snapshot`,
   `db status`, the snapshot format and `ELSQL037`–`ELSQL041` are unchanged: a page read is one more described
   statement.
2. **A page is checked against the record it reads.** A page read goes through `ELSQL038`–`ELSQL040` like a
   `QueryAsync<T>`: the record is the call's type argument when it is written, and otherwise the `T` of the
   `SqlSortMap<T>` argument, which infers it. A count is checked for refusal only (`ELSQL037`), as a write is.
3. **The order, the seek and the limit are not described.** They name only the record's sortable columns and
   parameters. Every sortable column is a mapped, non-nullable column of the record, so the check of decision 2 already
   proves what they need from the result: the column is there, holds the property's type, and is not read from a
   nullable table column. PostgreSQL reports a column read through a derived table with its table and column, so the
   nullability check holds through the wrapper. An offset page also runs the count; its text is not registered for an
   offset call, because a count over the same derived table is refused exactly when the page read is.
4. **`SqlOrderBy` takes a null order.** `SqlNullOrder` is `Default` (no clause: the database's placement), `First`
   (`NULLS FIRST`) or `Last` (`NULLS LAST`). Every factory and `Then…` method takes it as an optional last argument,
   and `SqlOrderTerm` carries it as `Nulls`. PostgreSQL and SQLite (from 3.30, older than the SQLite
   `Microsoft.Data.Sqlite` bundles) read the same syntax, so one rendering serves both and an explicit null order
   sorts alike on both. A value outside the enum is refused when the term is built.
5. **`SqlOrderBy.Reversed()` is the exact reverse.** Every direction flips, and an explicit null order moves to the
   other end with it. A `Default` term stays `Default`: both databases move NULLs to the other end when the direction
   flips (PostgreSQL ascending last, descending first; SQLite the opposite), so the reverse is exact on each without
   saying where the NULLs go. `SqlOrderTerm.Reversed()` does the same for one term. The session's paging renders its
   order through the same term rendering, and keeps reversing its own terms for a backward page.
6. **A nullable column still cannot be a keyset sort key.** ADR-0158's rule stays: the generator writes no
   `SortBy` column for a nullable column, and a `SqlSortMap` cannot name one. The null order removed one of ADR-0158's
   reasons (the providers' different defaults) but not the others. A keyset seek compares the cursor's values with
   `>` and `<`, which never match a NULL: a nullable key turns the row-value seek into a disjunction with `IS NULL`
   branches per nullable column, which an index serves poorly, and the cursor codec needs a null marker and a new tag
   rule. Allowing it for offset pages only would split one `SqlSortMap` into two kinds. A paged list that sorts by an
   optional value selects `coalesce(…)` into a record of its own; a list that is not paged sorts by it with
   `SqlOrderBy` and an explicit null order.

No diagnostic is added; `ELSQL043`–`ELSQL049` stay free.

## Consequences

- A list's main query on PostgreSQL fails the build when a migration breaks it or its record stops fitting it, as
  every other fixed-text query does.
- An application that pages lists on PostgreSQL runs `db snapshot` again once: until then each paging call warns with
  `ELSQL041`, and `db status` fails. The sample's snapshot gains its three page reads.
- A paging call given a `SqlStatement` built elsewhere, or a statement with a `SqlWhere`, stays undescribed, like any
  statement composed at run time.
- A paging statement whose own text cannot sit inside a derived table (a trailing `;`) is now refused at build time
  (`ELSQL037`) instead of when the list first runs.
- `SqlOrderBy` and `SqlOrderTerm` gain a parameter and a member, with defaults that keep existing calls compiling and
  rendering as before. `Elarion.Sql` gains `SqlNullOrder`.

## Rejected alternatives

- **Describing the handler's statement as written, without the wrapper.** It checks the same columns, but not the
  text the database runs: a statement that cannot be a derived table would pass the build and fail at run time.
- **Describing every order, seek and limit a sort map allows.** The generator would have to evaluate the sort map's
  builder chain, a runtime value; the combinations of keys, directions, seek shapes and cursor presence multiply the
  snapshot for clauses decision 3 already covers.
- **Registering the count text of an offset call as well.** It doubles the snapshot entries of every offset list and
  can fail only when the page read fails.
- **Nullable keyset sort keys with a required null order.** See decision 6: a disjunction per nullable column, a null
  marker in the cursor, and a seek an index serves poorly, for what `coalesce` into a record already does. Revisable
  when an application shows a list that needs it.
- **A diagnostic for an order by a nullable column without a null order.** An application on one database orders its
  NULLs consistently already; the warning would be noise for most and a suppression for the rest.
- **Separate `NullsFirst()` / `NullsLast()` methods that change the last term.** A method that edits the term before
  it reads well only in a chain, and makes the null order of a term built by `By` depend on what follows; an argument
  of the method that adds the term keeps a term whole.
- **Always rendering `NULLS FIRST`/`LAST`, filling the default in per provider.** `SqlOrderBy` is provider-neutral
  text; it would need the provider at render time, and it changes no row order the handler did not ask about.
