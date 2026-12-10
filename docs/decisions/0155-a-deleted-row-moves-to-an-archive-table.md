---
type: Architecture Decision Record
title: "ADR-0155: A deleted row moves to an archive table"
description: "A SQL record with a key may declare an archive table; the generator writes the moves of a row by its key into it and back, with the time and the caller of the archiving, a record that reads the archive, set-based moves for child rows with the caller's predicate, and a purge after a retention period; the drift check compares the archive table with its live table."
status: stable
---
# ADR-0155: A deleted row moves to an archive table

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amends: [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (its decision 9: a set-based statement
  with the caller's predicate, and the archive's own time as a predicate of the purge)
- Related: [The SQL tier as the main path](../sql-tier.md) (gap 2.9, section 6 "Archiving a row with children" and
  "Personal data"), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the
  drift check this extends), [spec 0028](../../specs/0028-sql-archive-tables.md)

## Context

An application deletes a row softly when someone wants it back later or has to keep it for a while. On the EF tier
the framework's answer is a recipe ([Archive and restore](../capabilities/archive-restore.mdx)): a nullable
`ArchivedAt` column and a predicate on every query. On the SQL tier every statement is hand-written, so a predicate
protects only the statements that remember it, and the author decided (2026-12-05, [gap 2.9](../sql-tier.md)) that
a softly deleted row moves to an archive table with the same columns and does not stay behind a flag. The live table
then holds live rows only: no query needs a predicate, a unique constraint and a foreign key mean what they say, and
the archive is where retention and erasure happen.

Gap 2.9 left the shape to decide, and section 6 of the same page two questions: whether children move with their
parent by themselves, and whether a column is marked as personal data. The key statements of ADR-0137 and the drift
check of ADR-0150 exist, so a move can be a statement by key and the archive table can be checked at build time.

## Decision

1. **A keyed record declares its archive.** `[SqlArchive]` on a `[SqlRecord]` names the archive table, by default the
   record's table with `_archive` appended. A record without a key, one that maps `archived_at` or `archived_by`, or
   one whose archive is its own table is `ELSQL031`.
2. **The archive table mirrors its live table.** It has every column of the live table with the same type and
   nullability, as a plain column (no identity, no computed column), plus `archived_at` (an instant, not null) and
   `archived_by` (text), and no primary key, unique key or foreign key, so that archiving cannot fail on one. A column
   of its own is allowed when it is nullable or has a default. With a current schema snapshot the build checks all of
   it against the live table, not against the record (`ELSQL032`, `ELSQL033`): a column added to the live table and
   not to the archive fails the build. On PostgreSQL the table is `CREATE TABLE orders_archive (LIKE orders,
   archived_at timestamptz NOT NULL, archived_by text NULL)`.
3. **A move copies the record's columns.** Archiving copies every column the record maps but PostgreSQL's system
   columns (an `xmin` version), and a record with an archive must map every column of its live table, or leave it out
   with `Omit` (`ELSQL034`), because an unmapped column would be lost. A restore writes back every copied column but
   those the database assigns outside the key, which it assigns again as on an insert; a key the database assigned
   keeps its value (`OVERRIDING SYSTEM VALUE` on PostgreSQL).
4. **A move is one statement where the database allows it.** On PostgreSQL a `DELETE … RETURNING` feeds the `INSERT`
   in one statement, so the row archived is exactly the row deleted. On SQLite, which has no data-modifying `WITH`, a
   move is a copy and a delete in the session's transaction, or in one of its own when the session has none; SQLite
   holds its one write lock from the copy to the delete. The provider is told by the connection at run time, so one
   assembly runs on both.
5. **The generated statements are moves by key.** `ArchiveAsync(Order.ByKey(id), stamp)` answers whether a row
   moved; a record with a version also has `ArchiveAsync(order, stamp)`, which compares it and answers with a
   `Result` (conflict, not found) as the key statements do. `RestoreAsync(key)` moves the archived row back.
   `FindArchivedAsync(key)` reads the archived rows of a key, the newest first, as `OrderArchived`: the generated
   record of the row as archived (`Order`) and its stamp, which is also an `ISqlRecord` for hand-written queries of
   the archive. `DeleteAsync` stays a real delete.
6. **The stamp is given, not found.** `SqlArchiveStamp(ArchivedAt, ArchivedBy)` is an argument of every archiving;
   `SqlArchiveStamp.Of(timeProvider, currentUser)` takes the time from `TimeProvider` and the user id of an
   authenticated caller. Rows archived together share one stamp.
7. **Children are archived by the handler.** Nothing moves rows the record does not name. A handler archives an
   order's lines and the order in its unit of work; `ArchiveWhereAsync<OrderLine>($"order_id = {id}", stamp)` and
   `RestoreWhereAsync<T>` move a set in one statement, with the caller's predicate between the column lists the
   generator writes. An empty predicate is refused before anything is sent.
8. **A key may be archived more than once.** The archive has no key, so a key reused after archiving is archived
   again beside the first. A restore of a key with several archived rows, or of a key a live row has again, fails with
   the database's unique violation and moves nothing, as an insert does.
9. **Retention is a period on the attribute and a purge the application schedules.** `RetentionDays` gives
   `OrderArchived` a `Retention` and `PurgeExpiredAsync(session, now)`, which deletes the rows archived before the
   period; a scheduled job runs it. Erasing one person's data earlier stays a hand-written statement on the archive.
10. **No personal-data mark.** A column is not marked as personal data. Erasure in the archive stays a hand-written
    `UPDATE` or `DELETE`, which knows what the application's erasure means.

ADR-0137 said a set-based statement is not generated. A set-based move is generated here, with a predicate that is
the caller's SQL, and the purge has a predicate of the generator's: the archive's own time. Neither is a query
whose meaning hides a translation: the predicate is written by the developer, and the purge compares the column
the archiving wrote.

## Consequences

- A handler deletes softly with one call and no query of the live table changes. A list of deleted rows queries the
  archive explicitly (`OrderArchived.Table`, `OrderArchived.Select`); nothing mixes the two.
- Every archive table is one more table in every migration that changes its live table, and the drift check makes
  that a build error rather than a lost column. `migration add` does not draft the second statement: drafting from
  arguments is not built, and the documentation gives the DDL.
- A record with an archive maps every column of its table. A projection keeps its own record without an archive.
- A move has two texts and the provider is detected per call. On SQLite a move without a session transaction opens
  one, which waits for the database's write lock like any write.
- A restore can fail loud, on a reused key or a key archived twice. The application deletes the older archived row by
  hand, or does not reuse keys; the documentation recommends UUID version 7 keys assigned in code.
- The generated `{Type}Archived` and `{Type}ArchivedSqlMapper` take two names in the record's namespace.
- An archived row of a record with an `xmin` version reads the archive row's own `xmin`; the version of an archived
  row means nothing, and the restored row gets a new one.

## Rejected alternatives

- **A flag or an `archived_at` column on the live table.** The author's decision for the SQL tier (gap 2.9): a
  predicate on every hand-written statement protects only the ones that remember it. The EF recipe stays as it is.
- **The copy and the delete on PostgreSQL too, for one text on both databases.** Under `READ COMMITTED` an update
  that commits between the two is lost, or the archive holds the row as it was before it. A row lock first would make
  three statements.
- **Read the deleted row into the application and insert it.** Two round trips on every database, and every value
  passes through the mapper: JSON is written again, and a column the record does not map is gone.
- **Columns from the schema snapshot.** The statement would then move every column of the table, mapped or not. Its
  text would change with a file that may be stale or missing; the snapshot checks statements and does not write them.
- **The session gives the time and the caller.** `ISqlSession` has neither, every bridge implements it, and the unit
  of work's own time of gap 2.2 is not built. When it is, a stamp from it needs no change to the statements.
- **A key on the archive table.** One archived row per key makes a second archiving of a reused key fail, or replace
  the first archived row, which is data loss in the one table meant to keep data.
- **The attribute names the parent, and the generator moves the children** (section 6). The generator would write
  statements the developer does not see, in an order foreign keys decide and the snapshot does not record. No
  application has asked for it; a set-based move with the handler's predicate covers the case in one line per table.
- **A purge the framework runs.** A hosted loop runs on every node, knows one database, and would be rewritten for the
  store per tenant (step 7), where it has to visit every tenant store. The scheduler exists and runs a job once.
- **A personal-data mark now** (section 6). Generated erasure needs to know what erasure means for each column
  (null, a placeholder, a hash), which the application knows; keeping values out of logged parameters is a concern of
  every statement, not of the archive. Both can come with a mark of their own when an application needs them.
- **Configurable names of the stamp columns.** Two fixed names keep every archive table alike and the drift check
  simple; a column that collides is `ELSQL031`.
