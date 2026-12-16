---
type: Specification
title: "Spec 0062: a typed client for HTTP endpoints that are not operations"
description: "The exported schema lists the [HttpEndpoint] handlers that are not operations, with their request, limits, errors and the route the application maps, and the TypeScript client generator writes a typed client for them; they stay uncallable over the operation wire, MCP and connections."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T10:00:00Z }
status: draft
---
# Spec 0062: a typed client for HTTP endpoints that are not operations

## Intent

The published pages [TypeScript client](../docs/capabilities/transports/typescript-client.mdx) and
[HTTP endpoints](../docs/capabilities/transports/http-endpoints.mdx) are the baseline: the exported schema listed the
operations, so a handler with `[HttpEndpoint]` and no `[Handler]` was absent from it. A first-party TypeScript
application calls such handlers too: a POST that takes up to a thousand ids and some options and answers a PDF is an
HTTP endpoint because its answer is a file, not because someone else calls it. That application wrote the request type,
the enum's values, the limits and the URL by hand, and nothing failed when the server's changed. After this change the
schema lists these endpoints and the generator writes a client for them from the same declarations it reads for
operations. Being in the schema does not make a handler callable anywhere new.

## User scenarios

### A report is downloaded with typed params (P1)

- Given a handler `ExportStatements` in the module `Banking` with `[HttpEndpoint(HttpVerb.Post, "statements/export")]`,
  a `Query` with `[Length(1, 1000)] int[] Ids` and an enum `Format`, and the answer `Result<ElarionFile>`, when the
  schema is exported and the client generated, then `http.banking.exportStatements({ids, format: 'Pdf'})` compiles,
  a format the enum does not have does not, the request is posted to the route the application maps, and the answer is
  a `File` with the name the server gave.
- Given 1,001 ids, when the client is called, then it throws the validation error before a request is sent, keyed by
  the member, and `httpLimits['banking.exportStatements'].ids.maxItems` is `1000`.

### A request that is not a JSON body (P2)

- Given a handler whose members are bound from the route, the query and a header, when it is called with one params
  object, then each member is sent where the server reads it.
- Given a form with a file and fields on an idempotent handler, when it is called with a `File`, then the request is
  multipart and carries an idempotency key.

## Requirements

- **FR-001**: The exported schema MUST list every mapped `[HttpEndpoint]` handler that is not served by the operation
  wire in an `endpoints` block: its verb, its route as the application maps it (group prefixes included, constraints
  dropped), its request schema with the declared limits, its answer (`file` or `result`), its module, its declared
  errors, and what it requires.
- **FR-002**: For an endpoint whose request is not its JSON body, the schema MUST say for each member the server binds
  where it travels (`route`, `query`, `header`, `form`, `body`) and under which name.
- **FR-003**: An endpoint in that block MUST NOT become an operation: it is in no method list, and the operation wire,
  MCP and connections answer it as unknown. A handler that is served by the operation wire is not in the block.
- **FR-004**: The TypeScript generator MUST write `http-client.ts` from the block: a function per endpoint with typed
  params, result and declared errors, validation before sending, the limits, the requirements and a URL builder. It
  throws the error types of the operation client.
- **FR-005**: A schema exported for one module MUST list that module's endpoints only.
- **FR-006**: A schema without such endpoints MUST be unchanged byte for byte, and so MUST the files generated from it.
- **FR-007**: Two handlers with one client name MUST be reported when the application builds (`ELHTTP009`), and the
  export MUST refuse two endpoints with one name and different requests. An endpoint mapped twice is listed once, at
  the route mapped first.

## Success criteria

- **SC-001**: An application calls a file download with no hand-written request type, enum values, limit or URL.
- **SC-002**: Renaming a member, an enum value or a route on the server breaks the client's type check or is followed
  by the generated client without an edit.

## Out of scope

- A client for other languages or third parties: that contract stays the OpenAPI document.
- Request presets, sort keys, resource events and the answer narrowing of decisions, for endpoints. Declare the handler
  as an operation to get them.
- Endpoints the application maps itself (`MapGet`, controllers).
- Streaming a response in the typed function: `client.fetch` hands out the unread `Response`.

## Decisions

- [ADR-0214](../docs/decisions/0214-the-first-party-client-covers-http-only-endpoints.md): the first-party client
  covers HTTP endpoints that are not operations.
