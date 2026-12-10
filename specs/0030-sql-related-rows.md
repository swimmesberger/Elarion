---
type: Specification
title: "Spec 0030: rows and children by keys on the SQL tier"
description: "What a developer on the SQL tier gets once a keyed SQL record loads several rows by their keys and a child record declares its parent's key column: the rows of a set of keys in one statement, the same rows locked in key order, the children of a set of parents in one statement grouped by parent, and a build that refuses a foreign key that does not match the key it references."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T21:00:00Z }
status: stable
---
# Spec 0030: rows and children by keys on the SQL tier

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page
and builds on the statements by key of [spec 0010](0010-sql-key-statements.md), the row locks of
[spec 0024](0024-session-locks.md) and the drift check of [spec 0023](0023-sql-schema-workflow.md). Why related rows
are loaded by keys, and what was rejected, is in
[ADR-0157](../docs/decisions/0157-rows-and-children-are-loaded-by-keys.md). Where this stands among the tier's other
gaps is in [The SQL tier as the main path](../docs/sql-tier.md), gap 2.5 and step 6 of section 4.

## Intent

A developer on the SQL tier loads an order with its lines, or a page of orders with theirs, with two calls and no
statement text: the parents, then the children by the parents' keys, grouped by parent. The child record declares
the column that holds its parent's key, and the build refuses a declaration that does not match the parent's key.
The same statement loads several rows of a record by their keys, and, with a row lock mode, holds them in one order
every command shares, so a command that locks a set of rows waits for another instead of deadlocking. Nothing is
loaded behind the developer's back: no navigation property, no lazy loading.

## User scenarios

### Load several rows by their keys (P1)

`Order` has a key of one column; `OrderLine` has a composite key.

- Given three stored orders, when the handler calls `FindManyAsync(Order.ByKeys([c, a, missing, a]))`, then it
  receives the orders `a` and `c`, once each, in ascending key order.
- Given no key, when the handler calls `FindManyAsync`, then it receives no row and no statement is sent.
- Given stored lines, when the handler calls `FindManyAsync` with keys built by `OrderLine.ByKey(orderId, line)`, then
  it receives exactly the lines with both values.
- Given a record whose key is a strongly typed id stored through a converter, when the handler finds rows by keys,
  then the keys bind as the column stores them.
- Given a PostgreSQL database, when the handler finds 501 rows by keys, then one statement text with one array
  parameter per key column is sent.

### Lock several rows in one order (P1)

- Given a transaction on the session, when the handler calls `FindManyAsync(keys, mode)` with each of the four modes,
  then it receives the rows.
- Given eight commands that each lock the same ten orders, listed in a different order by each, when they run at once
  and each changes every order, then every command succeeds and every order was changed eight times.
- Given a PostgreSQL transaction that locked three orders by keys, when another transaction locks any of them with a
  lock timeout, then it fails with SQLSTATE `55P03` until the first transaction ends.
- Given a SQLite transaction that locked orders by keys, when another session writes, then it fails as busy until the
  first transaction ends.
- Given no transaction on the session, when the handler locks rows by keys, even no key, then the call throws
  `InvalidOperationException` before anything is sent.
- Given a mode that is none of the four, then the call throws `ArgumentOutOfRangeException`.

### Load the children of a set of parents (P1)

`OrderLine.OrderId` is `[SqlForeignKey(typeof(Order))]`.

- Given two orders with lines and one without, when the handler calls
  `FindChildrenAsync(OrderLine.ForeignKeys.Order, orders)`, then `Of(order)` is each order's lines in the lines' key
  order, the order without lines has an empty list, and enumerating the result yields every line.
- Given the keys of some orders, when the handler calls `FindChildrenAsync` with those keys, then it receives the
  lines of those orders only.
- Given no parent, then it receives no child and no statement is sent.
- Given a note whose foreign key is the composite key of a line (`Name = "Line"` on two properties), when the handler
  loads the notes of a set of lines, then each line's notes are grouped under it.
- Given categories whose `ParentId` references their own record, when the handler loads the children of the roots and
  then the children of those, then each level is grouped under its parent.
- Given comments whose foreign key is a strongly typed ticket id, when the handler loads the comments of tickets, then
  each ticket's comments are grouped under it.

### Group the children of a statement of one's own (P2)

- Given children loaded by a hand-written statement with its own filter and order, when the handler calls
  `ForeignKeys.X.Group(rows)`, then each parent's children keep the statement's order, and a child whose nullable
  foreign key is null is in no group.

### Be told at build time what does not match (P2)

- Given `[SqlForeignKey]` whose parent is not a `[SqlRecord]` of the project, has no key, whose property has another
  type or storage than the parent's key, whose number of properties differs from the parent's key columns, whose
  property is JSON, an array or not mapped, whose properties of one name reference different records, or whose name
  is no member name, then the build fails with `ELSQL035` and no foreign key is generated.
- Given a current schema snapshot in which the foreign-key column has another type than the parent's key column, then
  the build fails with `ELSQL036`; given the same type, the build succeeds; given a stale snapshot, nothing is
  checked.
- Given a record with a member named `ByKeys` or `ForeignKeys`, then the build fails with `ELSQL011`.
- Given a composite key, then `ByKeys` does not exist; given a foreign key, then passing children where parents are
  expected does not build.

## Requirements

- **FR-001**: The SQL session MUST offer, for every record with a key, `FindManyAsync(keys)`, which returns the rows
  whose key is one of the keys in ascending key order, each once, leaving out a key no row has.
- **FR-002**: `FindManyAsync` with no key MUST return an empty list without sending a statement.
- **FR-003**: A record whose key is one column MUST offer `ByKeys(values)`, which returns its key structs.
- **FR-004**: On PostgreSQL the statement MUST bind one array parameter per key column and have one text for every
  number of keys; an array of a column with a PostgreSQL type name MUST carry that type.
- **FR-005**: On another database the statement MUST bind one parameter per key value.
- **FR-006**: The SQL session MUST offer `FindManyAsync(keys, mode)` for every record with a key, which holds the
  rows with the mode until the session's transaction ends and takes them in ascending key order.
- **FR-007**: `FindManyAsync(keys, mode)` MUST refuse, before sending anything and also for no key, a session without
  a transaction, a database other than PostgreSQL and SQLite, and a mode that is none of the four, as the find by key
  with a mode does.
- **FR-008**: The `Elarion.Sql` package MUST offer `[SqlForeignKey(typeof(Parent))]` on a property of a `[SqlRecord]`,
  with an optional `Name`; properties with one name form one foreign key, in the order of the parent's key.
- **FR-009**: The generator MUST emit, per foreign key, `{Child}.ForeignKeys.{Name}`, named by default after the
  parent type, of type `SqlForeignKey<TChild, TParent, TParentKey>`.
- **FR-010**: The SQL session MUST offer `FindChildrenAsync(foreignKey, parents)` and
  `FindChildrenAsync(foreignKey, parentKeys)`, which load in one statement every child whose foreign key is one of
  the parents' keys, ordered by the child's key when it has one, and return them grouped by parent.
- **FR-011**: The grouping MUST return, for a parent, its children in the order loaded, and an empty list for a
  parent without children; enumerating it MUST yield every child.
- **FR-012**: `SqlForeignKey.Group(children)` MUST group children loaded by any statement the same way, keeping their
  order, and leave out a child whose foreign key is null.
- **FR-013**: A foreign key MUST be allowed to be nullable, composite, of a converted type, and to reference its own
  record.
- **FR-014**: The build MUST report `ELSQL035` as an error, and generate no foreign key, for a `[SqlForeignKey]` whose
  parent is not a `[SqlRecord]` of the project or has no key, whose properties do not match the parent's key in count,
  type or storage, whose property is not a column of its own, is JSON, an array or `byte[]`, whose properties of one
  name reference different records, or whose name is not a member name.
- **FR-015**: With a current schema snapshot, the build MUST report `ELSQL036` as an error for a foreign-key column
  whose type differs from the type of the parent's key column (PostgreSQL: the type name; SQLite: the affinity).
- **FR-016**: `ByKeys` and `ForeignKeys` MUST be reserved member names of every `[SqlRecord]` (`ELSQL011`).
- **FR-017**: Nothing MUST be loaded that the call does not name: no navigation property, no lazy loading, no
  children loaded with their parents by themselves.
- **FR-018**: Every scenario except those that name PostgreSQL or SQLite MUST hold on both databases.
- **FR-019**: The calls MUST work in an application published with NativeAOT and trimming, without reflection.
- **FR-020**: A load by keys SHOULD allocate no more than the hand-written statement it replaces, and run within noise
  of it.

## Success criteria

- **SC-001**: A handler loads a page of parents with their children in two calls, with no statement text and no
  grouping code.
- **SC-002**: Two commands that lock overlapping sets of rows through `FindManyAsync` never deadlock on those rows.
- **SC-003**: A foreign key that does not store the parent key's type fails the build.
- **SC-004**: An application runs the same handlers unchanged against either supported database.

## Out of scope

- Navigation properties, lazy loading, relationship graphs and joins (section 3 of the SQL tier page).
- Loading the children in the parent's statement (JSON aggregation stays a hand-written statement).
- Several results in one round trip.
- Locking the children of a set of parents.
- A foreign key to a record of another assembly.
- Foreign keys in the schema snapshot, and creating the database's `REFERENCES` constraint.
- Splitting a large set of keys into several statements.

## Decisions

- [ADR-0157](../docs/decisions/0157-rows-and-children-are-loaded-by-keys.md): rows and children are loaded by keys;
  amends ADR-0137's decision 9 and ADR-0151.
- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md): the statements by key this
  builds on.
- [ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md): the row locks and their refusals.
- [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md): the
  drift check this extends.
