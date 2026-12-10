---
type: Plan
title: "Plan 0028: archive tables on the SQL tier"
description: "How spec 0028 is built: the attribute, the stamp and the texts in Elarion.Sql, the move on each database, what the generator emits per record with an archive, the archive check against the schema snapshot, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Plan 0028: archive tables on the SQL tier

How [spec 0028](0028-sql-archive-tables.md) is built. The decision and its rejected alternatives are in
[ADR-0155](../docs/decisions/0155-a-deleted-row-moves-to-an-archive-table.md).

## State

Built on 2026-12-07. Every FR is built; nothing of the spec is deferred. What the spec leaves out (a cascade, a
hosted purge, a personal-data mark, a drafted migration) is not started.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlArchiveAttribute`, `SqlArchiveStamp` (with `Of(TimeProvider, ICurrentUser?)`), `ISqlArchivableRecord<TSelf>`, `SqlArchiveTexts` (the statement texts of one record, composed once), `SqlArchiveStatements` (the moves, the read and the purge), `SqlArchiveExtensions` (`ArchiveWhereAsync`, `RestoreWhereAsync`). `SqlKeyStatements` shares its connection, command, exists and error helpers as `internal` |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Archive.cs`: reading the attribute, `ELSQL031` to `ELSQL034`, the check against the snapshot, and the emitted archive file. The model gains the archive table and the retention; the snapshot's column model gains `HasDefault` |
| `tests/Elarion.Tests` | `Sql/SqlArchiveRows.cs` (the records), `Sql/SqlArchiveTablesTests.cs` (the scenarios, abstract over the database), `Sql/PostgreSqlArchiveTablesTests.cs`, `Sql/SqliteArchiveTablesTests.cs`, `Generators/SqlArchiveGeneratorTests.cs`; the registration test asserts the archived mapper |

No sample changes: no sample record has an archive, and no snapshot of a sample changes.

## The texts

`SqlArchiveTexts` takes the live and archive table, three column lists (selected, moved, restored), whether a restore
needs `OVERRIDING SYSTEM VALUE`, the key predicate, the version predicate and the retention, and composes every text
once in its constructor, so a call allocates no string:

- PostgreSQL: `WITH moved AS (DELETE FROM t WHERE <p> RETURNING <moved>) INSERT INTO t_archive (<moved>, archived_at,
  archived_by) SELECT <moved>, @archived_at, @archived_by FROM moved`, and the restore the other way round without
  the stamp. The by-key, by-key-and-version and set-based texts differ only in the predicate; the set-based ones are a
  prefix and a suffix around the caller's SQL.
- Elsewhere: `INSERT INTO t_archive (…) SELECT …, @archived_at, @archived_by FROM t WHERE <p>` followed by
  `DELETE FROM t WHERE <p>`.
- The read: `SELECT <selected>, archived_at, archived_by FROM t_archive WHERE <key> ORDER BY archived_at DESC`.
- The purge: `DELETE FROM t_archive WHERE archived_at < @archived_before`.

The generator decides the lists: moved is every mapped column but `xmin`, `xmax`, `cmin`, `cmax`, `ctid` and
`tableoid`; restored is moved minus a `[SqlGenerated]` column outside the key; `OVERRIDING SYSTEM VALUE` when a key
column is `[SqlGenerated]`. The PostgreSQL text is used only on PostgreSQL, so the clause never reaches SQLite.

## The move

`SqlArchiveStatements.MoveAsync` opens the session's connection, asks `SqlProviderDetection.IsNpgsql` and either runs
the one statement, or runs the copy and, when it copied a row, the delete, both in the session's transaction or in
one it begins and commits itself (rolled back on any exception). The versioned archive runs the move with the key
and version; when nothing moved it asks `ExistsByKey` to tell a conflict from a missing row, as the key statements
do. The parameters are bound by the record's mapper (`BindArchiveParameters`, key and version only) and by
`SqlArchiveStatements.BindStamp`, which binds `archived_by` as text so a null caller has a type.

## What the generator emits

For a record with `[SqlArchive]` and a self-mapping:

- on the mapper: `ArchiveTableName`, the static `Archive` texts and `BindArchiveParameters`;
- on the record: `ISqlArchivableRecord<T>` with its `ArchiveTexts`;
- `{hint}.SqlArchive.g.cs`: `{Type}SqlArchiveStatements` (`ArchiveAsync` by key, by row when versioned,
  `RestoreAsync`, `FindArchivedAsync`, extension methods on `ISqlSession`, so a record without an archive has none of
  them), the record `{Type}Archived({Type}, ArchivedAt, ArchivedBy)` with `Table`, `Select`, an insert text, and
  `Retention` and `PurgeExpiredAsync` when the attribute has a retention, and `{Type}ArchivedSqlMapper`, which reads
  the live mapper's columns by name and the stamp after them;
- in the registration of a public record: the archived mapper.

`ArchiveWhereAsync<T>` and `RestoreWhereAsync<T>` are not generated: they are constrained to
`ISqlArchivableRecord<T>`, and reach the texts through the static abstract member, without reflection.

## The check against the snapshot

`CompleteArchive` runs after `Complete` (records from the schema and the drift check of ADR-0150) and only when the
snapshot is current. It looks up the archive table and compares it with the live table, not the record:
every live column by name, type and nullability (a live primary-key column may be nullable in the archive), no
identity or computed column, the two stamp columns, an own column only when nullable or with a default, no primary or
unique key, not a view. A live column the record does not map is `ELSQL034`, unless the record's `Omit` names it.
Each difference is one diagnostic on the attribute, so a developer sees all of them in one build.

## Tests

- `SqlArchiveTablesTests` holds the spec's scenarios once; the PostgreSQL class runs them on a Testcontainers
  database whose archive tables are created with `LIKE` as the documentation shows, the SQLite class on a database
  file with foreign keys on. Each test uses fresh keys, so the two clocks of database and test are never compared:
  the stamp is the test's own value, read back.
- The xmin scenario is only in the PostgreSQL class.
- `SqlArchiveGeneratorTests` covers the emitted texts and names, the column lists, `ELSQL031` to `ELSQL034` (one
  theory row per reason), a stale snapshot, and the calls that do and do not compile.

## Decisions taken while building

- The stamp columns are fixed names, `archived_at` and `archived_by`; ADR-0155 records why.
- `RetentionDays` is an `int` on the attribute, because an attribute argument cannot be a `TimeSpan`.
- The archived record's mapper reads the live columns by name, so an archive created with `LIKE` and the stamp after
  the live columns, and one with the columns in another order, read the same.
- An archive table name that is quoted gets the suffix inside the quotes; one with a schema gets it on its last part.

## Relies on

[ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md),
[ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md),
[ADR-0155](../docs/decisions/0155-a-deleted-row-moves-to-an-archive-table.md).
