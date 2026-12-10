---
type: Architecture Decision Record
title: "ADR-0158: A page of a hand-written statement"
description: "Pagination on the SQL session: the handler's statement is read as a derived table that the session orders, seeks, limits and counts; a SqlSortMap maps sort keys to sortable columns the generator writes on each SQL record; the envelopes, the request contracts, the sort grammar and the cursor codec are the EF tier's, from an Elarion.Paging that no longer depends on EF Core."
status: stable
---
# ADR-0158: A page of a hand-written statement

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amends: [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) (the schema exports the keys of a
  `SqlSortMap` as it does those of a `SortMap`)
- Related: [ADR-0168](0168-described-pages-and-null-orders-on-the-sql-tier.md) (amends this one: the paging calls'
  statements are described in the schema snapshot), [The SQL tier as the main path](../sql-tier.md) (gap 2.2, step 8 of section 4),
  [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) (why the codec does not move to Abstractions),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the generated members a record already has),
  [spec 0031](../../specs/0031-sql-pagination.md)

## Context

An application with lists cannot leave EF Core while paging exists only over `IQueryable`. The EF tier pages with
`ToOffsetPageAsync` and `ToKeysetPageAsync`, a `SortMap<T>` of typed selectors, a keyset definition the generator
writes, and the `OffsetPage<T>` and `Page<T>` envelopes, which the schema, the generated TypeScript client and the
headless `useList` read. Gap 2.2 proposed for the SQL tier "a page as fragments": `SqlOrderBy` over a generated
list of the record's sortable columns and a keyset or offset clause, composed by the handler like `SqlWhere`.
`SqlOrderBy` belongs to step 9, which is not built.

`Elarion.Paging` held both halves of the EF tier's paging, the provider-neutral sort grammar and cursor codec and
the `IQueryable` helpers, and referenced EF Core Relational for the second.

## Decision

1. **The session pages the handler's whole statement.** `QueryOffsetPageAsync`, `QueryKeysetPageAsync` and
   `QueryCountAsync` on `ISqlSession` take the statement a handler writes without paging (one `SELECT` with its
   filter) and read it as a derived table: `SELECT * FROM (…) AS elarion_page [WHERE seek] ORDER BY … LIMIT @n
   [OFFSET @m]`, and `SELECT count(*) FROM (…) AS elarion_count` with the same text and parameters. PostgreSQL and
   SQLite flatten the derived table, so an index on the filter and the sort serves the page as it serves the
   hand-written statement (the tests read the plan).
2. **The request and the response are the EF tier's.** The calls read `IOffsetPageRequest` and
   `IKeysetPageRequest` and return `OffsetPage<T>` and `Page<T>`, with the same size clamp (`PageSize.DefaultMax`
   100, `PageSize.Fallback` 20), the same flags, and `Page<T>.Empty` for an empty keyset page. An offset page counts
   first and skips the page statement when the count is zero; a total above `int.MaxValue` is clamped.
3. **Sort keys map to generated sortable columns.** The SQL generator writes `Record.SortBy.Column`, a
   `SqlSortColumn<Record>`, for every column that can order a keyset: not nullable, not JSON, not an array, no
   declared database type, and a provider type the cursor codec carries (the integral and floating types, `decimal`,
   `bool`, `string`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, an enum, a typed id over one of
   them). The column carries its name and reads the value its mapper binds: a converter's provider value, an enum's
   name or number, an instant in UTC. `SqlSortMap<T>` is built from those columns only, so a sort over another
   record's column, a nullable column or text does not compile, and the request's sort reaches the statement only as
   a column name the generator wrote. `SortBy` joins the reserved member names of `ELSQL011`.
4. **The grammar is shared.** `SortKeySet`, the new base of `SortMap<T>` and `SqlSortMap<T>`, holds the keys, the
   cap (`MaxLevels`, three by default), the parse of `key`, `+key`, `-key` and comma-separated keys, and
   `Validate`. A refused sort falls back to the default key, and `Validate` answers it with
   `paging.sort_key_unknown`, on both tiers alike.
5. **The keyset seek is a row value where it can be.** A sort with one direction throughout seeks with `(a, b) >
   (@a, @b)`, which PostgreSQL and SQLite both evaluate and an index serves; mixed directions expand to the
   lexicographic disjunction. A backward page reads in reversed order and returns the rows in the sort's order.
6. **A cursor belongs to its record and its sort.** The cursor is the EF tier's codec; its tag is FNV-1a over the
   record's full name and each term's column, value type and direction. A cursor of another list, another sort or a
   changed column type is refused with `MalformedCursorException`, as one with trailing bytes is. A keyset list that
   lets a person choose the sort passes the sort explicitly (`requestedSort`); `IKeysetPageRequest` has no sort.
7. **`Elarion.Paging` is provider-neutral.** It keeps the grammar, the cursor codec, `[Keyset<T>]` and `PageSize`,
   references `Elarion.Abstractions` only, and is AOT-compatible. `QueryablePagingExtensions` moves to
   `Elarion.EntityFrameworkCore` in the same namespace, so EF code compiles unchanged once it references that
   package, which an EF application does anyway. `Elarion.Sql` references `Elarion.Paging`.
8. **The schema and the generator know both maps.** The schema export finds a handler's one static sort map by its
   base type, so a `SqlSortMap` exports `sortKeys` and `maxSortLevels` as a `SortMap` does, and `ELRPC012` counts
   both. Presets are the handler's, whatever its tier.

## Consequences

- A handler on the SQL tier pages a list with one call and the statement it would write anyway; the client, the
  schema and `useList` do not tell the tiers apart.
- The statement must select the record's columns (it maps to the record anyway), so every sortable column is in the
  derived table. An `ORDER BY` or `LIMIT` of the handler's own is read inside the derived table and does not order
  the page.
- An offset page runs two statements, as `ToOffsetPageAsync` does. A keyset list that shows a total calls
  `QueryCountAsync` and sets `Total` on the page.
- A nullable column cannot be a sort key. PostgreSQL sorts nulls last and SQLite first, and a seek cannot pass a
  null; a list that sorts by an optional value selects it with `coalesce` into a record of its own. ADR-0168 gave
  `SqlOrderBy` an explicit null order and kept this rule for the seek's sake.
- Every SQL record gets a `SortBy` class when it has a sortable column; a property named `SortBy` is now `ELSQL011`.
- Step 9 ([ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)) landed beside this one with
  column tokens (`Order.SqlColumns`) and `SqlOrderBy`. A sortable column is not a column token: it also reads the
  column's value from a row for the cursor, and exists only for the columns a cursor can carry. The statement passed to
  a paging call was not described in the schema snapshot at first;
  [ADR-0168](0168-described-pages-and-null-orders-on-the-sql-tier.md) describes it as the derived-table read the call
  runs, which needs each application's snapshot written again.
- `Elarion.Paging` loses its EF Core dependency: an application that used `QueryablePagingExtensions` through
  `Elarion.Paging` alone references `Elarion.EntityFrameworkCore`. This is a breaking change of the package graph.

## Rejected alternatives

- **Fragments the handler composes** (gap 2.2's proposal). The handler would place the order, the seek, the limit and
  the extra row itself, and a forgotten seek or a reversed backward page is a silent bug in every list. Reading the
  statement as a derived table keeps the handler's text as it is and puts every paging clause in one place. It also
  does not need `SqlOrderBy`, which belongs to step 9.
- **A sort key mapped to text.** A `SqlSortMap` over column names as strings would compile with a typo or another
  table's column; the generated columns make it a build error and carry the value a cursor needs.
- **Nullable sort columns with `NULLS FIRST`/`LAST`.** SQLite and PostgreSQL disagree on the default, a row value
  does not compare nulls, and the disjunction would double in size. Excluded until an application needs it; reviewed
  and kept by ADR-0168.
- **The codec and the grammar in `Elarion.Abstractions`.** They are behavior, which ADR-0034 keeps out of
  Abstractions.
- **`Elarion.Sql` referencing `Elarion` core for the grammar**, or a copy of the grammar in `Elarion.Sql`. The first
  makes the SQL tier depend on the pipeline package; the second lets the tiers drift apart on the grammar the client
  sees.
- **A sort on `IKeysetPageRequest`.** It would change a public contract every keyset request implements, for the
  lists that let a person choose the sort; an explicit argument costs those lists one word.
- **A keyset definition generated from an attribute, as on the EF tier.** The sort map already names the columns and
  their order; a second declaration of the same order would be one more thing to keep in step.
