---
type: Research note
title: "What a query method answers: rows changed, one value and projections in Micronaut Data, Room, sqlx, Spring Data and Dapper"
description: "How frameworks that run SQL written on a method decide between the number of rows a statement changed and a value it selects, what a single-value or single-row answer does with no row, NULL or several rows, and how a projection (DTO) is mapped from the result columns and checked; for the answers of declared queries on the SQL tier."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T16:00:00Z }
status: draft
stale_after: 2027-06-30
sources:
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/data-processor/src/main/java/io/micronaut/data/processor/visitors/finders/RawQueryMethodMatcher.java
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/data-model/src/main/java/io/micronaut/data/annotation/Query.java
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/data-runtime/src/main/java/io/micronaut/data/runtime/intercept/DefaultUpdateInterceptor.java
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/data-processor/src/main/java/io/micronaut/data/processor/visitors/finders/FindersUtils.java
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/src/main/docs/guide/shared/querying.adoc
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/src/main/docs/guide/shared/querying/explicitQueries.adoc
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/data-runtime/src/main/java/io/micronaut/data/runtime/intercept/AbstractQueryInterceptor.java
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/src/main/docs/guide/shared/dataUpdates/exceptions.adoc
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/data-runtime/src/main/java/io/micronaut/data/runtime/mapper/DTOMapper.java
  - https://github.com/micronaut-projects/micronaut-data/blob/5.3.x/src/main/docs/guide/dbc/dbcNativeQueries.adoc
  - https://github.com/androidx/androidx/blob/androidx-main/room3/room3-compiler/src/main/kotlin/androidx/room3/parser/SqlParser.kt
  - https://developer.android.com/reference/kotlin/androidx/room/Query
  - https://github.com/androidx/androidx/blob/androidx-main/room3/room3-compiler/src/main/kotlin/androidx/room3/processor/ProcessorErrors.kt
  - https://github.com/androidx/androidx/blob/androidx-main/room3/room3-compiler/src/main/kotlin/androidx/room3/solver/query/result/SingleItemQueryResultAdapter.kt
  - https://developer.android.com/training/data-storage/room/accessing-data
  - https://github.com/androidx/androidx/blob/androidx-main/room3/room3-compiler/src/main/kotlin/androidx/room3/solver/query/result/DataClassRowAdapter.kt
  - https://docs.rs/sqlx/latest/sqlx/macro.query.html
  - https://docs.rs/sqlx/latest/sqlx/postgres/struct.PgQueryResult.html
  - https://docs.rs/sqlx/latest/sqlx/macro.query_as.html
  - https://docs.rs/sqlx/latest/sqlx/macro.query_scalar.html
  - https://docs.spring.io/spring-data/relational/reference/jdbc/query-methods.html
  - https://docs.spring.io/spring-data/jpa/reference/jpa/query-methods.html
  - https://github.com/DapperLib/Dapper/blob/main/Dapper/SqlMapper.cs
  - https://github.com/DapperLib/DapperAOT/blob/main/docs/rules/DAP025.md
  - https://github.com/DapperLib/DapperAOT/blob/main/docs/rules/DAP026.md
  - https://github.com/DapperLib/DapperAOT/blob/main/docs/rules/DAP038.md
  - https://github.com/DapperLib/DapperAOT/blob/main/docs/rules/DAP023.md
---
# What a query method answers

The question: a declared query (`[SqlQuery("…")]` on a `static partial` method, ADR-0194) answers a list of a SQL
record, one record or `int`, the rows changed. A sample declared `Task<int>` over `SELECT sum(…)` and got -1. How do
frameworks that run SQL written on a method decide what a number means, what a single answer does with no row, NULL
or several rows, and how a projection is mapped? Read from documentation and source on 2026-12-12 (Micronaut Data
`5.3.x`, androidx `androidx-main`). Where the behaviour was read from source and is not documented, it says so.

## Summary

- **The two frameworks closest to declared queries decide by the SQL's verb, not by the return type.** Micronaut Data
  scans the text for its first top-level keyword; Room parses it with its SQLite grammar. A number over `UPDATE` or
  `DELETE` is the rows changed; a number over `SELECT` is the value selected. Neither has a separate rows-changed type.
- **Frameworks where the caller picks the method** (sqlx `execute` vs `fetch_*`, Dapper `Execute` vs
  `ExecuteScalar`, Spring Data's `@Modifying`) put the meaning in the call or an annotation. Dapper.AOT adds an
  analyzer that warns when the SQL and the call disagree (DAP025, DAP026).
- **A single answer with no row** throws for a non-nullable type and answers `null` for a nullable one (Micronaut,
  Room for Kotlin types, sqlx's `fetch_one`/`fetch_optional`, Dapper's `Single`/`SingleOrDefault`). Several rows:
  Micronaut and Room take the first (Micronaut can be configured to throw), Dapper's `Single` throws.
- **Projections map by column name**, with an alias or a naming strategy (Micronaut, Room, sqlx, Dapper). Room and sqlx
  check the mapping at compile time against the schema or a live database; Micronaut does not check raw SQL.

## Micronaut Data

- **Read or write from the text.** `RawQueryMethodMatcher.findOperationType` strips comments, lowercases, and takes the
  first top-level keyword, skipping strings and parentheses (a CTE body): `select` is a query; `delete`, `insert`,
  `update`, `replace into` are writes; a top-level `RETURNING` makes a write `*_RETURNING`. The method name counts in
  one case only, an `UPDATE` on a `delete…` method (soft deletes). An unknown statement (`CALL`) is a query unless
  `@Query(readOnly = false)`.
- **A number answers by the verb.** An `UPDATE` goes to `DefaultUpdateInterceptor`: the rows affected, converted to the
  declared number type; `boolean` answers count > 0. A `SELECT` goes to `FindOneInterceptor`: the first row's value.
- **Compile-time agreement** is checked for `INSERT` only (void or a number). An `UPDATE` declared with an entity
  answers `null` at run time (read from source).
- **One result:** `Optional` empty, `null` for a nullable type, otherwise `EmptyResultException`, primitives included.
  Several rows: the first, or `NonUniqueResultException` with `unique-result-on-find-one=true`.
- **DTOs:** `@Introspected`, not an entity; allowed for queries and `*_RETURNING` writes. `DTOMapper` reads each
  property by the entity's column name, else by the naming strategy or an alias. Raw SQL is not parsed, so a raw
  query's columns are not checked when the project compiles.

## Room

- **The statement is parsed** (`SqlParser.findQueryType`): SELECT, INSERT, UPDATE or DELETE, anything else a compile
  error. `UPDATE`/`DELETE` return `void` or `Int`, the rows affected; `INSERT` returns `void` or `Long`, the row id;
  any other return type on a write is a compile error ("UPDATE query functions must either return void / Unit or
  Int"). An `Int` over `SELECT` is the value selected.
- **One result:** the cursor steps once, extra rows are ignored; no row is an error for a Kotlin non-null type,
  otherwise `null` (`0`/`false` for a Java primitive, read from source).
- **Data classes:** columns map to properties by name, `@ColumnInfo(name)` overrides; checked at compile time against
  the schema; an unused column or property is a `QUERY_MISMATCH` warning; a non-null property without a default and
  without a column is an error, as is a class no column matches.

## sqlx, Spring Data, Dapper

- **sqlx:** `execute` gives `rows_affected()`; `fetch_one` errors without a row and ignores extra rows,
  `fetch_optional` gives `None`; `query_scalar!` expects one column; `query_as!` maps by name and allows no unused
  field on either side; nullability is inferred from a live database, overridable per column (`"col!"`, `"col?"`).
- **Spring Data:** `@Modifying` makes a query an update; it returns `void`, `int` or `boolean`. A simple type expects
  one row of one column; constructor properties need a column, setter properties do not.
- **Dapper:** `Execute` is rows affected, `ExecuteScalar` the first cell; `First`/`Single` throw without a row,
  `Single` with two; a basic type reads the first column, otherwise columns map to members by name, case-insensitive.
  **Dapper.AOT** parses T-SQL and warns on `Execute` over a query (DAP025), a query call over SQL without a result
  (DAP026), an `OrDefault` of a non-nullable struct (DAP038); `[RowCount]` on a member captures rows affected
  (DAP023).

## What this means for declared queries

The precedent closest to `[SqlQuery]` (SQL on a method, the answer from the return type) lets the verb decide what a
number means, and Elarion's build-time lexer already reads the verb (ADR-0196). The alternative, a rows-changed type,
has no precedent among these frameworks; it trades the familiar `int` for a meaning the signature carries. Both are
weighed in the spec that adds single-value and projection answers.

## Sources

The URLs in the frontmatter; each claim above names the file or page it rests on.
