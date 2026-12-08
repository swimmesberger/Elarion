---
type: Architecture Decision Record
title: "ADR-0176: The outer side of an outer join is nullable in a described statement"
description: "db snapshot on PostgreSQL plans each described statement with EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON) and marks a result column nullable when the plan's output reads it as alias.column from a node under the nullable input of a left, right or full join, so ELSQL040 holds for joined reads; no SQL parser; generating row records from a described statement is the next step and not part of this decision."
status: stable
---
# ADR-0176: The outer side of an outer join is nullable in a described statement

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) (the described statements),
  [ADR-0177](0177-postgresql-16-is-the-minimum.md) (the minimum that gives `GENERIC_PLAN`),
  [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

`db snapshot` describes each fixed-text statement (ADR-0159): the protocol-level describe answers each result column's
type and, for a column read from a table as it is, the table and column, whose declared nullability the snapshot
records. It cannot tell that a `NOT NULL` column read through the inner side of a `LEFT JOIN` is NULL for every row
without a match, so `ELSQL040` (a non-nullable property reads a column that can be NULL) stays silent on the most
common joined read, and the read throws at run time instead. sqlc gets this right by parsing the SQL; this repository
adds no SQL parser to the build.

PostgreSQL 16's `EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)` plans a statement with its `$n` parameters unbound. Each
join node names its `Join Type` (`Inner`, `Left`, `Right`, `Full`, `Semi`, `Anti`), each input its
`Parent Relationship` (`Outer`, `Inner`), each scan its `Alias`, and every node its `Output`, qualified as
`alias.column` under `VERBOSE`.

## Decision

1. **`db snapshot` plans every described statement** on the throwaway database after describing it, with
   `EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)`. PostgreSQL 16 or later is required for it (ADR-0177).
2. **The nullable side is read from the plan.** Every node under the inner input of a `Left` join, the outer input of a
   `Right` join (the planner turns a left join into a right one when it hashes the other side) or either input of a
   `Full` join is on the nullable side; the aliases of those nodes are collected. A result column is nullable when the
   root's `Output` at its position is a plain `alias.column` whose alias is on the nullable side. `Semi` and `Anti` joins
   output only their outer input, which they never null.
3. **The snapshot records it as the column's nullability.** `SchemaStatementColumn.Nullable` becomes `true` for such a
   column even when its table declares it `NOT NULL`, so `ELSQL040` and every later reader of the description see the
   column as the statement returns it. The snapshot's format does not change.
4. **What the plan cannot tell stays as it was.** An expression over a column of the nullable side (`coalesce(c.name,
   '')`, `c.total + 1`) keeps the describe's answer, which is unknown; a statement the planner refuses keeps the
   describe's answer; output positions past the result's columns (a sort key the result does not select) are ignored.

Generating a row record's properties from a described statement (`[SqlRecord(FromStatement = …)]`, spec 0040 FR-014,
FR-015 and FR-017) builds on this description and is not part of this decision.

## Rejected alternatives

- **Parsing the SQL** (a PostgreSQL grammar in the generator, as sqlc does): a large dependency and a second grammar
  that drifts from the server's; the planner already resolved the joins.
- **`PREPARE` and `EXPLAIN EXECUTE` with NULL arguments** on older servers: NULL arguments change the plan (a filter on
  `= NULL` folds to false and can remove a join); the minimum is 16 instead (ADR-0177).
- **A separate `outerJoin` flag in the snapshot**: every reader would have to combine two fields to know whether a
  column can be NULL, and the declared nullability of the table's column is already in the table's description.
- **Marking every column of a statement with an outer join nullable**: turns `ELSQL040` into noise on the preserved side.

## Consequences

- A record that reads a `LEFT JOIN` with a non-nullable property for a column of the joined table gets `ELSQL040` at
  build time once the snapshot is written again.
- `db snapshot` sends one more round trip per described statement.
- A join the planner removes (a left join to a unique key whose columns the statement does not read) leaves nothing to
  mark, which is correct: no result column comes from it.
