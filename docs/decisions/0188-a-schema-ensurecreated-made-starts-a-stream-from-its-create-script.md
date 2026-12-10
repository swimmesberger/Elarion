---
type: Architecture Decision Record
title: "ADR-0188: A schema EnsureCreated made starts a stream from its create script"
description: "migration add <name> --from-dbcontext <context> writes the EF Core context's create script (Database.GenerateCreateScript, the statements EnsureCreated runs) as the first versioned script V{timestamp}__{name}.sql of a stream, written once and refused on a stream that has versioned steps; --kind B writes it as a baseline script that stands for them. db baseline <version> marks a database whose tables exist as being at that version. The EF half is a seam, IModelScriptGenerator, that Elarion.Migrations.EntityFrameworkCore registers."
status: stable
---
# ADR-0188: A schema EnsureCreated made starts a stream from its create script

- Status: Accepted (implemented 2026-12-09)
- Date: 2026-12-09
- Related: [ADR-0139](0139-a-new-database-starts-from-a-baseline-script.md) (baseline scripts, leaving EF Core's
  migrations), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the commands
  live in the application), [ADR-0143](0143-module-migration-streams.md) (streams),
  [ADR-0081](0081-one-migration-plan.md), [ADR-0057](0057-postgresql-sql-migration-runner.md) (`BaselineAsync`),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (package defaults),
  [spec 0023](../../specs/0023-sql-schema-workflow.md)

## Context

ADR-0139 gave an application on EF Core's migrations a way off them. An application that never used EF Core's
migrations had no documented way onto the plan at all: its schema comes from `Database.EnsureCreated()`, and changes
from hand-written upgrade code. A trial move of such an application wrote a throwaway program that called
`Database.GenerateCreateScript()` and saved the result as `V…__baseline.sql`. The Billing sample did the same thing the
other way round: it kept a hosted `EnsureCreated`, which does nothing once any table exists, so it had to start before
the plan created the outbox's table.

Three questions: which command writes the script, whether it is a versioned script or a baseline script, and how a
database `EnsureCreated` already made is told that the script has run.

## Decision

1. **`migration add <name> --from-dbcontext <context>` writes the create script.** It is `migration add` because it
   writes a script file and touches no database, as `migration add <name>` does; the `db` verbs act on a database.
   The context is found by its simple or full name among the application's registered service types, resolved from a
   scope of a provider built from the registrations, and asked for `Database.GenerateCreateScript()`: the statements
   `EnsureCreated` runs on an empty database, generated from the model by the context's provider. The context's
   connection is never opened, but the host must be able to build it, so the connection string must be configured.
   The script is written with a header line naming the context and with LF line endings.
2. **It is a versioned script by default.** `V{UTC yyyyMMddHHmmss}__{name}.sql`. A schema `EnsureCreated` made has no
   steps behind it; its create script is the first step of the stream, not a stand-in for steps. A versioned script
   runs on every new database as a baseline script would, and its checksum is compared, so an edit after it ran is
   refused instead of silently making new databases differ from deployed ones. `--kind B` writes
   `B{timestamp}__{name}.sql` for the other case: a stream that already holds versioned steps whose result the model
   describes, which the baseline script then stands for on a new database.
3. **It is written once.** The command refuses when the folder already holds a script of that description, and it
   refuses a versioned create script on a stream that has versioned steps, which it would collide with; the message
   names `--kind B`.

   *Amended 2026-12-10:* a trial move wrote a baseline script from a context that no longer mapped the tables already
   moved to the SQL tier, and a new database built from it lacked them. When a schema snapshot records the stream, the
   command now compares the tables the script creates with the tables and views the snapshot records for that stream,
   and refuses a script that lacks any with exit code 2, naming them; `--partial` writes it with a warning naming
   them, for their statements to be added by hand. Without a snapshot it says the script was not checked. History
   tables are never in a snapshot and the framework's stores have streams of their own, so nothing else is excluded.
   For this, `IModelScriptGenerator.GenerateCreateScript` returns a `ModelCreateScript`: the script and the tables it
   creates, which for EF Core leaves out a table excluded from migrations.
4. **It goes to the stream's folder.** The application's stream writes to `Migrations/` of the content root, as
   `migration add`. `--stream <name>` names a module's stream; when the stream's scripts are embedded from the
   application's own project, the folder is the `Migrations/` folder under the stream's namespace, the namespace below
   the application's name taken as the path. Otherwise `--output` is required, since a host cannot know another
   project's folder.

   *Amended 2026-12-10 (ADR-0192):* the command, and plain `migration add`, now find the folder from the stream's
   script sources, including a project of another assembly, print the path they wrote and warn when the stream will
   not read it; `--output` is needed only when that project cannot be found.
5. **`db baseline <version> [--stream <name>]` marks a database whose tables exist.** A baseline script runs on every
   database whose history is empty (ADR-0139), and so would the versioned create script: on a database
   `EnsureCreated` made, both fail on the first `CREATE TABLE`, and neither is recorded. `BaselineAsync` is what the
   plan has for that case; the command runs it, once, on the configured database (on a store per tenant, on the
   databases `--tenant`, `--all-tenants` or `--catalog` pick). It is refused on a stream with history, as
   `BaselineAsync` is. `db migrate` does not do it by itself: detecting existing tables is the "baseline for databases
   without any schema" ADR-0139 rejected.
6. **The EF half is a seam.** `Elarion.Migrations` holds the command and `IModelScriptGenerator` (`CanGenerate(Type)`,
   `GenerateCreateScript(object)`), and stays EF-free. `Elarion.Migrations.EntityFrameworkCore`, the package that
   already joins EF Core and the plan, registers the generator for `DbContext` from its package defaults, so a host
   that references it and composes with `builder.AddElarion(…)` has the option; `AddEntityFrameworkCreateScripts()`
   registers it without the entry. Without a generator the command says which package to reference.

The Billing sample now holds its schema as `Migrations/V…__create_schema.sql`, written by the command, embedded in its
host and applied by the plan after the framework stores' streams.

## Consequences

- An application leaves `EnsureCreated` in four moves: write the create script, embed it and remove `EnsureCreated`,
  run `db baseline <version>` once on each existing database, write every later change as a script. A new database
  runs the create script; an existing one records it without running it.
- The application keeps EF Core's model for reads and now also has the scripts: two descriptions of the schema, as
  after leaving EF Core's migrations (ADR-0139). The drift check compares the database with the snapshot, not with the
  model.
- Hand-written upgrade code that brought old databases up to the model must have run on every database before it is
  baselined; the baseline records the version, not the state.
- `Elarion.Migrations` gains one public interface that names no EF type; the generator is registered by the package
  that already references EF Core's relational layer.
- The command needs the connection string the host builds the context with, though it never opens it; a host that gets
  it from an orchestrator (Aspire) passes one on the command line's environment.

## Rejected alternatives

- **`db baseline --from-dbcontext` for the script.** "Baseline" names marking an existing database in Flyway and in
  `BaselineAsync`; the command that does that is `db baseline <version>`, and the script writer is a `migration add`,
  which writes files.
- **A baseline script by default.** It stands for steps that do not exist, its checksum is never compared, and it does
  not help an existing database either: it runs on every empty history. Kept as `--kind B` for the case it fits.
- **`db migrate` that baselines when the tables exist.** Rejected in ADR-0139 for the same reason: the history is the
  plan's one record, and an existing schema without history is the case for an explicit baseline.
- **A command of the EF package beside `db` and `migration`.** The command line runs the first registered command
  that answers a group, so a second `migration` command would never run; changing that contract for one option is not
  worth it.
- **Writing the script with `pg_dump` from a database `EnsureCreated` made (`db dump`).** `db dump` migrates a
  throwaway database with the plan, which has no step yet; the model is the only description of the schema, and EF
  Core already writes its DDL.
- **Generating the script at build time.** It would be a second description that changes whenever the model changes;
  a script is written once and the next change is a script of its own.
