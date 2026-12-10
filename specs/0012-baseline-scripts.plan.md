---
type: Plan
title: "Plan 0012: baseline scripts"
description: "How spec 0012 is built: discovery of B scripts, their place in the step catalog and the plan, the guard for a database that is too far behind, the session reset and the dump tools' output on PostgreSQL and SQLite, the documentation and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T15:00:00Z }
status: draft
---
# Plan 0012: baseline scripts

How [spec 0012](0012-baseline-scripts.md) is built. The decision and its rejected alternatives are in
[ADR-0139](../docs/decisions/0139-a-new-database-starts-from-a-baseline-script.md). Built on 2026-12-06
(steps 2 to 6). Step 1, the spike, ran first; what it found is the last section of this plan and has been worked
into the sections above it.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Migrations` | `MigrationScriptDiscovery` recognises the `B` prefix; `ScriptMigrationStep` knows that it is a baseline script; `MigrationStepCatalog` keeps baseline scripts apart from the versioned steps; `MigrationPlan.Build` chooses the baseline script and applies the guard; `MigrationRunner` runs it first and writes its row |
| `src/Elarion.Sql.PostgreSql` | the session runs a baseline script without `pg_dump`'s two client lines, with its `CREATE SCHEMA` made tolerant, and resets its settings afterwards |
| `src/Elarion.Sql.Sqlite` | nothing |
| `src/Elarion.Migrations.EntityFrameworkCore` | nothing; the way off EF is the absence of its step source |
| `tests/Elarion.Tests/Migrations` | the tests below, and baseline scripts as embedded resources under `Scripts` and `SqliteScripts` |
| `docs/capabilities/migrations.mdx` | the sections listed under "Documentation" |

## Discovery and the catalog

- `MigrationScriptDiscovery` parses `B{version}__{description}.sql` as it parses `V`: the same version syntax, the
  same checksum over normalised content, the same leading comment block. A `no-transaction` directive in a
  baseline script is a validation error (FR-008). Today every `.sql` resource must be a `V` or an `R` script; the
  `B` prefix joins that list, so an unknown prefix still fails.
- The step carries `IsBaseline`. Its `Kind` stays `sql`: the history's `kind` column says what ran, the
  `outcome` column says `baseline`.
- `MigrationStepCatalog` keeps a third list, `Baselines`, ordered by version. The duplicate-version check of the
  one version space runs over versioned steps only (FR-002, first half); a second check runs over the baseline
  scripts among themselves (FR-002, second half).

## The plan

`MigrationPlan.Build(steps, history)` decides, in this order:

1. **History empty and at least one baseline script**: the baseline script with the highest version becomes
   `PendingBaseline`, and its version is treated as `baseline` in the loop that already skips versions at or
   below an explicit baseline. Nothing else changes in the loop (FR-003, FR-005, FR-006).
2. **History not empty**: no baseline script is pending (FR-007). The guard (FR-011): let `maxKnown` be the
   highest recorded version and `newestBaseline` the highest baseline script's version. When
   `maxKnown < newestBaseline` and `steps.Versioned` holds no step with `maxKnown < version <= newestBaseline`,
   the plan gets an error. The loop's existing handling of recorded rows is unchanged; a recorded row without a
   planned step is already ignored (FR-009).
3. The checksum comparison already applies to rows with the outcome `applied` only, so a baseline row is never
   compared (FR-010). A test pins it.

`GetPendingAsync` lists `PendingBaseline` first, then what it lists today (FR-012). `ValidateAsync` reports the
guard's error and the discovery errors.

`BaselineAsync` keeps writing its row of kind `baseline`. After it the history is not empty, so no baseline
script runs (FR-017).

## The runner

- The runner executes `PendingBaseline` before any other step, in its own transaction, and writes its history
  row in that transaction: kind `sql`, outcome `baseline`, the script's version, file name, description and
  checksum (FR-004). A failure rolls back both, and the history stays empty (spec scenario "its statements
  fail").
- The step's row takes `installed_rank` 1, as the row of `BaselineAsync` does.
- After the baseline script the provider restores the session (FR-015, below).

## PostgreSQL: what `pg_dump` writes

The documented command:

```bash
pg_dump --schema-only --no-owner --no-privileges \
  --exclude-table='*.elarion_schema_history' --exclude-table='*."__EFMigrationsHistory"' \
  --file=B20261201120000__baseline.sql "$DATABASE_URL"
```

It dumps the whole database, which is one application's schema: in `public`, or in the schema of the provider
registration. Each part of it is there for a reason the spike showed:

- `--exclude-table` keeps the plan's history table out, since the runner creates it before the script runs, and
  EF Core's table out of a script that is meant to leave EF behind. The pattern needs `*.`: without a schema it
  matches only tables on the dumping session's search path, so a history table in a schema `app` stayed in the
  dump. An application that wants `__EFMigrationsHistory` on new databases too removes the second flag.
- No `--schema`. A dump limited to one schema leaves out the extensions its tables use (`citext` in the spike),
  and the script fails on a new database. A database that holds several schemas dumps one with
  `--schema=<name> --extension=<name>` for each extension; the spike ran that form as well.
- `--no-owner` and `--no-privileges` keep out `ALTER … OWNER TO` and `GRANT` for roles the new database may not
  have.

The runner handles three things in what `pg_dump` writes, so that the developer adds the file unchanged (FR-013):

- **`\restrict <key>` and `\unrestrict <key>`**, the first and the last line that is not a comment, written by
  `pg_dump` of PostgreSQL 17.12 and 18.7; which earlier minor releases write them was not checked. They are `psql` meta-commands; the server
  answers `42601`, a syntax error, at the first one. The runner removes these two lines before it sends the
  script. Any other line that starts with a backslash is a validation error naming the line, so a dump in another
  format fails at validation and not half-way. The key is random, so two dumps of one schema differ; the recorded
  checksum is computed over the file as it is.
- **`CREATE SCHEMA <name>;`**, which a dump of a database whose objects live in a schema other than `public`
  contains (and a dump with `--schema=public` too). The runner has created that schema already, so the statement
  fails with `42P06`. The runner sends it as `CREATE SCHEMA IF NOT EXISTS <name>;`. It rewrites only a line that
  is exactly `pg_dump`'s form, `CREATE SCHEMA` followed by one name and a semicolon.
- **The session's settings.** The dump sets `statement_timeout`, `lock_timeout`, `check_function_bodies` and
  others with `SET`, and the search path with `SELECT pg_catalog.set_config('search_path', '', false)`. All of
  them outlive the transaction. With the empty search path a later step failed (`3F000`, no schema selected to
  create in) and a repeatable script did not find its tables (`42P01`). After the baseline script the session runs
  `RESET ALL`, which returned the search path to the connection's own (`"$user", public`, or `app` from the
  registration) and every other setting with it; the later step and the repeatable script then ran in the right
  schema (FR-015). It is not run after other steps, whose behaviour stays as it is.

The objects are named with their schema. A baseline script therefore belongs to the schema it was dumped from
(ADR-0139, consequences); the documentation says so.

## SQLite: what the shell writes

The documented command is a query on `sqlite_schema`, run by the SQLite shell:

```bash
sqlite3 app.db "SELECT sql || ';' FROM sqlite_schema WHERE sql IS NOT NULL
  AND name NOT LIKE 'sqlite_%' AND tbl_name NOT IN ('elarion_schema_history', '__EFMigrationsHistory')
  ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 WHEN 'view' THEN 2 ELSE 3 END, rowid" \
  > B20261201120000__baseline.sql
```

The runner needs no change for it (FR-014). The shell's `.schema`, with or without `--nosys`, cannot leave the
plan's history table out, and its output failed on the history table's own index. The filter is on `tbl_name`,
so that an index of an excluded table goes too; a filter on `name` left that index in. `name NOT LIKE 'sqlite_%'`
leaves out `sqlite_sequence`, which SQLite creates itself with the first `AUTOINCREMENT` table, and the indexes
SQLite creates for `UNIQUE` and `PRIMARY KEY`, which have no `sql`. The order of views does not matter: SQLite does
not resolve a view's tables when the view is created, and a view created before the view it reads worked.

The same query run through `Microsoft.Data.Sqlite` writes the same script without the shell, which is what a
later `db dump` can do on SQLite.

## Order of work

1. **Spike, in `.scratch/`.** Done; the findings are the last section.
2. Discovery and the catalog, with their unit tests.
3. `MigrationPlan.Build` with the guard, with planner tests.
4. The runner and the PostgreSQL session, with integration tests on PostgreSQL and SQLite.
5. The EF scenario as an integration test on PostgreSQL and SQLite: migrate with the EF step source, then with
   the source removed and a baseline script at the last EF version.
6. Documentation and `CHANGELOG.md`.

## Tests

| Spec | Test |
|---|---|
| FR-001, FR-002, FR-008 | `MigrationScriptDiscoveryTests`: a `B` script is found; a `B` and a `V` of one version pass; two `B` of one version fail naming both; `no-transaction` in a `B` fails; a client line other than `\restrict`/`\unrestrict` fails |
| FR-003, FR-005, FR-006, FR-007, FR-011, FR-012 | `MigrationPlannerTests` over a history in memory: empty history picks the newest `B` and skips at or below; a history with rows picks none; the guard fires with the steps deleted and not with them present; pending lists |
| FR-004, FR-010, FR-017 | integration on PostgreSQL and SQLite: the row's outcome, version and checksum; an edited `B` after the run validates; a failing `B` leaves an empty history; `BaselineAsync` then no `B` |
| FR-009 | integration: a database migrated with steps 1 to 3, then a plan with `B3` and without them, validates and runs step 4 |
| FR-013, FR-014, FR-015 | integration: a committed dump of the test schema, written by the documented command in step 1, runs on an empty database; a later unqualified script lands in the registration's schema |
| FR-016 | `MigrationPlanEntityFrameworkTests` and `MigrationPlanEntityFrameworkSqliteTests`: the move off EF on a migrated and on an empty database |
| FR-018 | the NativeAOT sample job of CI publishes a sample that uses the migrations package with warnings as errors; discovery adds no reflection |

## Documentation

- `docs/capabilities/migrations.mdx`: the table of script conventions gains `B{version}__{description}.sql`; a new
  section "Starting a new database from a baseline script" (when to write one, the commands for both databases,
  that old steps may then go, the guard, data that old steps wrote, the schema the dump names); a new section
  "Leaving EF Core migrations" (the three moves, what stays behind, dropping `__EFMigrationsHistory` by a later
  script); the section "Adopting an existing database" says how `BaselineAsync` differs from a baseline script;
  the history table's `outcome` row names the baseline script.
- `docs/capabilities/entity-framework.mdx`, where it points to the migration plan: a link to "Leaving EF Core
  migrations".
- `GLOSSARY.md`: **Baseline script** moves from proposed to current.
- `CHANGELOG.md`: the new kind of script and the guard.
- [The SQL tier as the main path](../docs/sql-tier.md), section 2.6: the items point to this spec.

## What the spike found

Run on 2026-12-06 in `.scratch/spike-0012` (ignored by git): the real runner migrated a source database with four
scripts and a repeatable one; the dump was replayed on a new database the runner had prepared (schema and history
table, nothing else), as one command in one transaction, which is how the PostgreSQL and SQLite sessions run a
transactional script; then a later unqualified `CREATE TABLE` and the repeatable script ran on the same
connection; then the replayed database was dumped again and compared with the source.

- **Databases and tools.** PostgreSQL 17.12 and 18.7 in containers, each dumped by its own `pg_dump`, into
  `public` and into a schema `app` given by `Search Path`; SQLite 3.51.0 through the shell and
  `Microsoft.Data.Sqlite`. PostgreSQL 17 and 18 behaved the same in every case.
- **The schema.** PostgreSQL: the extension `citext`, an enum, a sequence, an identity column, a stored generated
  column, a check, a foreign key, a partial index, a table comment, a PL/pgSQL function and a trigger, a view over
  a view, a materialized view, a repeatable view, `__EFMigrationsHistory`, and a table filled by a script. SQLite:
  `AUTOINCREMENT`, `STRICT`, `WITHOUT ROWID`, a stored generated column, a partial index, a trigger, a table
  rebuilt by the four-step recipe, a view recreated under a view that reads it, a repeatable view.

| Dump | Replayed as written | With the runner's handling | Schema after replay |
|---|---|---|---|
| PostgreSQL, whole database, `public` | `42601` at `\restrict` | runs; later step and repeatable in `public` after `RESET ALL`, failing (`3F000`, `42P01`) without it | equal to the source |
| PostgreSQL, whole database, `app` | `42601`; without the two lines, `42P06` at `CREATE SCHEMA app` | runs; later step and repeatable in `app` | equal to the source |
| PostgreSQL, `--schema` without `--extension` | the extension is missing from the dump | not replayed | — |
| PostgreSQL, `--schema=<name> --extension=citext` | `42601`; then `42P06`, also for `public` | runs | equal to the source |
| PostgreSQL, unqualified `--exclude-table` in `app` | the history table and its index are in the dump; `42P07` | not usable | — |
| SQLite, the query on `sqlite_schema` by `tbl_name` | runs | nothing to handle | equal to the source |
| SQLite, the same query by `name` | the history table's index is in it; fails | not usable | — |
| SQLite, `.schema` and `.schema --nosys` | the history table is in it; fails | not usable | — |

Also found:

- **The data of old steps is not in a schema dump**, as expected: the rows a script inserted into `roles` were not
  in any dump. The documentation's paragraph on required data stands.
- **A repeatable script runs again after a baseline script**, because a new database has no row for it. A
  repeatable view that the dump already holds was replaced without an error on both databases; that is what
  repeatables are written for.
- **Two dumps of one schema differ** in the `\restrict` key and in the `-- Dumped by` comment. Nothing compares a
  baseline script's checksum (FR-010), so this costs nothing.

