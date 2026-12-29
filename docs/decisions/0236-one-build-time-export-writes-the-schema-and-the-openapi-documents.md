---
type: Architecture Decision Record
title: "ADR-0236: One build-time export writes the schema and the OpenAPI documents"
description: "Elarion's build-time export writes the host's OpenAPI documents in the same inert start as rpc-schema.json, through a seam the OpenAPI package fills, so a build starts the host once and no hosted service runs; one switch, BuildTimeExport.IsRunning in Elarion core, recognizes Elarion's export and Microsoft's, and replaces OperationSchemaGeneration."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T10:30:00Z }
status: stable
---
# ADR-0236: One build-time export writes the schema and the OpenAPI documents

- Status: Accepted
- Date: 2026-12-18
- Amends: [ADR-0026](0026-openapi-http-transport.md) (the OpenAPI document is no longer exported by Microsoft's tool,
  and the two exporters were not aligned)
- Amended by: [ADR-0315](0315-a-released-contract-is-kept-until-somebody-takes-it-back.md) (the export writes one
  more document and compares them with those of the last release)
- Related: [ADR-0161](0161-the-operation-wire.md) (the export reads the prefix from the mapped routes),
  [ADR-0214](0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md) (one start writes every
  UI package's schema), [ADR-0233](0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md) (one document per HTTP API),
  [spec 0080](../../specs/0080-one-build-time-export.md)

## Context

A host has two contracts it may write at build time: the schema (`rpc-schema.json`, with each UI package's schema) and
its OpenAPI documents. ADR-0026 gave them two exporters: `Elarion.AspNetCore.SchemaGeneration` for the schema, and
Microsoft's `Microsoft.Extensions.ApiDescription.Server` (`OpenApiGenerateDocuments`, run by `GetDocument.Insider`)
for OpenAPI. It found the two "structurally aligned" and their differences cosmetic.

They are not. Both run the application's entry point until its host has started, but they start different hosts:

- Elarion's tool removes every hosted service except the web host's own, which builds the routes. The start check,
  the migration plan, the outbox, the scheduler and the application's own hosted services do not run.
- `GetDocument.Insider` replaces only the server and the host lifetime, and waits until the host has started. Every
  hosted service runs. A build that exports the OpenAPI document connects to the database and migrates it.

The published page advised moving side-effecting work into a hosted service, which is right for Elarion's export and
wrong for Microsoft's. The switch that guards startup work, `OperationSchemaGeneration.IsRunning` in `Elarion.Schema`,
recognizes Elarion's tool only. A host that exported both contracts had to guard its startup twice: once with the
switch, once by hand against the entry assembly `GetDocument.Insider`, and remove the hosted services itself for the
second. It also had to reference `Elarion.Schema` just to reach the switch. A consuming application asked for one
switch for both exports.

One switch alone treats the symptom. The build would still start the host twice, the two starts would still behave
differently, and every application would still have to remove its hosted services for Microsoft's export.

Two facts make one export possible without leaking OpenAPI into Elarion's tool:

- Since .NET 10, `Microsoft.AspNetCore.OpenApi` resolves each document through a public `IOpenApiDocumentProvider`,
  a keyed service resolved with the document's name. It applies the document's transformers, so a caller outside Microsoft's tool gets the
  document `MapOpenApi()` serves, without the `servers` a request adds.
- The tool already has the host's services. Packages register what `app.MapElarion()` maps through a seam in
  `Elarion.AspNetCore` (`IElarionEndpointContributor`). The documents can reach the tool the same way.

## Decision

1. **One export writes every contract.** Elarion's build-time export writes each OpenAPI document of the host, the
   default document and one per HTTP API (ADR-0233), in the same start of the host as `rpc-schema.json` and the UI
   packages' schemas. A build starts the host once, and the host it starts is inert: no hosted service runs but the web
   host's own.
2. **The export knows no OpenAPI.**
   - `Elarion.AspNetCore` gets a seam, `IBuildTimeDocument`: a path below the documents directory, and a method that
     writes the document. A package registers one per document it describes.
   - `Elarion.AspNetCore.OpenApi` registers one for each document it adds, at `openapi/{name}.json`, the path it is
     served at. It writes the document from `IOpenApiDocumentProvider` in the OpenAPI version the document's options
     name.
   - The tool and `Elarion.AspNetCore.SchemaGeneration` reference no OpenAPI package, and `Elarion.AspNetCore.OpenApi`
     stays the only package that references `Microsoft.AspNetCore.OpenApi`.
   - The architecture rule "no Elarion OpenAPI MSBuild package" becomes: no OpenAPI-specific MSBuild package and no
     OpenAPI client generator. The build-time export writes the documents a host registers.
3. **Where the documents go.**
   - The documents go below `ElarionDocumentsOutputDirectory`, which defaults to `obj/` like the schema, at the path
     the seam names.
   - They are listed in the file list `ElarionGetSchemaDocuments` returns.
   - As with the UI packages, nothing is written unless every schema and every document was produced. A failure names
     the document.
   - The existing properties keep their names. `ElarionGenerateSchema` turns on the export of the schema and of the
     documents.
4. **One switch, in core.** `BuildTimeExport.IsRunning` (`Elarion.Hosting`, package `Elarion`) replaces
   `OperationSchemaGeneration`, which is removed with its unused `OutputPath`.
   - It is true while Elarion's export runs the application, recognized by its environment variable or its entry
     assembly.
   - It is also true while `GetDocument.Insider` runs it, so startup work guarded once is skipped by either exporter.
   - It lives in core, which every host references, rather than in `Elarion.Schema`, which a host references only when
     it exports.
5. **Both exporters on is a warning.** A project that sets `ElarionGenerateSchema` and `OpenApiGenerateDocuments`
   gets a build warning. It names the second property: the document would be written twice, once by a start of the
   host that runs every hosted service.

## Consequences

- A build that exports the schema and the OpenAPI documents starts the application once and runs none of its hosted
  services. The workaround the OpenAPI page showed, removing the hosted services by hand under `GetDocument.Insider`,
  is no longer needed for Elarion's export.
- A host that used Microsoft's exporter moves to Elarion's: it removes `OpenApiGenerateDocuments` and the reference to
  `Microsoft.Extensions.ApiDescription.Server`, and sets `ElarionGenerateSchema`.
- The file names change from `{ProjectName}.json` to `openapi/{name}.json`, the URL the document is served at. A host
  that commits the document sets `ElarionDocumentsOutputDirectory`.
- `OperationSchemaGeneration` is removed, and its environment variable `ELARION_SCHEMA_GENERATION` becomes
  `ELARION_BUILD_EXPORT`. Code that guarded startup work with it switches to `BuildTimeExport.IsRunning`, in a package
  the host already references.
- A host that exports only OpenAPI documents still gets an `rpc-schema.json`, in `obj/` by default. Writing it costs
  nothing the start has not already paid.
- A document written outside a request has no `servers`, as under Microsoft's export.
- A host composed by hand gets the documents too, because `AddElarionOpenApi` registers the seam.

## Rejected alternatives

- **One switch with a neutral name, and nothing else.** This is what the feedback asked for. It leaves two starts per
  build with two behaviors, and every application would still remove its hosted services for Microsoft's export.
- **Elarion leaves out its own hosted services under `GetDocument.Insider`.** This covers the start check, the
  migration plan, the outbox and the scheduler, but not the application's own hosted services. It also leaves two
  starts per build.
- **Elarion's export starts the hosted services, as Microsoft's does.** Then a build needs the database, the broker
  and every remote service a hosted service talks to.
- **The tool resolves `IOpenApiDocumentProvider` itself,** by referencing `Microsoft.AspNetCore.OpenApi` or by
  reflection. The reference leaks OpenAPI into the tool, which every exporting host loads. Reflection contradicts the
  preference for generated, trimmable code. The seam costs one interface.
- **A separate Elarion MSBuild package for OpenAPI.** It would start the host a second time, which is the problem
  this decision removes.
- **Refusing Microsoft's exporter at run time,** failing when the entry assembly is `GetDocument.Insider`. Other tools
  load applications through it, and a host may keep Microsoft's export on purpose. A warning where both are on is
  enough.
- **Renaming `ElarionGenerateSchema` and the other properties** to neutral names. That changes every exporting project
  for no change in behavior. The properties describe the export, and the export now writes more.
