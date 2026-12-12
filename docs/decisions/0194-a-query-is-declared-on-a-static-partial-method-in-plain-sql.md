---
type: Architecture Decision Record
title: "ADR-0194: A query is declared on a static partial method in plain SQL"
description: "Besides the interpolated statement, a hand-written query can be declared: plain SQL with @name placeholders in [SqlQuery] on a static partial method, kept in the handler that runs it, whose body the generator writes with the text fixed at build time in its provider's forms, parameters bound by type and rows read into an existing SQL record; it is described and checked like a fixed-text statement. Call-site interception, interpolation holes in the attribute, repository interfaces with derived queries, and .sql files are rejected."
status: draft
---
# ADR-0194: A query is declared on a static partial method in plain SQL

- Status: Proposed
- Date: 2026-12-11
- Related: [ADR-0193](0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md) (the provider forms a
  declared query is generated in), [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)
  (the descriptions it is checked against), [ADR-0058](0058-aot-sql-row-mapping.md) (no query DSL, SQL stays
  hand-written), [ADR-0006](0006-incremental-source-generator-conventions.md) (the generator conventions),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (`ELSQL068`), [spec 0043](../../specs/0043-sql-declared-queries.md)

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
   body. The first parameter is the SQL session, the last may be a `CancellationToken`, the others are the query's
   values. The method answers a list of a SQL record, one record or `null`, or the number of rows changed.
2. **Plain SQL with `@name` placeholders.** The attribute holds the SQL as the database takes it, a placeholder naming
   a parameter by its exact spelling. It reads, highlights and runs in a SQL console as written, and the text the
   database receives is that text with the placeholders numbered. No interpolation holes and no generated fragments:
   the SELECT list is written out, and the descriptions of ADR-0159 check it against the record.
3. **Placed where it is used.** A declared query lives in the handler that runs it, or in its module when several
   handlers share it. There is no interface to implement and no query derived from a name.
4. **Fixed at build time, in the provider's form.** The generator lexes the SQL once (the rules of the run-time rewrite
   of ADR-0193) and emits the named and the positional text as constants and a binder in placeholder order with typed
   values and typed nulls; at run time the command picks the form of its provider. Nothing is parsed, composed or
   boxed per call beyond what the provider's API requires.
5. **Checked like a fixed-text statement.** A declared query is registered for `db snapshot`, described on PostgreSQL,
   and checked by `ELSQL037`–`ELSQL041` against the record it answers, and by `ELSQL068` for a tenant-scoped table. A
   method the generator cannot honor is a build error (`ELSQL069`–`ELSQL071`), never a run-time fallback.

The first step covers one value per parameter and existing records as row types (spec 0043). Lists of values,
optional filters, sorting, paging and row types written from the description extend the same declaration later; until
then they stay on interpolated statements, which remain the tier's way to compose a statement at run time.

## Consequences

- A fixed query costs what a hand-written provider command costs, and a reviewer reads the exact SQL at the
  declaration. A benchmark row can show the two side by side.
- There are two ways to write a fixed query. The interpolated statement keeps what the declaration lacks: any C#
  expression as a value, fragments and composition. The documentation says when to use which.
- A handler that declares a query is `partial`, as a type around it must be for the generator to add a member.
- The SQL is a string to the C# compiler: a renamed parameter is caught by `ELSQL069`, not by the IDE's rename.
- The run-time rewrite of ADR-0193 and the build-time lexer share one set of rules, so a declared query and a composed
  command are numbered alike.

## Rejected alternatives

- **Intercepting the tier's query calls.** It gives the same generated code without a declaration, but a call the
  interceptor cannot see runs the slow path silently, a reviewer cannot tell from a diff which calls were
  specialised, and every consuming project must opt into the interceptor namespaces. It also needs source locations in
  the generator's model, which an edit anywhere in the file invalidates.
- **Interpolation holes in the attribute (`{customerId}`, `{Order.Select}`).** It keeps the interpolated syntax, so a
  statement moves between the two by copying, but the text is then neither C# the compiler checks nor SQL an editor or
  console accepts, and the generated fragments hide the column list the reviewer should read.
- **Repository interfaces and queries derived from method names (Spring Data, Micronaut Data).** An interface per
  table is the repository layer Elarion avoids, and a derived query hides its SQL.
- **`.sql` files with named statements (sqlc, SqlDelight).** Best for SQL tooling, but the query leaves the handler
  that runs it, and the generator gains a second input kind to keep incremental.
- **A `const string` field named by the attribute.** One more hop for the reader, nothing gained.
