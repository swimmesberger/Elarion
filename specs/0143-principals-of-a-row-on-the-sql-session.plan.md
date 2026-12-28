---
type: Plan
title: "Plan 0143: The principals of a row on the SQL session"
description: "Where the predicate over a row and a principal is composed, what the generator adds to a filter, and where each requirement of spec 0143 is tested."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T12:30:00Z }
status: draft
---
# Plan 0143: The principals of a row on the SQL session

Relies on ADR-0095 (the inverse of a resource rule), ADR-0287 (the rule as data) and ADR-0288 (`ISqlPrincipalDirectory`).
Creates ADR-0292.

## What changes

- `Elarion.Sql`: `SqlResourceRule<TRecord>` composes `AllowsPrincipal` and `DeniesPrincipal` beside `Allows` and `Denies`, and
  refuses a rule with a tenant claim or further members, for a caller that is not the generated code.
- `Elarion.Authorization.PostgreSql`: `ResourceGrantSql.SharedWithPrincipal`, over the statement text `SharedWith` uses.
- `Elarion.Sql.Generators`: writes the two forwarding methods when the filter has neither `TenantProperty` nor `Allow` nor
  `Require`.

## Data

No new table. The roles and claims are the directory's `SELECT`s, read in an `EXISTS` for one candidate each.

## Where it is tested

| Requirement | Test |
|---|---|
| FR-001, FR-003, FR-005, FR-006, FR-007 | `SqlResourcePrincipalTests` (texts and refusals) |
| FR-002, FR-003, FR-008 | `PostgreSqlResourcePrincipalTests`, against the lists of the same principals |
| FR-004 | `SqlResourceFilterGeneratorTests` |
| FR-008 | `SqliteResourceFilterTests` |
