---
type: Specification
title: "Spec 0028: archive tables on the SQL tier"
description: "What a developer on the SQL tier gets once a SQL record can declare an archive table: a row deleted softly moves into the archive by its key with the time and the caller, comes back by its key, is read from the archive as a record, child rows move with a predicate the handler writes, a retention period purges the archive, and the build checks the archive table against its live table."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Spec 0028: archive tables on the SQL tier

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx)
page and builds on the statements by key of [spec 0010](0010-sql-key-statements.md) and the drift check of
[spec 0023](0023-sql-schema-workflow.md). Why a deleted row moves to a table of its own, and what was rejected, is in
[ADR-0155](../docs/decisions/0155-a-deleted-row-moves-to-an-archive-table.md). Where this stands among the tier's
other gaps is in [The SQL tier as the main path](../docs/sql-tier.md), gap 2.9 and step 5 of section 4.

## Intent

A developer on the SQL tier marks a SQL record with a key as archived, and from then on deletes one of its rows
softly with one call: the row moves into the record's archive table, stamped with the time and the caller, in the
unit of work. The live table holds live rows only, so no query of it needs a predicate. The row comes back by its
key, the archived rows of a key are read as a record, and child rows move with a predicate the handler writes,
because nothing moves a row the handler did not name. A retention period on the record gives a purge the
application schedules. With a current schema snapshot the build fails when the archive table no longer matches its
live table, so a migration that changes one and forgets the other is caught before it ships.

## User scenarios

### Archive one row and restore it (P1)

A handler deletes an order softly, and a later handler brings it back. `Order` has a key, a version and
`[SqlArchive]`; its archive table is `orders_archive`.

- Given a stored order, when the handler calls `ArchiveAsync(Order.ByKey(id), stamp)`, then the order is no longer
  in `orders`, `orders_archive` holds it with the stamp's time and caller, and the call answers that a row moved.
- Given no order with that id, when the handler makes the same call, then the call answers that no row moved and the
  archive is unchanged.
- Given a stamp without a caller, when the handler archives an order, then the archived row has no caller.
- Given a transaction on the session that rolls back after an order was archived, then the order is live and the
  archive is unchanged; given one that commits, then the order is archived.
- Given a stored order that a row of another table still references by a foreign key, when the handler archives it,
  then the call fails with the database's error and the order is live and not archived.
- Given an archived order, when the handler calls `RestoreAsync(Order.ByKey(id))`, then the order is live again with
  every value it had when archived, it is no longer in the archive, and the call answers that a row moved.
- Given no archived order with that id, when the handler restores it, then the call answers that no row moved.
- Given an archived order whose key a live order has again, when the handler restores it, then the call fails with
  the database's error and nothing moves.
- Given a record whose key the database assigns and a column the database computes, when an order is archived and
  restored, then it keeps its key and the computed column is computed again.

### Refuse to archive a row someone else changed (P1)

- Given an order at version 3, when a handler calls `ArchiveAsync(order)` with the row it loaded at version 3, then
  the order is archived and the call succeeds.
- Given the order at version 4, when a handler archives the row it loaded at version 3, then the call returns a
  conflict error with the code `concurrency.conflict` and the order is live.
- Given no order with that id, when a handler archives a row it loaded earlier, then the call returns a not-found
  error.
- Given a record on PostgreSQL whose version is the system column `xmin`, when a handler archives the row it loaded,
  then the row moves; when another handler archives a row it loaded before a change, then it receives a conflict.

### Query live rows without a predicate (P1)

- Given an archived order and a live order, when a handler queries `orders` with no predicate, then it receives the
  live order only.

### Read the archive (P2)

- Given an order archived twice under the same key (archived, inserted again, archived again), when a handler calls
  `FindArchivedAsync(Order.ByKey(id))`, then it receives both archived rows, each with its stamp, the newest first.
- Given a row inserted into the archive with `InsertAsync(new OrderArchived(order, at, by))`, when a handler reads
  the archived rows of its key, then it receives that row.

### Archive the children of a row (P2)

An order has lines, which are archived with it. The handler names them.

- Given two orders with lines, when the handler calls `ArchiveWhereAsync<OrderLine>($"order_id = {id}", stamp)`,
  then every line of that order is archived in one call, the call answers their number, and the other order's lines
  stay live.
- Given archived lines of an order, when the handler calls `RestoreWhereAsync<OrderLine>($"order_id = {id}")`, then
  they are live again.
- Given an empty predicate, when the handler calls `ArchiveWhereAsync`, then the call fails before a statement is
  sent.

### Purge the archive after a retention period (P2)

- Given a record whose `[SqlArchive]` has `RetentionDays = 30` and rows archived 40 and 10 days ago, when a scheduled
  job calls `OrderArchived.PurgeExpiredAsync(session, now)`, then the row archived 40 days ago is deleted, the other
  is kept, and the call answers the number deleted.

### Be told at build time what the archive lacks (P2)

- Given `[SqlArchive]` on a record without a key, on a record that maps `archived_at` or `archived_by`, on a record
  whose archive table is its own table, or with a negative retention, when the project builds, then it fails with
  `ELSQL031`.
- Given a current schema snapshot without the archive table, when the project builds, then it fails with `ELSQL032`.
- Given a current snapshot whose archive table lacks a column of the live table, has it with another type or another
  nullability, has an identity or a computed column, lacks `archived_at` or `archived_by` or has them with the wrong
  type, has a column of its own that is not nullable and has no default, has a primary or unique key, or is a view,
  when the project builds, then it fails with `ELSQL033`.
- Given a current snapshot whose live table has a column the record does not map, when the project builds, then it
  fails with `ELSQL034`, unless a record from the schema leaves the column out with `Omit`.
- Given an archive table with a nullable column of its own, or one with a default, then the build has no error.
- Given a stale snapshot, or none, then no archive table is checked.
- Given a record without a version, a record without a retention, or a record without an archive, when code calls
  `ArchiveAsync` with a row, `PurgeExpiredAsync`, or `ArchiveWhereAsync` and `FindArchivedAsync`, then the call does
  not build.

## Requirements

- **FR-001**: The `Elarion.Sql` package MUST offer `[SqlArchive]` for a `[SqlRecord]` with a key, with an optional
  archive table name and an optional retention period in days.
- **FR-002**: The archive table MUST default to the record's table name with `_archive` appended to its last part.
- **FR-003**: `ArchiveAsync` with a key and a stamp MUST move the row with that key into the archive table with the
  stamp's time in `archived_at` and its caller in `archived_by`, and MUST answer whether a row moved.
- **FR-004**: A move MUST be atomic: the row is either live or archived, in the session's transaction when it has
  one.
- **FR-005**: `ArchiveAsync` with a key MUST NOT compare a version.
- **FR-006**: For a record with a version, `ArchiveAsync` with a row MUST move the row only when its stored version
  equals the row's, MUST return a conflict error with the code `concurrency.conflict` when it differs, and MUST
  return a not-found error when no row has the key.
- **FR-007**: `RestoreAsync` with a key MUST move the archived row with that key back into the live table and MUST
  answer whether a row moved.
- **FR-008**: A restore MUST fail with the database's error, and move nothing, when the live table has the key or
  the archive holds the key more than once.
- **FR-009**: A move MUST copy every column the record maps except PostgreSQL's system columns; a restore MUST write
  back every copied column except a column the database assigns that is not part of the key.
- **FR-010**: A restore MUST keep a key the database assigned.
- **FR-011**: `FindArchivedAsync` with a key MUST return every archived row with that key with its stamp, the newest
  first.
- **FR-012**: The package MUST generate, per record with an archive, a record `{Type}Archived` that holds the row as
  archived and its stamp and is a SQL record for hand-written queries and inserts of the archive.
- **FR-013**: The package MUST offer `ArchiveWhereAsync<T>` and `RestoreWhereAsync<T>` on the SQL session, which move
  every row matching the caller's predicate in one call and answer their number.
- **FR-014**: `ArchiveWhereAsync` and `RestoreWhereAsync` MUST fail before a statement is sent when the predicate is
  empty.
- **FR-015**: Nothing MUST move a row of a record other than the one the call names.
- **FR-016**: A record whose `[SqlArchive]` has a retention period MUST offer `{Type}Archived.PurgeExpiredAsync`,
  which deletes every archived row archived before the given time minus the period and answers their number.
- **FR-017**: The package MUST offer `SqlArchiveStamp`, and a way to build one from a time provider and the current
  user.
- **FR-018**: The build MUST report `ELSQL031` as an error for `[SqlArchive]` on a record without a key, on a record
  that maps `archived_at` or `archived_by`, on a record whose archive table is its own table, or with a negative
  retention period.
- **FR-019**: With a current schema snapshot, the build MUST report `ELSQL032` as an error when the snapshot lacks
  the archive table.
- **FR-020**: With a current schema snapshot, the build MUST report `ELSQL033` as an error for every way the archive
  table differs from its live table listed in the scenarios.
- **FR-021**: With a current schema snapshot, the build MUST report `ELSQL034` as an error for a column of the live
  table the record does not map, unless a record from the schema omits it.
- **FR-022**: Without a snapshot, or with a stale one, the build MUST NOT check an archive table.
- **FR-023**: A call of `ArchiveAsync` with a row for a record without a version, of `PurgeExpiredAsync` for a
  record without a retention period, and of any archive call for a record without an archive MUST fail the build.
- **FR-024**: Every scenario of this spec except the one that names `xmin` MUST hold on PostgreSQL and on SQLite.
- **FR-025**: The archive statements MUST work in an application published with NativeAOT and trimming, without a
  reflection fallback.
- **FR-026**: On PostgreSQL a move SHOULD take one statement.
- **FR-027**: The generated registration of a record's mappers MUST register the mapper of `{Type}Archived`.

## Success criteria

- **SC-001**: A handler deletes a row softly, and restores it, with one call each and no statement text.
- **SC-002**: No query of a live table needs a predicate to leave out deleted rows.
- **SC-003**: A migration that changes a live table and not its archive fails the build of an application with a
  current snapshot.
- **SC-004**: An archived row is never lost: a move either completes or leaves the row live.
- **SC-005**: An application runs the same handlers unchanged against either supported database.

## Out of scope

- A flag or a deleted-at column on the live table, and the EF tier's archive recipe, which stays as it is.
- Moving child rows by themselves; the handler names them.
- A purge the framework runs on its own; the application schedules it.
- Marking a column as personal data, and generated erasure in the archive.
- Drafting the archive table in `migration add`; drafting from arguments is not built.
- Configurable names of the stamp columns.
- A unit of work's own time and caller (gap 2.2 of the SQL tier page).

## Decisions

- [ADR-0155](../docs/decisions/0155-a-deleted-row-moves-to-an-archive-table.md): a deleted row moves to an archive
  table; amends ADR-0137's predicate rule.
- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md): the statements by key this
  builds on.
- [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md): the
  drift check this extends.
