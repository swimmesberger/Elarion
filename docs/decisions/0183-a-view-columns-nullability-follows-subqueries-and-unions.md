---
type: Architecture Decision Record
title: "ADR-0183: A view column's nullability follows subqueries and unions"
description: "The plan walk of ADR-0178 follows each output down to the node that computes it: a kept subquery by the column names its rewrite rule gives it (pg_rewrite's eref), an Append or Merge Append member by member (non-null when every member is, nullable when one is), an expression an input computes through the input; a SetOp never claims nullable, and GROUPING SETS, a custom scan, a CTE, a function and a subquery whose names are not certain stay unknown."
status: stable
---
# ADR-0183: A view column's nullability follows subqueries and unions

- Status: Accepted (implemented 2026-12-09)
- Date: 2026-12-09
- Amends: [ADR-0178](0178-a-view-columns-nullability-is-derived-from-its-plan.md) (decision 4 and the rejected
  alternative "following a kept subquery")
- Related: [ADR-0176](0176-a-row-record-is-written-from-its-statement-s-description.md) (the outer join rule),
  [ADR-0177](0177-postgresql-16-is-the-minimum.md), [spec 0039](../../specs/0039-module-read-surfaces.md)

## Context

ADR-0178 calls a view column non-null only when the root of the view's plan reads a `NOT NULL` column as it is or
computes one of a few forms. Everything below the root was unknown: a column of a `UNION` or `UNION ALL`, of a grouped
subquery in `FROM`, of a grouped view another view joins, and a literal an outer join's nullable side passes up. These
are the shapes read surfaces have (a report view over a grouped view, a union of two event tables), so a record over
them got nullable properties and the drift check said nothing.

`EXPLAIN (VERBOSE, FORMAT JSON)` on PostgreSQL 16 and later answers more than the root reads (measured on 17):

- A node passes an input's column up as `alias.column`, and an expression an input computed as that expression in
  parentheses (`(count(*))`, `('open'::text)`).
- An `Append` or `Merge Append` (a `UNION ALL`, a `UNION` under its `Unique` or `Aggregate`, partitions) writes no
  output; its parent names the first member's columns for every member's, and the members' outputs are positional.
- A `Subquery Scan` writes its columns in its parent's order (`s.total, s.n`), its subquery outputs them in its own
  (`invoices.customer_id, sum(…), count(*)`), and the plan never names the subquery's columns, so a column cannot be
  matched to its subquery output by position or by name.
- The view's rewrite rule (`pg_rewrite.ev_action`) names every range table entry's columns:
  `:eref {ALIAS :aliasname s :colnames ("customer_id" "total" "n")}`, and the plan's subquery scan carries the same
  alias, made unique with a suffix (`s_1`) when two entries share it.

## Decision

1. **Each output is followed down to where it is computed.** A column reference or a parenthesized expression is
   looked up in the inputs' outputs and has the input's nullability, or can be NULL when the input is an outer join's
   nullable side (ADR-0176). A scan of a relation answers as before: a table as declared, a materialized view by its
   own derivation. The forms ADR-0178 knows (literals, `count`, ranks, `COALESCE`, casts) are evaluated at the node
   that computes them.
2. **An append combines its members.** A column at a position is non-null when it is non-null in every member,
   nullable when it can be NULL in one, and not known otherwise. Under a `SetOp` (`INTERSECT`, `EXCEPT`), whose rows
   come from one side, only non-null is kept.
3. **A kept subquery is followed by its column names.** `db snapshot` reads the rewrite rule of the view and of every
   view it reads (through `pg_depend`), and of a materialized view's own definition, and collects each alias's column
   names; the outermost subquery scan is the view itself (`elarion_view` for a materialized view). A subquery scan's
   column is its subquery's output at the position its name has. An alias the rules do not name, or name with two
   different column lists (`*SELECT* 1` of two unions, say), is not known; a suffixed alias is looked up by its own
   name and by the name it was made from, and must agree with both.
4. **Unknown stays unknown** where the plan does not tell: `GROUPING SETS` (it nulls its grouping columns), a custom
   scan (TimescaleDB's), a CTE, a function or `VALUES` scan, an `InitPlan` or `SubPlan` value, and any other
   expression.
5. **A described statement's plan is followed the same way,** but with no subquery names: the statement has no rule
   to read them from, so a subquery the planner keeps in it stays unknown, as ADR-0178 decided.

## Rejected alternatives

- **Matching a subquery scan's columns by position:** wrong, the subquery scan reorders them to its parent's order.
- **Matching by name against the subquery's output text:** the output is `invoices.customer_id` or `sum(…)`, not the
  column's name, and an alias renames it.
- **Parsing the view's definition (`pg_get_viewdef`) for the subquery's select list:** a second SQL parser in the
  provider, where the rule already holds the names the planner used.
- **Naming the subqueries of a described statement too,** from the protocol describe or a parse of the text: neither
  names a nested subquery's columns; the statement's columns a view decides keep their fallback (ADR-0178, 6).

## Consequences

- More view columns are known: a `UNION` or `UNION ALL` column that is non-null in every member, a grouping column
  or count of a grouped subquery or view another view joins, and a literal on an outer join's nullable side (now
  nullable). `ELSQL024` and `ELSQL040` fire for them, and a record from the schema gets non-null properties.
- Some columns ADR-0178 left unknown are now proven nullable; a checked-in snapshot written again may make a record's
  non-null property over such a column fail the build, which is the point.
- `db snapshot` reads one more catalog query per view. A rule's text format is PostgreSQL's internal node format; a
  rule it cannot read leaves the view's subqueries unknown, never wrong.
- A statement's subquery, two unions sharing `*SELECT* 1` with different column names inside one view, and the forms
  of decision 4 stay unknown.
