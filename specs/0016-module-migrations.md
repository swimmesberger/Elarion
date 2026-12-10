---
type: Specification
title: "Spec 0016: module migrations"
description: "A module that declares its schema brings its migrations as a stream of their own: its own versions and its own history in its schema, run by the application's one plan, on its one connection, under its one lock, in module dependency order, also while the module is switched off."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: stable
---
# Spec 0016: module migrations

This spec changes what the published page [Migrations](../docs/capabilities/migrations.mdx) describes, which is
the baseline: one migration plan per database, with one version sequence, one history and one lock; a module's
steps can only join the application's versions. It builds step 3 of [Packaged modules](../docs/packaged-modules.md)
(section 13) on the module model of [ADR-0140](../docs/decisions/0140-the-module-model.md). Why it is shaped this
way, and what was rejected, is in [ADR-0143](../docs/decisions/0143-module-migration-streams.md).

## Intent

A module that owns its data ships its migrations with it. The developer of the module declares the module's schema
and writes the module's scripts with the module's own versions; the developer of the application references the
module and does nothing else. At start the application's one migration plan runs every module's steps, each module
with its own history in its own schema, in the order the modules depend on each other, and then the application's
own steps. A database built before modules had schemas notices nothing until a module declares one.

## User scenarios

### A module brings its own migrations (P1)

A module `Contacts` declares `Schema = "contacts"`; its project embeds `Migrations/V1__create_people.sql` and
`V2__add_email.sql`. The application has its own `V1__create_settings.sql`.

- Given a new database, when the plan runs, then the module's two scripts and the application's script run, and
  the module's rows are recorded in `contacts.elarion_schema_history` and the application's in
  `elarion_schema_history`.
- Given that database, when the plan runs again, then nothing runs and validation passes.
- Given the module's and the application's scripts both at version 1, when the plan is validated, then validation
  passes.
- Given the host, when it composes the module, then it registers no script of the module itself.

### Modules run in dependency order (P1)

A module `Billing` with `Schema = "billing"` injects a contract of `Contacts`.

- Given a new database, when the plan runs, then every step of `Contacts` runs before any step of `Billing`, and
  every module's step before any step of the application.
- Given two modules that do not depend on each other, when the plan runs, then the one whose name comes first
  ordinally runs first.
- Given a module without a schema between two modules with one, when the plan runs, then the dependency through
  it still orders the two streams.

### A switched-off module still migrates (P1)

- Given a host that switches the module off, when the host starts, then the module's steps run and its history is
  written, while its services and endpoints are absent.

### A failure leaves the other streams consistent (P1)

- Given a step of `Billing` that fails in its transaction, when the plan runs, then the steps of `Contacts` are
  recorded, `Billing`'s steps before the failed one are recorded, the failed step left no row and no change, and no
  step of the application ran.
- Given a non-transactional step of `Contacts` that fails, when the plan runs again, then it is refused naming the
  stream and the version, and the call that resolves it names the stream; resolving it in the application's stream
  fails, resolving it in `Contacts` lets the plan continue.

### Baselining per stream (P2)

- Given a module whose scripts include `B2__contacts.sql`, when the plan runs on a new database, then the baseline
  script runs as `baseline`, the module's steps at or below 2 do not run, and the steps above it do.
- Given a database whose module history has rows, when the plan with the baseline script runs, then it does not
  run.
- Given an empty module history, when `BaselineAsync("2", stream: "Contacts")` runs, then only the module's steps
  at or below 2 are skipped, and the other streams' pending steps are unchanged.

### Validation names the stream (P2)

- Given an applied module script that was edited, when the plan is validated, then the error names the script and
  the stream; when the plan runs, then it is refused before any stream runs.
- Given two streams that claim the same history, a stream with a blank name or a schema that is not a plain
  identifier, or a step two streams claim equally, when the runner is built or the plan validated, then it fails
  naming the problem.

## Requirements

- **FR-001**: `AppModuleAttribute` MUST have an optional `Schema`; a module with a schema MUST have a migration
  stream named after the module, and a module without one MUST NOT.
- **FR-002**: The generated `AddElarion` MUST register the stream of every module with a schema, outside the
  module's switch, when the host references `Elarion.Migrations`, and MUST NOT reference `Elarion.Migrations`
  otherwise.
- **FR-003**: A stream's `DependsOn` MUST be the modules with streams that its module depends on, directly or
  through modules without a stream.
- **FR-004**: A step MUST belong to the stream whose scope contains its origin (a script's assembly and resource
  name, a code step's type, an EF step's `DbContext`), the longest namespace winning; a step no scope contains
  MUST belong to the application's stream; a step two streams claim equally MUST be a validation error.
- **FR-005**: The embedded `.sql` resources inside a stream's scopes MUST be discovered without an `AddScripts` call,
  and a resource that both cover MUST be discovered once.
- **FR-006**: Versions, duplicates, out-of-order checks, baseline scripts, repeatable scripts and failed rows MUST
  be judged within one stream.
- **FR-007**: On PostgreSQL a stream's history MUST be `{schema}.{HistoryTableName}`, and the schema MUST be created
  when missing; on SQLite it MUST be the table `{schema}_{HistoryTableName}`. The application's stream MUST keep the
  history where the connection points.
- **FR-008**: Streams MUST run one after another in dependency order, ties by ordinal name, a cycle broken by name,
  and the application's stream last.
- **FR-009**: Every stream's history MUST be read and planned before any step runs, and a blocking error in any
  stream MUST refuse the run before any step runs.
- **FR-010**: A failing step MUST stop the run, leaving the earlier streams complete and the later ones untouched.
- **FR-011**: `GetPendingAsync`, `ValidateAsync` and `MigrateAsync` MUST report each step's stream, and a validation
  error MUST carry its stream.
- **FR-012**: `BaselineAsync` and `ResolveFailedAsync` MUST act on the stream they name, the application's when it
  is `null`, and MUST fail for a name no stream carries.
- **FR-013**: A failure message and `MigrationFailedStateException` MUST name the stream, and the resolve call they
  quote MUST name it.
- **FR-014**: The runner MUST refuse streams with a blank or repeated name, a schema or table name that is not a
  plain identifier, or a history another stream uses.
- **FR-015**: A database migrated before this change MUST keep its history and run nothing again while no module
  declares a schema.
- **FR-016**: Streams MUST work in an application published with NativeAOT and trimming, without reflection.

## Success criteria

- **SC-001**: A host composes a module's migrations by referencing the module, without naming a script.
- **SC-002**: Two modules and the application each number their steps from 1 without a conflict.
- **SC-003**: A module's history lives in the module's schema, apart from the application's.
- **SC-004**: Switching a module off never leaves its schema behind its code.
- **SC-005**: A failing step never leaves a stream before it half done.

## Out of scope

- Moving an existing module's tables into its schema: the documentation gives the step an application writes.
- A schema for the module's queries: the module's scripts and SQL name the schema; the connection's search path is
  unchanged.
- Code steps and EF contexts registered inside a module's own services run only while the module is on.
- Dropping a module's schema when the module is removed.
