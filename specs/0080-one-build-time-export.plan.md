---
type: Plan
title: "Plan for spec 0080: One build-time export writes the schema and the OpenAPI documents"
description: "How the export writes the OpenAPI documents: the IBuildTimeDocument seam in Elarion.AspNetCore, its OpenAPI implementation over IOpenApiDocumentProvider, the tool's documents directory and file list, the MSBuild property and warning, BuildTimeExport in core, and where the tests sit."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T10:45:00Z }
status: draft
---
# Plan for spec 0080: One build-time export writes the schema and the OpenAPI documents

Builds [spec 0080](0080-one-build-time-export.md) as decided in
[ADR-0236](../docs/decisions/0236-one-build-time-export-writes-the-schema-and-the-openapi-documents.md). Stacked on
the HTTP APIs ([spec 0076](0076-http-apis.md)), whose documents it writes.

## The switch (`Elarion`, namespace `Elarion.Hosting`)

- `BuildTimeExport`, a static class:
  - `IsRunning` is true when `ELARION_BUILD_EXPORT` is `true`, or when the entry assembly is
    `dotnet-elarion-getrpcschema` or `GetDocument.Insider` (FR-008).
  - Public constants hold the variable's name and both entry assembly names.
- `Elarion.Schema/OperationSchemaGeneration.cs` is removed, with its `OutputPath` and `ELARION_SCHEMA_OUTPUT`, which
  nothing reads (FR-009).
- The tool's `SchemaGenerationEnvironment` sets the new variable.

## The seam (`Elarion.AspNetCore`, beside `IElarionEndpointContributor`)

- `IBuildTimeDocument`:
  - `string Path`, relative, with forward slashes;
  - `Task WriteAsync(Stream destination, CancellationToken cancellationToken)`.
- The documentation says a package registers one per document. The tool writes every registration it resolves from
  the started host.

## The OpenAPI documents (`Elarion.AspNetCore.OpenApi`)

- `OpenApiBuildTimeDocument : IBuildTimeDocument`, internal:
  - It resolves the keyed `IOpenApiDocumentProvider` of its document and serializes the document as JSON, in the
    `OpenApiVersion` of the document's `OpenApiOptions` (FR-002). Microsoft registers the provider for any key and
    `OpenApiVersion` defaults to 3.2. A probe against 11.0.0 returned the document with its routes and no `servers`.
  - Microsoft names a document in lower case, so the key and the path use the lower-case name:
    `openapi/{name}.json` (FR-003).
- `AddElarionOpenApi(documentName, …)` registers one, so the package defaults (the default document and each HTTP
  API's) and a host composed by hand get it alike (FR-001).

## The tool (`Elarion.AspNetCore.SchemaGeneration.Tool`)

- A new option, `--documents <directory>`. Without it, the documents go to the directory of `--output`.
- After the schema and the UI packages:
  - It writes each `IBuildTimeDocument` of the host into memory, with the same failure rule as the UI packages: an
    exception becomes `Document 'openapi/v1.json': …` and nothing is written (FR-006).
  - The files are written after every part has succeeded, and added to the file list (FR-004).
  - Console: `Elarion document written to {path}`.
- `HostingListener` stays as it is: the hosted services are already removed (FR-005). The documents are produced from
  the same started host.
- The tool references no OpenAPI package (FR-007). The interface comes through `Elarion.AspNetCore`, which it already
  references.

## MSBuild (`Elarion.AspNetCore.SchemaGeneration/build*`)

- Props:
  - `ElarionDocumentsOutputDirectory` defaults to `$(BaseIntermediateOutputPath)`.
- Targets:
  - Pass `--documents "$(_ElarionDocumentsOutputDirectory)"`.
  - A target before `GenerateElarionSchema` warns when `OpenApiGenerateDocuments` is `true` (FR-010). The warning code
    is `ELARIONRPCGEN001`, the tool's prefix.
  - The documents' paths are not known before the host runs, so the incremental `Outputs` stay the schema files. The
    documents are written in the same run and listed in the cache.
- `buildMultiTargeting` hands `GenerateElarionSchema` to the inner build of one framework, so it needs no change.

## Tests

- **`OperationSchemaGenerationToolTests`** (a real fixture application, built and exported):
  - A fixture that references `Elarion.AspNetCore.OpenApi`, with an `[HttpEndpoint]` handler, a handler in an HTTP API
    the host maps, and a hosted service that throws on start. The export writes `rpc-schema.json`,
    `openapi/v1.json` and `openapi/{api}.json`, and the file list names all three (FR-001, FR-003, FR-004, FR-005).
  - The document's paths and the API document's routes are checked. The served document is compared from a
    `TestServer` test, not from the tool test.
  - `ElarionDocumentsOutputDirectory` moves them.
  - A host without the OpenAPI package writes no `openapi` folder (FR-011).
  - A failing document: a `UseOpenApi` configuration with a document transformer that throws. The run fails, names
    `openapi/v1.json` and writes nothing (FR-006).
  - The existing `IsRunning_DetectsSchemaGenerationToolEntryAssemblyName` becomes a theory over both entry assembly
    names, against `BuildTimeExport` (FR-008).
  - The build target with `OpenApiGenerateDocuments=true` prints the warning (FR-010).
- **`AspNetCore/OpenApi…`**: `OpenApiBuildTimeDocument` writes the document `MapOpenApi` serves, apart from `servers`,
  for the default document and an HTTP API's (FR-002).
- **FR-007:** the tool's deps file names no OpenAPI package. `Elarion.AspNetCore.SchemaGeneration` ships no build
  output and declares no dependency, so the tool is all it brings.

## Docs

- `openapi.mdx`: "Export the document at build time" now uses Elarion's export. It keeps a short note for a host that
  keeps Microsoft's exporter, which runs every hosted service, guarded by the switch.
- `schema-generation.mdx`: the export writes the documents, the new property, `BuildTimeExport`.
- `troubleshooting.mdx`, `CONTRIBUTING.md`, `packages.mdx`, `CHANGELOG.md` (breaking).
- The architecture rule in `AGENTS.md`.
- ADR-0026 gets the "Amended by" note, as it has for ADR-0219.
- `GLOSSARY.md`: **Build-time export**.
