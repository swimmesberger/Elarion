---
type: Research note
title: "Schema migration workflows: Flyway, Rails, Laravel, Prisma and Drizzle from first migration to production"
description: "What Flyway, Rails, Laravel, Prisma, Drizzle Kit and EF Core ship for each step from writing a migration to running it in production and adopting an existing database, which checks run before a migration, and where the migration command runs, with the edition and version each statement depends on."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T12:00:00Z }
status: draft
---
# Schema migration workflows: Flyway, Rails, Laravel, Prisma and Drizzle from first migration to production

Scope: what a complete migration story contains, from "I need a column" to "it runs in production", and how an
existing database adopts a migration tool. The note reads Flyway, Rails, Laravel, Prisma Migrate and Drizzle Kit
in depth, and EF Core, Django, `strong_migrations` and `squawk` where a question needs them. It is input for a
judgement of a migration runner and decides nothing.

It builds on [Data-layer choices in other frameworks](2026-12-05-data-layer-choices-in-other-frameworks.md),
which already covers, for Rails, Laravel, Django, EF Core, Ecto, sqlx, sqlc, Prisma and Drizzle: where the schema
truth lives, what the name-based and model-based generators derive, schema dumps and snapshots, test databases,
seeds and the single command line (its sections 1, 4, 5 and 9). This note does not repeat those points; it links
them where they matter.

Method: primary sources only, all read on 2026-12-06: official documentation sites, and the first-party
repositories the documentation is built from or the code is published in. Each claim carries the key of its
source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note,
not a statement of a source. "Could not verify" lists what was looked for and not confirmed.

Versions read:

- **Flyway**: the Redgate documentation as published in November 2026. The command reference was last updated
  19 November 2026, the feature summary 2 November 2026; neither page names an engine version. Source code on the
  `main` branch of `flyway/flyway`. Edition statements (Community, Teams, Enterprise) are those of these pages.
- **Rails** 8.1 (`8-1-stable`), **Laravel** 13.x (docs and framework), **Django** 6.1, **EF Core** documentation
  on `main`.
- **Next.js** documentation index for 16.5.0.
- **Prisma**: the Prisma ORM 7 documentation. Prisma ORM 8 is a release candidate that replaces the `migrate`
  commands; its upgrade page is summarised once in section 4.
- **Drizzle**: the documentation states no version on the pages read (a banner links a `v1.0.0-beta.2` release
  of the ORM); the runtime migrator was read on the `main` branch of `drizzle-team/drizzle-orm`.
- **`strong_migrations`**: README on `master` (it shows checks marked "[unreleased]"). **`squawk`**: README on
  `master` (its pre-commit example pins v2.74.0) and the rule pages on squawkhq.com.

## 1. Flyway

### Migration types and names

| Type | Name | Runs | Edition |
|---|---|---|---|
| Versioned | `V<version>__<description>.sql`; the version is dotted or underscored and sorted numerically; prefix, separator and suffix are settings [fw-versioned] | once, in version order, by `migrate` [fw-migrations] | all [fw-features] |
| Repeatable | `R__<description>.sql` | by `migrate` after all pending versioned migrations, when its checksum changed, in description order [fw-migrations] | all [fw-features] |
| Undo | `U<version>__<description>.sql`, same version as the versioned migration it reverses | by `undo` [fw-migrations] | Teams and Enterprise [fw-features] [fw-commands] |
| Baseline | `B<version>__<description>.sql`, for example `B5__...` is the state after `V5`; prefix set by `baselineMigrationPrefix` [fw-baseline-migrations] | by `migrate`, only on a new environment | all [fw-features] |
| Java migration | a class `V1_2__Another_user` extending `BaseJavaMigration`; version and description come from the class name [fw-java] | like a versioned or repeatable script | all [fw-features] |

- Baseline migrations are a squash mechanism: "Baseline migrations are only used when deploying to new
  environments." On a new environment `migrate` starts at the latest baseline and marks older versioned
  migrations `ignored`; on an environment that already has history the baseline is ignored. They are unrelated to
  the `baseline` command [fw-baseline-migrations].
- Java migrations "by default do not have a checksum" and so take no part in validation's change detection
  [fw-java].
- Each version must be unique. Flyway Desktop adds a timestamp to new versions by default to reduce conflicts
  when several people add migrations [fw-versioned].
- The rule on editing: "It is best practice not to make changes to existing versioned migrations" once they
  reached a permanent downstream environment; roll forward with a new migration instead [fw-versioned].

### Commands and editions

From the command reference [fw-commands] and the check page [fw-check]:

| Command | What it does | Edition |
|---|---|---|
| `init` | creates a project with default configuration and folders | Community |
| `add` | creates an empty migration named after the existing convention; computes the next version from the configured locations; `-type` (versioned, undo, baseline), `-description`, `-version`, `-timestamp`, `-nameOnly` [fw-add] | Community |
| `migrate` | applies pending migrations | Community |
| `info` | lists all migrations with their state (applied, pending, and so on) | Community |
| `validate` | compares the available migrations with the applied ones | Community |
| `repair` | removes failed entries and realigns checksums (below) | Community |
| `baseline` | marks an existing database as migrated up to a version | Community |
| `clean` | drops all objects in the configured schemas; "for development use only" | Community |
| `undo` | reverts the most recently applied versioned migration | Teams |
| `check -code` | code review of the migration scripts (section 6) | all editions |
| `check -dryrun` | writes the script `migrate` would run | Teams |
| `check -changes` | report of what pending migrations change; needs a build environment | Enterprise |
| `check -drift` | report of differences between the target database and the structure its applied migrations produce | Enterprise |
| `diff`, `diffText` | compares a source (schema model, migrations, database, snapshot) with a target | Enterprise |
| `generate` | writes versioned, undo or baseline scripts from a `diff` result | Enterprise |
| `model` | creates or updates a schema model | Enterprise |
| `snapshot` | captures a database's state for later comparison | Enterprise |
| `prepare`, `deploy` | writes and runs a deployment script (state-based deployment) | Enterprise |
| `auth`, `mcp`, `list-engines` | licence flow; an MCP server for coding agents; lists engines | Enterprise, Enterprise, Community |

`check -drift` and `-changes` run in one report; drift runs first [fw-check]. The feature summary limits drift,
changes and generation to "advanced" databases (SQL Server, Oracle, PostgreSQL, MySQL and some others)
[fw-features].

### Configuration that shapes the workflow

| Setting | Default | Effect |
|---|---|---|
| `outOfOrder` | `false` | with 1.0 and 3.0 applied, a new 2.0 is applied instead of ignored [fw-outoforder] |
| `baselineOnMigrate` | `false` | `migrate` on a non-empty schema without a history table first runs `baseline`; the page warns that it removes the guard against migrating the wrong database after a configuration mistake [fw-baselineonmigrate] |
| `validateOnMigrate` | `true` | `migrate` runs `validate` first [fw-validateonmigrate] |
| `cleanDisabled` | `true` | `clean` refuses to run until set to `false` [fw-cleandisabled] |
| `group` | `false` | all pending migrations of one `migrate` in one transaction; only advisable with transactional DDL [fw-group] |
| `mixed` | `false` | allows transactional and non-transactional statements in one migration, which then runs without a transaction; relevant on PostgreSQL, SQL Server and SQLite [fw-mixed] |
| `lockRetryCount` | 50 | retries of the migration lock, once per second; `-1` retries forever [fw-lockretry] |

- **Per-script configuration.** A file `V2__my_script.sql.conf` next to a script sets `executeInTransaction`,
  `encoding` and `placeholderReplacement` for that script (all editions), and `shouldExecute` (Teams) to skip it
  [fw-scriptconf]. A Java migration overrides `canExecuteInTransaction` [fw-tx].
- **Placeholders.** `${name}` in scripts is replaced from configuration, for differences between environments
  [fw-migrations].
- **Callbacks.** SQL or Java hooks on events named after the command: for `migrate` `beforeMigrate`,
  `beforeRepeatables`, `beforeEachMigrate`, `beforeEachMigrateStatement`, `afterEachMigrateStatement`,
  `afterEachMigrateStatementError`, `afterEachMigrate`, `afterEachMigrateError`, `afterMigrate`,
  `afterMigrateApplied`, `afterVersioned`, `afterMigrateError`; the same before/after/error triple for `clean`,
  `info`, `validate`, `baseline`, `repair`, `deploy` and `undo` (the undo events need Teams); and
  `beforeConnect`, `afterConnect`, `beforeCreateSchema` [fw-callbacks]. The feature summary lists callbacks in
  Community as limited [fw-features].

### Failure, `repair` and the history table

- Each migration runs in its own transaction by default; a failure is rolled back where the database allows it,
  and no further migration runs [fw-tx].
- With transactional DDL (the FAQ names PostgreSQL, DB2, Derby, EnterpriseDB and, to a lesser extent, SQL
  Server) the failed migration is rolled back. Without it (the FAQ's example is Oracle, which commits around each
  DDL statement) Flyway marks the migration failed; the developer undoes its partial effects by hand, runs
  `repair`, fixes the script and runs again [fw-faq] [fw-tx].
- A statement that cannot run in a transaction is detected and its migration runs without one, marked
  non-transactional [fw-tx].
- `repair` removes failed entries from the history table (objects they created stay and are cleaned by hand),
  realigns checksums, descriptions and types with the files on disk, and marks migrations whose files are gone as
  deleted, so it needs the same locations as `migrate` [fw-repair].
- `validate` fails on a changed checksum, name or type, on applied versions that no longer resolve locally, and on
  pending versions [fw-validate]. The history page names the states `Failed`, `Failed (Missing)` and
  `Failed (Future)` among others [fw-history].
- History table on PostgreSQL (table name set by `table`, default `flyway_schema_history`): `installed_rank` (int,
  primary key), `version` (varchar 50, null for repeatables), `description`, `type`, `script`, `checksum` (int,
  nullable), `installed_by`, `installed_on` (default `now()`), `execution_time`, `success` (indexed) [fw-pg-db].

### Concurrent `migrate`

- The FAQ says several nodes may migrate at once; Flyway coordinates them with the database's own locking
  [fw-faq].
- On PostgreSQL the lock is a non-blocking `pg_try_advisory_lock` (session level by default, the transactional
  `pg_try_advisory_xact_lock` when `transactionalLock` is set) on a number derived from the word "Flyway", retried
  under `lockRetryCount` [fw-pg-lock] [fw-lockretry]. With the session lock Flyway uses a single connection
  [fw-pg-db].

### Adopting an existing database and squashing

- Adopting: run `baseline` (or `migrate` with `baselineOnMigrate`) on each existing downstream environment; with
  existing scripts, set `baselineVersion` so older scripts are skipped. A greenfield database needs no baseline
  [fw-baselines].
- Downstream environments (test, staging, production) should be in sync first; development may be ahead.
  Otherwise bring them into sync or create several baselines [fw-baselines].
- For shadow and build databases, capture the baseline state either by provisioning (clone, backup) or by a
  baseline script that runs against an empty database [fw-baselines].
- Re-baselining ("squashing"): Flyway will not baseline over an existing history table. The page says to condense
  the current schema into a baseline script, discard the old migrations and baseline onto an empty history table;
  Flyway Desktop has no streamlined support for re-baselining yet [fw-baselines]. Baseline migrations
  (`B`) are the alternative that keeps existing environments' history intact [fw-baseline-migrations].

### Recommended development workflow

- Flyway Desktop: the developer changes a development database, saves the change into a schema model (object
  scripts in source control), and generates the next versioned migration (and optionally an undo) by comparing
  the schema model with a shadow database on which all migrations have been run. The generated script is reviewed
  and edited; some change types are listed as needing extra review [fw-generating].
- A shadow or build database is one Flyway may clean and rebuild: it runs all migrations from empty (or a
  baseline) to show what the database should look like. Desktop reprovisions it only when a checksum changed or a
  run failed; a provisioner (for example Docker) can reset it. One shadow per developer, never shared, never an
  important database [fw-shadow] [fw-generating]. The shadow page is marked Enterprise [fw-shadow]; generation
  is Enterprise in the feature summary [fw-features].

## 2. Laravel, beyond the existing note

The existing note covers `make:migration`'s table guessing, `schema:dump`, `migrate:fresh` in tests, seeding and
`artisan` (its sections 1, 4, 5, 9).

- **`migrate --isolated`.** The docs give the reason: an application deployed to several servers that run
  migrations during deployment should not have two servers migrate at once [laravel-migrations]. The flag takes an atomic lock in the application's cache
  driver, which must be `memcached`, `redis`, `dynamodb`, `database`, `file` or `array`, shared by all servers
  [laravel-migrations]. The lock is named after the command, expires when the command finishes or after one hour
  [laravel-artisan] [laravel-mutex]. A second invocation does not run and "will still exit with a successful exit
  status code" unless a code is given (`--isolated=12`) [laravel-artisan]. So a second server can start while the
  first is still migrating (inferred).
- **Production guard.** Destructive commands ask for confirmation in production; `--force` skips the prompt
  [laravel-migrations]. `migrate` also offers to create a missing SQLite, MySQL or PostgreSQL database, and
  `--graceful` turns a failure into a warning and exit code 0 [laravel-migratecmd].
- **Inspection.** `migrate:status` lists ran and pending migrations; `--pretend` prints the SQL of `migrate` or
  `migrate:rollback` without running it [laravel-migrations].
- **Going back.** `migrate:rollback` reverts the last batch (one `migrate` run), `--step=N` the last N migrations,
  `--batch=N` one batch; `migrate:reset` reverts all; `migrate:refresh` reverts all and migrates again
  (`--seed`, `--step`); `migrate:fresh` drops all tables regardless of their prefix and migrates
  [laravel-migrations].
- **Schema dump.** `schema:dump --prune` writes `database/schema/<connection>-schema.sql` and deletes the
  migration files. On an empty database `migrate` loads the dump first and then runs the migrations newer than it;
  tests on another connection need their own dump (`--database=testing`) [laravel-migrations]. `migrate` loads
  the dump only when no migration is recorded, and `--schema-only` stops after it [laravel-migratecmd].
- **Generator names.** `create_<table>_table` (or `create_<table>`) means a new table; `..._to_<table>_table`,
  `_from_` and `_in_` mean a change to an existing table [laravel-tableguesser].
- **Per-migration switches.** `$connection` picks the connection; `shouldRun()` can skip a migration (the docs'
  example ties it to a feature flag) [laravel-migrations]; `$withinTransaction` (default `true`) wraps the
  migration in a transaction where the database supports it [laravel-migration-class].
- **Events.** `MigrationsStarted`, `MigrationsEnded`, `MigrationStarted`, `MigrationEnded`, `MigrationFailed`,
  `NoPendingMigrations`, `DatabaseRefreshed`, `SchemaDumped`, `SchemaLoaded` [laravel-migrations].
- **Package migrations.** A package calls `publishesMigrations` in its service provider; publishing copies the
  files into `database/migrations` and rewrites their timestamps to the current time [laravel-packages].
- **Deployment.** The deployment page does not mention migrations [laravel-deployment]; the only deployment
  guidance found is the `--isolated` paragraph above.

## 3. Rails, beyond the existing note

The existing note covers the generator's name conventions and `column:type` arguments, `schema.rb` against
`structure.sql`, the test helper and its parallel databases, seeds and `bin/rails` (its sections 1, 4, 5, 9).

- **`db:prepare`** is idempotent: no database, it runs `db:setup` (create, load schema, seed); a database without
  tables, it loads the schema, runs pending migrations, dumps the schema and seeds [rails-migrations]. With
  `schema_migrations` present, the task's source runs the pending migrations, dumps the schema only if one ran,
  and does not seed [rails-dbtasks]. The generated `docker-entrypoint` runs `./bin/rails db:prepare` before
  `./bin/rails server` [rails-entrypoint], so a new Rails application migrates at container start (inferred from
  the template and the task).
- **Status and stepping.** `db:migrate:status` shows each migration as up or down and marks rows without a file as
  `NO FILE`; `db:rollback STEP=n`; `db:migrate:redo STEP=n`; `db:migrate VERSION=` moves up or down to a version;
  `db:migrate:up` and `db:migrate:down VERSION=` run one migration; `db:migrate:reset` replays all migrations,
  `db:reset` rebuilds from the schema file [rails-migrations].
- **Reversible migrations.** `change` is reversed automatically for supported operations; `reversible` with
  `direction.up` and `direction.down` covers the rest inside `change`; `up` and `down` is the older form; `revert`
  undoes an earlier migration or block; `ActiveRecord::IrreversibleMigration` makes a rollback fail on purpose
  [rails-migrations].
- **Transactions.** On databases with transactional DDL each migration runs in a transaction; elsewhere partial
  changes are undone by hand; `disable_ddl_transaction!` turns the wrapper off for statements that cannot run in a
  transaction [rails-migrations].
- **Version stamp.** Subclassing `ActiveRecord::Migration` directly raises an error asking for
  `ActiveRecord::Migration[major.minor]` [rails-migration-rb]. The stamp selects a compatibility layer: "This file
  exists to ensure that old migrations run the same way they did before a Rails upgrade." Examples: a 5.2
  migration keeps datetime columns without the precision default Rails 6 introduced; a 4.2 migration keeps
  nullable timestamps [rails-compat].
- **Advisory lock.** `Migrator#migrate` takes a database advisory lock when the adapter supports it; the lock id is
  a fixed salt times the CRC32 of the database name. If the lock is taken it raises `ConcurrentMigrationError`
  ("Cannot run migrations because another migration process is currently running"); after acquiring it, it reloads
  the applied versions [rails-migration-rb]. `advisory_locks: false` in `database.yml` turns it off, for example
  behind PgBouncer [rails-config].
- **Pending migrations in development.** `config.active_record.migration_error = :page_load` (set in the generated
  `development.rb`, not a framework default) installs a middleware that raises `ActiveRecord::PendingMigrationError`
  on the first request and again only when files in the migration paths change; the error page offers an action that runs
  the pending migrations [rails-config] [rails-migration-rb]. `maintain_test_schema` (default `true`) keeps the
  test database in step with the schema file when tests run [rails-config].
- **Environment guards.** `protected_environments` (default `production`) blocks destructive tasks with
  `ProtectedEnvironmentError` unless `DISABLE_DATABASE_ENVIRONMENT_CHECK=1`; `EnvironmentMismatchError` stops a
  task when the database was last used by another environment, both read from `ar_internal_metadata`
  [rails-migration-rb] [rails-config].
- **Other settings.** `timestamped_migrations` (default `true`, recommended for teams), `dump_schema_after_migration`
  (`false` in the generated `production.rb`), `schema_migrations_table_name` [rails-config].
- **Multiple databases.** Each writer has its own `migrations_paths` folder and schema file; generators take
  `--database`; tasks exist per database (`db:migrate:animals`, `db:migrate:status:primary`); replicas are skipped;
  `database_tasks: false` leaves a database alone [rails-multidb].
- **Engines.** An engine's migrations are copied into the application with `bin/rails <engine>:install:migrations`
  or `railties:install:migrations`; copies get new timestamps after the application's own, and a second run copies
  only new files. `db:migrate SCOPE=<engine>` runs one engine's migrations; `VERSION=0` reverts them
  [rails-engines]. The migrations guide advises keeping copied engine migrations, because reinstalling deleted
  ones may run them again [rails-migrations].
- **Data in migrations.** The guide advises against data migrations in migration files and points to the
  `maintenance_tasks` gem [rails-migrations]; the reasons are in the existing note, section 5.

## 4. The Next.js ecosystem: Prisma Migrate and Drizzle Kit

**Next.js** has no migration feature. Its documentation index for 16.5.0 lists no page on database migrations,
schemas or ORM setup; the only "migration" pages are framework upgrade guides [next-llms] [next-pages-llms]. The
official tutorial creates its tables and sample rows from a `/seed` route and says to drop tables by hand to
re-run it [next-learn-db].

### Prisma Migrate (Prisma ORM 7)

| Command | What it does |
|---|---|
| `migrate dev` | replays the history in a shadow database to detect drift, applies teammates' pending migrations there, generates a migration if the schema changed, applies it to the development database, regenerates the client; prompts for a reset when applied migrations were edited or removed or the database drifted [prisma-devprod] |
| `migrate dev --create-only` | writes the migration without applying it, so it can be edited (renames, triggers, data copies) [prisma-devprod] [prisma-customizing] |
| `migrate deploy` | warns if applied migrations were modified, applies pending ones; no drift check, no reset, no shadow database [prisma-devprod] |
| `migrate reset` | drops or soft-resets the database and reapplies all migrations [prisma-devprod] |
| `migrate status` | compares the folder with `_prisma_migrations`; exit code 1 on unapplied, diverged or failed migrations or no table (since 4.3.0) [prisma-status] |
| `migrate resolve --applied / --rolled-back` | records a migration as applied without running it, or a failed one as rolled back [prisma-patching] |
| `migrate diff` | SQL between two of: empty, a schema file, the migrations folder, a database [prisma-down] [prisma-baselining] |
| `db execute` | runs a SQL file "without interacting with the Prisma migrations table" [prisma-dbexecute] |
| `db push` | brings the database to the schema with no migration files and no history, for prototyping [prisma-prototyping] |

- **Shadow database.** Created and dropped on each `migrate dev` (or a configured `shadowDatabaseUrl` is reset);
  it also lets Prisma evaluate the generated SQL for data loss and warn. It needs `CREATEDB` or superuser on
  PostgreSQL. Not used by `deploy` or `resolve` [prisma-shadow].
- **Development and production.** Development uses `migrate dev`; production uses `migrate deploy`, generally
  from an automated CI/CD pipeline, not from a laptop; on Heroku in the release phase [prisma-devprod]
  [prisma-deploying].
- **Lock.** `migrate deploy`, `migrate dev` and `migrate resolve` take an advisory lock with a fixed 10-second
  timeout; on timeout the command is rerun; `PRISMA_SCHEMA_DISABLE_ADVISORY_LOCK` disables it (since 5.3.0)
  [prisma-devprod].
- **Customising.** A rename is generated as drop and add; the developer replaces it with `RENAME COLUMN` in a
  `--create-only` draft. Data-moving SQL "must be written by hand" [prisma-customizing].
- **Expand and contract** is documented in seven steps: add the new field; deploy code that writes both and reads
  the old; copy data in an empty migration; verify; read the new; stop writing the old; drop the old field in a
  last migration [prisma-customizing].
- **Failed migration in production.** The error is in the `logs` column of `_prisma_migrations`; `deploy` refuses
  to continue until it is resolved. Either mark it `--rolled-back` (after making it idempotent or reverting its
  partial steps by hand), fix it and deploy again, or complete its steps by hand and mark it `--applied`. A hotfix
  made directly in production is drift: mirror it in the schema, generate a migration, and mark it applied on each
  patched database [prisma-patching].
- **Down migrations** are not built in: generate `down.sql` with `migrate diff --from-schema ... --to-migrations`,
  keep it beside the migration, and after a failed up migration run it with `db execute` and mark the migration
  `--rolled-back`. "This requires the use of the `migrate resolve` command, which can only be used on failed
  migrations"; a successful migration is undone with a new migration. Custom SQL (views, triggers) needs a
  hand-written inverse [prisma-down].
- **Squashing.** Two documented cases. Before merge: reset the local migrations folder to `main` and create one
  migration with `migrate dev`. Whole history: delete the folder, create `000000000000_squashed_migrations` from
  `migrate diff --from-empty --to-schema`, and `migrate resolve --applied` it on production. "The production
  database still contains the history of applied migrations in the migrations table." Custom SQL in old
  migrations is lost and must be re-added [prisma-squashing].
- **Prisma ORM 8 (release candidate).** The `migrate` commands are replaced: `db update` (development, with
  `--dry-run`), `migration plan` then `db migrate` (reviewed migration folders; `db migrate` replaces
  `migrate deploy`), `migration status`, `db init`, `db sign` (records that a database matches the schema
  contract) and `db verify`. Prisma ORM 8 never resets a database. Migration folders such as
  `migrations/app/20260911T1030_add_bio` hold a `migration.ts` file. Prisma 7 keeps owning the migrations until
  the upgrade guide's hand-over step [prisma-from-7] [prisma-release-status].

### Drizzle Kit

| Command | What it does [drizzle-kit] |
|---|---|
| `generate` | diffs the TypeScript schema with the last JSON snapshot and writes a folder `<timestamp>_<name>/` with `migration.sql` and `snapshot.json`; prompts for renames when the diff is ambiguous; `--custom` writes an empty migration; `--name` [drizzle-generate] |
| `migrate` | applies the SQL files not yet in the log table (`__drizzle_migrations` in schema `drizzle` by default, both configurable) [drizzle-migrate] |
| `push` | applies the schema directly, no files; `--force` accepts data-loss statements, `--explain` prints the plan [drizzle-push] |
| `pull` | introspects the database into a `schema.ts`; `--init` records the pulled schema as an applied migration so later migrations diff against it [drizzle-pull] |
| `check` | checks the consistency of the migration history, especially useful when several developers change the schema on branches; commutativity checks [drizzle-check] |
| `up` | upgrades stored snapshots when the snapshot format changes [drizzle-up] |
| `export` | prints the schema as SQL DDL [drizzle-kit] |
| `studio` | starts a database browser [drizzle-kit] |

- **Custom migrations** (`generate --custom`) are for DDL the generator does not support and for seed data; custom
  TypeScript migration or seed scripts are not supported yet [drizzle-custom].
- **`push` or `migrate`.** The migrations page lists six options: `pull` (database first); `push`, "the best
  approach for rapid prototyping", which it also reports in production use; `generate` and `migrate`; `generate`
  and `migrate(db)` called at application start, widely used for monoliths, or once during deployment for
  serverless; `generate` and an external tool; `export` and an external tool [drizzle-migrations]. The `push`
  page says it "pairs exceptionally well with blue/green deployment strategy and serverless databases"
  [drizzle-push].
- **Runtime migrator.** `migrate(db, config)` from the driver's `migrator` module reads the migration files and
  calls the dialect's `migrate` [drizzle-np-migrator]. On PostgreSQL it creates the schema and table
  (`id serial`, `hash text`, `created_at bigint`), reads only the latest row, runs every migration whose folder
  timestamp is newer than that row's `created_at`, all in one transaction, and takes no lock
  [drizzle-pg-dialect]. Hashes are stored but not compared, a migration older than the latest applied one never
  runs, and two instances can race (all three inferred from the code).

## 5. Adopting a migration tool on a live database, or leaving an ORM's migrations behind

| Tool | Steps prescribed | Old migrations | Databases that are behind |
|---|---|---|---|
| Flyway [fw-baselines] [fw-baselineonmigrate] | 1. write or capture a baseline script (or provision shadow/build databases from a copy); 2. set `baselineVersion` when scripts exist; 3. run `baseline`, or `migrate` with `baselineOnMigrate`, on every downstream environment | when re-baselining: condense into a baseline script and discard; or add a `B` migration and keep the `V` files for existing environments [fw-baseline-migrations] | bring them into sync with production first, or keep several baselines |
| Prisma [prisma-baselining] | 1. move the old `prisma/migrations` away; 2. create `0_init`; 3. `migrate diff --from-empty --to-schema --script > 0_init/migration.sql`; 4. `migrate resolve --applied 0_init` on each existing database | archived or deleted | not discussed; marking a migration as applied does not check that the database matches it; development databases are reset and replay the full history |
| Drizzle [drizzle-pull] [drizzle-migrations] | `drizzle-kit pull --init` introspects the database into `schema.ts` and records it as the applied first migration; filters limit tables, schemas and extensions | not discussed | not discussed |
| EF Core [ef-managing] | for squashing (the page's section on resetting all migrations): back up; delete the rows of `__EFMigrationsHistory`; delete the Migrations folder; add a new migration and script it; insert one history row for it, since its tables exist | deleted; "any custom migration code" is lost and re-applied by hand | confirm every deployed database is at a known migration before squashing; new databases use the new initial migration |
| EF Core, deployment of mixed states [ef-applying] | `dotnet ef migrations script --idempotent` produces SQL that checks the history table and applies only missing migrations, for databases at different states; not supported by every provider (SQLite) | kept | the idempotent script is the documented answer |
| Rails [rails-migrations] [rails-config] | no adoption procedure; set `schema_format` to `:sql` to dump with `pg_dump`; the schema file, not the migrations, rebuilds a database | may be deleted once the schema file exists; applied rows stay and show as `NO FILE` | not discussed |

- EF Core's migrations pages contain no procedure for starting migrations on a database that already exists; the
  squash procedure is the closest [ef-managing] [ef-mig-index]. Its scaffolding path is in the existing note,
  section 1.
- Django's equivalent is `migrate --fake-initial`, which marks initial migrations applied when their tables exist
  [django-migrations].
- Prisma and Flyway both separate a new environment, which replays a short history, from an existing
  environment, which keeps its history table, and both rely on a command that writes a history row without running the script
  (`migrate resolve --applied`, `baseline`) (inferred from the two procedures).

## 6. Checks that a migration is safe before it runs

| Tool | What it checks | How | Ships enabled |
|---|---|---|---|
| Flyway `check -code` [fw-checkcode] [fw-features] | SQLFluff rules, plus Redgate rules in a bundled SQLFluff (`RG01` drop table, `RG13` truncate, `RG14` drop column, `RG15` create table without primary key, `RG16` drop partition, `RG07` broad grants, `RG08` password and role changes, `RG11` create role, `RG17` no table description) [fw-sqlfluff-rules] | static, on the files in `filesystem:` locations; `check.code.failOnError` fails on error-level violations; later chained verbs still run | Code analysis in all editions; custom and regex rules Enterprise; failing the pipeline Teams (SQLFluff) and Enterprise [fw-features]. The bundled `sqlfluff.cfg` disables all rules by default (search result summary; see Could not verify) |
| Flyway `validate`, `check -drift`, `check -changes` | changed or missing scripts; database differs from its migrations; what pending migrations change | against the database (and a build database for changes) | `validateOnMigrate` default `true`; drift and changes Enterprise [fw-validateonmigrate] [fw-check] |
| `strong_migrations` (Rails) [strong-migrations] | raises on: remove column, change column type, rename column or table, `create_table force:`, auto-increment or stored generated column, foreign key or check constraint, `execute`; on PostgreSQL non-concurrent index, unique or exclusion constraint, `json` column, volatile default, `NOT NULL` on an existing column, enum value and schema renames; on MySQL/MariaDB COPY algorithm, shared/exclusive lock, expression default; best practice: at most three columns in a non-unique index | runs inside the migration, per operation; `safety_assured { }` marks a step safe; `remove_column` always needs it; `execute` and `change_table` are blocked by default | timeouts recommended: `lock_timeout` 10 s, `statement_timeout` 1 h for migrations, `lock_timeout_retries` 3 (experimental); `safe_by_default` rewrites index, foreign key, check and `NOT NULL` additions into the safe form; `start_after` exempts migrations older than the gem; `target_version` matches production's database version; checks off on rollback unless `check_down` |
| `squawk` (PostgreSQL) [squawk-readme] [squawk-rules] | 79 rules on the rules page, for example `require-concurrent-index-creation`, `constraint-missing-not-valid`, `adding-not-nullable-field`, `adding-field-with-default`, `changing-column-type`, `renaming-column`, `ban-drop-column`, `require-lock-timeout`, `require-statement-timeout`, `prefer-bigint-over-int`, `prefer-identity`, `transaction-nesting` | static, on `.sql` files; `--pg-version`, `--assume-in-transaction`, `--exclude`/`--include`, `.squawk.toml`, `-- squawk-ignore` comments; a GitHub action and PR comments | `require-lock-timeout` wants `set lock_timeout` before any DDL in the file [squawk-lock-timeout]; defaults per rule were not read |
| Prisma 7 [prisma-shadow] | data loss in a generated migration | `migrate dev` evaluates the SQL in the shadow database and warns | yes, in development only |
| Drizzle [drizzle-check] [drizzle-push] | consistency and commutativity of the history across branches; data-loss statements in `push` | `check`; `push` asks unless `--force` | `check` is run by hand |
| EF Core [ef-managing] [ef-applying] | a model change without a migration | `migrations has-pending-model-changes` (EF 8); `Migrate` throws on it since EF 9 | yes since EF 9 |

- `squawk` describes itself as "A linter, code formatter, and language server for Postgres migrations & SQL"
  [squawk-readme]. Flyway's and squawk's checks read SQL text and need no database; `strong_migrations` sees the
  Rails DSL calls and cannot inspect raw SQL, which is why it blocks `execute` [strong-migrations].
- Only `strong_migrations` and squawk address lock duration (timeouts, concurrent index builds, `NOT VALID`
  constraints). No migration runner read sets a lock timeout of its own (inferred from the pages read).

## 7. Where the migration command runs

| Tool | Where | Several instances at start |
|---|---|---|
| Rails | `bin/rails db:migrate`, a command of the application; the generated container entrypoint runs `db:prepare` before the server [rails-entrypoint] | advisory lock; a second process fails with `ConcurrentMigrationError` instead of waiting [rails-migration-rb] |
| Laravel | `php artisan migrate`, a command of the application [laravel-migrations] | `--isolated`: a cache lock; the others skip and exit 0 [laravel-artisan] |
| Django | `manage.py migrate`, a command of the project [django-migrations] | the migrations page says nothing on concurrent runs (see Could not verify) |
| Flyway | a separate CLI (and Maven/Gradle plugins and an API) [fw-commands] | database lock with up to 50 one-second retries by default [fw-faq] [fw-lockretry] |
| Prisma | the `prisma` CLI, recommended in CI/CD; the CLI may have to move from dev dependencies to dependencies for platforms that prune them [prisma-deploying] | advisory lock, 10 s timeout, not configurable [prisma-devprod] |
| Drizzle | `drizzle-kit migrate`, or `migrate(db)` inside the application at start [drizzle-migrations] | no lock in the PostgreSQL migrator read [drizzle-pg-dialect] |
| EF Core | `dotnet ef`, a bundle (`efbundle`), a SQL script, or `Migrate()` at start [ef-applying] | since EF 9 a database-wide lock; start-up migration acceptable for simple deployments; a separate step preferred for review, least-privilege credentials and high availability (wording in the existing note, section 5) [ef-applying] |

- EF Core's guidance that applies to every row: "always inspect the generated migrations and test them before
  applying to a production database", with a deployment identity that may change the schema and an application
  identity that may not [ef-applying].
- Only Drizzle and EF Core document running at application start as a normal option; Rails reaches the same place
  through its generated entrypoint; Prisma and Flyway describe a pipeline step (inferred from the rows above).

## What a complete migration story contains

The steps below are the union of what the tools read ship. "Edition" applies to Flyway only.

| Step | Flyway | Rails | Laravel | Prisma 7 | Drizzle Kit | EF Core |
|---|---|---|---|---|---|---|
| 1. Create the next migration file with the right name and version | `add` (Community) | `generate migration` (name and `field:type` infer content) | `make:migration` (name infers table) | `migrate dev [--create-only]` | `generate [--custom]` | `migrations add` |
| 2. Draft its content from a diff | `generate` against a shadow (Enterprise) | no | no | yes, schema against history in a shadow | yes, schema against last snapshot | yes, model against snapshot |
| 3. Apply in development and keep the dev database current | `migrate` | `db:migrate`; page-load error while pending; `db:prepare` | `migrate` | `migrate dev`, reset on drift | `migrate` or `push` | `database update` |
| 4. Show applied and pending | `info` | `db:migrate:status` | `migrate:status` | `migrate status` (non-zero exit) | none listed | `migrations list` |
| 5. Preview the SQL | `check -dryrun` (Teams) | not found | `--pretend` | `migrate diff` | `push --explain`, `export` | `migrations script` |
| 6. Lint for unsafe operations | `check -code` | `strong_migrations` (third party) | not found | data-loss warning | data-loss prompt in `push` | none found |
| 7. Detect edited or missing applied scripts | `validate` on migrate (checksums) | `NO FILE` in status | not found | `deploy` warns on modified | no (hash not compared) | not found |
| 8. Detect drift of the database | `check -drift` (Enterprise) | no | no | `migrate dev` (shadow) | no | model only (`has-pending-model-changes`) |
| 9. Rebuild a development database | `clean` (off by default) + `migrate` | `db:reset`, `db:migrate:reset` | `migrate:fresh`, `migrate:refresh` | `migrate reset` | not listed | `database drop` + `update` |
| 10. Undo | `undo` (Teams) | `down`, `db:rollback` | `down`, `migrate:rollback` | hand-made `down.sql` for failed migrations only | no | `Down`, `database update <earlier>` |
| 11. Recover from a failed migration | `repair` | transaction or by hand | transaction or by hand | `migrate resolve` | one transaction for all pending | not documented beyond bundles |
| 12. Per-migration execution options | `.sql.conf` (`executeInTransaction`, `shouldExecute`) | `disable_ddl_transaction!` | `$withinTransaction`, `shouldRun()`, `$connection` | edit the SQL | edit the SQL | not read |
| 13. Hooks around a run | callbacks per event | not read | events | no | no | not read |
| 14. Deploy step and concurrency | CLI; retrying lock | command or entrypoint; failing lock | command; skipping cache lock | CLI in CI; 10 s lock | CLI or `migrate(db)`; no lock | bundle, script or start; lock |
| 15. Production guard | `cleanDisabled` | protected environments, environment mismatch | confirmation unless `--force` | `deploy` never resets | none found | not read |
| 16. Squash history | `B` migrations; re-baseline | delete old files, load schema file | `schema:dump --prune` | documented procedure | not found | manual reset procedure |
| 17. Adopt an existing database | `baseline`, `baselineOnMigrate` | none prescribed | not read | baselining procedure | `pull --init` | squash procedure, idempotent scripts |
| 18. Migrations shipped by packages or modules | not read | engines copy migrations into the app | packages publish migrations into the app | n/a | n/a | not read |
| 19. Keep old migrations behaving after a framework upgrade | Java migrations without checksum | `Migration[x.y]` | not found | n/a | `up` upgrades snapshots | snapshots (existing note) |

Read across, a complete story has five parts (inferred from the table):

- **Authoring**: a command that names and versions the next file (all six tools), and, in four of six, a draft of
  its content from a diff. Edits are allowed until the migration reaches a shared environment; after that every
  tool says to roll forward.
- **The development loop**: apply, see status, preview SQL, rebuild the database from scratch. Five of six have a
  status command and five of six a rebuild. Rails and Prisma also stop the developer when the database is behind
  (page-load error, `migrate dev` prompt).
- **Checks before production**: checksum validation of applied scripts (Flyway), a non-zero status exit for CI
  (Prisma), lint for locking hazards (Flyway Community, or `strong_migrations` and squawk beside the runner),
  drift detection (Flyway Enterprise, Prisma development only).
- **Running in production**: a separate step in a pipeline is the default advice of Flyway, Prisma and EF Core; a
  lock serialises instances in five of six, with three different behaviours for the loser (wait and retry, fail,
  skip with success). Failure recovery is a command in Flyway (`repair`) and Prisma (`resolve`); elsewhere it is
  the database's transaction or manual work.
- **Life after many migrations**: squashing (five of six document a way, two as a manual procedure), adopting an
  existing database (Flyway, Prisma and Drizzle with a command or recipe; EF Core and Rails without one), and, for
  frameworks with modules or engines, copying module migrations into the application's ordered history (Rails,
  Laravel).

## Could not verify

- **Flyway engine version.** The documentation pages state update dates, not versions. Release numbers seen in
  search results (12.x and 13.x during 2026) came from a reseller's mirror of the release notes, not from Redgate,
  and are not used above.
- **Flyway SQLFluff defaults.** That the bundled `sqlfluff.cfg` disables all rules by default comes from a search
  summary of a Redgate page that was not read in full.
- **Flyway `info` states.** Only the history page's failed states were read; the full list (pending, ignored,
  outdated, superseded and so on) was not confirmed on a fetched page.
- **Flyway default placeholders** (`${flyway:defaultSchema}`, `${flyway:user}`, `${flyway:timestamp}`,
  `${flyway:filename}` and others) appear in search summaries of Redgate pages that were not read.
- **Flyway Java API at application start.** The FAQ says several nodes may migrate at once; the API page and the
  Spring Boot integration were not read.
- **Flyway `ignoreMigrationPatterns`** and its default, which decide how `validate` treats missing and future
  migrations, were not read.
- **Flyway and `CREATE INDEX CONCURRENTLY`.** The transaction page describes automatic detection of statements
  that cannot run in a transaction but does not name this statement.
- **Rails `db:prepare` wording.** The summary of the guide read for this note said that nothing happens when the
  tables exist; the task's source runs pending migrations in that case. The source is followed above; the exact
  guide sentence was not re-read.
- **`migrate:status`-like command in Drizzle Kit.** None is in the command list read; a status view in Drizzle
  Studio was not checked.
- **Prisma 7 transaction per migration**, the full column list of `_prisma_migrations`, and how a failed migration
  differs between PostgreSQL and MySQL: not on the pages read.
- **Which Prisma version `npm install prisma` gets.** Search results from Prisma's site say `prisma@latest`
  installs the Prisma ORM 8 release candidate; no fetched page confirmed it.
- **Prisma ORM 8 release date and GA status.** The release-status page calls it a release candidate and gives no
  date; the shadow-database question in Prisma 8 is not answered by the page read.
- **Django and concurrent `migrate`.** The migrations topic does not mention locking; `django-admin.txt` was not
  read for this note.
- **Laravel migration transactions on PostgreSQL in practice.** Only the `$withinTransaction` property was read,
  not the migrator code that honours it.
- **Squawk rule defaults.** The rules page lists names only; which rules are enabled by default was not read.
- **EF Core per-migration transactions.** The applying page does not state the boundary; provider documentation
  was not read.

## Sources

All accessed 2026-12-06.

[fw-commands]: https://documentation.red-gate.com/fd/reference/commands
[fw-check]: https://documentation.red-gate.com/fd/check-277578869.html
[fw-features]: https://documentation.red-gate.com/fd/feature-summary-165740620.html
[fw-migrations]: https://documentation.red-gate.com/fd/migrations-271585107.html
[fw-versioned]: https://documentation.red-gate.com/fd/versioned-migrations-273973333.html
[fw-baseline-migrations]: https://documentation.red-gate.com/fd/baseline-migrations-273973336.html
[fw-baselines]: https://documentation.red-gate.com/fd/baselines-273973441.html
[fw-java]: https://documentation.red-gate.com/fd/java-based-migrations-273973387.html
[fw-add]: https://documentation.red-gate.com/fd/add-277578864.html
[fw-validate]: https://documentation.red-gate.com/fd/validate-277578898.html
[fw-repair]: https://documentation.red-gate.com/fd/repair-277578892.html
[fw-history]: https://documentation.red-gate.com/fd/flyway-schema-history-table-273973417.html
[fw-faq]: https://documentation.red-gate.com/fd/frequently-asked-questions-277579363.html
[fw-tx]: https://documentation.red-gate.com/fd/migration-transaction-handling-273973399.html
[fw-scriptconf]: https://documentation.red-gate.com/fd/reference/script-configuration
[fw-callbacks]: https://documentation.red-gate.com/fd/reference/callback-events
[fw-outoforder]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-out-of-order-setting
[fw-baselineonmigrate]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-baseline-on-migrate-setting
[fw-validateonmigrate]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-validate-on-migrate-setting
[fw-cleandisabled]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-clean-disabled-setting
[fw-group]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-group-setting
[fw-mixed]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-mixed-setting
[fw-lockretry]: https://documentation.red-gate.com/fd/reference/configuration/flyway-namespace/flyway-lock-retry-count-setting
[fw-shadow]: https://documentation.red-gate.com/fd/shadow-and-build-environments-273973434.html
[fw-generating]: https://documentation.red-gate.com/fd/generating-migrations-138347054.html
[fw-checkcode]: https://documentation.red-gate.com/fd/reference/commands/check/check-code
[fw-sqlfluff-rules]: https://documentation.red-gate.com/fd/replacing-redgate-regex-rules-with-sqlfluff-rules-325423793.html
[fw-pg-db]: https://github.com/flyway/flyway/blob/main/flyway-database/flyway-database-postgresql/src/main/java/org/flywaydb/database/postgresql/PostgreSQLDatabase.java
[fw-pg-lock]: https://github.com/flyway/flyway/blob/main/flyway-database/flyway-database-postgresql/src/main/java/org/flywaydb/database/postgresql/PostgreSQLAdvisoryLockTemplate.java
[laravel-migrations]: https://github.com/laravel/docs/blob/13.x/migrations.md
[laravel-artisan]: https://github.com/laravel/docs/blob/13.x/artisan.md
[laravel-deployment]: https://github.com/laravel/docs/blob/13.x/deployment.md
[laravel-packages]: https://github.com/laravel/docs/blob/13.x/packages.md
[laravel-tableguesser]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Console/Migrations/TableGuesser.php
[laravel-migratecmd]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Console/Migrations/MigrateCommand.php
[laravel-migration-class]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Migrations/Migration.php
[laravel-mutex]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Console/CacheCommandMutex.php
[rails-migrations]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_migrations.md
[rails-config]: https://github.com/rails/rails/blob/8-1-stable/guides/source/configuring.md
[rails-multidb]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_multiple_databases.md
[rails-engines]: https://github.com/rails/rails/blob/8-1-stable/guides/source/engines.md
[rails-migration-rb]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/migration.rb
[rails-compat]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/migration/compatibility.rb
[rails-dbtasks]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/tasks/database_tasks.rb
[rails-entrypoint]: https://github.com/rails/rails/blob/8-1-stable/railties/lib/rails/generators/rails/app/templates/docker-entrypoint.tt
[next-llms]: https://nextjs.org/docs/llms.txt
[next-pages-llms]: https://nextjs.org/docs/pages/llms.txt
[next-learn-db]: https://nextjs.org/learn/dashboard-app/setting-up-your-database
[prisma-devprod]: https://www.prisma.io/docs/orm/prisma-migrate/workflows/development-and-production
[prisma-shadow]: https://www.prisma.io/docs/orm/v7/prisma-migrate/understanding-prisma-migrate/shadow-database
[prisma-status]: https://www.prisma.io/docs/cli/v7/migrate/status
[prisma-dbexecute]: https://www.prisma.io/docs/cli/v7/db/execute
[prisma-baselining]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/baselining
[prisma-squashing]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/squashing-migrations
[prisma-patching]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/patching-and-hotfixing
[prisma-down]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/generating-down-migrations
[prisma-customizing]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/customizing-migrations
[prisma-prototyping]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/prototyping-your-schema
[prisma-deploying]: https://www.prisma.io/docs/orm/v7/prisma-client/deployment/deploy-database-changes-with-prisma-migrate
[prisma-release-status]: https://www.prisma.io/docs/orm/release-status
[prisma-from-7]: https://www.prisma.io/docs/orm/coming-from-prisma-orm-7
[drizzle-kit]: https://orm.drizzle.team/docs/kit-overview
[drizzle-migrations]: https://orm.drizzle.team/docs/migrations
[drizzle-generate]: https://orm.drizzle.team/docs/drizzle-kit-generate
[drizzle-migrate]: https://orm.drizzle.team/docs/drizzle-kit-migrate
[drizzle-push]: https://orm.drizzle.team/docs/drizzle-kit-push
[drizzle-pull]: https://orm.drizzle.team/docs/drizzle-kit-pull
[drizzle-check]: https://orm.drizzle.team/docs/drizzle-kit-check
[drizzle-up]: https://orm.drizzle.team/docs/drizzle-kit-up
[drizzle-custom]: https://orm.drizzle.team/docs/kit-custom-migrations
[drizzle-pg-dialect]: https://github.com/drizzle-team/drizzle-orm/blob/main/drizzle-orm/src/pg-core/dialect.ts
[drizzle-np-migrator]: https://github.com/drizzle-team/drizzle-orm/blob/main/drizzle-orm/src/node-postgres/migrator.ts
[ef-managing]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/managing.md
[ef-applying]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/applying.md
[ef-mig-index]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/index.md
[django-migrations]: https://github.com/django/django/blob/stable/6.1.x/docs/topics/migrations.txt
[strong-migrations]: https://github.com/ankane/strong_migrations/blob/master/README.md
[squawk-readme]: https://github.com/sbdchd/squawk/blob/master/README.md
[squawk-rules]: https://squawkhq.com/docs/rules
[squawk-lock-timeout]: https://squawkhq.com/docs/require-lock-timeout
