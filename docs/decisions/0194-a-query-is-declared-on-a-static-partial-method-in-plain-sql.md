---
type: Architecture Decision Record
title: "ADR-0194: A query is declared on a static partial method in plain SQL"
description: "Besides the interpolated statement, a hand-written query can be declared: plain SQL with @name placeholders in [SqlQuery] on a static partial method, kept in the handler that runs it, whose body the generator writes with the text fixed at build time in its provider's forms, parameters bound by type and rows read into an existing SQL record. The method takes the values and answers a SqlQuery<T>, which the caller runs on a session or adds to a statement batch. It is described and checked like a fixed-text statement. An optional filter written (@p IS NULL OR …) is folded at build time into one query variant per combination of nulls. A collection binds as one array value (= ANY(@ids)), without a wrapper. A method that runs itself, call-site interception, interpolation holes in the attribute, repository interfaces with derived queries, .sql files, directives in comments, one text for every filter combination and an IN list expanded at run time are rejected."
status: draft
---
# ADR-0194: A query is declared on a static partial method in plain SQL

- Status: Proposed
- Date: 2026-12-11, amended 2026-12-12 (optional filters, point 6; table and column names), 2026-12-23 (array
  parameters, point 7) and 2026-12-25 (the query is a value, point 8)
- Related: [ADR-0193](0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md) (the provider forms a
  declared query is generated in), [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)
  (the descriptions it is checked against), [ADR-0058](0058-aot-sql-row-mapping.md) (no query DSL, SQL stays
  hand-written), [ADR-0006](0006-incremental-source-generator-conventions.md) (the generator conventions),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (`ELSQL068`),
  [ADR-0077](0077-sql-array-parameters.md) (array parameters of interpolated statements),
  [spec 0043](../../specs/0043-sql-declared-queries.md), [spec 0102](../../specs/0102-sql-declared-query-arrays.md)

## Context

A hand-written statement on the SQL tier is an interpolated string. Each run builds its segments, a `StringBuilder`,
its text and a boxed value per hole, and since ADR-0193 binds them positionally on PostgreSQL from the statement's own
numbering. When the statement's text is fixed, all of that is known when the project builds: the generator already
recognises such statements and rebuilds their text for `db snapshot` (ADR-0159). Spending it at run time is the
abstraction cost a hand-written ADO.NET command does not pay.

Frameworks in other ecosystems close that gap by declaring the query: sqlx's `query!` (Rust) checks the SQL against a
database or its recorded description at compile time and generates the row type; Room (Android) and Micronaut Data
(JVM) take SQL in an annotation on a method and generate its implementation at build time; sqlc (Go) generates typed
functions from annotated `.sql` files. The JVM frameworks put those methods on repository interfaces, Spring Data also
derives queries from method names. Elarion has no repository layer by design, and its SQL mapping page already rejects
call-site interception (Dapper.AOT): a call the interceptor cannot see compiles and runs the slow or failing path, so
"if it builds, it maps" cannot hold.

## Decision

A query can be declared as well as interpolated.

1. **The declaration.** `[SqlQuery("…")]` on a `static partial` method of a `partial` type; the generator writes the
   body. Its parameters are the query's values, and it answers a `SqlQuery<T>`, where `T` is a list of a SQL record, one
   record or `null`, or the number of rows changed. How the query runs is not part of it (point 8).
2. **Plain SQL with `@name` placeholders.** The attribute holds the SQL as the database takes it, a placeholder naming
   a parameter by its exact spelling. It reads, highlights and runs in a SQL console as written, and the text the
   database receives is that text with the placeholders numbered, or a query variant of it (point 6). No interpolation holes and no generated fragments:
   the SELECT list is written out, and the descriptions of ADR-0159 check it against the record.
3. **Placed where it is used.** A declared query lives in the handler that runs it, or in its module when several
   handlers share it. There is no interface to implement and no query derived from a name.
4. **Fixed at build time, in the provider's form.** The generator lexes the SQL once (the rules of the run-time rewrite
   of ADR-0193) and emits the named and the positional text as constants, the order of the placeholders and what types
   a null; at run time the command picks the form of its provider. Nothing is parsed, composed or
   boxed per call beyond what the provider's API requires.
5. **Checked like a fixed-text statement.** A declared query is registered for `db snapshot`, described on PostgreSQL,
   and checked by `ELSQL037`–`ELSQL041` against the record it answers, and by `ELSQL068` for a tenant-scoped table. A
   method the generator cannot honor is a build error (`ELSQL069`–`ELSQL071`), never a run-time fallback.
6. **Optional filters fold into query variants.** A parenthesised group `(@p IS NULL OR condition)`, `p` a nullable
   parameter, is an optional filter. For every combination of its parameters being null or not (at most five
   parameters, 32 variants), the generator writes a query variant with each filter replaced by `(TRUE)` or by its
   condition, and the one that matches the bound values runs. `@p IS NULL` is never unknown, so the variant
   means exactly what the declared SQL means; each variant is a fixed text, described, checked and planned on its own.
   One text for every combination is planned badly: SQLite scans the table on every call, and PostgreSQL keeps a
   full-scan generic plan once unfiltered calls made it look as cheap (spec 0044). Past five parameters the query
   runs as one text with a warning (`ELSQL072`), and `FoldOptionalFilters = false` opts a query out.
7. **A collection binds as one array value.** A parameter of type `T[]`, `List<T>`, `IReadOnlyList<T>` or
   `IReadOnlyCollection<T>` is one PostgreSQL array, its elements bound as a column of their type, for `= ANY(@ids)`,
   `<> ALL(@ids)`, the array operators and `unnest(@ids)`. It takes no wrapper: ADR-0077 wraps the collection of an
   interpolated statement because a collection hole already means an `IN` list there, and a text fixed at build time has
   no such list, so a collection has one meaning. An empty collection is an empty array, a null one is NULL and so an
   optional filter that is left out, and a null passed for a non-nullable one throws. `IN (@ids)` is the error
   `ELSQL078`, which names `= ANY(@ids)`. A provider without array parameters refuses the query by name before it is
   sent, whatever the values.
8. **The query is a value; the caller runs it.** Calling the method sends nothing. `db.RunAsync(OpenOrders(id), ct)` runs
   it on a session, `batch.Add(OpenOrders(id))` adds it to a statement batch (ADR-0263). The declaration says what is asked
   and what comes back, and neither where it runs nor with what it shares a round trip, so one declaration serves both.
   `SqlQuery<T>` is a struct that holds the query's definition, one object per declaration, and the values as ADO.NET takes
   them. ADO.NET boxes each value anyway, so the value moves an allocation and adds none; an array for the values from the
   fifth on is the exception, and the measured queries still allocate less than when their method ran them (plan 0103). The
   definition is data; the code that binds and runs it is the library's, not written again for every query.

The first step covers one value per parameter and existing records as row types (spec 0043); the second, optional
filters (spec 0044); a later one, array parameters (spec 0102). Sorting, paging and row types written from the
description extend the same declaration later; until then they stay on interpolated statements, which remain the tier's
way to compose a statement at run time.

## Consequences

- A fixed query costs what a hand-written provider command costs, and a reviewer reads the exact SQL at the
  declaration. A benchmark row can show the two side by side.
- There are two ways to write a fixed query. The interpolated statement keeps what the declaration lacks: any C#
  expression as a value, fragments and composition. The documentation says when to use which.
- A handler that declares a query is `partial`, as a type around it must be for the generator to add a member.
- The SQL is a string to the C# compiler: a renamed parameter is caught by `ELSQL069`, not by the IDE's rename.
- The run-time rewrite of ADR-0193 and the build-time lexer share one set of rules, so a declared query and a composed
  command are numbered alike.
- A declared query names its table and columns literally. The names are owned by the migration scripts: the SQL tier
  is database-first, a `[SqlRecord]` follows the scripts (by snake_case or `[SqlColumn]`), and no migration is
  generated from a record; the EF Core tier is the code-first option. The schema snapshot that `db snapshot` writes
  from the scripts connects the two. A rename is therefore a migration (`ALTER TABLE invoices RENAME COLUMN sent_at TO
  issued_at`), then `db snapshot`, and the build lists every use of the old name: the record no longer matches its
  table (`ELSQL021`–`ELSQL026`), and PostgreSQL refuses each declared query and fixed-text statement that names it
  (`ELSQL037` with its SQLSTATE, `ELSQL038` when a mapped column is no longer read). The cost is that a rename edits
  every query naming the column, as SQL written by hand always has; the build finds each one, the IDE's rename does
  not reach into the string. Generating the column list instead (`{Invoice.Select}`) is the interpolation-holes
  alternative below. The check needs a snapshot that describes statements, which PostgreSQL gives: an application on
  SQLite alone has its records checked against its tables, but a misspelled column in a declared query fails only
  when the query runs, so a test that runs the query is its check.

## Rejected alternatives

- **A method that runs itself**, `Task<List<OrderRow>> OpenOrdersAsync(ISqlStatementSession db, …, CancellationToken ct)`,
  the first form of this decision. It reads like any async method and the compiler warns about a missing `await`, but the
  declaration then says how the query runs. A statement batch needed a second signature, and a query used both ways a
  second declaration. The warning about a query that goes nowhere is `ELSQL079` instead.
- **A second method per query, written by the generator**, that takes the batch. One declaration would serve both, but the
  method appears in no source, and every query would carry one that most never use.
- **Intercepting the tier's query calls.** It gives the same generated code without a declaration, but a call the
  interceptor cannot see runs the slow path silently, a reviewer cannot tell from a diff which calls were
  specialised, and every consuming project must opt into the interceptor namespaces. It also needs source locations in
  the generator's model, which an edit anywhere in the file invalidates.
- **Interpolation holes in the attribute (`{customerId}`, `{Order.Select}`).** It keeps the interpolated syntax, so a
  statement moves between the two by copying, but the text is then neither C# the compiler checks nor SQL an editor or
  console accepts, and the generated fragments hide the column list the reviewer should read. It would spare a rename
  the edit of each query, but the snapshot check already finds every query a rename breaks, so the indirection buys
  less than the readable column list costs. An interpolated statement keeps `{Invoice.Select}` for whoever prefers it.
- **Repository interfaces and queries derived from method names (Spring Data, Micronaut Data).** An interface per
  table is the repository layer Elarion avoids, and a derived query hides its SQL.
- **`.sql` files with named statements (sqlc, SqlDelight).** Best for SQL tooling, but the query leaves the handler
  that runs it, and the generator gains a second input kind to keep incremental.
- **A `const string` field named by the attribute.** One more hop for the reader, nothing gained.
- **One text for every filter combination (`IS NULL OR` as written).** Correct and checked, but planned for no call in
  particular (point 6). Forcing custom plans (`plan_cache_mode = force_custom_plan`) fixes PostgreSQL only, for the
  whole session, at the cost of planning every statement, and does nothing for SQLite.
- **Directives in comments (Doma's two-way SQL, `/*%if p*/ … /*%end*/`).** A second language inside the SQL, and the
  text with the comments ignored is not always valid SQL (a chosen `ORDER BY`). Folding the guard the developer would
  write anyway needs no new syntax.
- **Fragments named in the SQL and given in attributes (`{author}` plus `[SqlWhen(nameof(author), "…")]`, the shape of
  sqlx-conditional-queries).** The SQL is no longer SQL, the reader jumps between attributes, and it is the
  interpolation hole rejected above.
- **Predicates derived from nullable parameters named like columns.** It hides the SQL, like a derived query, and
  covers equality only.
- **An `IN` list that follows the collection (`IN (@ids)` expanded at run time).** The text would no longer be fixed:
  one statement per length to describe, prepare and plan, and an empty collection has no valid list. An interpolated
  statement keeps it.
- **Requiring `SqlArray` as the parameter's type.** One spelling for both forms, but the wrapper resolves an ambiguity a
  declared query does not have, hides the element type from the generator, which then cannot check or convert the
  elements when the project builds, and makes every caller wrap.
- **Accepting `IEnumerable<T>`.** It has no count, may run a query of its own or answer differently the second time, and
  says nothing about being read once per call. A caller writes `[.. values]`.
- **Emulating arrays on SQLite (`json_each` over a JSON text).** The SQL would have to change with the provider
  (`= ANY` is not SQLite's), against point 2, for a database that must not shape the feature (ADR-0226).
- **Reporting an array parameter when a SQLite application builds.** A declared query does not know the provider it will
  run on; a module may serve both. The refusal at run time does not depend on the values, so the first run finds it.
- **Typing a null array everywhere.** ADO.NET has no provider-neutral name for an array type, so only an assembly that
  declares Npgsql types it. Elsewhere a folded filter never sends the null, and a query run as one text casts it where
  PostgreSQL cannot infer the type (`@ids::uuid[] IS NULL`); reading Npgsql's types by reflection was not worth that
  case.
