---
type: Architecture Decision Record
title: "ADR-0161: The operation wire"
description: "Each operation of a host is served at its own URL, POST {prefix}/{operation} with the request DTO as a JSON body, and under QUERY as well for a query; the answer is 200 with the response DTO, 204 without a value, or a problem details body with code, data and reference and the status of HttpAppErrorMapper; the Idempotency-Key header keys an idempotent call; MapElarionOperations maps the operations once per host and MapElarion calls it at /rpc; the schema export runs the host until it starts and writes the mapped prefix; JSON-RPC over HTTP, its batch and the client's $batch are removed, and JSON-RPC stays MCP's format; the OpenAPI document describes each operation as its own path item."
status: stable
---
# ADR-0161: The operation wire

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amends: [ADR-0021](0021-idempotency.md) (on the wire the key of a call is the `Idempotency-Key` header;
  `params._meta` stays MCP's)
- Related: [The next-generation application model](../next-gen.md) (section 4, slice F),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition entry and `MapElarion`),
  [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) (the stable code),
  [ADR-0026](0026-openapi-http-transport.md) (the OpenAPI package),
  [ADR-0162](0162-an-operation-belongs-to-one-module.md) (the module of an operation),
  [research note](../research/2026-12-05-rpc-over-http-one-url-per-operation.md),
  [spec 0034](../../specs/0034-operation-wire.md)

## Context

Before this decision a host served its operations as JSON-RPC 2.0 over HTTP: one `POST /rpc`, the operation name in
the body's `method`, the request in `params`, the idempotency key at `params._meta`, an error as a JSON-RPC error
object with a numeric code, and a batch of calls in one request. The envelope hid every fact a log, a trace, a
proxy, a rate limit or a browser's network panel reads from HTTP: which operation ran, whether it was a read, and
whether it failed. The batch made the one `Idempotency-Key` header ambiguous, so the key had to move into the body.

Section 4 of [the next-generation application model](../next-gen.md) decided to move the envelope into HTTP and
gave the rules, with their precedents in the research note: nine RPC-over-HTTP systems put the operation name in the
path, five derive the status from a closed set of codes, and MCP's own revision now requires the method name in a
header for intermediaries. What that section left to slice F is recorded here: the wire's exact answers, the
mapping call, how the client learns where the operations are, what happens to JSON-RPC, and how OpenAPI describes
the wire.

## Decision

1. **One URL per operation.** Each operation on the wire (`HandlerTransports.Rpc`, renamed from `JsonRpc`) is
   served at `{prefix}/{operation}`, the operation name verbatim with its dot: `POST /rpc/invoices.create`. The
   name matches without regard to case, as the bus keys it. The body is the request DTO and is sent as
   `application/json` (any `+json` type too); a request without a JSON content type is refused with `415` before the
   body is read, because a cross-site form or a `no-cors` fetch sends exactly that without a CORS preflight. An empty
   body counts as `{}`.
2. **`POST` for every operation, `QUERY` beside it for a query, never `GET`.** A query is an operation whose request
   implements `IQuery`; the schema marks it `readOnly`. It is served under `QUERY` (RFC 10008) and `POST` at the same
   URL with the same body. A command is served under `POST` only, and a command called under `QUERY` answers `405`
   with `Allow: POST`; `GET` answers `405` from routing. Kestrel and endpoint routing carry `QUERY` through
   `MapMethods`, tested on a real Kestrel host. The cross-origin protection checks `QUERY` like `POST`.
3. **The answer is HTTP.** A success is `200` with the response DTO, or `204` with no body for an operation without a
   value: `Unit`, or a response type with no member to write, as an `[HttpEndpoint]` decides it. A failure is a
   problem details body (RFC 9457) with the extension members `code`, `data` and `reference`, and the status of the
   kind from `HttpAppErrorMapper`, the mapping `[HttpEndpoint]` uses; the code decides where the status is shared
   (`Conflict` and `DecisionRequired` both answer `409`). A request that never reaches a handler answers the same
   way with a framework code: `404` `operation.not_found` for a name the wire does not serve (an operation that is
   not on the wire included), `405` `request.method_not_allowed`, `415` `request.unsupported_media_type`, and `400`
   `validation` with the field errors for a body that is not JSON, is `null`, or does not bind to the request. A
   caller the operation's gate refuses gets the gate's `401` or `403` before a body refusal, as on every transport.
   An unexpected exception answers `500` with the code `internal` and the support reference.
4. **The `Idempotency-Key` header keys the call** of an `[Idempotent]` operation. A request is one call, so the
   header is no longer ambiguous.
5. **Each call runs in the request scope**, where `UseElarion()` set the current user; the wire opens no child
   scope of its own.
6. **`MapElarionOperations(prefix = "/rpc")`** maps the operations, one endpoint per operation named after it, in a
   `RouteGroupBuilder` it returns, so the host adds a rate limit, CORS or an endpoint filter to all of them.
   Authorization stays in the handler pipeline; `RequireAuthorization()` on the group adds a host condition. The
   operations are mapped once per host and a second call throws. `MapElarion()` calls it at `/rpc` unless the host
   called it before, in which case `MapElarion()` leaves the operations where the host put them. A last endpoint
   `{prefix}/{operation}` answers the `404`, `405` and `415` above; routing prefers every operation's literal route to
   it. `AddElarion` registers the wire (`AddElarionOperations`) when a composed module has an operation on it.
7. **The schema carries the prefix.** The export tool runs the application's entry point until its host has
   started, inert: the server is a no-op, the lifetime waits for nothing, and no hosted service runs but the web
   host's own, which builds the request pipeline. It reads the prefix from the routes of the operations' endpoints
   and writes it as `prefix` into `rpc-schema.json`; the generated client takes it as its default URL, and its `url`
   option overrides it. Code between `Build()` and `Run()` now runs under the export; work that needs infrastructure
   belongs in a hosted service.
8. **JSON-RPC over HTTP is removed**: `MapElarionJsonRpc`, `AddElarionJsonRpc`, `JsonRpcOptions`, the batch,
   `MaxBatchSize`, `IBatchExecutionStrategy` and the client's `$batch`. `Elarion.JsonRpc` stays as MCP's format and
   as the protocol a custom transport may reuse: `JsonRpcDispatcher` dispatches a JSON-RPC message without binding
   a wire, and MCP keeps its endpoint, since MCP requires JSON-RPC on one URL.
9. **OpenAPI describes the wire.** Each operation is its own path item with the operation name as `operationId`,
   its module as its tag, the request as the JSON body and the `200` or `204` answer beside the problem details of
   the error kinds. The document is OpenAPI 3.2 by default, where a query is described under `query`, with the
   `operationId`, and under `post` without one, since an id is unique in a document. A host that sets 3.0 or 3.1 gets
   the query under `post` alone, with its id; its route still answers `QUERY`.
10. **The generated client keeps its surface.** `rpc.invoices.create(input)` sends the DTO to the operation's URL,
    `QUERY` for a query (the option `queryMethod: 'POST'` sends `POST` for a deployment where something refuses
    the method), and reads the status and the problem details into `RpcError` with `status`, `kind`, `code`, `data`
    and `reference`. The kind comes from the method's declared error contract for the code, else from the status.

## Rejected alternatives

- *Keep JSON-RPC over HTTP beside the new wire.* Two encodings of one call, two error shapes on HTTP, and the batch
  kept alive for nobody: a host that wants JSON-RPC over HTTP maps `JsonRpcDispatcher` itself.
- *`GET` with the request in a query parameter for a query.* Connect and tRPC both had to add a `POST` fallback for
  long URLs, a second request encoding; `QUERY` reuses the body.
- *Always `200`, with the failure in the body,* as gRPC and Slack do: an HTTP client then reads an error as a
  success, which gRPC's own specification names as the cost.
- *A `kind` member in the problem details.* The status already says the kind, and the code decides where two kinds
  share a status; the client reads the kind from the method's declared contract. A member would be a third place
  for one fact.
- *The prefix as an option of `AddElarion`.* It would be a second place to say where a route lives; the mapping call
  is the place, as for every Minimal API route.
- *The export stopping after `Build()`, as before.* The prefix is decided by the mapping call after `Build()`, so the
  export could not know it. ASP.NET Core's own build-time OpenAPI generation runs the application to the same point.
- *A child dispatch scope per call*, as the JSON-RPC endpoint had for its batch: one request is one call now, and
  the request scope already holds the current user and the request's services.
- *An `operationId` on both the `query` and the `post` operation of a query, with a suffix on one.* A generated
  OpenAPI client would get two methods for one operation; omitting the id on the alternative keeps one.

## Consequences

- Logs, traces (ASP.NET's `http.route` names the operation), rate limits and proxies read the operation, the read and
  the outcome from HTTP. No new activity source is added; the wire records no JSON-RPC spans.
- An application's code between `Build()` and `Run()` runs under the schema export. The Billing sample moved its
  `EnsureCreated` into a hosted service.
- A third party gets a client from any OpenAPI generator, with no `[HttpEndpoint]` written for it.
- Breaking: a client on `POST /rpc` with a JSON-RPC envelope, a batch, `params._meta.idempotencyKey`, or a JSON-RPC
  error code must move to the operation URLs, the header and the problem details; the generated client does so when
  regenerated. `HandlerTransports.JsonRpc` and `ElarionCapability.JsonRpc` are `Rpc`.
- Open: the names `Elarion.JsonRpc`, `JsonRpcSchemaExporter`, `@swimmesberger/elarion-jsonrpc-client-generator` and the
  `ElarionJsonRpc*` MSBuild properties still say JSON-RPC; renaming packages is its own change. `JsonRpcDispatcher`
  still carries the batch fields of its telemetry. The wire does not send a file as raw bytes.
