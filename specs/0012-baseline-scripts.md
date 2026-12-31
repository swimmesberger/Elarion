---
type: Specification
title: "Spec 0012: baseline scripts"
description: "A migration script named B{version}__name.sql builds a new database in one step instead of the whole history, lets an application delete old steps, and is how an application leaves EF Core's migrations without touching a deployed database."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T15:00:00Z }
status: stable
---
# Spec 0012: baseline scripts

This spec changes what the published page [Migrations](../docs/capabilities/migrations.mdx) describes, which is
the baseline: a database is built by running every step of the migration plan since the first; versioned and
repeatable scripts, code steps and EF Core migrations share one version space; `BaselineAsync` marks an existing
schema as being at a version. Why this changes, and what was rejected, is in
[ADR-0139](../docs/decisions/0139-a-new-database-starts-from-a-baseline-script.md).

## Intent

A developer can replace the old steps of a migration plan with one script that holds the schema as it is after
them. A new database runs that script and the steps after it; a deployed database never runs it and does not
notice that the old steps are gone. The developer writes the script with the database's own dump tool and adds
it to the plan unchanged. An application on EF Core uses the same script to stop running EF Core's migrations: it
keeps every deployed database as it is and writes its later changes as SQL scripts.

## User scenarios

### A new database starts from the baseline script (P1)

A developer has a plan with steps up to version 30 and adds `B30__baseline.sql`, dumped from a database the plan
migrated.

- Given a database whose history is empty, when the plan runs, then the baseline script runs first, no versioned
  step at or below version 30 runs, and the steps above 30 and the repeatable scripts run after it.
- Given that database afterwards, when its history is read, then it holds one row for the baseline script with
  the outcome `baseline`, and rows for the steps that ran after it.
- Given a database whose history is empty, when its pending steps are listed, then the list holds the baseline
  script and the steps above 30, and none at or below 30.
- Given two baseline scripts, `B10__…` and `B30__…`, when a database with an empty history is migrated, then
  only `B30__…` runs.

### A deployed database does not notice (P1)

- Given a database that ran steps 1 to 30, when the plan with the baseline script runs, then the baseline script
  does not run and nothing changes.
- Given that database, when the steps 1 to 30 are deleted from the plan and the plan runs, then validation passes
  and the steps above 30 run.
- Given a database that ran the baseline script, when the baseline script is edited and the plan validated, then
  validation passes.

### A database that is too far behind is refused (P1)

- Given a database whose history ends at version 20, and a plan whose steps up to 30 were deleted and replaced by
  `B30__…`, when the plan runs or is validated, then it fails, names the database's version and the baseline
  script, and says that the steps between were deleted; no step runs.
- Given a database whose history ends at version 20, and a plan that still holds the steps 21 to 30 beside
  `B30__…`, when the plan runs, then the steps 21 to 30 and the later steps run.

### The dump runs as written (P1)

- Given a PostgreSQL database the plan migrated, when its schema is dumped with the command the documentation
  gives and the output is added unchanged as a baseline script, then a new database with the same schema name is
  migrated by it without an error, and the steps after it run in the schema they would run in without it.
- Given a SQLite database the plan migrated, when its schema is written with the command the documentation gives
  and the output is added unchanged as a baseline script, then a new database is migrated by it without an error.
- Given a baseline script with the directive `-- elarion: no-transaction`, when the plan is validated, then
  validation fails and names the script.
- Given a baseline script whose statements fail, when the plan runs on a database with an empty history, then
  nothing of it remains and the history stays empty.

### An application leaves EF Core's migrations (P1)

An application runs its EF Core migrations through the plan. Its last EF migration has the version
`20261201120000`.

- Given a deployed database that ran every EF step, when the application adds `B20261201120000__baseline.sql`,
  removes the EF step source from the plan and adds a SQL script with a later version, then the plan runs the new
  script and nothing else, and validation passes.
- Given a database with an empty history, when the same plan runs, then the baseline script and the new script
  run, and no EF Core migration runs.
- Given a deployed database whose history ends at an EF step older than the last one, when the same plan runs,
  then it is refused as in the scenario above.

### A database that only EF Core migrated is taken over (P1)

An application calls `Database.MigrateAsync()`. Its next release has the baseline script `db dump` wrote, a script with a later
version, and no EF Core migration.

- Given a deployed database in which EF Core ran every migration, when the plan runs, then the baseline script is recorded and
  does not run, the later script runs, and the database has the schema of a new one.
- Given a deployed database that lacks the last EF Core migration, when the plan runs or is validated, then it is refused, the
  message names the migration, and no step ran, also none of a store's stream.
- Given a deployed database whose EF Core history holds a migration the script does not name, when the plan runs, then it is
  refused and the message names the migration.
- Given that application with its EF Core migrations still in the plan, when the plan runs on a database that lacks one of them,
  then that migration runs.

### The rules of a version (P2)

- Given a baseline script and a versioned step of the same version, when the plan is validated, then validation
  passes.
- Given two baseline scripts of the same version, when the plan is validated, then validation fails and names
  both.

## Requirements

- **FR-001**: An embedded SQL resource named `B{version}__{description}.sql`, in the scope the plan discovers
  scripts in, MUST be recognised as a baseline script.
- **FR-002**: A baseline script MAY have the version of another step of any kind; two baseline scripts MUST NOT
  have the same version, and validation MUST fail naming both when they do.
- **FR-003**: When the history has no rows, a run MUST execute the baseline script with the highest version
  before any other step, and no other baseline script, except on a database FR-020, FR-021 or FR-023 is about.
- **FR-004**: A baseline script's statements and its history row MUST commit in one transaction; the row MUST
  have the outcome `baseline`, the script's version and name, and its checksum.
- **FR-005**: On a database whose history holds a baseline script's row, no versioned step of any kind at or
  below that version MUST run, in that run or a later one.
- **FR-006**: The repeatable scripts and the versioned steps above the baseline script's version MUST run as on
  a database without a baseline script.
- **FR-007**: When the history has rows, a run MUST NOT execute any baseline script.
- **FR-008**: Validation MUST fail, naming the script, for a baseline script with the directive
  `-- elarion: no-transaction`.
- **FR-009**: Validation MUST NOT fail because a step recorded in the history is no longer in the plan.
- **FR-010**: Validation MUST NOT compare the checksum of a baseline script with the checksum recorded for it.
- **FR-011**: When the history has rows, its highest recorded version is below the highest version of a baseline
  script, and the plan holds no versioned step above the recorded version and at or below the baseline script's,
  a run MUST fail before any step runs, and validation MUST fail, with a message that names the recorded version
  and the baseline script and says that the steps between them are no longer in the plan.
- **FR-012**: On a database whose history is empty, the pending steps MUST list the baseline script that would
  run and the steps above its version, and MUST NOT list a step at or below it.
- **FR-013**: The output of the PostgreSQL dump command that the documentation gives, run against a database the
  plan migrated, MUST run unchanged as a baseline script on a database with an empty history and the same schema
  name.
- **FR-014**: The output of the SQLite command that the documentation gives, run against a database the plan
  migrated, MUST run unchanged as a baseline script on a database with an empty history.
- **FR-015**: The steps that run after a baseline script MUST run with the session settings they would have had
  if the baseline script had not run.
- **FR-016**: A plan without its EF step source and with a baseline script at the version of its last EF step
  MUST migrate a database that ran every EF step without running any step at or below that version, and MUST
  validate without an error on it.
- **FR-017**: `BaselineAsync` MUST keep working as it does, and a database it baselined MUST NOT run a baseline
  script.
- **FR-018**: Discovering and running baseline scripts MUST work in an application published with NativeAOT and
  trimming, without a trim or AOT warning.

- **FR-019**: A baseline script MAY name the EF Core migrations it stands for, each in a line `-- elarion: ef-migration {id}`
  before its first statement. Validation MUST fail, naming the script, for such a line in any other script.
- **FR-020**: When a stream's history has no rows and EF Core's own history holds every migration the stream's newest baseline
  script with such lines names, and none that is unknown to the plan, a run MUST record that script with the outcome `baseline`
  without executing it, and MUST then run the steps above its version. An id is known when a baseline script or a versioned step
  of any stream has it.
- **FR-021**: When EF Core's history lacks some of the named migrations or holds an unknown one, a run MUST fail before any step
  of any stream runs, and validation MUST fail, with a message that names the migrations and the script.
- **FR-022**: When EF Core's history holds none of the named migrations and no unknown one, the database MUST be treated as new
  to the stream.
- **FR-023**: When EF Core's history lacks some of the named migrations, holds no unknown one, and the plan holds every one it
  lacks as a step, a run MUST run the steps as if there were no baseline script.
- **FR-024**: `db dump` MUST write these lines for every EF Core step the script stands for, and MUST NOT write any when the
  script also stands for a versioned step of another kind.
- **FR-025**: EF Core's history MUST be read without a reference to EF Core and without a write, from `__EFMigrationsHistory` where
  the connection points, with the column `MigrationId` or `migration_id`, also for a stream whose database role may not read it,
  and only for a stream whose history has no rows.

## Success criteria

- **SC-001**: A new database of a plan with a baseline script is migrated by the baseline script and the steps
  after it, however long the history before it was.
- **SC-002**: An application can delete every step at or below a baseline script's version without a change to
  any deployed database that ran them.
- **SC-003**: An application can stop running EF Core migrations without a change to any deployed database and
  without converting a migration.
- **SC-004**: A database that cannot be brought to the baseline script's state is never migrated past it.
- **SC-005**: A developer adds the output of the documented dump command to the plan without editing it.
- **SC-006**: An application that calls `Database.MigrateAsync()` leaves EF Core's migrations with one release and no command per
  database.

## Out of scope

- The command `db dump` that writes a baseline script. It comes with the other commands of
  [The SQL tier as the main path](../docs/sql-tier.md) (section 2.6), whose place is open; until then the
  documentation gives the database tool's command line.
- Rewriting the history of a deployed database, and a re-baseline of a database that has history.
- Removing `__EFMigrationsHistory` or EF Core's model snapshot from an application; a later SQL script may drop
  the table.
- Comparing EF Core's model with the schema after the move.
- A baseline script for a plan that migrates into several schemas of different names.
- Data written by old steps: a schema dump does not hold it, and the documentation says where it goes.
- A lock timeout for each step, a lint, the versions of a module's steps and `down` migrations (the same page,
  section 2.6 and section 6).

## Decisions

- [ADR-0139](../docs/decisions/0139-a-new-database-starts-from-a-baseline-script.md): a baseline script as a
  file of the plan, run on an empty history only, at the version of the last step it holds; old steps may be
  deleted; the way off EF Core's migrations.
- [ADR-0330](../docs/decisions/0330-a-baseline-script-takes-over-a-database-ef-core-migrated.md): the script names the EF Core
  migrations it stands for, and a database in exactly that state is taken over.
- [ADR-0081](../docs/decisions/0081-one-migration-plan.md): the one plan, which this spec extends by a kind of
  script.
- [ADR-0057](../docs/decisions/0057-postgresql-sql-migration-runner.md): no repair and no undo, which stays.
