---
type: Specification
title: "Spec 0044: optional filters in declared queries"
description: "What a developer on the SQL tier gets from the second step of declared queries: an optional filter written in plain SQL as (@p IS NULL OR …) is folded at build time into one fixed text per combination of its parameters being null or not, each described, checked and planned on its own, chosen when the query runs from the values as they are bound; with a warning past the variant limit and an information diagnostic for a null test that is not an optional filter."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T10:00:00Z }
status: stable
---
# Spec 0044: optional filters in declared queries

This spec changes the declared queries of [spec 0043](0043-sql-declared-queries.md), described on the published
[SQL mapping](../docs/capabilities/sql-mapping.mdx#declared-queries) page. The decision and its rejected alternatives
are in [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), amended for
this step. How it is built is in the [plan](0044-sql-query-variants.plan.md).

## Intent

A search form filters by whatever the user filled in. In a declared query a developer writes such an optional filter
in plain SQL, `(@author IS NULL OR author = @author)`, and today the one text serves every combination of filters. The
database then cannot plan it for the filters a call actually uses: SQLite scans the whole table on every call, and
PostgreSQL, once it has seen a few calls without filters, keeps a plan that scans the whole table for calls with them
too. With this change the generator folds each optional filter when the project builds: for every combination of its
parameters being null or not, it writes a query variant, the declared SQL with each optional filter replaced by
`TRUE` or by its condition, and the query runs the variant that matches the values it is given. Each variant is a
fixed text, described and checked like any declared query and planned by the database for exactly the filters it
holds. The developer writes nothing new: the SQL that runs means exactly what the declared SQL means, and the query
answers the same rows as before, faster.

## User scenarios

### Filter a list by what the user filled in (P1)

A record `BookRow` mapping `books`, with an index on `author`, and a handler declaring:

```csharp
[SqlQuery("""
    SELECT id, title, author, created_at FROM books
    WHERE (@title IS NULL OR title ILIKE '%' || @title || '%')
      AND (@author IS NULL OR author = @author)
    ORDER BY created_at DESC, id
    """)]
private static partial Task<List<BookRow>> SearchAsync(
    ISqlStatementSession db, string? title, string? author, CancellationToken ct);
```

- Given books by several authors, when the query runs with `author` set and `title` null, then it answers the books
  of that author, and the database receives the variant whose `WHERE` clause is `TRUE AND (author = …)`.
- Given the same books, when the query runs with both values null, then it answers every book, and the database
  receives the variant with both optional filters replaced by `TRUE`.
- Given every combination of `title` and `author` being null or set, when the query runs, then it answers the same
  rows, in the same order, as the declared SQL run as one text with the same values.
- Given an optional filter whose parameter is a converted type, an enum, a nullable value type or an instant, when
  the query runs with a value and with `null`, then the variant is chosen by whether the value bound is null.
- Given a parameter named in an optional filter and elsewhere in the SQL, when the query runs with it null, then the
  variant still binds it where it is named outside the optional filter.
- Given the query on SQLite and the same on PostgreSQL, when each runs with the same values, then both answer the
  same rows.
- Given an `ISqlCommandListener`, when the query runs, then the listener observes the variant's SQL, written with the
  placeholders of the attribute.

### A filtered call uses its index whatever ran before (P1)

The query of the first story on PostgreSQL, with many books per page and few per author.

- Given the query ran several times with both values null on a connection, when it runs on that connection with
  `author` set, then the database reads the books through the index on `author`.
- Given the query on SQLite, when it runs with `author` set, then the database reads the books through the index on
  `author`.

### Each variant is checked against the schema (P1)

An application on PostgreSQL with a current schema snapshot that describes statements.

- Given a declared query with optional filters, when the developer runs `db snapshot`, then the snapshot describes
  each of its variants as a fixed-text statement.
- Given an optional filter that names a column a migration renamed, when `db snapshot` ran and the project builds,
  then it fails with `ELSQL037` at the declaration.
- Given an optional filter over a tenant-scoped table that holds the query's only test of the tenant column, when the
  project builds, then it reports `ELSQL068` for the variant without it.

### Be told when a query is not folded (P2)

- Given a declared query with optional filters over more than five parameters, when the project builds, then it
  reports `ELSQL072` as a warning at the attribute, and the query runs as one text.
- Given `@author IS NULL` written outside an optional filter (not first in its group, without the group's
  parentheses, or with a cast), with `author` a nullable parameter, when the project builds, then it reports
  `ELSQL073` as information at the attribute, and the query runs as written.
- Given `ELSQL072` suppressed on the method with `[SuppressMessage]`, when the project builds, then it reports
  nothing and the query runs as one text.
- Given `[SqlQuery(sql, FoldOptionalFilters = false)]`, when the query runs, then the database receives the declared
  SQL as one text, whatever the values.

### Complex SQL is folded only where folding is exact (P1)

- Given an optional filter inside a subquery, a common table expression, a `CASE`, a function's only argument or
  another optional filter's condition, when the query runs, then the filter is folded there and every variant answers
  the rows the declared SQL answers.
- Given `@p IS NULL OR` inside a string, a quoted name, a dollar-quoted string or a comment, when the project builds,
  then nothing is folded there.
- Given a parenthesised group that begins with `@p IS NULL OR` and holds more than one item (a row, an argument
  list), when the project builds, then it is not folded.
- Given the same parameter in two optional filters, when the query runs, then both are folded alike and the query has
  two variants for that parameter, not four.

## Requirements

- **FR-001**: An optional filter MUST be a parenthesised group in a declared query's SQL that holds one condition and
  begins with `@p IS NULL OR`, where `p` is a parameter of the method of a nullable type; the condition after `OR`
  is the filter's condition. Keywords MAY be written in any case and separated by any whitespace or comments.
- **FR-002**: For a declared query with optional filters over at most five distinct parameters, the generator MUST
  write one query variant per combination of those parameters being null or not, and nothing else MUST distinguish
  two variants.
- **FR-003**: In a query variant, each optional filter MUST be replaced by `(TRUE)` where its parameter is null and by
  its condition in parentheses where it is not; the rest of the SQL MUST be as written.
- **FR-004**: The variant a call runs MUST be chosen from whether each parameter's value is null as it is bound, after
  any SQL converter, so the database never receives a variant that answers different rows than the declared SQL
  would with the same values.
- **FR-005**: A query variant MUST bind exactly the parameters it names.
- **FR-006**: Choosing the variant MUST NOT allocate, and a call MUST NOT build or parse SQL text.
- **FR-007**: Each query variant MUST be a fixed-text statement for `db snapshot`, `db status` and the build checks
  `ELSQL037` to `ELSQL041` and `ELSQL068`, checked against the record its method answers.
- **FR-008**: The build MUST report `ELSQL072` as a warning for a declared query with optional filters over more than
  five distinct parameters, and such a query MUST run as one text, as written.
- **FR-009**: The build MUST report `ELSQL073` as information for `@p IS NULL` outside an optional filter, outside a
  string, a quoted name or a comment, where `p` is a parameter of a nullable type.
- **FR-010**: An `ISqlCommandListener` MUST observe a declared query with optional filters with the SQL of the variant
  it runs, written with the placeholders of the attribute. This replaces FR-012 of spec 0043 for such a query.
- **FR-011**: A declared query without optional filters MUST behave as spec 0043 specifies.
- **FR-012**: Optional filters MUST work on PostgreSQL and on SQLite, and in an application published with NativeAOT
  without trim or AOT warnings.
- **FR-013**: `[SqlQuery]` MUST offer `FoldOptionalFilters`, `true` by default; with `false` the query MUST run as
  one text, as written, and no variant is described.
- **FR-014**: A group that begins with `@p IS NULL OR` but holds more than one item, or that the generator cannot
  delimit inside one statement, MUST NOT be folded.
- **FR-015**: The SQL mapping page SHOULD document the optional filter as the way to write a filter the caller may
  leave out, with its limit, and interpolated statements for a shape beyond it.

## Success criteria

- **SC-001**: For every combination of null and set values, a declared query with optional filters answers the same
  rows, in the same order, as its declared SQL run as one text, on PostgreSQL and on SQLite.
- **SC-002**: A call that filters by an indexed column reads through the index, whatever calls ran before it on the
  same connection, on PostgreSQL and on SQLite.
- **SC-003**: A call of a declared query with optional filters allocates no more than a call of the same query
  written without them.
- **SC-004**: The text the database receives is the declared SQL with each optional filter replaced by `(TRUE)` or by
  its condition in parentheses, and is otherwise the attribute's text, character for character apart from its
  placeholders. This replaces SC-004 of spec 0043 for such a query.

## Out of scope

- Choosing the sort, or any part other than a filter, when the query runs; a follow-up spec.
- Other guards: `@p IS NOT NULL AND`, a `bool` parameter (`@flag OR`), `coalesce(@p, column)`, `@p IS NULL` after
  the group's first token.
- Folding optional filters in interpolated statements.
- Lists of values for `IN`, paging and row locks. Array parameters came with
  [spec 0102](0102-sql-declared-query-arrays.md), which folds an optional filter over one as well.
- More than five parameters with optional filters in one query.

## Decisions

- [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), amended
  2026-12-12: optional filters are folded into query variants at build time; directives in comments, fragments
  named in attributes, predicates derived from parameter names and one text for every filter combination are
  rejected.
- [ADR-0159](../docs/decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md): fixed-text
  statements are described in the schema snapshot.
- [ADR-0193](../docs/decisions/0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md): each statement
  runs in its provider's fastest form.
