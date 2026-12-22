---
type: Specification
title: "Spec 0090: bulk insert and upsert with read-back, in a package that stands alone"
description: "What a developer on EF Core gets from the redesigned bulk package: ExecuteInsertAsync and ExecuteUpsertAsync on a DbSet, from one package that needs no framework and no registration; an upsert said in one flat builder with EF Core's words (Match, SetProperty, Where, DoNothing) plus SetProperties and SetAllExcept; stream sources; read-back of the stored key and the database-generated values into the given instances; every call atomic, keeping the stored primary key, and working under row-level security."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T16:30:00Z }
status: stable
---
# Spec 0090: bulk insert and upsert with read-back, in a package that stands alone

This spec replaces the bulk insert described on the published [Bulk operations](../docs/capabilities/bulk-operations.mdx)
page, which is the baseline: `ExecuteInsertAsync` on a `DbSet`, from two packages, with a registration on the context
options and an options bag for conflicts. Compatibility with the baseline's API is not a goal. The decision and its
rejected alternatives are
[ADR-0249](../docs/decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md);
the survey behind it is the
[research note](../docs/research/2026-12-21-bulk-insert-apis-and-postgresql-mechanics.md). How it is built is in the
[plan](0090-bulk-insert.plan.md).

## Intent

A bulk insert writes many entities of one set in one call, without tracking them. Every application on EF Core and
PostgreSQL needs it sooner or later, with or without the rest of Elarion, and the baseline makes it harder than it
has to be: two packages and a line of startup code, conflicts handled through an options bag with property names as
strings, no choice of what an update writes, an update that replaces the stored row's primary key, nothing read
back, and a call that fails on a table under row-level security. After this change a developer references one
package and writes `ExecuteInsertAsync` or `ExecuteUpsertAsync`. An upsert says in one builder which key matches,
which columns change, to what, and when, in the words the EF Core team chose for its own planned verbs. A read-back
verb writes the stored key and the database-generated values into the instances the call was given, so parents and
their children can be inserted in two calls. Every call is all or nothing.

## User scenarios

### Bulk insert in any EF Core application (P1)

- Given an application that references `Elarion.EntityFrameworkCore.BulkOperations` and no other Elarion package,
  and a context on PostgreSQL with nothing registered for it, when it calls
  `db.Orders.ExecuteInsertAsync(orders, ct)`, then every order is stored and the answer is their number.
- Given an asynchronous stream of a million rows, when it is passed to `ExecuteInsertAsync`, then the rows are
  written as they are produced and the stream is never held in memory.
- Given an empty source, when a bulk verb is called, then the answer is 0 and nothing is sent to the database.
- Given an open transaction of the context, when a bulk insert runs and the transaction is rolled back, then none
  of its rows is stored.
- Given a row that violates a unique constraint, when `ExecuteInsertAsync` runs, then it fails and none of its
  rows is stored.
- Given a table whose row-level security applies to the role of the connection, when rows the policy allows are
  bulk-inserted, then they are stored; when one row is not allowed, then the call fails and none is stored.
- Given an application whose command interceptor sets a session setting before each command, and a row policy or a
  trigger that reads the setting, when it calls a bulk verb, then the statement that writes runs with the setting
  of that moment, also after the setting's value changed between two calls on one open connection.
- Given a context on another database, when a bulk verb is called, then it fails with a message that names the
  context's provider and the one that is supported, and nothing is sent.
- Given the entity shapes the baseline page lists (value converters, complex properties, a table per hierarchy),
  when they are bulk-inserted, then they are stored as the baseline says; the shapes it refuses are still refused.

### Upsert in one builder (P1)

- Given counters of which some are stored, when the call is `db.Counters.ExecuteUpsertAsync(counters, ct)`, then
  the stored ones take every incoming value, the others are inserted, and the answer is the number of both.
- Given tags of which some names are stored, when the call says `u => u.Match(t => t.Name).DoNothing()`, then the
  new tags are stored, the stored ones are unchanged, and the answer is the number of new ones.
- Given a unique index over `(DeviceId, At)` and readings with new primary keys, when the call says
  `u => u.Match(r => new { r.DeviceId, r.At })`, then each stored reading keeps its primary key and takes the other
  incoming values.
- Given `SetProperties(r => new { r.Value, r.ReceivedAt })`, then only those two columns change on a stored
  reading.
- Given `SetAllExcept(c => c.CreatedAt)`, then a stored row takes every incoming value but `CreatedAt`, the match
  key and the primary key.
- Given `.Where((stored, incoming) => incoming.ReceivedAt > stored.ReceivedAt)`, when an incoming reading is older
  than the stored one, then the stored one is unchanged, the incoming one is not inserted, and the answer does not
  count it.
- Given a match on the primary key and a row that violates another unique index, when the upsert runs, then it
  fails and nothing is stored.
- Given a unique index that covers live rows only (a filtered index), when its properties are the match key, then
  the upsert matches live rows and inserts beside archived ones.
- Given a source that holds the same key twice, when an upsert that updates runs, then it fails with a message that
  says the source holds a key twice, and nothing is stored.
- Given two upserts that update the same hundred keys, sent in opposite orders at the same time, when both run,
  then both succeed.
- Given a context without a transaction, when an upsert fails halfway, then nothing of it is stored and nothing of
  it is left in the database.
- Given an asynchronous stream, when it is passed to `ExecuteUpsertAsync`, then it is written as it is produced.

### Compute a value from the stored row (P2)

- Given counters, when the call says `SetProperty(c => c.Hits, (stored, incoming) => stored.Hits + incoming.Hits)`,
  then a stored counter's hits grow by the incoming hits and nothing else of it changes.
- Given `SetProperty(c => c.Source, "import")`, then every updated row holds that value.
- Given `SetAllExcept(c => c.CreatedAt)` followed by a `SetProperty` for `Hits` with the sum, then a stored row
  takes every incoming value but `CreatedAt`, and the sum for `Hits`.
- Given a value that uses a captured variable, then the variable's value is used, and it never becomes part of the
  statement's text.
- Given a comparison of two nullable properties with `==`, when both are null, then they count as equal.
- Given a value or a condition that calls a method, reads a navigation, or does arithmetic on a property with a
  value converter, when the call is made, then it fails with a message that names the expression, and nothing is
  sent.

### Read back what the database stored (P2)

- Given orders whose key the database generates, when the call is `ExecuteInsertReadBackAsync(orders, ct)`, then
  afterwards every order holds the key of its own row, whatever order the database answered in.
- Given an entity with a column default the insert leaves to the database, a computed column and a row version, when
  it is inserted with read-back, then afterwards every instance holds the three values of its row.
- Given `ExecuteUpsertReadBackAsync` matched on a unique index, when a row was stored before, then its instance
  afterwards holds the primary key of the stored row.
- Given `DoNothing()` with read-back, when a row was left, then its instance is unchanged.
- Given orders read back, when the caller copies each order's key to its lines and bulk-inserts the lines, then
  the lines refer to their orders, without a query in between.
- Given PostgreSQL 16 and a key the database generates, when `ExecuteInsertReadBackAsync` is called, then it fails
  with a message that names the server's version, the version that is needed and the way out, and nothing is sent.

### Be told before the database is touched (P1)

- Given a match key that is no key or unique index of the model, a property the model does not map, `DoNothing()`
  together with a setter or a condition, `SetProperties` together with `SetAllExcept`, `Match`, `Where` or a list
  called twice, the same property in two `SetProperty` calls, a setter or a list that names a database-generated
  column, the match key or the primary key, or an update that leaves no column to write, when the call is made,
  then it fails with a message that names the member, and nothing is sent.

### A small set costs one round trip (P2)

- Given an upsert or a read-back of a list of 1,000 entities without array columns, when the call runs, then one
  statement is sent and no table is created.

## Requirements

- **FR-001**: The package `Elarion.EntityFrameworkCore.BulkOperations` MUST reference no other Elarion package, and
  its verbs MUST work on a context that uses the Npgsql provider without any registration.
- **FR-002**: The package `Elarion.BulkOperations.PostgreSql`, `UseElarionPostgreSqlBulkOperations()`,
  `BulkInsertOptions`, `BulkInsertConflictBehavior` and the public types of the provider seam MUST be removed.
- **FR-003**: A public type, member or option of the package MUST NOT carry a database's name.
- **FR-004**: `ExecuteInsertAsync(entities, cancellationToken)` MUST be offered on `DbSet<TEntity>` for
  `IEnumerable<TEntity>` and for `IAsyncEnumerable<TEntity>`, and MUST answer the number of rows inserted as
  `Task<long>`.
- **FR-005**: `ExecuteUpsertAsync` MUST be offered on `DbSet<TEntity>` as `(entities, cancellationToken)` and as
  `(entities, Action<UpsertBuilder<TEntity>> configure, cancellationToken)`, each for `IEnumerable<TEntity>` and for
  `IAsyncEnumerable<TEntity>`, and MUST answer the number of rows inserted and updated as `Task<long>`.
- **FR-006**: `UpsertBuilder<TEntity>` MUST offer `Match(key)`, `SetProperty(property, (stored, incoming) => value)`,
  `SetProperty(property, value)`, `SetProperties(properties)`, `SetAllExcept(properties)`, `Where(condition)` and
  `DoNothing()`, each returning the builder; `key` and `properties` MUST accept one property or an anonymous type of
  several.
- **FR-007**: A call for an empty source MUST answer 0 and MUST NOT send a statement.
- **FR-008**: A call on a context whose provider is not supported MUST fail before a statement is sent, with a
  message that names the context's provider and the supported one.
- **FR-009**: A bulk verb MUST run on the context's connection, inside its current transaction and with its command
  timeout, MUST NOT track the entities, and MUST be all or nothing whether or not the context has a transaction.
- **FR-010**: `ExecuteInsertAsync` and `ExecuteUpsertAsync` MUST write a stream as it is produced, without holding
  it.
- **FR-011**: A bulk verb MUST succeed on a table whose row-level security applies to the role of the connection,
  and the policy MUST check every row.
- **FR-012**: `ExecuteInsertAsync` MUST fail on a violated constraint, and `ExecuteUpsertAsync` on a violated
  constraint other than the match key's.
- **FR-013**: An upsert without `Match` MUST match on the primary key; the properties `Match` names MUST be a key or
  a unique index of the model.
- **FR-014**: A match key that is a filtered unique index MUST match the rows the index covers and no others.
- **FR-015**: An upsert that names no column and not `DoNothing()` MUST assign every written column of a matching
  stored row except the columns of the match key and of the primary key.
- **FR-016**: `DoNothing()` MUST leave a matching stored row unchanged and insert the others.
- **FR-017**: An upsert that names columns MUST assign exactly these: with `SetProperties(properties)` the named
  columns from the incoming row; with `SetAllExcept(properties)` every written column from the incoming row but the
  named ones, the match key's and the primary key's; and with each `SetProperty` its one column from the value
  expression or the constant, in place of an assignment a list gave that column.
- **FR-018**: `Where(condition)` MUST gate the update only: a matching row that fails it MUST NOT be updated, MUST
  NOT be inserted and MUST NOT be counted.
- **FR-019**: A value and a condition MUST accept the mapped scalar properties of both rows, complex properties
  included, constants, captured values, arithmetic on numbers, comparisons, `&&`, `||`, `!`, a comparison with
  `null`, `??` and `?:`, and MUST treat two nulls as equal.
- **FR-020**: A constant or captured value MUST reach the database as a parameter, never as text of the statement.
- **FR-021**: An expression outside FR-019 MUST fail the call before a statement is sent, with a message that names
  the expression.
- **FR-022**: A source that holds a match key twice MUST fail an upsert that updates, with a message that says so,
  and MUST store nothing.
- **FR-023**: Two concurrent upserts that update the same keys MUST NOT deadlock each other because of the order of
  their rows.
- **FR-024**: `ExecuteInsertReadBackAsync` and `ExecuteUpsertReadBackAsync` MUST take the arguments of their plain
  verbs over an `IReadOnlyCollection<TEntity>`, and MUST assign, to every instance whose row was inserted or updated,
  the primary key of its stored row and every value the database generated for it: a generated key, a column default
  the insert left to the database, a computed column and a row version.
- **FR-025**: Read-back MUST assign each value to the instance its row came from, independent of the order in which
  the database answers.
- **FR-026**: Read-back MUST leave an instance unchanged whose row `DoNothing()` left or the condition turned down.
- **FR-027**: `ExecuteInsertReadBackAsync` for an entity whose key the database generates MUST fail on a PostgreSQL
  server older than 17 before a statement that writes is sent, with a message that names the server's version, the
  needed one, and assigning the key as the way out.
- **FR-028**: A configuration that cannot run (a match key that is no key or unique index, a property the model
  does not map, `DoNothing()` with a setter, a list or a condition, `SetProperties` with `SetAllExcept`, a second
  `Match`, `Where`, `SetProperties` or `SetAllExcept`, a property in two `SetProperty` calls, a setter or a list
  that names a database-generated column, a column of the match key or the primary key, an update with no column
  left) MUST fail before a statement is sent, with a message that names the member.
- **FR-029**: A bulk verb for a source held in memory of 1,000 rows or fewer, whose written columns
  hold no array, MUST send one statement and MUST NOT create a database object.
- **FR-030**: A call that creates a temporary object MUST leave none behind, whether it succeeds, fails or is
  cancelled.
- **FR-031**: The entity shapes the baseline page supports MUST stay supported, and the shapes it refuses MUST stay
  refused before a statement is sent.
- **FR-032**: The analyzer that checks which module writes a shared entity MUST treat `ExecuteUpsertAsync`,
  `ExecuteInsertReadBackAsync` and `ExecuteUpsertReadBackAsync` as writes, as it treats `ExecuteInsertAsync`.
- **FR-033**: The package SHOULD NOT offer an option that chooses how the rows are sent.
- **FR-034**: The published page SHOULD say how each call is written with the EF Core team's planned verbs.
- **FR-035**: Every statement of a bulk verb except a binary copy MUST be sent as a command of the context, so that
  the application's command interceptors run before it and its command logging shows it; and a call MUST send such
  a command before a binary copy into the target table.

## Success criteria

- **SC-001**: A developer adds bulk insert to an EF Core application with one package reference and one call, and
  no startup code.
- **SC-002**: A developer writes each of the four common upserts (every column, none, these columns, all but these)
  in one line, without naming a column as text.
- **SC-003**: A plain bulk insert of 100,000 rows takes no more than 10 % longer, and allocates no more than 10 %
  more, than a hand-written load of the same rows.
- **SC-004**: An upsert of 100 rows is faster than before this change, and an upsert of 100,000 rows is no slower.
- **SC-005**: A developer inserts parents whose keys the database generates, and then their children, with two calls
  and no query between them.
- **SC-006**: No upsert changes the primary key of a stored row.

## Out of scope

- Source compatibility with the baseline's API, and with the EF Core team's planned verbs beyond the plain insert.
- A source of another type than the entity, a projection of the written rows (`Returning`), shadow properties, and
  synchronous methods.
- A second database. SQLite is refused by name; a fallback is added when an application needs one.
- The SQL tier: `CopyInAsync` and `InsertManyAsync` stay as they are.
- Skipping a row on any unique constraint, and reading back the stored row for a row that `DoNothing()` left.
- Counts of inserted and of updated rows apart.
- Removing rows with the same key from the source for the caller.
- A match key named by a constraint's name, or one over an expression the model does not know.
- Raw SQL anywhere in the configuration.
- Inserting an object graph in one call, and deleting what the source lacks.
- A batch size, a progress callback and a timeout of the call's own.
- Entity shapes the baseline refuses: several tables per entity, owned types, JSON-mapped collections, shadow
  properties other than the discriminator.
- Support for more than the EF Core major version the repository builds against.
- What hangs off the change tracker: change capture, tenant stamping and domain events do not see a bulk verb, as
  the baseline says.

## Decisions

- [ADR-0249](../docs/decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md):
  the verbs, the one builder, read-back, the choice of mechanism and the one package.
- [ADR-0051](../docs/decisions/0051-postgresql-bulk-insert.md): the baseline, superseded.
- [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): why no seam, package or setting exists for a
  second database.
