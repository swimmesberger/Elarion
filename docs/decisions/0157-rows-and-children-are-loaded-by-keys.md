---
type: Architecture Decision Record
title: "ADR-0157: Rows and children are loaded by keys"
description: "A keyed SQL record loads several rows by their keys in one statement, ordered by the key, and locks them in that order; a child record declares the column that holds its parent's key with [SqlForeignKey], and the generator writes the statement that loads the children of a set of parents and the grouping by parent; the column must store the parent key's type, checked in the build and against the schema snapshot; no navigation property, no lazy loading."
status: stable
---
# ADR-0157: Rows and children are loaded by keys

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amends: [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (its decision 9: loading several rows by
  their keys is generated), [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md) (several rows are locked on the
  SQL session)
- Related: [The SQL tier as the main path](../sql-tier.md) (gap 2.5, step 6 of section 4, section 6 "A key type that
  foreign keys share"), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the
  snapshot the check reads), [ADR-0144](0144-mapped-types-are-generated-conversions.md) (the strongly typed id),
  [spec 0030](../../specs/0030-sql-related-rows.md)

## Context

An application on the SQL tier loads an order with its lines, a page of orders with theirs, or the rows a bulk command
changes. Today every one of these is a hand-written statement and a hand-written grouping: `WHERE order_id =
ANY(…)`, then a `ToLookup`, then a loop that attaches. Gap 2.5 of the SQL tier page proposes to build the default of
Rails `includes`, Laravel `with`, Django `prefetch_related` and Ecto `preload`: load the parents, then the children by
the parents' keys in one statement, then group. Section 3 keeps relationship mapping, lazy loading and a query builder
out.

The same statement closes two other gaps. ADR-0137 left "loading several rows by their keys" hand-written, and
ADR-0151 left locking several rows on the SQL session until the session could read rows by several keys: on the EF
tier `LockRowsAsync` sorts the keys and locks one row per statement, so that two commands that lock overlapping sets
take them in one order and wait instead of deadlocking.

The schema snapshot has no foreign keys, and the tier has no navigation properties. So the child has to say which of
its columns holds the parent's key, and the build has to check that column against the parent's key without the
database's constraint.

## Decision

1. **Rows by keys are one statement.** A keyed record gets `db.FindManyAsync(keys)`, which returns `List<T>` with the
   rows whose key is one of the keys, in ascending key order (`ORDER BY` the key columns). A key no row has is left
   out, a key given twice yields its row once, no key sends no statement. A record whose key is one column gets
   `Order.ByKeys(ids)`, which turns the key values into key structs; a composite key builds its keys with `ByKey`.
2. **One text per record on PostgreSQL, a list elsewhere.** On PostgreSQL the statement binds one array per key
   column: `WHERE id = ANY(@id)`, or `WHERE (a, b) IN (SELECT * FROM unnest(@a, @b))` for a composite key. Its text is
   the same for every number of keys, so the server's plan is cached; an array of a PostgreSQL-only type carries that
   type (`citext[]`). Elsewhere (SQLite) the keys expand into `IN (@k0_0, @k1_0, …)`, or row values for a composite
   key. The provider is told by the connection at run time, as for the archive moves. SQLite's limit of 32,766
   parameters bounds a set; the statement is not split.
3. **Several rows are locked in key order.** `db.FindManyAsync(keys, RowLockMode.NoKeyUpdate)` is the same statement
   with the mode's lock clause after the `ORDER BY`, so PostgreSQL locks the rows as it returns them, in key order, in
   one statement. Two commands that lock overlapping sets take the shared rows in one order and wait instead of
   deadlocking. As for one row (ADR-0151) the mode is always written, the call refuses to run without a transaction or
   on another database, also with no key, and on SQLite the transaction's write lock already holds every row. The
   order is the database's order of the key type (for `uuid`, its bytes), which can differ from the .NET comparer the
   EF tier sorts with; a command that locks one set on both tiers in one transaction is not a case the framework
   supports.
4. **A child declares the column that holds its parent's key.** `[SqlForeignKey(typeof(Order))]` on a property of a
   `[SqlRecord]` names the parent. A composite parent key is several properties that share a `Name`, in the order of
   the parent's key. The generator emits `OrderLine.ForeignKeys.Order`, a `SqlForeignKey<OrderLine, Order,
   OrderSqlKey>` named by the attribute's `Name` or by default the parent's type name, so a record with two foreign
   keys to one parent names them. The declaration is the child's, as the column is; the parent learns nothing of its
   children.
5. **Children by keys are one statement and a grouping.** `db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders)`
   (or with the parents' keys) loads every child whose foreign key is one of the parents' keys, with the statement of
   decision 2 over the foreign-key columns, ordered by the child's own key (or unordered when the child has none), and
   returns `SqlChildren`: `children.Of(order)` is the order's lines, empty when it has none, and enumerating it yields
   every child. A hand-written statement that filters or orders the children differently groups its rows with
   `OrderLine.ForeignKeys.Order.Group(lines)`. A nullable foreign key is allowed; a child whose foreign key is null
   belongs to no parent. A record may reference itself. Loading the children of the children is a second call with
   the children as parents.
6. **The foreign key must store the parent key's type.** Each foreign-key property must have the type of the parent's
   key property it stands for (nullable allowed) and be stored the same way: the same column kind, the same converter,
   the same database type name. A property that is not a column of its own, is JSON or an array, a parent that is not
   a `[SqlRecord]` of the same project or has no key, a count of properties that does not match the parent's key, or
   a name that is no member name is `ELSQL035`. With a current schema snapshot, a foreign-key column whose type
   differs from the parent's key column (PostgreSQL: the type name; SQLite: the affinity) is `ELSQL036`. Whether the
   column exists at all is the drift check's (`ELSQL022`).
7. **A key type that foreign keys share is the application's strongly typed id** (SQL tier section 6). A parent whose
   key is `OrderId`, a converted type (ADR-0144), forces its children's foreign key to be `OrderId` too, by
   decision 6: the compiler then keeps one record's key from being passed for another's. The generator does not
   generate key types, and it does not need foreign keys in the snapshot for this.
8. **Nothing else is generated.** No navigation property, no attach of children to their parent, no lazy loading, no
   cascade, no join, no locking of children by their parent, no statement for a many-to-many table beyond its own
   foreign keys. A one-statement load (a `json_agg` subquery into a `[SqlJson]` property) stays a hand-written
   statement, documented beside this one.

## Consequences

- A handler that loads a page of orders with their lines writes two calls and no SQL, and the grouping no longer
  repeats per handler. The statement is the one it would write by hand; the benchmark against it is in plan 0030.
- A bulk command locks its rows with one call, in an order every caller shares, and the SQL session reaches the EF
  tier's `LockRowsAsync`. The order is by the database's comparison, which is the order the rows come back in.
- Every keyed record gains `FindManyAsync` and its locked overload, a single-column key gains `ByKeys`, and a record
  with a foreign key gains a nested `ForeignKeys` class. `ByKeys` and `ForeignKeys` are reserved member names
  (`ELSQL011`).
- A foreign key to a record of another assembly cannot be declared. A module's table belongs to its module, the
  snapshot check needs both tables, and the parent's key storage is only known to the generator in its own project. A
  hand-written statement and `Group` still work across assemblies: `SqlForeignKey` is a public type an assembly could
  implement, but the framework writes none by hand.
- The database's own foreign-key constraint stays the migration's; the attribute neither requires nor creates one.
- On SQLite a large set is a long statement with many parameters. Applications on the tier's scale load pages, not
  tens of thousands of parents.

## Rejected alternatives

- **A navigation property, `[SqlChildren] List<OrderLine> Lines` on the parent, filled by the call.** It is the first
  step of a relationship graph (section 3): the record would then hold rows of another table whose presence depends on
  how it was loaded. A grouping the handler reads is explicit and leaves the record a row.
- **The foreign keys from the schema snapshot.** The snapshot has no foreign keys today, and a constraint is optional:
  many applications leave it out on a partitioned or archived table. The generated members would then appear and
  vanish with a file that may be stale. The attribute is the declaration; the snapshot checks it.
- **The attribute on the parent, naming the child and its column.** A parent then lists every table that references
  it, across modules, and a new child changes the parent's file. The column is the child's.
- **One statement per key, as `LockRowsAsync` on the EF tier.** Correct but one round trip per row. One statement with
  `ORDER BY` and the lock clause takes the rows in the same order, because PostgreSQL locks rows as the sorted result
  returns them.
- **An expanded `IN` list on PostgreSQL too, for one text on both databases.** Each count of keys is a new text, so a
  new plan and a new prepared statement; Npgsql's own guidance is the array parameter.
- **Chunking a large set on SQLite.** It would split one statement into several, lose the one ordering across chunks
  and the one lock statement, and hide a cost the application should see. The limit is documented.
- **The children ordered by their foreign key.** The grouping makes the parent order irrelevant; the child's key is
  the order a handler wants inside one parent, and the one a page of children is stable in.
- **Generated key types for every keyed record** (`OrderSqlKey` used as the foreign key's type). The key struct is
  the statements' argument, not a domain type; a column of it would need a converter of its own, and the application's
  own id type already exists where it matters. Decision 7 makes the shared type the application's.
- **Locking the children of a set of parents.** Locking the parent is the documented way to serialize changes to its
  children; a lock on every child row takes more locks, misses children inserted concurrently, and is a call no
  application asked for.
