---
type: Specification
title: "Spec 0035: module tooling"
description: "What a developer gets for packaged modules: the composition document an application writes with dotnet run -- composition, the application command line in Elarion core, the elarion-module template that creates a module passing the install test, and ELMOD018 for a module's reference to another module's implementation."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T23:00:00Z }
status: stable
---
# Spec 0035: module tooling

This spec builds step 10 of [Packaged modules](../docs/packaged-modules.md) (sections 9, 10 and 13). The baselines are
the published [Hosting](../docs/capabilities/hosting.mdx), [Modules](../docs/concepts/modules.mdx) and
[Commands](../docs/reference/commands.mdx) pages. Why, and what was rejected, is in
[ADR-0163](../docs/decisions/0163-module-tooling.md).

## Intent

A team that ships modules as packages, and the tool that deploys the applications composing them, get three things.
The application says what it composes in a composition document, written by the application itself without a
database: every module at its version, its schema, its required ports and who implements them, its extension points
and their contributions, its permissions and flags. A new module starts from a template in the shape the framework
checks, with a test project that is its reference host and runs the install test. And a module that references
another module's implementation, instead of its contract, is told so in its own build.

## User scenarios

### Write the composition document (P1)

A deployment pipeline needs to know what an application composes.

- Given a host composed with `AddElarion` that calls `RunElarionCommandAsync(args)`, when `dotnet run -- composition`
  runs, then `elarion-composition.json` is written to the content root and the command exits with 0, without opening
  a database.
- Given the TimeTracking sample, when its document is written, then it lists TimeTracking with its contract assembly,
  its part, its schema `time_tracking`, its required port `IWorkerDirectory` implemented by `StaffDirectory` and its
  extension point `ITimeEntryRule` with Payroll's contribution, then Payroll, which depends on TimeTracking; each with
  its assembly's version, its switch and its permissions.
- Given `Modules:Payroll:Enabled=false`, when the document is written, then Payroll is listed with
  `"enabled": false` and its build facts, and TimeTracking's extension point has no contribution.
- Given `--output deploy/app.json` or `--output -`, when the command runs, then the document is written to that file,
  relative to the content root, or to standard output.
- Given the same composition twice, when the document is written, then it is the same bytes, ending in one line feed.
- Given an unknown argument, when the command runs, then it exits with 2; given a host not composed with
  `AddElarion`, it exits with 1.

### Run commands of several packages on one command line (P1)

A host references `Elarion.Migrations` and composes with `AddElarion`.

- Given the host calls `AddElarionMigrations`, when it runs `db help`, then the database command answers; when it runs
  `composition`, the composition command answers; for any other arguments `RunElarionCommandAsync` returns `null` and
  the application starts.
- Given a host that does not call `AddElarionMigrations`, when it runs `db status`, then `RunElarionCommandAsync`
  returns `null`.

### Create a packaged module from the template (P1)

A developer starts a new module.

- Given `Elarion.Templates` is installed, when `dotnet new elarion-module --name Contoso.TimeTracking` runs, then it
  creates `src/Contoso.TimeTracking.Contract` (`[assembly: ModuleContracts("TimeTracking")]`, a required port and an
  extension point, on `Elarion.Abstractions` alone), `src/Contoso.TimeTracking`
  (`[AppModule("TimeTracking", Schema = "time_tracking")]` and `Migrations/V1__create_items.sql`) and
  `tests/Contoso.TimeTracking.Tests`, with no web package.
- Given `--ui`, when the template runs, then it also creates `web/`, the package `@contoso/time-tracking` whose
  manifest is gated by the module `TimeTracking`.
- Given the created module and the Elarion packages of the template's version, when it is built and tested with a
  container runtime, then the install test passes: the module, composed alone into its reference host with a stub
  of its required port, migrates a fresh PostgreSQL in its own stream, starts and passes its tests.
- Given the created module, when its missing-port test runs, then the reference host without the stub does not start,
  with the sentence `Module TimeTracking requires IOwnerDirectory, and no implementation is registered.`

### Keep a module off another module's implementation (P2)

A module's project references another module.

- Given a module whose assembly, or one of its parts, references an assembly that declares another module, or a part
  of another module, when it builds, then `ELMOD018` is reported once per such reference at its module declaration.
- Given the module references the other module's contract assembly instead, when it builds, then nothing is reported.
- Given a part that references its own module's implementation, the host, or an assembly under no module, when it
  builds, then nothing is reported.

## Requirements

- **FR-001**: `RunElarionCommandAsync` MUST be an extension of `IHostApplicationBuilder` in Elarion core, MUST run the
  registered `IElarionCommand` whose groups contain the first argument and return its exit code, and MUST return
  `null` for any other arguments.
- **FR-002**: Every host composed with `AddElarion` MUST have the `composition` command; `AddElarionMigrations` MUST
  register the database commands once.
- **FR-003**: `composition` MUST write the composition document to `elarion-composition.json` in the content root,
  or to the file `--output` names, or to standard output for `--output -`, MUST build no service provider and open no
  database, and MUST exit with 2 on an unknown argument and with 1 for a host not composed with `AddElarion`.
- **FR-004**: The document MUST hold its format number, the application's name and version, the database kind, every
  composed module in initialization order with its implementation assembly, contract assembly and parts with their
  versions, its dependencies, whether it is switchable, its switch key, whether it is on, its schema, its required
  ports with their non-keyed implementations, its extension points with their contributions, its permissions, roles
  and flags, and the host's scheduled jobs.
- **FR-005**: A module that configuration switches off MUST be listed as off with what the build knows of it.
- **FR-006**: The document MUST be the same bytes for the same composition, with LF line endings and one line feed at
  the end, and MUST NOT name a connection string, a setting value or a secret.
- **FR-007**: `Elarion.Templates` MUST provide the template `elarion-module`, which MUST create a contract assembly on
  `Elarion.Abstractions` alone, the implementation with a schema and a migration stream of its own, and a test project
  that is the module's reference host with the install test and the missing-port test; with `--ui` it MUST also create
  a UI package.
- **FR-008**: The template MUST name the module after the last segment of the name, its schema in snake case, and MUST
  reference the Elarion packages at the version `--elarion-version` names, by default the version of the template
  package.
- **FR-009**: A module created by the template MUST build without warnings against the Elarion packages of the
  template's version, and its install test and missing-port test MUST pass where a container runtime runs.
- **FR-010**: `ELMOD018` MUST be reported, once per reference, when an assembly of a module references an assembly
  that declares another module or a part of another module, and MUST NOT be reported for a reference to a contract
  assembly, for a part's reference to its own module, for the host or for an assembly under no module.
- **FR-011**: A host that does not reference `Elarion.JsonRpc` MUST compile with modules whose handlers are on MCP.

## Success criteria

- **SC-001**: A deployment tool learns every module, version, schema and port implementation of an application from one
  file the application writes in under a few seconds, without a database.
- **SC-002**: A developer goes from nothing to a module whose install test passes with two commands and no edit.
- **SC-003**: A module that depends on another module's implementation is caught in that module's own build, before
  any host composes it.

## Out of scope

- Operation names in the composition document; the wire work of step 5 adds them ([spec 0034](0034-operation-wire.md), FR-016).
- Settings and the framework stores' migration streams in the document.
- A generated client of the module's operations in the template's UI package.
- The module suite's reference host and its composition, removal and label tests (section 10); they are the suite's.
- A deployment tool that reads the document.

## Decisions

- [ADR-0163](../docs/decisions/0163-module-tooling.md): the composition document, the application command line in core,
  the module template, `ELMOD018`.
- [ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md), amended
  by ADR-0163.
- [ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md): the ports the document and the template
  show.
