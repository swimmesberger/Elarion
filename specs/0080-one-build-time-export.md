---
type: Specification
title: "Spec 0080: One build-time export writes the schema and the OpenAPI documents"
description: "Elarion's build-time export writes the host's OpenAPI documents in the same inert start as rpc-schema.json, so a build starts the host once and runs none of its hosted services, and one switch, BuildTimeExport.IsRunning, guards startup work under Elarion's export and under Microsoft's."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T10:40:00Z }
status: stable
---
# Spec 0080: One build-time export writes the schema and the OpenAPI documents

## Intent

The baseline is the published pages [Schema generation](../docs/capabilities/transports/schema-generation.mdx) and
[OpenAPI](../docs/capabilities/transports/openapi.mdx).

Today a host writes its contracts at build time with two exporters. `Elarion.AspNetCore.SchemaGeneration` writes
`rpc-schema.json` from a host that runs none of its hosted services. Microsoft's exporter writes the OpenAPI document
from a host that runs all of them, the migration plan included. Startup work is guarded by
`OperationSchemaGeneration.IsRunning`, which only the first exporter sets.

After this change, a developer who sets `ElarionGenerateSchema` gets `rpc-schema.json` and every OpenAPI document of
the host from one start of the application, in which no hosted service of theirs runs. One switch,
`BuildTimeExport.IsRunning` in the package every host references, skips startup work under either exporter
([ADR-0236](../docs/decisions/0236-one-build-time-export-writes-the-schema-and-the-openapi-documents.md)).

## User scenarios

### A host writes its schema and its OpenAPI document in one build (P1)

Given a host that references `Elarion.AspNetCore.OpenApi` and `Elarion.AspNetCore.SchemaGeneration`, has an
`[HttpEndpoint]` handler and an operation, and sets `ElarionGenerateSchema` to `true`:

- When the project builds, then `obj/rpc-schema.json` and `obj/openapi/v1.json` are written.
- And the file list the build returns for the export names both files.
- And `openapi/v1.json` is the document the running host serves at `/openapi/v1.json`, apart from `servers`.

### A host with an HTTP API (P1)

Given that host, with a handler in the HTTP API `public-v1` that the host maps under `/api/v1`:

- When the project builds, then `obj/openapi/public-v1.json` is written as well, and it holds the routes of
  `public-v1` only.

### A host whose hosted service needs infrastructure (P1)

Given that host, with a hosted service that fails when it starts because no database is reachable during the build:

- When the project builds, then the schema and the OpenAPI documents are written, and the hosted service never
  starts.

### Startup work guarded by the switch (P1)

Given a host that runs startup work between `builder.Build()` and `app.Run()` only when `BuildTimeExport.IsRunning` is
`false`:

- When Elarion's export runs the application, then the work does not run.
- When Microsoft's exporter (`GetDocument.Insider`) runs the application, then the work does not run.
- When the application runs on its own, then the work runs.

### Both exporters turned on (P2)

Given a project that sets both `ElarionGenerateSchema` and `OpenApiGenerateDocuments` to `true`:

- When the project builds, then the build warns, and the warning names `OpenApiGenerateDocuments`.

### A host without the OpenAPI package (P2)

Given a host that sets `ElarionGenerateSchema` and does not reference `Elarion.AspNetCore.OpenApi`:

- When the project builds, then `obj/rpc-schema.json` is written and no `openapi` folder is created.

### A document that cannot be written (P2)

Given a host whose OpenAPI document fails to generate:

- When the project builds, then the export fails with a message that names the document.
- And neither the schema nor any document is written.

### The documents go where the host says (P2)

Given a host that sets `ElarionDocumentsOutputDirectory` to `$(MSBuildProjectDirectory)/contracts/`:

- When the project builds, then the OpenAPI document is written to `contracts/openapi/v1.json`.

## Requirements

- FR-001: The build-time export MUST write each OpenAPI document the host serves, the default document and one per
  HTTP API, in the same start of the application as the schema.
- FR-002: A written OpenAPI document MUST be the document the host serves at `/openapi/{name}.json`, apart from
  `servers`.
- FR-003: The export MUST write each OpenAPI document at `openapi/{name}.json` below `ElarionDocumentsOutputDirectory`,
  which defaults to the project's intermediate output directory.
- FR-004: The export MUST list every file it writes in the file list `ElarionGetSchemaDocuments` returns.
- FR-005: No hosted service of the application except the web host's own MUST start during the export.
- FR-006: When the schema or any document cannot be produced, the export MUST fail, name what failed, and write none
  of its files.
- FR-007: `Elarion.AspNetCore.SchemaGeneration` MUST NOT bring an OpenAPI package into the application.
- FR-008: `BuildTimeExport.IsRunning`, in the package `Elarion`, MUST be `true` while Elarion's export or
  `GetDocument.Insider` runs the application, and `false` otherwise.
- FR-009: `OperationSchemaGeneration` MUST NOT exist any more.
- FR-010: The build MUST warn when `ElarionGenerateSchema` and `OpenApiGenerateDocuments` are both `true`, naming
  `OpenApiGenerateDocuments`.
- FR-011: A host that does not reference `Elarion.AspNetCore.OpenApi` MUST get the schema and no OpenAPI document.

## Success criteria

- SC-001: A build that writes a host's schema and its OpenAPI documents starts the application once and runs none of
  its hosted services.
- SC-002: One guard skips startup work under every build-time exporter a host may use.

## Out of scope

- YAML documents.
- Client generation from the OpenAPI documents. The OpenAPI page documents `openapi-typescript` and the other
  off-the-shelf generators.
- Renaming `ElarionGenerateSchema` and the export's other properties.
- Making Microsoft's exporter inert. A host that keeps it guards its startup with the switch.
- Writing the OpenAPI documents of one module (`--module`). The documents describe the host.

## Decisions

- [ADR-0236](../docs/decisions/0236-one-build-time-export-writes-the-schema-and-the-openapi-documents.md): one export,
  the seam, the switch in core.
- [ADR-0233](../docs/decisions/0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md): one document per HTTP
  API.
- [ADR-0026](../docs/decisions/0026-openapi-http-transport.md): the OpenAPI package, amended by ADR-0236.
