---
type: Specification
title: "Spec 0051: the module template's UI package generates its client"
description: "A module created with dotnet new elarion-module --ui exports its schema from its reference host in a test, writes it to web/rpc-schema.json, and its UI package generates its client and capability vocabulary from it before it builds, binding its contribution kit to the generated ModuleVocabulary; OperationSchemaExporter gains an overload that exports from a host's services."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T00:30:00Z }
status: stable
---
# Spec 0051: the module template's UI package generates its client

This spec changes the `elarion-module` template ([ADR-0163](../docs/decisions/0163-module-tooling.md),
[spec 0035](0035-module-tooling.md)) and the schema export described on the published
[Schema generation](../docs/capabilities/transports/schema-generation.mdx) page. It builds on
[spec 0049](0049-module-client-vocabulary.md), which makes the client generator write a module's `vocabulary.ts`. The
decision and its rejected alternatives are [ADR-0202](../docs/decisions/0202-a-module-s-reference-host-exports-its-schema-in-a-test.md). How it is built is in the
[plan](0051-module-template-ui-client.plan.md).

## Intent

A module created with `dotnet new elarion-module --ui` has a UI package whose vocabulary is written by hand, "until
the module's own client is generated from its operations", and no client at all: the UI package cannot call its
module. [Packaged modules](../docs/packaged-modules.md) section 8.2 says a packaged module's reference host exports the
schema its UI package's client is generated from, but the reference host is a test project: the schema tool runs an
application's entry point, and a test project's entry point is its test runner. With this change the reference host
exports the module's schema in a test, the UI package generates its client and vocabulary from that schema before it
builds, and its manifest binds the contribution kit to the generated `ModuleVocabulary`. A developer who adds an
operation runs the module's tests and builds the UI package, and the operation's client and permission are there.

## User scenarios

### A new module's UI package calls its module (P1)

1. Given a module created with `dotnet new elarion-module --name Contoso.TimeTracking --ui`, when its tests run, then
   `web/rpc-schema.json` holds the module's two operations, `"module": "TimeTracking"` and the permissions
   `timeTracking.addItem` and `timeTracking.listItems`, and the tests pass.
2. Given that schema, when the UI package builds or type-checks, then it first generates its client into
   `web/src/generated` (`rpc-client.ts`, `rpc-schemas.ts`, `rpc-types.ts`, `vocabulary.ts`), and its manifest's
   contribution kit is bound to the generated `ModuleVocabulary` with no capability name written by hand.

### The schema follows the operations (P1)

1. Given a module whose `web/rpc-schema.json` no longer matches its operations (an operation added, renamed or
   removed), when its tests run, then the schema test fails, names the file, and writes the current schema to it.
2. Given that the file was written, when the tests run again, then they pass, and a build of the UI package
   regenerates the client from it.

### The test needs no database (P2)

1. Given a machine without a container runtime, when the module's tests run, then the schema test runs and passes,
   while the tests that need PostgreSQL skip.

### A module without a UI package is unchanged (P2)

1. Given a module created without `--ui`, when it is created, then it has no schema test and no `rpc-schema.json`,
   and its files are those it had before.

### Exporting from a host's services (P3)

1. Given a built host that composes Elarion with `AddElarion`, when code calls
   `OperationSchemaExporter.Generate(services, new OperationSchemaExportOptions { Module = "TimeTracking" })`, then it
   gets the schema the schema tool writes for that host with `--module TimeTracking`, apart from the prefix the tool
   reads from mapped endpoints.

## Requirements

- FR-001: With `--ui`, the template MUST create a test in the reference host's test project that exports the
  module's schema (its operations only, with `module` set) from the reference host's services without starting the
  host or connecting to a database.
- FR-002: The schema test MUST compare the export with `web/rpc-schema.json`; when the file is missing it MUST write
  it and pass, and when it differs it MUST write the export to it and fail with a message naming the file and saying
  to regenerate the client.
- FR-003: The schema test MUST write the schema with LF line endings and a final line feed, so that two runs on any
  operating system write the same bytes.
- FR-004: With `--ui`, the template's UI package MUST have a `gen:rpc` script that runs `elarion-client-generator`
  over `rpc-schema.json` into `src/generated`, and its `build` and `typecheck` scripts MUST run it first.
- FR-005: The UI package MUST list `@swimmesberger/elarion-client-generator` and `zod` as development dependencies at
  the template's Elarion and pinned versions, and `zod` as a peer dependency, as the generated client imports it.
- FR-006: The UI package's manifest MUST bind `createContributionKit<ModuleVocabulary>()` from the generated
  `vocabulary.ts` and name its module through the generated `Modules`; the template MUST NOT write a module,
  permission, flag or role name into the UI package's TypeScript source by hand. The UI module marker and the source
  label in its `package.json` name the module, as ADR-0165 requires the marker to.
- FR-007: Without `--ui`, the template MUST create neither the schema test nor `web/`, and the reference host's test
  project MUST NOT reference the schema export package.
- FR-008: `Elarion.Schema` MUST offer `OperationSchemaExporter.Generate(IServiceProvider services,
  OperationSchemaExportOptions? exportOptions = null)`, which reads the host's operations, its serializer options and
  every vocabulary input the options leave unset from the services, and otherwise behaves as the existing `Generate`.
- FR-009: The schema generation tool MUST produce byte-identical schemas after it switches to that overload.
- FR-010: The repository's CI MUST type-check the UI package of a module created with `--ui` after its tests have
  written the schema, with the client generator packed from the same commit.

## Success criteria

- SC-001: A module created with `--ui` passes its tests and its UI package type-checks with no file edited by hand.
- SC-002: Adding an operation to a created module takes one test run and one UI build to reach a typed client and a
  typed permission in the UI package.
- SC-003: No capability or operation name of the module appears in the template's UI package's TypeScript source
  except through the generated files.

## Out of scope

- A UI page that calls the module's operations; the template's UI package stays minimal (a manifest, a route factory,
  the generated client).
- A schema for a module without a UI package.
- Committing the generated client in the template; the UI package generates it at build.
- Exporting the schema from a test project through the schema tool or the MSBuild target.
- The Billing sample's time-tracking module, which exports from the composing application.

## Decisions

- [ADR-0162](../docs/decisions/0162-an-operation-belongs-to-one-module.md): the module schema.
- [ADR-0163](../docs/decisions/0163-module-tooling.md): the module template; this spec does the step its UI package
  waited for.
- [ADR-0200](../docs/decisions/0200-a-module-schema-s-client-writes-its-vocabulary.md): the module's `vocabulary.ts`.
- [ADR-0202](../docs/decisions/0202-a-module-s-reference-host-exports-its-schema-in-a-test.md): a module's reference host exports its schema in a test.
