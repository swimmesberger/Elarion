---
type: Architecture Decision Record
title: "ADR-0176: A row record is written from its statement's description"
description: "[SqlRecord(FromStatement = nameof(Member))] names a static member of the record that returns new SqlStatement($\"…\") of one fixed-text interpolated string; the generator registers its text for db snapshot and writes a property per result column from the description in the same pass as the mapper, declared properties replacing generated ones and checked; db snapshot on PostgreSQL plans each described statement with EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON) and marks a column of the nullable side of an outer join nullable, so the generated property is nullable and ELSQL040 holds for joined reads; ELSQL063 refuses, ELSQL064 waits; no SQL parser."
status: stable
---
# ADR-0176: A row record is written from its statement's description

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (records from the schema, whose merge of
  declared and generated properties this follows), [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)
  (the described statements), [ADR-0177](0177-postgresql-16-is-the-minimum.md) (the minimum that gives `GENERIC_PLAN`),
  [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

A projection of a joined query is a record written by hand. `db snapshot` describes each fixed-text statement
(ADR-0159), and the build checks the record a statement reads against the description, but the author still writes
every property, its type and its nullability, which the description already holds. sqlc writes such a row type from
the query; this repository keeps the SQL text as the truth (ADR-0058) and adds no SQL parser to the build.

Two things stood in the way. The protocol-level describe answers each result column's type and, for a column read
from a table as it is, the table and column, whose declared nullability the snapshot records. It cannot tell that a
`NOT NULL` column read through the inner side of a `LEFT JOIN` is NULL for every row without a match, so a property
written from it would be non-nullable and throw at run time, and `ELSQL040` (a non-nullable property reads a column
that can be NULL) stays silent on the most common joined read. And a source generator does not see the properties it
writes, so the record's mapper cannot be found from the record's symbol alone.

PostgreSQL 16's `EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)` plans a statement with its `$n` parameters unbound. Each
join node names its `Join Type` (`Inner`, `Left`, `Right`, `Full`, `Semi`, `Anti`), each input its
`Parent Relationship` (`Outer`, `Inner`), each scan its `Alias`, and every node its `Output`, qualified as
`alias.column` under `VERBOSE`.

## Decision

### The outer side of an outer join is nullable

1. **`db snapshot` plans every described statement** on the throwaway database after describing it, with
   `EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)`. PostgreSQL 16 or later is required for it (ADR-0177). The
   parameters stay unbound: the text, its `@pN` written as `$N+1` outside literals and comments, goes as a value to a
   function of the session that runs the `EXPLAIN`, because a bound value is planned as a constant and a command with
   `$n` and nothing to bind is refused at the protocol level.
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

### A row record from a statement

5. **`[SqlRecord(FromStatement = nameof(Query))]` names the statement.** The member is a static property, method or
   field of the record that returns `new SqlStatement($"…")` of one fixed-text interpolated string: literal text, values
   bound as parameters (a method's parameters among them), and another record's `Table`, `Select` or column tokens, as
   in a described call (ADR-0159). The generator registers its text with the other fixed-text statements, so
   `db snapshot` describes it. The application runs it as any statement: `QueryAsync<Row>(Row.Query(id))`.
6. **The description is the shape.** In the pass that writes the record's mapper, the generator takes the statement's
   description from the snapshot and writes one property per result column the record does not declare: named from the
   column (`owner_name` → `OwnerName`), of the type `FromSchema` maps the column type to, `required` and non-nullable
   only when the description says the column cannot be NULL. A column of the nullable side of an outer join (above) and
   an expression whose nullability the describe does not know are nullable. The mapper is written from the same
   columns, so the generator never needs to see its own properties: one path, the one records from the schema take
   (ADR-0150).
7. **A declared property wins.** A property the record declares keeps its name, type and attributes, the generator
   writes none for its column, and the declared one is checked against its result column (`ELSQL038` to `ELSQL040`).
8. **A row record maps no table and has no key.** It is read, not written; a table name, a key, or `FromSchema` with
   `FromStatement` is refused.
9. **`ELSQL063` refuses, `ELSQL064` waits.** `ELSQL063` is an error: the member is missing, not static, not of type
   `SqlStatement`, not one fixed-text interpolation, or uses the record's own generated members, or the `Select` or a
   column token of a record whose columns come from the snapshot; the snapshot is SQLite's, which describes no
   statement; a result column has a type it does not map or a name that collides. `ELSQL064` is a warning that stays
   one under `TreatWarningsAsErrors`, like `ELSQL030` and `ELSQL041`, because `db snapshot` needs the build: the
   snapshot is missing, stale, describes no statement yet, or not this one. The record then has the properties it
   declares, and no mapper if it declares none. A statement the database refuses is `ELSQL037`, as for a call.

## Rejected alternatives

- **Parsing the SQL** (a PostgreSQL grammar in the generator, as sqlc does): a large dependency and a second grammar
  that drifts from the server's; the planner already resolved the joins.
- **`PREPARE` and `EXPLAIN EXECUTE` with NULL arguments** on older servers: NULL arguments change the plan (a filter on
  `= NULL` folds to false and can remove a join); the minimum is 16 instead (ADR-0177).
- **A separate `outerJoin` flag in the snapshot**: every reader would have to combine two fields to know whether a
  column can be NULL, and the declared nullability of the table's column is already in the table's description.
- **Marking every column of a statement with an outer join nullable**: turns `ELSQL040` into noise on the preserved side.
- **A second generator pass, or a mapper that reads the record's generated properties from the symbol**: a generator
  cannot see its own output, and the description already says what the properties are.
- **The statement named by a string in the attribute** (`FromStatement = "SELECT …"`): the text would not bind values
  or another record's tokens, and the application would have to repeat it to run it.
- **A row record from a call's statement** (`QueryAsync<Row>($"…")` writing `Row`): one record could be read by several
  calls with different results, and the generated shape would depend on which call the build saw first.
- **Non-nullable when the describe does not know**: an expression such as `count(*)` is never NULL, but `max(x)` is on
  an empty group; nullable is the default that cannot fail at run time, and a declared property narrows it.

## Consequences

- A record that reads a `LEFT JOIN` with a non-nullable property for a column of the joined table gets `ELSQL040` at
  build time once the snapshot is written again.
- `db snapshot` sends one more round trip per described statement.
- A join the planner removes (a left join to a unique key whose columns the statement does not read) leaves nothing to
  mark, which is correct: no result column comes from it.
- A projection of a joined read has no property written by hand. Changing its statement changes its properties after
  `db snapshot`; until then the record keeps its declared properties and the build warns.
- A new row record is written in two steps: declare it and build (`ELSQL064`), run `db snapshot`, then write the code
  that reads its generated properties.
- Row records from a statement need PostgreSQL, like the descriptions they come from.

*Amended by [ADR-0178](0178-a-view-columns-nullability-is-derived-from-its-plan.md):* a result column that reads a view's
column takes the nullability the statement's plan proves, in which the view is expanded, or, where it proves nothing,
the view column's derived nullability (nullable when that can be NULL, not known otherwise). A row record from a
statement over a view gets a non-null property where the plan proves it.
