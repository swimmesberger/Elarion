---
type: Plan
title: "Plan 0044: optional filters in declared queries"
description: "How spec 0044 is built: the declared-query lexer recognises optional filter groups, the generator writes one named and one positional text per query variant with its own binder, the body picks the variant from the bound values' nullness by a bitmask, and each variant is registered as a described statement; why the fold is exact, the rules that keep it conservative, and the tests (generator cases, a differential test over a corpus of complex SQL, plan checks on both databases) that prove nothing breaks."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T10:00:00Z }
status: stable
---
# Plan 0044: optional filters in declared queries

This plan describes the first form, whose generated method ran the query. Since 2026-12-25 the method answers a
`SqlQuery<T>`, and choosing the variant, binding, refusing and running are in `SqlQueryDefinition`
([plan 0043](0043-sql-declared-queries.plan.md#state)).

How [spec 0044](0044-sql-query-variants.md) is built, on top of [plan 0043](0043-sql-declared-queries.plan.md). The
decision and its rejected alternatives are in
[ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md).

## State

Implemented (2026-12-12). Decisions taken in the implementation, revisable:

- The equivalence test runs every variant of its corpus on SQLite and PostgreSQL against the same query declared with
  `FoldOptionalFilters = false`, so a variant that is not valid SQL fails there. The test assembly holds no PostgreSQL
  snapshot, so its variants are not described by the describer in a test; a variant's catalog text is the form of any
  fixed text, which the describer test of spec 0043 covers.
- A mutation check during the implementation (folding a null filter to `(FALSE)`) failed the equivalence test on both
  databases.
- The generator tests compile the generated code and fail on any warning in it, so a consuming project that treats
  warnings as errors builds.
- Choosing the variant and binding run in a synchronous local function that answers the command, so the async method
  holds across its awaits only what the one-text body holds. Written inline, the values, the mask and the two texts
  were stored in the state machine: 40 bytes more per call.
- SC-003, measured on PostgreSQL 17 with one of two filters set (`--filter "*SqlKeyStatement*Search*"`): the variants
  allocate 1.45 KB, the same query without optional filters 1.44 KB (its method has one parameter fewer, which the
  state machine carries), one text 1.67 KB, the statement composed with `SqlWhere` 3.42 KB.

The measurements that motivate it (2026-12-12, a throwaway database, 500,000 books, an index on
`author`):

| Database | `(@author IS NULL OR author = @author)`, author set | The folded text `author = @author` |
| --- | --- | --- |
| PostgreSQL 17, prepared, custom plans | index, 0.05 ms plus 0.014–0.05 ms planning per call | index, 0.05 ms, planning about 0 |
| PostgreSQL 17, after five calls with both values null | the generic plan, a full scan, 10 ms | index, 0.05 ms |
| SQLite 3.51 | full scan, 14 ms | index, under 0.1 ms |

PostgreSQL folds the guard itself while it plans each call with its values, but with `plan_cache_mode = auto` it
switches to the generic plan once the custom plans it has seen cost about as much, which unfiltered calls do; the
switch holds for the life of the prepared statement on that connection. SQLite plans once and never folds.

## Why the fold is exact

`@p IS NULL` is never unknown: it is true or false. In SQL's three-valued logic `TRUE OR r` is true and `FALSE OR r`
is `r` for every `r`, unknown included. So where `p` is null, the group `(@p IS NULL OR r)` equals `(TRUE)`, and where
it is not, it equals `(r)`. Replacing an expression by an equal one keeps the meaning of every expression around it
(`NOT`, `CASE`, `AND`, a function argument, a subquery's `WHERE`, another filter's condition), and the replacement is
parenthesised, so no operator binds differently. Substitutions compose, so nested filters and several filters on one
parameter fold alike.

The one difference a reader could observe: a volatile or side-effecting function inside `r` (`nextval`, `random`)
is not evaluated where the group folds to `TRUE`. Neither database promises to evaluate it there today either (`OR`
may short-circuit in any order), so no row changes. The published page says so.

The value tested is the value bound, after the SQL converter (`SqlValueConversions.ToProvider<T>`), because that is
the value the database tests. A converter that maps a non-null value to null would otherwise pick a variant the
database disagrees with (FR-004).

## The rules that keep it conservative

The fold changes one exact shape and leaves everything else as written. A group the rules do not match runs as one
text, which is correct, only slower; `ELSQL073` says so where the developer probably meant a filter.

- The declared-query lexer of plan 0043 already knows strings, `E'…'`, quoted names, dollar-quoted strings, line and
  nested block comments. Only code tokens are matched, so nothing inside those is ever folded.
- A group is an opening parenthesis and its matching closing parenthesis, counted over code tokens only. The first
  three tokens after the opening parenthesis, skipping whitespace and comments, must be `@p`, `IS`, `NULL`, then
  `OR`, keywords in any case. `@p::text IS NULL`, `ISNULL`, `NOT @p IS NULL` and `(x OR @p IS NULL)` do not match.
- The group must hold one item: a comma at depth zero inside it (a row constructor, an argument list) stops the match
  (FR-014).
- `p` must be a parameter of the method whose type is a nullable reference type or `Nullable<T>`. A non-nullable
  parameter is never folded; a caller who passes `null` through it still gets the declared SQL's meaning.
- More than five distinct guarded parameters: `ELSQL072`, no variants, one text (FR-008). Five gives 32 variants.
- `FoldOptionalFilters = false` on the attribute: no variants, no `ELSQL072` or `ELSQL073` (FR-013).

## Modules that change

- `src/Elarion.Sql/SqlQueryAttribute.cs`: `public bool FoldOptionalFilters { get; init; } = true;`.
- `src/Elarion.Sql.Generators/SqlRecordMapperGenerator.Queries.cs`:
  - the lexer records each placeholder's token position and each group's span, and finds the optional filters;
  - `DeclaredQueryModel` gains `Variants`: an equatable array of (mask, named text, positional text, catalog text,
    placeholder order), the guarded parameters in declaration order, and the diagnostics `ELSQL072`/`ELSQL073`;
  - the emitted body computes `mask` with one comparison per guarded parameter on the converted value
    (`bit i` set when parameter `i` is not null) and indexes static arrays of texts; one `switch` on the mask binds
    the variant's parameters in its own placeholder order. No allocation beyond the declared query of plan 0043.
- `SqlRecordMapperGenerator.Statements.cs`: each variant's catalog text joins the described statements with the
  method's site, so `db snapshot` describes it and `ELSQL037`–`ELSQL041` and `ELSQL068` run per variant, reported at
  the attribute with the variant's mask in the message.
- `src/Elarion.Sql/SqlDeclaredQueries.cs`: unchanged; `Notify` already takes the named text and the names.
- `AnalyzerReleases.Unshipped.md`: `ELSQL072` (warning) and `ELSQL073` (info).
- Docs: the declared-queries section of `docs/capabilities/sql-mapping.mdx`, `docs/reference/diagnostics.mdx`,
  `docs/reference/attributes.mdx` (`FoldOptionalFilters`), `CHANGELOG.md`, the `elarion` skill's SQL rule, and
  `GLOSSARY.md` (optional filter, query variant).

## Tests

Three layers, each catching what the one before cannot.

1. **Generator cases** (`SqlDeclaredQueryVariantGeneratorTests`), one per rule and per edge: the guard in a string,
   `E'…'`, a quoted name, a dollar quote, a line and a nested block comment; a cast, `ISNULL`, `NOT`, the guard
   second; a row constructor and an argument list; a function's only argument; a subquery, a CTE, `LATERAL`, a
   window clause, `CASE`; a filter inside another filter's condition; one parameter in two filters; a parameter in a
   filter and outside it; a non-nullable parameter; six guarded parameters (`ELSQL072`); `FoldOptionalFilters =
   false`; the exact texts of every variant asserted, and the incremental cache test.
2. **Differential test** (`SqlDeclaredQueryVariantEquivalenceTests`, abstract, SQLite and PostgreSQL): a corpus of
   declared queries with optional filters in the shapes above, over seeded rows that include nulls in the filtered
   columns; for every query and every combination of null and set values (several values each), the generated
   method's rows must equal the rows of the declared SQL run as one text through `FoldOptionalFilters = false`,
   in order (SC-001). This proves the guarantee on real databases, not only the generated text.
3. **Plan checks** (PostgreSQL and SQLite): the measured scenario of spec 0044's second story, asserting with
   `EXPLAIN` that a filtered call after unfiltered calls reads through the index (SC-002).

Plus: every variant of the corpus runs on both databases, so a variant that is not valid SQL fails there, as it
would fail an application's build after `db snapshot`.

## Benchmarks

`PostgreSqlSqlKeyStatementBenchmarks` gains a search with two optional filters: the declared query
with variants, the same with `FoldOptionalFilters = false`, and the interpolated statement with `SqlWhere`, for a call
with one filter set; allocations must match the declared query without filters (SC-003).

## Open points

- Whether `(TRUE)` should be written `(1=1)` for a SQLite older than 3.23; the bundled SQLite is newer, so `TRUE`
  for now.
- Npgsql's auto-prepare keeps 64 statements per connection by default (Elarion's setting); a query with 32 variants
  in use can push others out. The limit of five parameters keeps it bounded; revisit if an application shows churn.
