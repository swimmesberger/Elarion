---
type: Architecture Decision Record
title: "ADR-0174: Binary COPY on the SQL session"
description: "CopyInAsync(rows) on the SQL session writes a record's rows with PostgreSQL's binary COPY inside the session's transaction, through a writer the generator emits under the Npgsql provider (one typed NpgsqlBinaryImporter write per column that is not [SqlGenerated], with the type the parameter binds with, else the snapshot column's type); SqlCopyIn<T> keeps Elarion.Sql Npgsql-free through a static virtual ISqlRecord<T>.CopyIn; another provider or a record without a writer falls back to the batched insert; no conflict staging. Supersedes ADR-0068."
status: stable
---
# ADR-0174: Binary COPY on the SQL session

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Supersedes: [ADR-0068](0068-aot-sql-binary-copy.md)
- Related: [ADR-0051](0051-postgresql-bulk-insert.md) (the EF tier's COPY),
  [ADR-0058](0058-aot-sql-row-mapping.md) (the generated mapper),
  [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot whose column
  types the writer uses), [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

The SQL tier's only way to write many rows is `InsertManyAsync`: one command per row in one transaction, each a round
trip. PostgreSQL's binary `COPY … FROM STDIN` ingests the same rows an order of magnitude faster, and the EF tier has
it since [ADR-0051](0051-postgresql-bulk-insert.md), through expression trees compiled at run time that the
NativeAOT tier cannot use. [ADR-0068](0068-aot-sql-binary-copy.md)
proposed a generated writer, an `INpgsqlCopyRecord<T>` interface in `Elarion.Sql.PostgreSql`, the verb
`ExecuteInsertAsync` and conflict handling through a staging table; it was never built.

Two facts shape the writer. Binary COPY sends each value's bytes as they are and the server reads them with the
column type's receive function, so an `int` written to a `bigint` column breaks the stream ("insufficient data left
in message") and the connection with it; the value must be written with the column's type. And the generator already
knows each column's provider value and the parameter type it binds with, and since ADR-0150 the column's type in the
schema snapshot.

## Decision

1. **`CopyInAsync(rows)` on the SQL session.** An extension on `ISqlStatementSession` in `Elarion.Sql`, beside
   `InsertManyAsync`: it runs on the session's connection, joins its transaction (COPY is a statement of the
   connection's transaction), streams the rows as they are enumerated, and answers the number of rows written. A
   failure rolls the whole copy back. The name says the direction and the mechanism; `ExecuteInsertAsync` is the EF
   tier's verb for a different shape (options, conflict handling).
2. **The writer is generated, the seam is provider-neutral.** `SqlCopyIn<T>` in `Elarion.Sql` is an abstract writer over
   `DbConnection` (`CanCopy`, `CopyAsync`), and `ISqlRecord<T>` gains `static virtual SqlCopyIn<TSelf>? CopyIn => null`.
   Under `[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]` the generator implements it: the mapper gets the
   `COPY` text of every column that is not `[SqlGenerated]`, a writer that casts to `NpgsqlConnection`, and
   `CopyRowsAsync`, one `importer.WriteAsync(value, type)` per column with the same provider conversion the
   parameters use (enums, converters, JSON, arrays, flattened value objects) and `WriteNullAsync` for a null. No
   reflection, no expression trees; the generated code references Npgsql only in an assembly that already does.
3. **The type of each value.** The type the column's parameter binds with (`[SqlColumn(TypeName)]`, `jsonb`, `xid`),
   else the column's type in a PostgreSQL schema snapshot (`int8`, `_int4`, an enum's name), else none, and Npgsql
   writes the value's default type. Without a snapshot a property whose type differs from its column's fails at the
   first row; the drift check already reports most such pairs.
4. **The batched insert is the fallback.** A record without a writer (generated without the Npgsql provider) or a
   connection that is not PostgreSQL's (SQLite, also under the Npgsql provider) gets `InsertManyAsync`'s behavior: one
   command per row in one transaction. The caller writes the same call on both databases.
5. **No conflict handling.** A row that violates a constraint fails the copy; there is no staging table and no merge.
   An upsert of many rows is a statement of its own and out of scope; a unique violation is never a declared error
   here (ADR-0173). `IEnumerable<T>` only; an `IAsyncEnumerable<T>` overload can follow when a caller needs it.

## Rejected alternatives

- **ADR-0068's interface in `Elarion.Sql.PostgreSql` with a compile-time constraint**: a record compiled without the
  Npgsql provider could not call the verb, so an application that runs its tests on SQLite would need two code paths.
  The static virtual member gives the fallback and keeps core Npgsql-free.
- **The CLR type's default PostgreSQL type for every value**: breaks on every `int` property of an `int8` column and
  every `string` of an enum column with a type name; the snapshot knows the column's type.
- **Boxing every value and writing `object`**: one allocation per value on the path whose point is throughput; the
  typed write costs nothing more to generate.
- **Conflict staging (`DoNothing`, `Update`) now**: a temporary table per call and a merge statement whose semantics
  differ from a plain copy; nothing in scope needs it.

## Consequences

- A handler or job copies thousands of rows in one statement; the measured numbers are on the
  [SQL mapping](../capabilities/sql-mapping.mdx#copy-many-rows) page.
- `InsertManyAsync` stays the convenience for tens of rows and for `sqlSuffix` clauses; its documentation points to
  `CopyInAsync` instead of the EF package.
- The generated mapper of a record under the Npgsql provider grows by the COPY text, a writer and one method.
- A command listener does not see a copy: COPY is not a `DbCommand`.
