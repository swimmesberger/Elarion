---
type: Architecture Decision Record
title: "ADR-0169: What serves the operation wire is named after operations"
description: "The schema export moves out of Elarion.JsonRpc into a new package, Elarion.Schema, as OperationSchemaExporter, OperationSchemaExportOptions and OperationSchemaGeneration; the build properties lose JsonRpc (ElarionGenerateSchema, ElarionSchema*, the target GenerateElarionSchema); the npm package becomes @swimmesberger/elarion-client-generator with the bin of that name; the ELRPC diagnostics take the category Elarion.Operations; Elarion.JsonRpc keeps its name because it now holds only JSON-RPC, MCP's format, and Elarion.AspNetCore no longer references it; the old docs URL redirects to the operation wire's page."
status: stable
---
# ADR-0169: What serves the operation wire is named after operations

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0161](0161-the-operation-wire.md) (whose consequences left these names open),
  [ADR-0162](0162-an-operation-belongs-to-one-module.md) (the module's own schema),
  [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) (where behavior lives)

## Context

[ADR-0161](0161-the-operation-wire.md) replaced JSON-RPC over HTTP with the operation wire and kept JSON-RPC as MCP's
format. It left open that the names of what serves the new wire still said JSON-RPC: the schema exporter
(`JsonRpcSchemaExporter`, its options, the `JsonRpcSchemaGeneration` guard), the MSBuild properties of the build-time
export (`ElarionJsonRpcGenerateSchema`, `ElarionJsonRpcSchema*`), the npm package that generates the TypeScript client
(`@swimmesberger/elarion-jsonrpc-client-generator`), the category of the `ELRPC` diagnostics and the published page's
old URL. A reader who meets `JsonRpcSchemaExporter` asks where the JSON-RPC is; there is none on the wire it describes.

The exporter lived in `Elarion.JsonRpc` beside the JSON-RPC envelopes, `JsonRpcDispatcher` and MCP's tool model. MCP
builds its tool input schemas with the exporter's JSON Schema builder, and `Elarion.AspNetCore` referenced
`Elarion.JsonRpc` although the operation wire uses nothing in it. So renaming the types alone would have left a
package whose name described half of it.

## Decision

1. **The schema export moves to a new package, `Elarion.Schema`.** It references `Elarion.Abstractions` only and
   holds `OperationSchemaExporter`, `OperationSchemaExportOptions` and `OperationSchemaGeneration` (namespace
   `Elarion.Schema`). "Schema" is the glossary's term for `rpc-schema.json`; "operation" says what the schema
   describes. The exporter's overload that took a `JsonRpcDispatcher` is removed: it read the dispatcher's registry,
   which callers pass directly.
2. **`Elarion.JsonRpc` keeps its name**, since what is left in it is JSON-RPC: MCP's format and tool model, and
   `JsonRpcDispatcher` for a custom transport. It references `Elarion.Schema` for MCP's input schemas.
   `Elarion.AspNetCore` no longer references it, so a host without MCP no longer gets it.
3. **The build properties lose `JsonRpc`.** `ElarionGenerateSchema`, `ElarionGenerateSchemaOnBuild`,
   `ElarionSchemaOutputPath`, `ElarionSchemaOutputDirectory`, `ElarionSchemaFileName`, `ElarionSchemaEnvironment`,
   `ElarionSchemaApplicationArguments`, `ElarionSchemaGenerationOptions`, `ElarionSchemaToolPath`,
   `ElarionSchemaTargetFramework`; the targets `GenerateElarionSchema` and `ElarionGetSchemaDocuments`; the project
   capability `ElarionGenerateSchema`; the environment variables `ELARION_SCHEMA_GENERATION` and
   `ELARION_SCHEMA_OUTPUT`. The tool's assembly keeps its name, `dotnet-elarion-getrpcschema`, which already says
   "rpc schema" as the file does.
4. **The npm package is `@swimmesberger/elarion-client-generator`**, in `src/elarion-client-generator`, with the bin
   `elarion-client-generator`. It generates the whole client of a schema: the operations, the session client, the
   client events and the constants, so the name says "client", the glossary's word for what it writes, rather than
   "operation", which would describe one of its files.
5. **The `ELRPC` diagnostics take the category `Elarion.Operations`.** The ids stay: `RPC` is the wire's short name
   in code (`HandlerTransports.Rpc`, `rpc-schema.json`, `RpcError`), and a diagnostic id is what a suppression
   names. The two messages that said "JSON-RPC" for the operation wire (`ELRPC005`, `ELRPC008`) say "operation
   wire".
6. **The old page URL redirects.** `/docs/capabilities/transports/json-rpc/` is exported as a page that sends the
   browser to the operation wire's page with a meta refresh and names it canonical, since the static export on GitHub
   Pages has no server-side redirect. The website keeps a table of moved pages for the next move.

## Rejected alternatives

- *Rename the types and leave them in `Elarion.JsonRpc`.* The package name would describe the half that is not the
  schema, and every operation-wire host would keep referencing JSON-RPC.
- *Move the exporter into `Elarion` core.* It is build-time reflection code used by the schema tool and MCP only; core
  would carry it for every application, worker and test project.
- *Move the exporter into `Elarion.AspNetCore`.* MCP's tool schemas, in a protocol package, would then depend on a host
  package, the reverse of the protocol/host split.
- *Rename `Elarion.JsonRpc` too* (to `Elarion.Mcp` or similar). It holds `JsonRpcDispatcher` for a custom transport as
  well as MCP's model, and both are JSON-RPC, so the name is accurate.
- *`@swimmesberger/elarion-operation-client-generator`, or `-rpc-client-generator`.* The first names one part of what
  it writes; the second keeps a wire's short name in a package that a reader meets before the wire.
- *Keep the old names as aliases* (a second package id, `[Obsolete]` types, both property spellings). The branch keeps
  no backward compatibility ([the next generation](../next-gen.md), section 1); two spellings would be documented,
  tested and searched for forever.
- *A server-side redirect.* GitHub Pages serves files; there is no redirect rule to write.

## Consequences

- Breaking for consumers: `using Elarion.JsonRpc;` for the exporter becomes `using Elarion.Schema;` with a reference
  to `Elarion.Schema` (the build-time package brings it), the MSBuild properties and target are renamed, and the npm
  dependency and the `gen` script name the new package and bin. A host that called the exporter with a
  `JsonRpcDispatcher` passes `dispatcher.Registry`. A host that relied on `Elarion.AspNetCore` for `Elarion.JsonRpc`
  references it itself.
- The new npm name needs its own trusted-publisher policy on npmjs.com before the publish workflow can release it, as
  every npm package of the repository has one; the old package stays published at its last version.
- `docs/decisions/`, `specs/`, the research notes and the changelog's released sections keep the old names: they are
  history.
- Not changed: `rpc-schema.json`, the `/rpc` prefix, `HandlerTransports.Rpc`, `RpcError` and the `ELRPC` ids, which
  name the wire by its short name; `JsonRpcTelemetry`, which is MCP's and `JsonRpcDispatcher`'s.
