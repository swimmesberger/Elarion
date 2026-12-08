---
type: Specification
title: "Spec 0034: the operation wire"
description: "Each operation is served at its own URL, POST {prefix}/{operation} with a JSON body and QUERY beside it for a query, answering 200, 204 or a problem details body with code, data and reference; the Idempotency-Key header keys a call; MapElarionOperations maps the operations and MapElarion does so at /rpc; JSON-RPC over HTTP and its batch are removed; the schema carries the prefix and each operation's module, and exports one module for its own client; two modules declaring one operation are a build error."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Spec 0034: the operation wire

This spec changes what the published page on JSON-RPC (now [Operation wire](../docs/capabilities/transports/operations.mdx))
described before it, which is the baseline: a host served its operations as JSON-RPC 2.0 on one `POST /rpc`, with the
operation in the body's `method`, the idempotency key at `params._meta`, a numeric JSON-RPC error code, and a batch of
calls in one request. It builds slice F of [The next generation](../docs/next-gen.md) (section 4) and step 5 of
[Packaged modules](../docs/packaged-modules.md) (section 13). Why it is shaped this way, and what was rejected, is in
[ADR-0161](../docs/decisions/0161-the-operation-wire.md) and
[ADR-0162](../docs/decisions/0162-an-operation-belongs-to-one-module.md).

## Intent

Everything a log, a trace, a proxy, a rate limit or a browser's network panel reads from HTTP says what happened:
which operation ran, whether it was a read, and whether it failed and why. A generated client keeps its surface, and
a packaged module ships a client of its own operations only.

## User scenarios

### An operation is called at its own URL (P1)

- Given an operation `things.create`, when a caller sends `POST /rpc/things.create` with a JSON body, then the
  handler runs with the body as its request and the answer is `200` with the response.
- Given an operation without a value (`Unit`, or a response with no member), when it is called, then the answer is
  `204` with no body.
- Given the name in another case (`/rpc/Things.Create`), then the same operation runs.
- Given no body, then the request is the empty object.

### A query is a read (P1)

- Given a query (its request implements `IQuery`), when a caller sends `QUERY /rpc/things.find` through Kestrel, then
  it runs; under `POST` it runs too.
- Given a command, when it is called under `QUERY`, then the answer is `405` with `Allow: POST`; under `GET`, `405`.
- Given a cross-site `QUERY`, then the cross-origin protection refuses it as it refuses a cross-site `POST`.

### A request the wire refuses (P1)

- Given a name the wire does not serve, or an operation that is not on the wire, then `404` with the code
  `operation.not_found`.
- Given a body sent as `text/plain`, a form, multipart or without a content type, then `415` with the code
  `request.unsupported_media_type`, and the handler is not called; any `+json` type is accepted.
- Given a body that is not JSON, is `null`, or does not bind to the request, then `400` with the code `validation`,
  naming the field where one is known.
- Given a caller the operation's gate refuses, then the gate's answer, before the body is judged.

### A failure is HTTP (P1)

- Given a handler that fails with an `AppError`, then the answer is a problem details body with `code`, and `data`
  when the error carries it, with the status of its kind from `HttpAppErrorMapper`.
- Given an exception, then `500` with the code `internal` and a `reference`.

### An idempotent call is keyed by a header (P1)

- Given an `[Idempotent]` operation and an `Idempotency-Key` header, then the handler sees the key; without the
  header, it sees none.

### The host maps the operations (P1)

- Given `MapElarionOperations("/api")`, then each operation is one endpoint named after it under `/api`, in the
  returned group, which carries the host's conventions to every operation.
- Given a second call, then it throws; given no registration of the wire, then it throws naming the call to add.
- Given `MapElarion()`, then the operations are at `/rpc`; given `MapElarionOperations` before it, then `MapElarion()`
  leaves them where they are.

### JSON-RPC over HTTP is gone (P1)

- Given a host, then there is no `MapElarionJsonRpc`, `AddElarionJsonRpc`, `JsonRpcOptions`, batch, `MaxBatchSize`
  or `IBatchExecutionStrategy`, and the generated client has no `$batch`; MCP serves its tools without the operation
  wire.

### The schema and OpenAPI describe the wire (P1)

- Given a host that maps its operations at `/api`, when the export tool runs, then `rpc-schema.json` has
  `"prefix": "/api"`; code between `Build()` and `Run()` runs, and hosted services that need infrastructure do not.
- Given OpenAPI 3.2 (the default), then each operation is a path item with its name as `operationId` and its module as
  tag, a query under `query` with the id and under `post` without one, and `204` for an operation without a value.
- Given OpenAPI 3.1, then a query is under `post` only, with its id.

### The generated client uses the wire (P1)

- Given a client generated from a schema with a prefix, then each call goes to `{url or prefix or /rpc}/{operation}`,
  a query under `QUERY` (or `POST` with `queryMethod: 'POST'`), a command under `POST`, with the key of an idempotent
  call in the `Idempotency-Key` header.
- Given a `204`, then the result is empty; given a problem details body, then an `RpcError` with `status`, `kind`,
  `code`, `data` and `reference`, the kind from the method's declared contract for the code, else from the status.

### An operation belongs to one module (P2)

- Given two modules that declare one operation name (in any case), then the build fails with `ELMOD019` naming the
  operation and both modules; a duplicate within one module stays the warning `ELRPC003`.
- Given the schema of a host, then each method names its module.
- Given the export with `--module Billing`, then the schema holds Billing's operations, its capability module with
  its feature flags, its permissions, the roles its handlers require and its constants, and names the module; given a
  module with no operation on the wire, then the export is refused.
- Given the client generator run over a module's schema, then the client holds that module's operations and exports
  `rpcModule`.
- Given a host whose modules serve operations on the wire, when it writes its composition document, then each
  module lists the names of its operations on the wire as `operations`, sorted, switched off or not; an operation
  served only over MCP or a connection is not listed.

## Requirements

- **FR-001**: Each operation on the wire MUST be served at `{prefix}/{operation}` under `POST`, the name matched
  without regard to case, the body read as the request DTO, an absent body as `{}`.
- **FR-002**: A query MUST also be served under `QUERY`; a command MUST NOT be, and MUST answer `405` with
  `Allow: POST` there. No operation MUST be served under `GET`.
- **FR-003**: A success MUST answer `200` with the response, or `204` without a body for an operation without a value.
- **FR-004**: A failure MUST answer a problem details body with `code`, `data` and `reference` and the status of its
  kind from `HttpAppErrorMapper`; an unexpected exception MUST answer `500` with `internal` and a reference.
- **FR-005**: An unknown name MUST answer `404`, a request without a JSON media type `415` before the body is read,
  and a body that is not JSON, is `null` or does not bind `400` with the field errors; the gate's refusal MUST come
  first.
- **FR-006**: The `Idempotency-Key` header MUST key an `[Idempotent]` operation's call.
- **FR-007**: `MapElarionOperations(prefix = "/rpc")` MUST map one named endpoint per operation into a returned
  `RouteGroupBuilder`, MUST throw when called twice, and `MapElarion()` MUST call it at `/rpc` unless it was called.
- **FR-008**: The cross-origin protection MUST check `QUERY` as it checks `POST`.
- **FR-009**: JSON-RPC over HTTP, its batch and the client's `$batch` MUST be removed; MCP MUST NOT depend on the wire.
- **FR-010**: The export tool MUST run the application until the host starts, without starting hosted services
  other than the web host's own, and MUST write the mapped prefix into the schema.
- **FR-011**: OpenAPI MUST describe each operation as its own path item named by its `operationId`; under 3.2 a query
  under `query` and `post` with one id; under 3.0 and 3.1 under `post` alone.
- **FR-012**: The generated client MUST keep `rpc.{path}(input)`, send to the operation's URL with the schema's
  prefix as default and `url` as override, send `QUERY` for a query unless `queryMethod: 'POST'`, and read the status
  and problem details into `RpcError`.
- **FR-013**: The generator MUST record each operation's module, and two modules declaring one operation name MUST be
  the error `ELMOD019`.
- **FR-014**: The schema MUST name each method's module, and the export MUST take a module and write only its
  operations and vocabulary, refusing a module without operations.
- **FR-015**: `HandlerTransports.JsonRpc` and `ElarionCapability.JsonRpc` MUST be renamed `Rpc`, with no alias.
- **FR-016**: The composition document MUST list each module's operations on the wire, in format 1.

## Success criteria

- **SC-001**: The Billing sample calls its operations on the new routes, its client is regenerated from a schema with
  the prefix, and its web app type-checks and builds.
- **SC-002**: The generated `rpc-types.ts`, `rpc-schemas.ts` and `rpc-client.ts` type-check under
  `moduleResolution: NodeNext`.

## Out of scope

- Renaming `Elarion.JsonRpc`, `JsonRpcSchemaExporter`, the client generator package and the `ElarionJsonRpc*` MSBuild
  properties. Done since, apart from `Elarion.JsonRpc`, which holds only MCP's format
  ([ADR-0169](../docs/decisions/0169-what-serves-the-operation-wire-is-named-after-operations.md)).
- A file sent as raw bytes on the wire.
- Client-event topics with a module of their own.

## Decisions

- [ADR-0161](../docs/decisions/0161-the-operation-wire.md): the wire, the mapping call, the schema prefix, the removal
  of JSON-RPC over HTTP and OpenAPI; amends [ADR-0021](../docs/decisions/0021-idempotency.md).
- [ADR-0162](../docs/decisions/0162-an-operation-belongs-to-one-module.md): the module of an operation, `ELMOD019`
  and the module export.
