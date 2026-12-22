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
- Amended by: [ADR-0250](0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md) (`CopyInAsync` takes an
  `IAsyncEnumerable<T>` as well)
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

## Amendment (2026-12-21): a table under row-level security gets a staged copy

PostgreSQL refuses `COPY … FROM` on a table whose row-level security applies to the current role (`ERROR: COPY FROM
not supported with row-level security`, SQLSTATE `0A000`; seen on 16, 17 and 18). That is every table of a
`[SqlTenantScoped]` record under `EnforceTenantRows()` ([ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md)): its
policy is forced, and the application's login is no superuser and has no `BYPASSRLS`, which the login check asks for.
So `CopyInAsync` failed on exactly the tables whose isolation the policy exists for. The tests did not see it: the
tenant tests that copy ran as the container's superuser on tables without the policy.

1. **The copy asks first.** Before it copies, `CopyInAsync` runs `SELECT row_security_active('table')`, the
   database's own answer to whether a policy applies to this role on this table: false for a superuser, a `BYPASSRLS`
   login, the owner of a table whose policy is not forced, and a table without row-level security. Those keep the
   direct copy.
2. **When it applies, the rows are staged.** `DROP TABLE IF EXISTS pg_temp.elarion_copy_in; CREATE TEMPORARY TABLE
   elarion_copy_in ON COMMIT DROP AS SELECT <columns> FROM table WITH NO DATA` in one command (the copied columns with
   their types, no constraints; the drop clears a staging table an earlier copy left in a transaction that went on, as
   a cancellation between two of its statements can, at the cost of a notice), the same binary COPY into
   `pg_temp.elarion_copy_in`, one `INSERT INTO table (<columns>) SELECT <columns> FROM pg_temp.elarion_copy_in`, which
   the policy's `WITH CHECK` sees row by row and which applies the table's constraints, triggers and the defaults of the
   columns left out, then `DROP TABLE`, so a second copy in the same transaction stages again. The answer is the rows
   the move stored, as a direct COPY answers: a `BEFORE INSERT` trigger that skips a row makes it fewer than the rows
   sent. The temporary table needs a transaction: the session's when a unit of work is open, else one the copy opens
   and commits, or rolls back on a failure. The tenant stamp writes each row's tenant during the copy into the staging
   table as before, so a row of another tenant still throws `TenantScopeViolationException` before anything reaches the
   table; a row the policy refuses fails the move with SQLSTATE `42501`, and no row of the copy is stored.
3. **The seam.** `SqlCopyIn<T>` gains `Staging` (a `SqlCopyStaging` with the statement texts, built from the table and
   the copied columns) and `CopyStagedAsync`; the generator emits both and a second COPY text, `CopyInStaged`, built
   from `SqlCopyStaging.Table` so the staging table's name has one source.
   `Elarion.Sql` runs the staging statements over `DbConnection`, so it stays Npgsql-free.

The cost is one round trip on every copy on PostgreSQL, and under row-level security a transaction of its own when
none is open, three more statements and the second write of the rows inside the database. The login needs the
`TEMPORARY` privilege on the database, which `PUBLIC` holds unless it was revoked.

Measured with `PostgreSqlSqlCopyInBenchmarks` (`--filter "*SqlCopyIn*"`), which gained a 10-row case and
`CopyInUnderAPolicy`: the same rows as a `NOSUPERUSER NOBYPASSRLS` login into a table with a forced policy. Before
(`48157c87`) and after, medians of ten loads, Apple M4 Pro, .NET 11, PostgreSQL 17 in Docker on the same machine,
2026-12-21. The machine was loaded (load average about 19), so the times of the two runs differ by more than the
change, as the hand-written importer, which did not change, shows; the allocations are exact.

| Rows | `CopyIn` before / after | `CopyInUnderAPolicy` | Hand-written importer before / after | `CopyIn` allocated before / after |
| ---: | ---: | ---: | ---: | ---: |
| 10 | 0.95 / 1.16 ms | 3.43 ms | 0.96 / 0.75 ms | 3.68 / 5.99 KB |
| 1,000 | 7.77 / 4.10 ms | 7.92 ms | 3.94 / 5.25 ms | 51.3 / 52.0 KB |
| 10,000 | 24.3 / 12.2 ms | 16.7 ms | 15.2 / 11.9 ms | 472.9 / 474.0 KB |

The direct copy pays the check: 2.3 KB more per call and one round trip, which shows at ten rows (0.4 ms over the
hand-written importer in the same run, none before) and not above the noise at thousands. The staged copy costs about
40 % more than the direct one at 10,000 rows and is still faster than `InsertManyAsync` (21.0 ms in the same run); at
ten rows its fixed cost (the transaction, the temporary table's catalog entries, three statements) dominates. A copy is
the call for thousands of rows; tens of rows belong to `InsertManyAsync`, which needs no check. If the round trip
matters for small copies, the revisable step is to remember the answer per login and table for the life of the
connection, which a `SET ROLE` or a policy changed while the connection lives would make wrong, so it is not done now.

### Rejected alternatives

- **Falling back to `InsertManyAsync` when row-level security applies.** Simplest, and its statement over arrays is
  checked by the policy, but it gives up the copy's speed and allocation on the tables where an application is most
  likely to load tenant data in bulk.
- **Staging every tenant-scoped record without asking.** Saves the round trip, but makes the superuser and owner paths
  pay for staging they do not need, and misses a table whose row-level security is the application's own policy, not
  ADR-0190's.
- **Catching the refusal and retrying staged.** The rows are an `IEnumerable<T>` that may be enumerable once, and the
  refusal aborts the session's transaction, so there is nothing to retry in.
- **`CREATE TEMPORARY TABLE … (LIKE table)`.** Copies every column and its `NOT NULL` constraints, including the
  `[SqlGenerated]` columns the copy leaves out, which then fail as null in the staging table.
