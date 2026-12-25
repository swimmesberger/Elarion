---
type: Plan
title: "Plan 0047: what a declared query answers"
description: "How spec 0047 is built: the lexer's verb reading widened to a statement kind with RETURNING, the answer classified in the declared-query model (SQL record, single value, plain row type, rows changed, none), a reader generated into the query's own partial type for single values and plain row types from the record column mapping, the described-statement checks extended to both, and the run-time helpers in SqlDeclaredQueries."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T22:00:00Z }
status: stable
---
# Plan 0047: what a declared query answers

This plan describes the first form, whose generated method ran the query. Since 2026-12-25 the method answers a
`SqlQuery<T>`, and choosing the variant, binding, refusing and running are in `SqlQueryDefinition`
([plan 0043](0043-sql-declared-queries.plan.md#state)).

How [spec 0047](0047-sql-declared-query-answers.md) is built. The decision is
[ADR-0197](../docs/decisions/0197-a-declared-query-s-answer-follows-what-its-statement-returns.md). It builds on
ADR-0196 (`ELSQL074`, the verb read in `LexDeclaredQuery`) and on spec 0048 (`QueryValueAsync<T>`, and the read each
converted type and enum registers beside its bind), both on `main`.

## State

Implemented. Where the build differs from the design below:

- Single values and the members of a plain row type are not read by an inline `ReadExpression`: the generated code
  calls `SqlDeclaredQueries.ReadValueAsync<T>`, `ReadValuesAsync<T>` and `ReadColumn<T>`, which read through
  `SqlValueReader`, the reader `QueryValueAsync<T>` uses. One code path, not two kept alike, so FR-008 holds by
  construction; a converted type or an enum reads through the conversion the assembly registers (spec 0048). The
  conversions a declared query uses are registered with the assembly's (`QueryRulesModel` into `EmitValues`), so a
  type only a declared query reads or binds is registered too, which also fixes a text enum bound only by one.
- A plain row type is read by a static lambda the generated method passes to `ReadRowsAsync<T>`/`ReadRowAsync<T>`,
  given the ordinals the helper resolves by name once per result; its member names and snake_case live in two static
  fields beside the method, named after the method and its parameter types (`__{Method}_{Types}Members`,
  `…Columns`). The generated file is named after the parameter types too, so overloads of one name each get a body
  (before, a second overload's file collided with the first).
- A list of rows is refused only when its element is written nullable (`List<Order?>`); in code without nullable
  annotations it is read, and a single answer there reads as `T?` (FR-017).
- With a description, a member two result columns both match is `ELSQL076` at the declaration (FR-013).
- A struct record answered as `T?` reads through `ReadOneOrNullAsync<T>`; a struct plain row type as `Nullable<T>`.
- `ELSQL038`–`ELSQL040` keep their messages: a single value names the method (`ListDevices.TotalAsync`), a plain row
  type its member.

## Modules that change

- `src/Elarion.Sql.Generators/SqlRecordMapperGenerator.Queries.cs`
  - `LexedQuery.RowReadingVerb` becomes a statement kind: `ReturnsRows`, `ChangesRows`, `Other` (FR-001). The lexer
    already reads the main verb in its one pass; it also notes a top-level `RETURNING` (depth 0, outside the common
    table expressions) after a verb that changes rows.
  - `QueryResultKind` grows from `List`/`Single`/`Count` to an answer: shape (`None`, `Count`, `List`, `One`,
    `OneOrNull`) and element (`Record`, `Value`, `Plain`). `ReadQueryAnswer` accepts the non-generic `SqlQuery`
    (FR-002), classifies the element in the order SQL record → single value (the `MapValue` the parameters use, FR-008)
    → plain row type (FR-009), and reports `ELSQL070` for the rest as today.
  - `ELSQL074` widens from "int over a statement that reads rows" to "the answer does not fit the statement's kind"
    (FR-003 to FR-006); its message names the kind and the answers it allows.
  - A plain row type is read into an equatable model in the transform: the constructor chosen (FR-010), each member's
    name, column-matching names (the member's name and its snake_case, compared ignoring case, FR-011) and its
    `ColumnModel` from `MapValue` with the query assembly's `TypeRules` (converters, enum storage). Problems are
    `ELSQL076` (FR-013). No `ISymbol` crosses the pipeline (ADR-0006).
- Emitted code, per declared query: the reader of a single value or a plain row type is a private static local
  function of the generated method (or a nested `file`-scoped helper when the variant body needs it), reading by
  ordinal with the typed getter a record's mapper uses for that `ColumnModel` (`ReadExpression`), so SQLite's `long`
  and text dates read as a record's do (FR-020). Ordinals resolve by name once per result set, as the record mappers
  do; a missing column or an extra column throws `InvalidOperationException` before the first row is answered
  (FR-016). A record answered as `T` reuses `ReadSingleOrDefaultAsync` with a no-row throw. The inline read is the
  expression the assembly's `SqlValues` class registers for the type (spec 0048), so a declared single value and
  `QueryValueAsync<T>` cannot read one column differently (FR-008); their messages for no row, a second row, other
  than one column and NULL are the same.
- `src/Elarion.Sql/SqlDeclaredQueries.cs`: `ExecuteAsync` without a result (FR-002), `ReadOneAsync<T>` for a `T`
  record answer, and delegate-free helpers the generated reader calls for the row-count rules (FR-017): read the
  first row, throw on none or on a second. Single values and plain rows are read by generated code, not through
  `ISqlRecord<T>`, so a foreign type needs nothing.
- `SqlRecordMapperGenerator.Statements.cs`: a declared query's site carries its answer's columns (record, single value
  or plain members), and the description check runs `ELSQL038`–`ELSQL040` over them; new `ELSQL075` (single value,
  column count) and `ELSQL077` (column without member) (FR-014, FR-015). The kind cross-check of FR-007 compares the
  lexer's kind with whether the description has result columns.
- `AnalyzerReleases.Unshipped.md`: `ELSQL075`–`ELSQL077`, and `ELSQL074`'s widened note.
- Query variants (spec 0044): folding replaces predicates only, so every variant shares the kind and the result
  columns; the variant body takes the same reader (FR-019).

## Tests

- `tests/Elarion.Tests/Generators/SqlDeclaredQueryGeneratorTests.cs`: one theory per answer shape and element; the
  kind matrix of FR-003 to FR-006 with `RETURNING`, `WITH`, `CALL`; `ELSQL075`–`ELSQL077` and the reused `ELSQL038`–
  `ELSQL040` against hand-written descriptions; a plain row type from a referenced assembly (a second compilation);
  the cache test after an irrelevant edit.
- `tests/Elarion.Tests/Sql/` (SQLite in memory, and PostgreSQL through Testcontainers, `Category=Integration`): each
  acceptance scenario of the spec, by name, on both providers; the run-time throws of FR-016 to FR-018.
- `tests/Elarion.Benchmarks`: a single value through a declared query beside `QueryValueAsync<T>` in
  `PostgreSqlSqlValueBenchmarks` and `SqliteSqlValueBenchmarks` (SC-002), both async models
  (`ELARION_BENCH_RUNTIME_ASYNC=compare`).

## Documentation

- `docs/capabilities/sql-mapping.mdx`, Declared queries: the answers table, single values, plain row types, the
  statement kinds; `docs/reference/diagnostics.mdx`: `ELSQL074` widened, `ELSQL075`–`ELSQL077`;
  `docs/reference/attributes.mdx`: `[SqlQuery]`.
- `CHANGELOG.md`: Added (answers), Changed and breaking (`int` over `RETURNING`, FR-021).
- `GLOSSARY.md`: single value, plain row type (added with the spec).
- ADR-0196 is marked superseded by ADR-0197 when this ships.
