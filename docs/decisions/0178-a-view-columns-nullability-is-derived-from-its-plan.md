---
type: Architecture Decision Record
title: "ADR-0178: A view column's nullability is derived from its plan"
description: "db snapshot on PostgreSQL plans SELECT * FROM each view with EXPLAIN (VERBOSE, FORMAT JSON) and calls a view column non-null only when the plan proves it (a NOT NULL column read as it is off the nullable side of every outer join, a literal, count(…), COALESCE with such an argument, a cast of one), nullable when it proves that, and not known otherwise; the snapshot's format becomes 2 and leaves 'nullable' out of a view column that is not known; a described statement's column over a view is decided by the statement's own plan; ELSQL024 and ELSQL040 hold for reads of a read surface; a record from the schema over a view gets non-null properties."
status: stable
---
# ADR-0178: A view column's nullability is derived from its plan

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Amends: [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (its last consequence),
  [ADR-0176](0176-a-row-record-is-written-from-its-statement-s-description.md) (the nullability of a described
  statement's column over a view)
- Related: [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (read surfaces, whose gap this closes),
  [ADR-0176](0176-a-row-record-is-written-from-its-statement-s-description.md) (the outer side of an outer join, the
  same plan walk; row records from a statement), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) and
  [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) (the snapshot and the described
  statements), [ADR-0177](0177-postgresql-16-is-the-minimum.md), [spec 0039](../../specs/0039-module-read-surfaces.md)

## Context

PostgreSQL keeps no `NOT NULL` for a view's columns (`attnotnull` is false for each), so the schema snapshot called
every view column nullable, a record from the schema over a view got only nullable properties, the drift check skipped
a view's nullability (`ELSQL024`), and a described statement's result column read from a view had no nullability, so
`ELSQL040` never fired. A read surface (ADR-0171) is normally a view, which left the reads between modules, the ones
the build checks hardest, without the check that catches a `NULL` read into a non-null property.

A view's definition says what each column is. ADR-0176 already reads the planner's answer for a described statement:
`EXPLAIN (VERBOSE, FORMAT JSON)` names each join's type, its inputs' relationship, each scan's relation and alias, and
the root's output, `alias.column` for a column read as it is.

## Decision

1. **`db snapshot` plans each view.** On the migrated throwaway database it plans `SELECT * FROM` the view, in which
   the planner has expanded the view and every view it reads, and a materialized view, which the planner scans as a
   table, as `SELECT * FROM (` its definition `)`. Each root output position is the view column at that position.
2. **Non-null only where the plan proves it.** A column is non-null when the root output reads `alias.column` of a
   relation scan that is on the nullable side of no outer join (the rule of ADR-0176) and the relation declares the
   column `NOT NULL` (a NOT NULL domain counted), or a materialized view's derivation calls it non-null; or when the
   root computes a literal other than `NULL`, `count(…)`, `row_number()`, `rank()`, `dense_rank()`, `percent_rank()`
   or `cume_dist()` (an aggregate or window node at the root, with or without `FILTER` and `OVER`), `COALESCE` with an
   argument that is non-null, or a cast of a non-null column or literal.
3. **Nullable where the plan proves that,** with the same forms: a nullable column read as it is, any column of an
   outer join's nullable side, `NULL`, a cast of such a column, `COALESCE` of one argument that is.
4. **Not known otherwise.** An expression computed below the root (the plan writes it in parentheses: an aggregate
   under a sort, a literal on an outer join's nullable side), an alias that is no relation scan (a subquery the
   planner keeps, a CTE, a function or `VALUES` scan), an alias of two scans, a scan that is a member of an append (a
   `UNION`, inheritance, partitions, a custom scan such as TimescaleDB's, where the output names the first member's
   column for every member's), every column under `GROUPING SETS`, every other expression, and a view the planner
   refuses. A column that is not known is nullable to every reader and reported by no check. *Amended by
   [ADR-0183](0183-a-view-columns-nullability-follows-subqueries-and-unions.md):* an expression computed below the
   root, an append's members and a subquery the view's rules name are followed; a custom scan, `GROUPING SETS`, a CTE,
   a function or `VALUES` scan, and a subquery of a described statement stay unknown.
5. **The snapshot records it in the column's `nullable`,** with no new member: `false` and `true` for a view column
   the plan proves, and no `nullable` at all for one it does not. The format becomes **2**, so that a reader tells a
   view column a format 1 file called nullable without knowing (every one) from one format 2 proves nullable; both
   readers (`SchemaSnapshot.Parse` and the generator) read formats 1 and 2, and a view column of a format 1 file is
   not known. `SchemaColumn.Nullable` stays the safe answer (`true` when not known), and
   `SchemaColumn.NullabilityUnknown` marks the columns a check must skip. A SQLite view's columns are not known.
6. **A described statement's column over a view is decided by the statement's own plan,** which expands the view too:
   the view's own derivation would miss an outer join of the statement whose nullable side computes the column (a
   literal of the view, say). Where the statement's plan proves nothing (the planner kept the view as a subquery), a
   column the view proves nullable stays nullable, and another is not known.
7. **The checks.** `ELSQL040` fires for a non-null property over a result column that reads a view column that can be
   NULL. `ELSQL024` fires for a record over a view when a non-null property maps a view column proven nullable; its
   other half, a nullable property over a `NOT NULL` column, is not checked for a view, which is read and not written,
   and whose derivation may improve. A record from the schema over a view gets a non-null property for a column the
   view proves non-null, `required` like a table's, and so does a row record from a statement (ADR-0176) for a result
   column whose nullability the statement's plan proves.

A described statement is planned as ADR-0176 plans it, with `GENERIC_PLAN` through the session's
`pg_temp.elarion_plan`; a view is planned without parameters, so it needs neither.

## Rejected alternatives

- **The describe of `pg_get_viewdef`** (the protocol-level describe ADR-0159 runs), as ADR-0171 proposed: it names the
  table column a result column reads through views and subqueries, but not whether an outer join inside a subquery
  nulls it; combined with the plan it would call a column non-null that a subquery's outer join nulls. The plan alone
  answers less often and never wrongly.
- **A separate tri-state member** (`nullability: "unknown"`) beside `nullable`: every reader would combine two fields
  (the objection of ADR-0176), and a format 1 file still could not be told from a new one without the format.
- **Keeping format 1 and reading `nullable: false` only:** a format 1 file says `true` for every view column, so
  `ELSQL024` could never fire for a view column proven nullable, which is the case a read surface needs.
- **Calling every expression nullable for the checks:** turns `ELSQL024` and `ELSQL040` into noise on sums, upper-cased
  names and every column the planner keeps in a subquery; the checks report what is proven, as for a table.
- **Following a kept subquery into its definition** (`booked_hours.person` of a grouped view read by another view): the
  plan does not name the subquery's columns, and matching them by name fails on an alias. Not known instead.
  *Reversed by [ADR-0183](0183-a-view-columns-nullability-follows-subqueries-and-unions.md),* which reads the
  subquery's column names from the view's rewrite rule.

## Consequences

- A record or a statement that reads a read surface's column that can be NULL into a non-null property fails the
  reader's build (`ELSQL024`, `ELSQL040`) once the snapshot is written again; a record from the schema over a view has
  non-null properties where the view guarantees a value.
- Every checked-in snapshot is written again (format 2). An older Elarion refuses a format 2 file (`ELSQL028`, and
  `SchemaSnapshot.Parse` throws); this one reads both.
- `db snapshot` sends one more round trip per view.
- A column of a grouped view read by another view, a union's columns and a `GROUPING SETS` grouping column are not
  known: a record from the schema gets nullable properties for them, and no check reports them.
