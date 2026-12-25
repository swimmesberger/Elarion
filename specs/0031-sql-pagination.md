---
type: Specification
title: "Spec 0031: pagination on the SQL session"
description: "What a developer on the SQL tier gets once the SQL session pages a hand-written statement: an offset page with its total and a keyset page with its cursors, in the envelopes the EF tier returns, sorted by keys that map to the record's generated sortable columns, with the size clamped, a refused sort answered as on the EF tier, and the keys exported in the schema."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T21:00:00Z }
status: stable
---
# Spec 0031: pagination on the SQL session

This spec adds to the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page
the paging the EF tier has on the published [Pagination](../docs/capabilities/pagination.mdx) page. Why the session
pages the handler's whole statement, and what was rejected, is in
[ADR-0158](../docs/decisions/0158-a-page-of-a-hand-written-statement.md). Where this stands among the tier's other
gaps is in [The SQL tier as the main path](../docs/sql-tier.md), gap 2.2 and step 8 of section 4.

## Intent

A developer on the SQL tier writes a list handler as on the EF tier: the request implements the offset or keyset
page request, the response is the offset page or the keyset page, and a sort map names the keys a client may sort
by. The handler writes its query as one statement with its filter and hands it to the SQL session, which counts it,
orders it, seeks past a cursor and cuts out the page. A sort key maps to a sortable column the generator wrote for
the record, so the client's sort text never reaches the statement, and a sort over a column that cannot order a
page does not build. The page has the wire shape of the EF tier's, so the schema, the generated client and the
headless list do not tell the two tiers apart, and an application with lists can leave EF Core.

## User scenarios

### Read a numbered page with its total (P1)

A handler lists orders, twenty-three of them for one customer, sorted by the newest first.

- Given the second page of size 10, when the handler calls `QueryOffsetPageAsync`, then it receives rows 11 to 20 in
  the sort's order with the total 23, and a next and a previous page.
- Given the last page, then it receives the rest of the rows and no next page.
- Given a page past the end, then it receives no rows, the total, and a previous page.
- Given no matching row, then it receives an empty page with the total 0, after one round trip.
- Given a size above the handler's maximum, then the page has the maximum's number of rows.
- Given a size below 1, then the page has 20 rows, or the maximum when it is smaller.
- Given a page number near the largest integer, then the page is empty and nothing overflows.
- Given a page below 1, then the first page is read.

### Sort by the keys the handler allows (P1)

The handler's sort map allows `createdAt` (newest first, by default), `customer`, `amount`, `status`, `priority` and
`rush`, each with the order's key as its tiebreaker.

- Given a sort naming allowed keys in any of the forms `key`, `+key` and `-key`, one or several, when the handler
  reads every page, then the rows come in the order a hand-written statement with the same `ORDER BY` returns them.
- Given an unknown key, a key named twice, more keys than the map allows or an empty key, then the page is sorted by
  the default key, and the sort map's validation answers the sort with a validation error with the code
  `paging.sort_key_unknown`.
- Given a sort that carries SQL, then nothing of its text reaches the statement.
- Given an enum stored by its number, then it sorts by the number; given a typed key, then it sorts by the value its
  converter stores.

### Page through a feed by cursor (P1)

- Given a sort, when the handler reads the first keyset page and follows each page's end cursor with
  `QueryKeysetPageAsync`, then it visits every row once, in the sort's order, and only the last page has no next.
- Given a page's start cursor as `before`, then the handler receives the previous page in the sort's order.
- Given a second page of more than one before it, when the handler reads before it, then that page has a previous.
- Given no matching row, then the handler receives the empty page.
- Given a size above the handler's maximum, then the page has the maximum's number of rows.
- Given a malformed cursor, a truncated one or one with bytes appended, then the call fails with
  `MalformedCursorException` and reads nothing.
- Given a cursor read with another sort or for another record, then the call fails with `MalformedCursorException`.
- Given a sort with one direction throughout on PostgreSQL, then the page seeks with one row-value comparison that an
  index on the filter and the sort serves without a sort step.

### Count a list (P2)

- Given a statement with parameters, when the handler calls `QueryCountAsync`, then it receives the number of its
  rows.
- Given a keyset list that shows a total, when the handler sets the count on the page, then the page carries it.

### Page in the unit of work (P2)

- Given a transaction on the session with rows it has not committed, when the handler reads an offset page and a
  keyset page, then both see those rows.

### Sort only by columns that can order a page (P2)

- Given a SQL record, when the project builds, then the record has a sortable column for every column that is not
  nullable, not JSON, not an array and not binary, of a type a cursor can carry, and none for the others.
- Given a record without such a column, then it has no sortable columns.
- Given a record with a member named `SortBy`, when the project builds, then it fails with `ELSQL011`.
- Given a sort map over another record's column, a column that has no sortable column, or a column named as text,
  when the project builds, then it fails.

### See the keys in the schema (P2)

- Given a handler with one static SQL sort map, when the schema is exported, then the method has the map's keys and
  its cap, and the handler's presets.
- Given a handler with a SQL sort map and another sort map, when the project builds, then it warns with `ELRPC012`.

### Be told at build time what a page's statement gets wrong (P2)

An application on PostgreSQL has a schema snapshot with described statements
([spec 0032](0032-sql-described-queries.md)).

- Given a page call with a fixed-text statement, when the developer runs `db snapshot`, then the snapshot describes
  the derived-table read the call runs, `SELECT * FROM (…) AS elarion_page`, and a count call's
  `SELECT count(*) FROM (…) AS elarion_count`.
- Given a page call whose statement names a column the schema does not have, when the project builds, then it fails
  with `ELSQL037` at the statement.
- Given a page read whose result lacks a column the record maps, when the project builds, then it fails with
  `ELSQL038`, whether the call names the record or infers it from its sort map.
- Given a page call that the snapshot does not describe, when the project builds, then it warns with `ELSQL041`.
- Given a page call with a statement composed at run time, then it is not described and not checked.

### List devices and readings in the EF-free sample (P3)

- Given registered devices, when a client lists them over HTTP by page, sort and kind, then it receives the devices
  of that page with the total; given a sort key the list does not allow, then it receives a validation problem.
- Given readings of a device, when a client follows the feed's cursors over HTTP, then it receives them newest first,
  page by page and back; given a made-up cursor, then it receives a validation problem.

## Requirements

- **FR-001**: The `Elarion.Sql` package MUST offer `QueryOffsetPageAsync` on the SQL session, which takes a statement,
  an `IOffsetPageRequest`, a `SqlSortMap<T>` and a maximum size and returns an `OffsetPage<T>` with the page's rows,
  the total and both flags.
- **FR-002**: The package MUST offer `QueryKeysetPageAsync` on the SQL session, which takes a statement, an
  `IKeysetPageRequest`, a `SqlSortMap<T>`, an optional requested sort and a maximum size and returns a `Page<T>` with
  the page's rows, its start and end cursors and both flags.
- **FR-003**: The package MUST offer `QueryCountAsync` on the SQL session, which returns the number of rows of a
  statement.
- **FR-004**: A page MUST be read from the statement as the handler wrote it, with its filter and its parameters.
- **FR-005**: Nothing of the request MUST reach a statement as text: the page, the size and a cursor's values are
  parameters, and a sort key reaches it only as the name of a column the generator wrote.
- **FR-006**: A size above the maximum MUST be clamped to it, and a size below 1 MUST be replaced by 20 or the
  maximum, whichever is smaller, as on the EF tier.
- **FR-007**: An offset page MUST be ordered by the request's sort, or by the map's default key when it names none or
  a refused one, followed by the tiebreakers of its last key.
- **FR-008**: An offset page with no matching row MUST be read in one round trip. On PostgreSQL that is every offset page
  ([spec 0103](0103-several-statements-in-one-round-trip.md), FR-024).
- **FR-009**: A keyset page MUST visit every row of a unique order once when its end cursors are followed, and MUST
  return the previous page in the sort's order when its start cursor is passed as `before`.
- **FR-010**: A keyset page MUST fail with `MalformedCursorException` for a cursor that is malformed, truncated,
  extended, or read with another sort, another record or another column type.
- **FR-011**: The `Elarion.Paging` package MUST offer `SortKeySet` with the sort grammar, the cap and `Validate`,
  shared by `SortMap<T>` and `SqlSortMap<T>`, so both refuse the same sorts with `paging.sort_key_unknown`.
- **FR-012**: The SQL generator MUST write, on each SQL record, a sortable column `Record.SortBy.Column` for every
  column that is not nullable, not JSON, not an array, has no declared database type, and whose stored type is an
  integral or floating number, `decimal`, `bool`, `string`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly` or
  `TimeOnly`.
- **FR-013**: A sortable column MUST order and seek by the value the record's mapper stores: a converter's provider
  value, an enum's name or number, an instant in UTC.
- **FR-014**: A `SqlSortMap<T>` MUST accept only sortable columns of `T`.
- **FR-015**: A member named `SortBy` on a SQL record MUST be reported as `ELSQL011`.
- **FR-016**: The JSON-RPC schema MUST export the keys and the cap of a handler's one static `SqlSortMap<T>` as it
  does those of a `SortMap<T>`, and the generator MUST count both in `ELRPC012`.
- **FR-017**: The pages MUST have the wire shape of the EF tier's `OffsetPage<T>` and `Page<T>`.
- **FR-018**: Every scenario of this spec except those that name PostgreSQL MUST hold on PostgreSQL and on SQLite.
- **FR-019**: The pages MUST work in an application published with NativeAOT and trimming, without a reflection
  fallback.
- **FR-020**: The `Elarion.Paging` package MUST NOT depend on EF Core; the EF tier's paging helpers MUST stay
  available in the same namespace from `Elarion.EntityFrameworkCore`.
- **FR-021**: A keyset page over a sort with one direction throughout SHOULD seek with a row-value comparison.
- **FR-022**: A fixed-text statement passed to `QueryOffsetPageAsync` or `QueryKeysetPageAsync` MUST be a described
  statement of spec 0032 whose text is the derived-table read the call runs, `SELECT * FROM (\n…\n) AS elarion_page`;
  one passed to `QueryCountAsync` MUST be described as `SELECT count(*) FROM (\n…\n) AS elarion_count`. The order,
  the seek and the limit a request adds MUST NOT be part of the description.
- **FR-023**: A described page read MUST be checked against the record the page reads (`ELSQL038`–`ELSQL040`), the
  call's type argument or, when the call infers it, the record of its `SqlSortMap<T>`; a described count MUST be
  checked for refusal only.
- **FR-024**: The text the generator registers for a page or a count MUST equal the start of the statement the
  session runs for it.

## Success criteria

- **SC-001**: A list handler on the SQL tier pages, sorts and counts with one call and the statement it would write
  without paging.
- **SC-002**: A client of a list cannot tell from the wire which tier serves it.
- **SC-003**: No client input changes the text of a paging statement.
- **SC-004**: A page costs no more than the hand-written statements it replaces, within noise.

## Out of scope

- Sort fragments a handler composes by hand (`SqlOrderBy`, spec 0032).
- Nullable sort columns, also with `NULLS FIRST` or `NULLS LAST` (ADR-0168 keeps the rule).
- Describing the order, the seek and the limit a request adds to a page.
- A sort on the keyset request contract.
- The unit of work's own time and the updated-time trigger, resource filters as SQL predicates, and tenant scoping
  (other rows of gap 2.2; tenant scoping is step 7).
- A query builder, a LINQ translation, or a statement the framework writes from a description.

## Decisions

- [ADR-0158](../docs/decisions/0158-a-page-of-a-hand-written-statement.md): a page of a hand-written statement;
  amends ADR-0100.
- [ADR-0168](../docs/decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md): a page's statement is
  described as the derived-table read the call runs; a nullable column stays no sort key.
- [ADR-0100](../docs/decisions/0100-the-schema-exports-constants-presets-and-limits.md): the schema exports a
  handler's sort keys and presets.
- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md): the generated members of a SQL
  record this adds to.
