---
type: Plan
title: "Plan 0051: the module template's UI package generates its client"
description: "How spec 0051 is built: the export's service-reading moves from the schema tool into an OperationSchemaExporter overload, the template's test project gains a schema test and the Elarion.Schema reference under --ui, the UI package gains gen:rpc before build and typecheck and binds its kit to the generated vocabulary, and the template tests and the module-template CI job follow."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T00:30:00Z }
status: stable
---
# Plan 0051: the module template's UI package generates its client

How [spec 0051](0051-module-template-ui-client.md) is built. The decision is
[ADR-0202](../docs/decisions/0202-a-module-s-reference-host-exports-its-schema-in-a-test.md).

## State

Implemented 2026-12-13, not yet merged. Checked by hand as the CI job runs it: the packages packed into a local feed
(with a NuGet cache of its own), a module created with `--ui`, its six tests passed and wrote `web/rpc-schema.json`, a
changed schema failed the test once and was rewritten byte for byte, and the UI package generated its client and
type-checked against the packed contribution kit and generator, refusing a misspelled permission. The schema tool,
switched to the overload, wrote the Billing sample's two schemas byte for byte (FR-009).

## Modules that change

- `src/Elarion.Schema/OperationSchemaExporter.cs`: `Generate(IServiceProvider, OperationSchemaExportOptions?)`
  resolves `HandlerDispatcher` (an actionable error without one, as the tool gives), `IElarionJsonSerialization`, and
  fills `ClientCapabilities`, `FeatureFlags`, `PermissionCatalog`, `ClientEventTopics`, `ClientConstants` and
  `HandlerTypes` from the services where the options leave them `null` (`with` on the record). `HandlerTypes` comes from
  the keyed `HandlerMetadata` registrations, moved from the tool (FR-008).
- `src/Elarion.AspNetCore.SchemaGeneration.Tool/Program.cs`: calls the overload with `Prefix` and `Module` only; the
  prefix stays in the tool, which is the one that knows ASP.NET endpoints (FR-009). Its existing tests in
  `Elarion.Tests` pin the output.
- `src/Elarion.Templates/content/elarion-module`:
  - `tests/Acme.Module.Tests/SchemaTests.cs` (excluded without `--ui` in `template.json`): builds
    `ReferenceHost.Compose("Host=unused", …)` without starting it, exports with `Module = "TemplateModule"`, normalizes
    to LF with a final line feed, and compares with `web/rpc-schema.json`, found by walking up from the test's build
    output to the folder holding `web/package.json` (not `[CallerFilePath]`, which a build with deterministic source
    paths maps to `/_/`) (FR-001 to FR-003).
  - `tests/Acme.Module.Tests/Acme.Module.Tests.csproj`: `Elarion.Schema` under `<!--#if (Ui) -->` (FR-007).
  - `web/package.json`: `gen:rpc`, `prebuild`/`pretypecheck` running it, the generator and `zod` (FR-004, FR-005).
  - `web/src/index.ts`: `createContributionKit<ModuleVocabulary>()`, `Modules.TemplateModule`, the hand-written names
    gone (FR-006). The template ships no `rpc-schema.json` and no `src/generated`; the first test run writes the
    schema, the first build the client.
  - `README.md`: the schema test and the regenerate loop, under `#if (Ui)`.
- `tests/Elarion.Tests/Templates/ModuleTemplateTests.cs`: the `--ui` file list gains `SchemaTests.cs`; its content,
  the package scripts and the kit binding are asserted; the no-UI test asserts neither the test nor the package
  reference (P2 scenarios as far as instantiation shows them).
- `tests/Elarion.Tests`: a test of the new overload against a composed host, compared with the tool's path through
  `OperationSchemaExporter.Generate(registry, …)` (P3.1).
- `.github/workflows/ci.yml`, job `module-template`: packs `src/elarion-client-generator` beside the contribution kit
  and installs both, plus `zod`, before `npm run typecheck`, which now generates first (FR-010). The install test step
  runs before it, so the schema is there.

## Checked where

- P1 and the drift loop: the `module-template` CI job runs the created module's tests, checks the written schema's
  module, operations and permissions, then changes the schema and runs the schema test twice, expecting a failure and
  then a pass; and it generates the client and type-checks the UI package. Locally the same steps were run by hand.
- P2 (no database): by construction, as for the missing-port test: the schema test builds the host and never starts
  it. The CI runner has a container runtime, so no automated run shows the skip path beside it.
- P2 (without `--ui`) and the shape of the files: `ModuleTemplateTests`.
- P3: the exporter tests in `Elarion.Tests` over a service collection: the vocabulary, the options taking precedence,
  the refusal without a dispatcher, and the handler types read from keyed `HandlerMetadata`
  (`ClientExportsSchemaTests`). FR-009 (the tool's output byte for byte) was checked by hand on the Billing sample's
  two schemas; the tool's own tests pin its content.

## Documentation

- `docs/capabilities/transports/schema-generation.mdx`: exporting from a host's services, for a reference host.
- `docs/packaged-modules.md` section 8.2 and ADR-0163's note on the template's UI package (left as is: accepted ADRs
  are not rewritten; ADR-0202 says what changed).
- ADR-0202, `docs/decisions/index.md`, `docs/log.md`, `CHANGELOG.md`.
