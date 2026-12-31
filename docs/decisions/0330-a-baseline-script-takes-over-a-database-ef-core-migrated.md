---
type: Architecture Decision Record
title: "ADR-0330: A baseline script takes over a database that EF Core migrated"
description: "A baseline script names the EF Core migrations it stands for. A database without a migration history in which EF Core's own history lists exactly these is recorded as being at the script's version; any difference is refused by name. So an application leaves EF Core's migrations in one release."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-31T12:00:00Z }
status: stable
---
# ADR-0330: A baseline script takes over a database that EF Core migrated

- Status: Accepted
- Date: 2026-12-31
- Amends: [ADR-0139](0139-a-new-database-starts-from-a-baseline-script.md) (its point 3, "it runs on an empty history and
  nowhere else"), [ADR-0057](0057-postgresql-sql-migration-runner.md) (`BaselineAsync` is no longer the only way to mark an
  existing schema)
- Related: [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (core knows EF Core by name only),
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md), [spec 0012](../../specs/0012-baseline-scripts.md)

## Context

An application leaves EF Core's migrations with a [baseline script](../../GLOSSARY.md) at the version of its last EF Core
migration (ADR-0139). A deployed database skips the script because the migration plan has a history there. It has one only when
the application ran its EF Core migrations through the plan. An application that calls `Database.MigrateAsync()` has none, and
the script then fails with "already exists".

There were two ways around it. The application ships a release in between, which only runs the old migrations through the plan
and has to reach every database before the next one. Or somebody runs `db baseline <version>` on every database by hand. That
command believes what it is told: on a database that missed the last two migrations it marks them as done, nothing ever runs
them, and the first statement on a missing column finds out.

The information is there. EF Core keeps the ids of the migrations it ran in `__EFMigrationsHistory`. What is missing after the
migration classes are deleted is the list to compare them with.

## Decision

1. **A baseline script names the EF Core migrations it stands for**, one line each at its top:
   `-- elarion: ef-migration 20260901000300_RequireSlug`. `db dump` writes the lines from the steps of the plan. The list is in
   the file that depends on it, is reviewed with it, and needs no option and no migration class.
2. **A database without a migration history that EF Core brought to exactly this list is taken over.** The runner records the
   script as a `baseline` row without running it, then runs the steps above it. This is a check and not a guess, which is why
   it needs no switch: the same database failed before.
3. **Any difference is refused before a step runs, and named.** A listed migration that EF Core did not run would be skipped for
   good. An id the script does not know means a newer release, combined migrations or another application's, and only a person
   can tell which. `db status` says the same.
4. **Ids count for every stream together.** The contexts of an application share one table. An id that another stream's script or
   step names is accounted for, and a stream none of whose ids is there is new to the database, such as a module added in the
   same release.
5. **While the plan still holds the missing migrations as steps, they run.** An application that keeps its EF Core migrations and
   has the script for new databases deploys new migrations as before.
6. **`db dump` names no migration when the script also stands for a script or a code step.** EF Core's history says nothing about
   those. Such an application ran the plan, so its databases have a history.
7. **Only the default table is read**: `__EFMigrationsHistory` where the connection points, with the column `MigrationId` or, from
   a context with snake_case names, `migration_id`. Elsewhere `db baseline` remains the way.

Core reads the table with SQL and references nothing of EF Core. A database that has a history costs no statement.

## Consequences

- An application goes from `Database.MigrateAsync()` to the SQL session in one release: the takeover, the tables of the stores
  and its own script run in one start.
- Every database must have run the last EF Core migration before that release. One that did not is refused and needs the last
  release with the migrations first.
- The run is not one transaction. Each step commits by itself, so when the application's script fails, the stores' streams have
  taken their tables over already. A backup before the start is part of the move.
- A database whose EF Core migrations were combined at some time still lists the old ids and is refused. `db baseline` takes it
  over once somebody has looked.
- The ids say which migrations ran, not that nobody changed the schema since. `db status` against the schema snapshot finds that.
- An `IMigrationSession` of another provider finds no ids until it implements `FindEntityFrameworkMigrationsAsync`, and behaves as
  before.

## Rejected alternatives

- **Keep the release in between.** It works, but every application needs one more release that reaches every database, and one
  database that skips it fails in the next.
- **Extend `db baseline`.** It marks one database, by hand, and checks nothing. Checking there would still leave a command per
  database between stopping the old version and starting the new one.
- **Keep the migration classes and the EF Core step source for the check.** They are what the application wants to delete, and
  they keep EF Core in it.
- **An option that names the last EF Core migration** (`options.AdoptEntityFramework("…")`). It sits beside the script and can
  disagree with it, and the newest id alone does not show a migration that is missing in the middle.
- **Compare only the newest id.** A migration merged late has an older timestamp, so a database can have the newest and lack
  one before it.
- **Compare the schema with the script's.** It needs a second database at every start, and a harmless difference, such as an
  index added by hand, would stop the application.
- **Ignore ids the script does not know**, as EF Core does. A database that a newer release migrated would be taken for the
  older state.
- **Baseline any database that has tables but no history** (`baselineOnMigrate`), which ADR-0057 rejects. That marks a schema
  nobody checked; this stays rejected.
