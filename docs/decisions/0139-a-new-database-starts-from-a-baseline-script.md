---
type: Architecture Decision Record
title: "ADR-0139: A new database starts from a baseline script"
description: "The migration plan gains a third kind of script, B{version}__name.sql, which runs only on a database with an empty history and stands for every step at or below its version. It lets an application delete old steps, and it is how an application leaves EF Core's migrations without touching a deployed database."
status: stable
---
# ADR-0139: A new database starts from a baseline script

- Status: Accepted
- Date: 2026-12-06
- Amended by: [ADR-0330](0330-a-baseline-script-takes-over-a-database-ef-core-migrated.md) (point 3: a database that only EF Core
  migrated is taken over)
- Amends: [ADR-0081](0081-one-migration-plan.md) (the kinds of step in the one plan, and "one version space")
- Related: [ADR-0057](0057-postgresql-sql-migration-runner.md) (the runner, no repair and no undo),
  [The SQL tier as the main path](../sql-tier.md) (section 2.6),
  [Schema migration workflows](../research/2026-12-06-schema-migration-workflows.md) (sections 1, 5 and the
  table "What a complete migration story contains"),
  [Data-layer choices in other frameworks](../research/2026-12-05-data-layer-choices-in-other-frameworks.md)
  (the schema file, the dump and the snapshot), [spec 0012](../../specs/0012-baseline-scripts.md)

## Context

A database is built by the [migration plan](../capabilities/migrations.mdx) by replaying every step since the
first. That has three costs, and they grow with the application:

- **A new database takes the whole history.** Every test database, every developer's database and every new
  tenant's store runs every step, also the ones that created a table a later step dropped.
- **Old steps can never go.** A step stays in the assembly as long as a new database might need it. A code step
  stays with the types it uses, and an EF Core step keeps `Microsoft.EntityFrameworkCore.Relational` and the
  migrations assembly in the application.
- **An application cannot leave EF Core's migrations.** Its EF migrations are steps of the plan, and they are the
  only description of its schema. The plan refuses a version whose recorded kind changes, so the EF steps cannot
  be replaced by SQL scripts of the same versions. The eight surveyed EF applications hold about 180 of them
  ([The SQL tier as the main path](../sql-tier.md), section 5.1), and the long-term direction is that applications
  move to the SQL tier.

`BaselineAsync` does not help. It marks an existing schema as being at a version; it does not create one.

Every tool read has an answer, in two shapes
([Schema migration workflows](../research/2026-12-06-schema-migration-workflows.md), section 5 and row 16):

- **A file that a new database loads instead of the history.** Rails loads its schema file, Laravel runs its
  schema dump first when no migration has run, and Flyway runs its newest baseline migration (`B5__…`, "the state
  after `V5`") on a new environment and ignores it on one with history, in every edition.
- **A history that is rewritten.** Flyway's re-baselining, Prisma's squash and EF Core's reset delete the old
  migrations, write one new migration, and record it as applied on every deployed database by hand
  (`baseline`, `migrate resolve --applied`, an `INSERT` into `__EFMigrationsHistory`).

## Decision

**A script named `B{version}__{description}.sql` is a baseline script. It runs only on a database whose history
is empty, and it stands for every versioned step at or below its version.**

1. **It is a file of the plan.** It is an embedded resource beside the versioned and repeatable scripts and is
   discovered and validated with them. It is not a second mechanism beside the plan.
2. **It carries the version of the last step it contains.** `B20261201120000__baseline.sql` is the state after
   the step `20261201120000`. Its version may therefore equal a step's version; it is the one exception to "a
   version belongs to one step". Two baseline scripts may not share a version.
3. **It runs on an empty history and nowhere else.** When the history has no rows, the plan runs the baseline
   script with the highest version first, records it as a `baseline` row with its checksum in the same
   transaction, and skips every versioned step of every kind at or below its version, as after `BaselineAsync`.
   Repeatable scripts and the steps above it run as on any database. When the history has rows, no baseline
   script runs: a deployed database keeps its history and never notices the script.
4. **Old steps may be deleted.** The plan already ignores a recorded step that is no longer planned. Once every
   deployed database has run the steps a baseline script stands for, they may leave the assembly.
5. **A database that can no longer be brought up is refused.** When a database's highest recorded version is
   below the newest baseline script's version and the plan holds no versioned step between the two, the steps it
   lacks were deleted. The run and the validation fail and say so, instead of applying newer steps to a schema
   that lacks the older ones.
6. **It is written by the database's own tool.** `pg_dump --schema-only` on PostgreSQL and the SQLite shell's
   schema output, from a database the plan migrated. The plan runs that output unchanged: what the tool writes
   that is not a statement for the server is the plan's to handle, not the developer's to edit away. A baseline
   script is always transactional; `-- elarion: no-transaction` is refused in it.
7. **An application leaves EF Core's migrations in three moves.** It writes a baseline script at the version of
   its last EF migration, removes the EF step source from the plan, and writes every later change as a SQL
   script. A deployed database keeps its `ef` rows and skips the baseline script; a new one runs the baseline
   script and never meets EF. Nothing is converted, and the rule that a version names one kind of step stays.

## Consequences

- A new database costs one script and the steps after it, also in tests and for a new tenant's store.
- An application can delete its old code steps and EF steps, and with the EF steps its dependency on EF Core's
  migrations.
- A baseline script made by `pg_dump` names its objects with their schema. It is bound to the schema it was
  dumped from; a deployment that migrates one plan into several schemas of different names replays the history or
  writes its baseline script by hand.
- The data that old steps wrote is not in a schema dump. Required data goes into the baseline script (a dump of
  those tables' rows) or into a repeatable step.
- A step merged after the dump, with a version at or below the baseline script's, runs on deployed databases and
  is skipped on new ones. Timestamp versions make this rare; the documentation says to dump from a database on
  the main line.
- Changing a baseline script after it ran changes nothing for the databases that ran it, so its checksum is
  recorded and never compared.
- An application that still reads through EF Core after leaving its migrations has two descriptions of its
  schema, EF's model and the scripts, and nothing compares them.
- `db dump`, the command that writes a baseline script, comes with the other commands of
  [The SQL tier as the main path](../sql-tier.md) (section 2.6); until then the documentation gives the tool's
  command line.

## Rejected alternatives

- **Rewrite the history of deployed databases** (Flyway's re-baselining, Prisma's squash, EF Core's reset).
  Rejected: every deployed database needs a hand-made change to its history, at the same moment as the release,
  and a database that missed it fails. A baseline script changes nothing on a deployed database.
- **A schema file loaded by a separate command** (Rails `db:schema:load`, Laravel `schema:dump`). Rejected as a
  second way to build a database beside the plan: it would need its own lock, its own record and its own answer
  to "which steps does it stand for". Flyway's form is the same idea as a step of the plan.
- **Convert EF migrations into SQL scripts of the same versions**, by allowing a recorded `ef` row to be matched
  by a `sql` step. Rejected: it turns about 180 files into 180 others, each a generated script nobody reviews,
  and it weakens the rule that a version names one step forever, which is what makes the history trustworthy.
- **Generate the baseline from the catalog in the framework.** Rejected: `pg_dump` and SQLite's shell already
  write a schema completely, and a generator of DDL would have to follow every object type the databases add.
- **Concatenate the old scripts into one.** Rejected: code steps and EF steps cannot be concatenated, and the
  result replays every dropped table.
- **Run the baseline script on a database with history when it is behind.** Rejected: the script creates what
  exists already. A database that is behind is migrated with the release that still holds its steps.
- **A baseline only for databases without any schema**, detected by looking at the catalog instead of the
  history. Rejected: the history is the plan's one record of what it did, and an existing schema without history
  is the case `BaselineAsync` exists for.
