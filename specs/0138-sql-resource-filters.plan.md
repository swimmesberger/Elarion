---
type: Plan
title: "Plan 0138: Resource filters on the SQL tier"
description: "Which packages carry the SQL resource filter, what the generator writes and what the runtime does, and where each requirement of spec 0138 is tested."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:30:00Z }
status: draft
---
# Plan 0138: Resource filters on the SQL tier

Relies on ADR-0095 (one resource rule), ADR-0145 (the grants table on the SQL session), ADR-0185 and ADR-0159 (column names
and tokens), ADR-0190 (rows per tenant). Creates ADR-0287.

## What changes

- `Elarion.Abstractions`: `ResourceFilterAttribute<TEntity>` loses its class constraint and gains `Allow` and `Require`;
  `IdProperty` has no default of its own any more.
- `Elarion.Sql`: `ISqlResourceFilter<TRecord>` (a static abstract `Rule`),
  `SqlResourceRule<TRecord>` (the declared rule as data, and the one place that composes the predicate),
  `SqlResourceColumn<TRecord>`, `SqlResourceRequest<TRecord>` (what an `Allow` or `Require` method gets), `SqlRows`
  (`None`, `All`), the internal `SqlFilterResourceAuthorizer`, and `AddElarionSqlResourceFilter<TRecord, TFilter>()`.
- `Elarion.EntityFrameworkCore.Generators`: skips a `[SqlRecord]`, and composes `Allow` and `Require` with `QueryAuthorizers`
  around the filter's own scope and grants, which become two nested authorizers.
- `Elarion.Sql.Generators`: a partial of `SqlRecordMapperGenerator` that resolves the declaration against the completed
  records, so a record from the schema works, and writes the rule as data plus the two forwarding methods.
- `Elarion.Authorization.PostgreSql`: `ResourceGrantSql.SharedWith`, the one statement of what a share is. The generated
  filter and the grants point check both use it.
- `Elarion.Generators`: the manifest's resource-filter entry says whether the filter is over a SQL record; the bootstrapper
  and the registrar of a non-public filter then register the point check instead of an `IQueryAuthorizer<T>`.

## Data

A list: the handler's statement with one spliced fragment. The point check: one `SELECT EXISTS` by key with that fragment.
No new table.

## Where it is tested

| Requirement | Test |
|---|---|
| FR-001, FR-002, FR-003, FR-004, FR-005, FR-007, FR-008, FR-012 | `SqlResourceRuleTests` (texts and parameters), `PostgreSqlResourceFilterTests` |
| FR-006, FR-010, FR-011 | `PostgreSqlResourceFilterTests` |
| FR-009 | `ModuleBootstrapperTransportTests`, `ElarionManifestGeneratorTests`, `SqlResourceRuleTests` |
| FR-013 | `SqlResourceFilterGeneratorTests` |
| FR-014 | the project references |
| FR-015 | `SqliteResourceFilterTests` |
| FR-016 | `ResourceFilterGeneratorTests` (compiled filters, run over rows, in both directions) |
