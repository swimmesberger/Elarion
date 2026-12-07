---
type: Specification
title: "Spec 0010: key statements on the SQL tier"
description: "What a developer on the SQL tier gets once a SQL record can declare its key: find, update, delete, upsert and a partial update by key without writing SQL, values the database assigns read back, a lost update reported as a conflict, and no whole-row update that overwrites unseen changes without saying so."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T23:50:00Z }
status: stable
---
# Spec 0010: key statements on the SQL tier

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx)
page, which is the baseline: today a `[SqlRecord]` has a generated mapper, column constants and a full-row insert,
and every statement with a predicate is hand-written. Why the line moves, and what was rejected, is in
[ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md). Where this stands among the
tier's other gaps is in [The SQL tier as the main path](../docs/sql-tier.md), section 2.1. How the version fits the
framework's other answers to concurrent writes is in [Concurrency control](../docs/concurrency.md), sections 4.4
and 4.5.

## Intent

A developer on the SQL tier marks the key of a SQL record and from then on loads, updates and deletes one row,
inserts or replaces it, and changes single columns of it, without writing a statement. A value the database
assigns comes back with the row. A record with a version refuses to overwrite a row that someone else changed, and
tells the handler so as a result it can return, not as an exception. A record without a version has no whole-row
update under that name: the call that writes a whole row over whatever happened in between is called an
overwrite. Every statement with any other predicate stays SQL the developer writes, exactly as today.

## User scenarios

### Load one row, change it and save it (P1)

A handler receives an id, loads the row, changes it and stores it. `Order` has a key and a version.

- Given a record `Order` whose `Id` is marked `[SqlKey]` and a stored order, when the handler calls
  `FindAsync(Order.ByKey(id))`, then it receives that order.
- Given no order with that id, when the handler calls `FindAsync(Order.ByKey(id))`, then it receives nothing and
  no error.
- Given a loaded order whose status the handler changed, when it calls `UpdateAsync(order)`, then every column of
  the stored row except the key and the version has the order's value, and the call returns the order as stored.
- Given an order that is not stored, when the handler calls `UpdateAsync(order)`, then the call returns a
  not-found error and no row is written.
- Given a record whose key is two properties, when the handler calls `FindAsync(OrderLine.ByKey(orderId, line))`,
  then it receives the row with both values, and the arguments are in the order the properties are declared.
- Given a transaction on the session, when any key statement runs and the transaction rolls back, then the
  stored rows are as before.

### Delete one row (P1)

- Given a stored order, when the handler calls `DeleteAsync(Order.ByKey(id))`, then the row is gone and the call
  answers that a row was deleted.
- Given no order with that id, when the handler calls `DeleteAsync(Order.ByKey(id))`, then the call answers that
  no row was deleted, and raises no error.

### Refuse a lost update (P1)

Two callers load the same row and both save it.

- Given a record with a numeric property marked `[SqlVersion]` and a row at version 3, when a handler updates the
  row it loaded at version 3, then the stored version is 4 and the returned row carries version 4.
- Given the same row, now at version 4, when a second handler updates the row it loaded at version 3, then the
  call returns a conflict error with the code `concurrency.conflict` and the stored row is unchanged.
- Given a row loaded at version 3 and since deleted, when a handler updates it, then the call returns a
  not-found error, not a conflict.
- Given a row at version 4, when a handler calls `DeleteAsync(order)` with the row it loaded at version 3, then
  the call returns a conflict error and the row is still stored.
- Given a record on PostgreSQL whose version is the system column `xmin`, marked `[SqlVersion]` and
  `[SqlGenerated]`, when two handlers update the row they both loaded, then the first succeeds and receives the
  row with its new version, and the second receives a conflict.
- Given a record with a version, when a handler calls `DeleteAsync(Order.ByKey(id))`, then the row is deleted
  whatever its version: the key alone was given, so nothing is compared.

### Save an edit a person made (P1)

A person opens an order, edits it and saves. The response that showed the order carried its version, and the
command that saves the edit carries it back.

- Given a stored order at version 3 and a command that carries version 3, when the handler calls
  `FindAsync(Order.ByKey(id), command.Version)`, then it receives the order.
- Given a stored order at version 4 and a command that carries version 3, when the handler makes the same call,
  then the call returns a conflict error with the code `concurrency.conflict`.
- Given no order with that id, when the handler makes the same call, then the call returns a not-found error.
- Given an order received from that call, when another caller changes the row before the handler saves it, then
  the handler's `UpdateAsync(order)` returns a conflict error.

### Overwrite a row of a record without a version (P2)

`Country` has a key and no version.

- Given a stored country, when the handler calls `OverwriteAsync(country)`, then every column of the stored row
  that is not part of the key has the country's value, whatever was written since the handler read the row, and
  the call returns the country as stored.
- Given no country with that key, when the handler calls `OverwriteAsync(country)`, then the call returns a
  not-found error and no row is written.

### Let the database assign a value (P2)

- Given a record whose key is marked `[SqlKey]` and `[SqlGenerated]` and a table that assigns the key, when the
  handler calls `InsertAsync(row)`, then the insert does not send a value for that column and the call returns
  the row with the assigned key.
- Given a record with a `[SqlGenerated]` column that has a default in the table, when the handler inserts a row,
  then the returned row carries the default the database stored.
- Given a record with a `[SqlGenerated]` column that the database recomputes on every write, when the handler
  updates the row, then the update does not send a value for it and the returned row carries the new value.
- Given a record without `[SqlGenerated]` columns, when the handler calls `InsertAsync(row)`, then the call
  returns the row it was given.

### Change single columns of a row (P1)

A handler marks an order as shipped without loading it.

- Given a stored order, when the handler calls
  `UpdateAsync(Order.ByKey(id), Order.Set.Status(OrderStatus.Shipped), Order.Set.ShippedAt(now))`, then those two
  columns have the new values, every other column is as before, and the call answers that the row existed.
- Given no order with that id, when the handler makes the same call, then the call answers that no row existed.
- Given a record with a numeric version and a row at version 3, when a handler changes single columns by key,
  then the stored version is 4, so that a caller holding version 3 gets a conflict on its next update.
- Given a row the handler loaded at version 3 and a stored row at version 4, when the handler calls
  `UpdateAsync(order, Order.Set.Status(OrderStatus.Shipped))`, then the call returns a conflict error and
  nothing is written.
- Given a row loaded at the stored version, when the handler calls
  `UpdateAsync(order, Order.Set.Status(OrderStatus.Shipped))`, then only that column changes and the call returns
  the row as stored.
- Given a call that names no column, when it runs, then it fails before any statement is sent.

### Insert a row or replace the one with its key (P2)

- Given no stored row with the key, when the handler calls `UpsertAsync(row)`, then the row is stored.
- Given a stored row with the key, when the handler calls `UpsertAsync(row)`, then every column that is not part
  of the key has the new row's value, and one row with that key exists.

### Be told at build time what a record cannot do (P2)

- Given a record without `[SqlKey]`, when code calls a key statement for it, then the build fails at that call.
- Given a record with a `[SqlVersion]`, or with a key the database assigns, when code calls `UpsertAsync` for it,
  then the build fails at that call.
- Given a record without `[SqlVersion]`, when code calls `UpdateAsync(row)`, `UpdateAsync(row, assignments)`,
  `DeleteAsync(row)` or `FindAsync` with an expected version for it, then the build fails at that call.
- Given a record with `[SqlVersion]`, when code calls `OverwriteAsync` for it, then the build fails at that call.
- Given a `[SqlKey]` property that is nullable, stored as JSON or not mapped, when the project builds, then the
  build reports `ELSQL013` on that property.
- Given `[SqlVersion]` on a record without a key, on two properties, or on a key property, when the project
  builds, then the build reports `ELSQL014`.
- Given a `[SqlVersion]` property that is neither `int` nor `long` and not marked `[SqlGenerated]`, when the
  project builds, then the build reports `ELSQL015`.
- Given a record that declares a member named `ByKey` or `Set`, when the project builds, then the build reports
  `ELSQL011`.
- Given a key or `[SqlGenerated]` column, when code tries to assign it through `Order.Set`, then the build fails,
  because no assignment exists for it.

## Requirements

- **FR-001**: The `Elarion.Sql` package MUST offer `[SqlKey]` for properties of a `[SqlRecord]`, and several
  marked properties MUST form one key in declaration order.
- **FR-002**: A record with a key MUST offer `ByKey`, which takes one argument per key property, in declaration
  order and of the property's type.
- **FR-003**: `FindAsync` MUST return the row with the given key, or nothing when no row has it.
- **FR-004**: `UpdateAsync` with a row MUST assign every mapped column that is neither part of the key nor
  `[SqlGenerated]`, to the row with the row's key, and MUST return the row as stored.
- **FR-005**: `UpdateAsync` with a row MUST return a not-found error, and write nothing, when no row has the key.
- **FR-006**: `DeleteAsync` with a key MUST delete the row with that key and MUST answer whether a row was
  deleted; a missing row MUST NOT be an error.
- **FR-007**: `DeleteAsync` with a key MUST NOT compare a version.
- **FR-008**: The package MUST offer `[SqlVersion]` for one property of a record with a key.
- **FR-009**: `UpdateAsync` and `DeleteAsync` with a row of a versioned record MUST affect the stored row only
  when its version equals the row's version.
- **FR-010**: When the stored row has another version, `UpdateAsync` and `DeleteAsync` with a row MUST return a
  conflict error with the code `concurrency.conflict` and MUST leave the stored row unchanged.
- **FR-011**: When no row has the key, `UpdateAsync` and `DeleteAsync` with a row of a versioned record MUST
  return a not-found error and MUST NOT return a conflict.
- **FR-012**: A version of type `int` or `long` MUST be incremented by one by every key statement that changes
  the row, and a returned row MUST carry the incremented version.
- **FR-013**: A version that is also `[SqlGenerated]` MUST be compared and read back and MUST NOT be written; on
  PostgreSQL the system column `xmin` MUST be usable as such a version.
- **FR-014**: The package MUST offer `[SqlGenerated]` for a property whose value the database assigns.
- **FR-015**: `InsertAsync`, `InsertManyAsync`, `UpdateAsync` and `UpsertAsync` MUST NOT send a value for a
  `[SqlGenerated]` column.
- **FR-016**: `InsertAsync` and `UpdateAsync` MUST return the row with the value of every `[SqlGenerated]`
  column as the database stored it.
- **FR-017**: `InsertAsync` MUST return the row as stored for every record, and no longer the number of affected
  rows.
- **FR-018**: A record with a key MUST offer `Set` with one assignment per mapped column that is neither part of
  the key, nor `[SqlGenerated]`, nor the version; an assignment takes a value of the property's type.
- **FR-019**: `UpdateAsync` with a key and assignments MUST change the named columns of the row with that key and
  no other column except a numeric version, and MUST answer whether the row existed.
- **FR-020**: `UpdateAsync` with a row and assignments MUST apply FR-009 to FR-011 and, on success, MUST return
  the row as stored.
- **FR-021**: `UpdateAsync` with assignments MUST fail before a statement is sent when no assignment is given or
  one column is assigned twice.
- **FR-022**: An assignment MUST carry a value; the package MUST NOT offer an assignment that carries an SQL
  expression.
- **FR-023**: `UpsertAsync` MUST store the row when no row has its key, and otherwise MUST assign every mapped
  column that is not part of the key to the row with that key.
- **FR-024**: A call of `UpsertAsync` for a record with a version, or with a `[SqlGenerated]` key property, MUST
  fail the build.
- **FR-025**: A call of `FindAsync`, `UpdateAsync` or `DeleteAsync` for a record without a key MUST fail the
  build.
- **FR-026**: The build MUST report `ELSQL013` as an error for a `[SqlKey]` property that is nullable, marked
  `[SqlJson]` or marked `[SqlIgnore]`.
- **FR-027**: The build MUST report `ELSQL014` as an error for `[SqlVersion]` on a record without a key, on more
  than one property of a record, or on a `[SqlKey]` property.
- **FR-028**: The build MUST report `ELSQL015` as an error for a `[SqlVersion]` property that is neither `int`
  nor `long` and not `[SqlGenerated]`.
- **FR-029**: `ELSQL011` MUST also cover a record that declares a member named `ByKey` or `Set`.
- **FR-030**: Every key statement MUST run on the SQL session's connection and MUST join the session's
  transaction when one is active.
- **FR-031**: Every scenario of this spec except the one that names `xmin` MUST hold on PostgreSQL and on SQLite.
- **FR-032**: A record without `[SqlKey]` MUST keep its mapper, its constants, `InsertAsync` and
  `InsertManyAsync`, changed only by FR-015 and FR-017.
- **FR-033**: The key statements MUST work in an application published with NativeAOT and trimming, without a
  trim or AOT warning from the package or from generated code.
- **FR-034**: A statement with any predicate other than a record's key and version MUST NOT be generated.
- **FR-035**: The success path of a key statement SHOULD take one round trip to the database.
- **FR-036**: `UpdateAsync` with a row, `UpdateAsync` with a row and assignments, and `DeleteAsync` with a row
  MUST exist for a record with a version only; a call for a record without one MUST fail the build.
- **FR-037**: A record with a key and without a version MUST offer `OverwriteAsync` with a row, which assigns
  every mapped column that is neither part of the key nor `[SqlGenerated]` to the row with the row's key, returns
  the row as stored, and returns a not-found error when no row has the key.
- **FR-038**: A call of `OverwriteAsync` for a record with a version MUST fail the build.
- **FR-039**: `FindAsync` with a key and an expected version MUST return the row when its stored version equals
  the expected one, a conflict error with the code `concurrency.conflict` when it differs, and a not-found error
  when no row has the key; the expected version has the type of the record's version property.

## Success criteria

- **SC-001**: A handler that loads one row by its key, changes it and saves it contains no statement text.
- **SC-002**: When many callers save the same versioned row at once, each from the same loaded state, exactly one
  succeeds and every other one is told of a conflict; no caller's change is overwritten silently.
- **SC-003**: A caller can tell a row that no longer exists from a row that was changed, from the result alone.
- **SC-004**: An application runs the same handlers unchanged against either supported database.
- **SC-005**: Loading, updating or deleting one row by key takes no more time and no more round trips than the
  hand-written statement it replaces.
- **SC-006**: No call writes a whole row over changes its caller did not see, unless the call is named an
  overwrite or an upsert.

## Out of scope

- A generated statement with any other predicate, a join or an ordering; these stay hand-written.
- Loading several rows by their keys, and anything about related rows (gap 2.5 of the SQL tier page; built by [spec 0030](0030-sql-related-rows.md)).
- Row locks on a find by key and advisory locks on the session. They are step 4 of
  [Concurrency control](../docs/concurrency.md) and get their own spec.
- The answer to a serialization failure, a deadlock or a lock timeout, and the repeated run of an aborted
  transaction; these belong to the pipeline (the same page, sections 4.1 to 4.3).
- An assignment with an expression, such as incrementing a counter.
- Set-based updates and deletes, and reading values back from `InsertManyAsync`.
- Turning a violated unique constraint or foreign key into an error result; the provider's exception stays.
- Created and updated timestamps, archive tables, the store per tenant and the framework's own stores, which
  build on this spec and have their own.
- Checking a declared key against the database's primary key; that is the drift check of gap 2.3.
- The EF tier.

## Decisions

- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md): the only predicate the
  generator writes is the key, with the version; a lost update is a value.
- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md): the tier this changes, and the non-goals that stay.
