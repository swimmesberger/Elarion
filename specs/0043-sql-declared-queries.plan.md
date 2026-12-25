---
type: Plan
title: "Plan 0043: declared queries on the SQL tier"
description: "How spec 0043 is built: the attribute in Elarion.Sql, a generator partial triggered by ForAttributeWithMetadataName that validates the method, lexes the SQL once at build time into its named and positional texts, and emits a body over the tier's execution helpers and the row record's mapper; registration with the described statements, the build checks, and the tests and benchmark rows that prove it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-11T16:00:00Z }
status: stable
---
# Plan 0043: declared queries on the SQL tier

How [spec 0043](0043-sql-declared-queries.md) is built. The decision and its rejected alternatives are in
[ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md).

## State

**2026-12-25: the method answers a value.** What a declared query's method answers is a `SqlQuery<T>` that the caller runs
([ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), point 8). The generator
writes no body that opens a connection any more: it writes the query's `SqlQueryDefinition<T>` as data, in a nested class
per query so that a query never called is trimmed, and a method that pairs it with the converted values. The choice of the
variant, the binding, the notice to listeners and the run are `SqlQueryDefinition` and `SqlQueryExtensions.RunAsync` in
`Elarion.Sql`. Read "Emitted body" and `SqlDeclaredQueries.Notify` below as the first form. The struct is measured in
[plan 0103](0103-several-statements-in-one-round-trip.plan.md#measured).

Implemented (2026-12-11). Decisions taken in the implementation, revisable:

- The build-time lexer lives in the generator alone (`LexDeclaredQuery`); the run-time rewrite
  (`SqlPositionalParameters`) keeps its own, and the generator tests run the edge cases (strings, `E'…'`, quoted
  names, dollar quotes, nested comments) through it. A linked source would have tied the generator's netstandard2.0
  build to the runtime's, for a lexer of fifty lines.
- The registered and checked text is the catalog text: the SQL with its placeholders written `@p0`, `@p1` by first
  appearance, the form of every fixed-text statement. The describer derives a statement's parameters through Npgsql,
  which takes `@pN` but refuses `$n` for a command with nothing bound (found when `db snapshot` ran over the samples,
  so the first form, the positional text, was replaced), and an interpolated statement of the same SQL shares the
  description.
- The command takes its final form when it is created; listeners are notified after binding (`SqlDeclaredQueries.Notify`),
  so they see the named text with named parameters, as the listener contract says. Without a listener the call is one
  check.
- A parameter is mapped by the same `MapValue` as a record's column, so it binds as a binder does; a text enum binds
  through `SqlValueConversions.ToProvider<T>`, since the generated `ToText` of an enum exists only for the enums a
  record maps.
- Rows are read by name (the mapper's `Read`); reading by position stays open.
- `?` is not reported by ELSQL071 (FR-016 amended): it is PostgreSQL's `jsonb` operator.

## Modules that change

- `src/Elarion.Sql/SqlQueryAttribute.cs` (new): `[AttributeUsage(AttributeTargets.Method)]`, one constructor
  argument `Sql`, `[StringSyntax("Sql")]` on it so editors that know the hint highlight the text.
- `src/Elarion.Sql.Generators/SqlRecordMapperGenerator.Queries.cs` (new partial of the SQL generator, so it shares the
  snapshot, the record models and the described-statement registration):
  - a `ForAttributeWithMetadataName("Elarion.Sql.SqlQueryAttribute")` pipeline, as ADR-0006 requires; the model is an
    equatable record of the method's containing types, accessibility, parameters (name, type, bind kind), return
    shape and the SQL, with the diagnostics as data;
  - the SQL lexed once at build time with the rules of `SqlPositionalParameters` (strings, `E'…'`, quoted names,
    dollar quotes, nested comments), moved to a shared source file both projects compile, so the run-time and
    build-time lexers are one: the placeholders in order, the named text (`@name` kept) and the positional text
    (`$n`, numbered by first appearance), and the checks of FR-014 and FR-016;
  - the record a method answers resolved to its mapper, from the compilation or from a referenced assembly's
    generated `ISqlRecord<T>` (as the fixed-text statements resolve `Select` today).
- Emitted body, per method: the two texts as constants; a body that opens the connection as the session's query
  methods do (`SqlKeyStatements.OpenAsync`), creates the command with the session's transaction
  (`SqlKeyStatements.CreateCommand`), and binds:
  - on an Npgsql command (`SqlPositionalParameters.IsNpgsql`): the positional text, unnamed parameters in placeholder
    order, values through the converter the generator already calls for record columns, a null typed as in the binders
    (`NullDbType`);
  - otherwise: the named text and `@name` parameter names (the SQLite form of ADR-0193).
  Listeners are notified after binding, with the named text and named parameters (FR-012). Rows are read
  with `T.SqlMapper.Read` by name for a list; reading by position is left to the descriptions (see Open points).
- `SqlRecordMapperGenerator.Statements.cs`: a declared query joins the project's fixed-text statements, registered in
  `SqlDescribedStatements` by the module initializer and checked against the snapshot (FR-017). The text registered
  is the catalog text (`@pN`), which `db snapshot` describes like any other.
- `SqlRecordMapperGenerator.Tenancy.cs`: the ELSQL068 check runs over a declared query's text and reads
  `[SuppressMessage]` on the method (FR-018).
- `AnalyzerReleases.Unshipped.md`: `ELSQL069`, `ELSQL070`, `ELSQL071`.
- `docs/capabilities/sql-mapping.mdx`: a section "Declared queries" after "Safe SQL interpolation", with the handler
  example and the placement guidance (FR-020); the diagnostics in `docs/reference/diagnostics.mdx`; the attribute in
  `docs/reference/attributes.mdx`; `GLOSSARY.md` gains **Declared query**.

## Tests

- Generator (`tests/Elarion.Tests/Generators/SqlDeclaredQueryGeneratorTests.cs`): the emitted texts and binder order;
  each diagnostic of FR-014 to FR-016 with its location; the cached-output tests of ADR-0006 (an edit elsewhere leaves
  the step cached).
- Runtime on SQLite (`tests/Elarion.Tests/Sql/SqlDeclaredQueryTests.cs`): one test per acceptance scenario of the
  first story, named after it.
- PostgreSQL integration (`PostgreSqlDeclaredQueryTests`, Docker-gated): the same scenarios, the command text sent
  (positional, unnamed parameters), a typed null running prepared, and `db snapshot` describing a declared query.
- AOT: a declared query in the AOT smoke project (FR-019).

## Benchmarks

`PostgreSqlSqlKeyStatementBenchmarks` gains, in its Find and PartialUpdate categories, the declared query and a
hand-written provider command bound by position (SC-001), beside the interpolated statement and the key statement.
Measured on PostgreSQL 17 (2026-12-11, Apple M-series, `--filter "*SqlKeyStatement*"`), allocated per call:

| Category | Interpolated | Key statement | Declared query | Provider command |
| --- | --- | --- | --- | --- |
| Find | 2.86 KB | 1.50 KB | 1.41 KB | 1.60 KB |
| PartialUpdate | 2.52 KB | 1.84 KB | 1.33 KB | 1.66 KB |

Times are within noise of one another (a round trip dominates). The declared query allocates less than the provider
command, which builds generic `NpgsqlParameter<T>` instances where the generated body takes the provider's own. The
end-to-end web benchmark's idiomatic application moves its fixed-text reads to declared queries in a later change.

## Open points

- Reading by position: a declared query's SELECT list is the developer's, so its columns are in the record's order only
  when the developer writes them so. With a current description the generator knows the result columns and can emit an
  ordinal map at build time; without one it reads by name. Decide in the implementation, measure both.
- The lexer: kept in the generator (see State). Fold the two into one if the run-time rewrite grows a rule.
