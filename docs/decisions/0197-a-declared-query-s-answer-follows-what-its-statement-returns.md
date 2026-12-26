---
type: Architecture Decision Record
title: "ADR-0197: A declared query's answer follows what its statement returns"
description: "A declared query reads its answer from the rows its statement returns (SELECT, VALUES, TABLE, WITH … SELECT, or a write with RETURNING): every row, exactly one, or one or none, into a SQL record, a single value or a plain row type of any assembly without attributes, matched by column name; a statement that changes rows answers int, the rows changed; any statement can answer nothing. The statement's kind comes from the build-time lexer and is cross-checked against its description. A rows-changed type, a marker attribute on plain row types, row records only and a generated row type are rejected."
status: stable
---
# ADR-0197: A declared query's answer follows what its statement returns

- Status: Accepted
- Date: 2026-12-12, reworded 2026-12-25: a method answers `SqlQuery<T>` where it answered `Task<T>` (ADR-0194, point 8);
  what `T` may be is unchanged
- Supersedes: [ADR-0196](0196-a-declared-query-that-reads-rows-cannot-answer-rows-changed.md) (its rule that `int` is
  always the rows changed, and its rejection of single values)
- Related:
  [ADR-0194](0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md),
  [ADR-0198](0198-an-interpolated-statement-reads-one-value-as-a-record-reads-a-column.md) (the rules a single value
  is read by),
  [ADR-0176](0176-a-row-record-is-written-from-its-statement-s-description.md),
  [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md),
  [spec 0047](../../specs/0047-sql-declared-query-answers.md),
  [research note](../research/2026-12-12-what-a-query-method-answers.md)

## Context

A declared query (ADR-0194) answers a list of a SQL record, one SQL record or `null`, or `int`, the rows changed.
A sample declared `Task<int>` over `SELECT sum(…)` and got -1; ADR-0196 made that a build error and left one value,
and rows read into a type that is not a SQL record, to the interpolated API, which reads one value with `QueryValueAsync<T>` (ADR-0198) but composes its text on every
call and checks its types only when it runs. A handler whose response type has the shape of its query's rows
still needs a SQL record to read them and a copy into the response.

The frameworks closest to declared queries, SQL on a method with the answer from the return type, let the statement
decide what a number means: Micronaut Data scans the SQL for its first top-level keyword and Room parses it; a number
over `UPDATE` or `DELETE` is the rows changed, over `SELECT` the value, and Micronaut reads a write with `RETURNING`
like a query. Both map projections by column name; Room and sqlx check them at compile time (research note).

## Decision

1. **The statement's kind decides.** The generator's lexer, which already reads the main verb (ADR-0196), classifies
   the statement: it returns rows (`SELECT`, `VALUES`, `TABLE`, `WITH … SELECT`, or a write with a top-level
   `RETURNING`), it changes rows (`INSERT`, `UPDATE`, `DELETE`, `MERGE`, `REPLACE` without one), or it is neither
   (`CALL`, `DO`, …). With a description in the snapshot, the build cross-checks the kind against the result columns.
2. **A statement that returns rows is read into the answer.** `List<T>` (every row), `T` (exactly one) or `T?` (one
   or `null`; more than one throws, as today), where `T` is a SQL record, a single value or a plain row type. `int` is
   a single value like any other, so `SqlQuery<int>` over `SELECT count(*)` is the count and over `RETURNING seq` the
   sequence number.
3. **A statement that changes rows answers `int`, the rows changed, or nothing.** Any other answer is `ELSQL074`.
4. **Any statement can answer nothing** (`SqlQuery` without a type argument); a statement of neither kind can only answer nothing,
   because the generator does not guess what it returns.
5. **A single value** is a type a declared query's parameter may have: a scalar the tier maps, an enum, a type with a
   SQL converter, nullable or not. It is read from the one result column as a SQL record's property of that type is
   read, with the record's typed getter, never `ExecuteScalar` and a cast: the read `QueryValueAsync<T>` makes
   (ADR-0198), except that a reference type's nullability follows its annotation, which the generator sees.
6. **A plain row type** is any accessible class, record or struct that is neither a SQL record nor a single value, from
   any assembly, with no attribute and no `partial`: a handler's response type in a contracts assembly qualifies. Its
   reader is generated into the declared query's own type. It is built through its one public constructor (or its
   parameterless one among several) and its settable and `init` properties; a column matches a member by the
   member's name or its snake_case, ignoring case, and is renamed with `AS` in the SQL. The match is strict both ways:
   every member needs a column and every column a member, checked against the description (`ELSQL038`–`ELSQL040`,
   `ELSQL077`) and at run time without one.

## Consequences

- One value and the handler's response rows are declared without a SQL record and without the interpolated API, and
  with a description the build checks them as it checks a record.
- The sample's method builds as written and answers the sum.
- `Task<int>` over a write with `RETURNING` changes from the rows changed to the returned value: a breaking change of a
  form shipped days before, listed in the changelog.
- `ELSQL074` widens from "int over a statement that reads rows" to "the answer does not fit the statement's kind".
- The meaning of `int` depends on the SQL; the SQL is in the attribute directly above the signature, and the build
  rejects every combination that does not fit.
- A plain row type cannot rename a column or flatten a value object: that needs an attribute, which would make a
  contracts assembly reference Elarion. The SQL's `AS` renames; a value object stays on a SQL record.

## Rejected alternatives

- **A rows-changed type (`SqlRowsChanged(int Count)`), `int` always one value.** The signature alone would carry the
  meaning, which ADR-0196 preferred. No surveyed framework has one; every `Task<int>` write would have to change;
  the interpolated `ExecuteAsync` answers `int` anyway; and the type adds a name for what the attribute already shows.
  A struct of execution facts has nothing more to carry: rows changed is the only fact every provider reports.
- **`int` always the rows changed, other single values added** (ADR-0196 as it stands). `int` would be the one number
  type that cannot be read, and the most natural way to write a sum stays an error.
- **Row records only (`[SqlRecord(FromStatement)]`).** They need a PostgreSQL snapshot, and a hand-written copy into
  the response type, the boilerplate the tier exists to remove. They stay the way to derive a row's shape.
- **A row type generated by the declared query.** Snapshot-only, a generated type in a hand-written signature, and
  the same ground as ADR-0176.
- **A marker attribute on plain row types.** It would make contracts assemblies reference Elarion.
- **Lenient matching (an unread column or an unset member a warning, as in Room).** A misspelled alias would leave a
  default silently; sqlx's strictness is the safer default and the SQL can always select less.
- **`bool` as "any row changed" (Micronaut).** A second meaning for a value type; `bool` is a single value only.
- **"The first row wins" for a single answer (Micronaut, Room).** It hides a missing `WHERE`; the record answer
  already throws on a second row.
