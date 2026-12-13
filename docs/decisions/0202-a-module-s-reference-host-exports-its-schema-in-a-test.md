---
type: Architecture Decision Record
title: "ADR-0202: A module's reference host exports its schema in a test"
description: "A packaged module's reference host is a test project, which the schema tool cannot run; the module template's schema test builds the reference host without starting it, exports the module's schema through a new OperationSchemaExporter overload over the host's services, writes web/rpc-schema.json when it is missing and rewrites it and fails when it differs; the UI package generates its client from it before it builds, and the template ships nothing generated."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T01:30:00Z }
status: stable
---
# ADR-0202: A module's reference host exports its schema in a test

- Status: Accepted
- Date: 2026-12-13
- Related: [ADR-0162](0162-an-operation-belongs-to-one-module.md) (the module schema),
  [ADR-0163](0163-module-tooling.md) (the module template, whose UI package waited for its client),
  [ADR-0200](0200-a-module-schema-s-client-writes-its-vocabulary.md) (the module's `vocabulary.ts`),
  [packaged modules](../packaged-modules.md) section 8.2, [spec 0051](../../specs/0051-module-template-ui-client.md)

## Context

[Packaged modules](../packaged-modules.md) section 8.2 has a packaged module's UI package call its module through a
client generated from "a schema of the module's operations, which the suite's reference host exports". The export has
two front ends, the schema tool and the MSBuild target over it, and both run an application's entry point until its
host has started. A module's reference host is its test project: the host is built by a fixture, and the entry point
is the test runner. So nothing could export a module's schema from the module's own repository, the template's UI
package wrote its vocabulary by hand and had no client, and the Billing sample's packaged module exported its schema
from the application that composes it.

## Decision

1. **The schema test.** With `--ui`, the template's test project gets `SchemaTests`: it builds the reference host with
   a placeholder connection string, without starting it (as the missing-port test does), exports the module's schema,
   and compares it with `web/rpc-schema.json`. Building needs no database, so the test runs where the install test
   skips.
2. **It writes, and fails on drift.** A missing file is written and the test passes: a new module has nothing to drift
   from. A file that differs is rewritten and the test fails once, naming the file and saying to regenerate the client;
   the next run passes. The schema is written with LF and a final line feed, so every operating system writes the same
   bytes.
3. **An export over a host's services.** `OperationSchemaExporter.Generate(IServiceProvider, OperationSchemaExportOptions?)`
   in `Elarion.Schema` reads the frozen dispatcher, the serializer options and every vocabulary input the options leave
   unset from the services. The schema tool calls it too, keeping only what needs ASP.NET (the prefix of the mapped
   endpoints), so the two exports cannot drift apart.
4. **The UI package generates its client at build.** `build` and `typecheck` run `gen:rpc` first, the generator and
   `zod` are development dependencies, and the manifest binds `createContributionKit<ModuleVocabulary>()`. The template
   ships neither the schema nor the generated files: the first test run writes the one, the first build the other.

## Consequences

- A module created with `--ui` has a typed client and vocabulary after one test run and one build, and an operation
  added later reaches the UI package the same way.
- The schema of a reference host has no prefix: it maps no endpoints. The client then defaults to `/rpc`, and the shell's
  transport sets the URL in a composed application anyway.
- A test writes a file in the source tree, the `web/` folder found by walking up from the test's build output (a source
  path from `[CallerFilePath]` would be `/_/…` in a build with deterministic source paths). That is the price of
  exporting from a host only a test builds; the file is the module's, and the test says when it changed. The test is
  not idempotent on drift: it fails once and passes after its rewrite, as a snapshot test does when it is accepted.
- The CI job for the template packs the client generator too, and type-checks the UI package after the module's tests
  wrote the schema.

## Alternatives considered

- **An entry point for the export**, a small console project in the template that composes the module like the
  reference host and runs the MSBuild target. It would duplicate the reference host's composition, stubs included,
  since the start check refuses a host without its required ports, and add a project to every module.
- **A schema command on the application command line**, like the composition document. A test project has no
  application command line either.
- **Commit the schema and the generated client in the template.** The template would carry generated files the
  repository then has to keep current with every change to the exporter or the generator, with the template's tokens
  in them.
- **A test that only compares.** A new module would fail its first run for a file nothing wrote yet, and the developer
  would need a separate command to write it.
- **Assemble the export options in the template's test.** Ten lines in every module, repeating what the schema tool
  reads, and drifting from it.
