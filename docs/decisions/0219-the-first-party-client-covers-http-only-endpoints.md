---
type: Architecture Decision Record
title: "ADR-0219: The first-party client covers HTTP endpoints that are not operations"
description: "The generated mapping attaches an inert contract to every [HttpEndpoint] route that is not an operation, the exported schema lists those contracts in an endpoints block at the route the application serves them, and the TypeScript generator writes http-client.ts from it; OpenAPI stays the contract for everyone else, and nothing becomes callable over another transport."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T10:00:00Z }
status: draft
---
# ADR-0219: The first-party client covers HTTP endpoints that are not operations

- Status: Proposed
- Date: 2026-12-16
- Related: [ADR-0026](0026-openapi-http-transport.md) (amended here: "no bespoke HTTP client" holds for third parties),
  [ADR-0039](0039-binary-file-responses.md) (why a file answer is an HTTP endpoint),
  [ADR-0071](0071-generator-owned-http-endpoint-binding.md) (the generator knows where each member is bound),
  [ADR-0085](0085-handler-declarations-are-projected-not-copied.md) (declarations are projected, not copied),
  [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md), [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md)
  (the name such a handler has), [spec 0065](../../specs/0065-typed-client-for-http-only-endpoints.md)

## Context

A handler with `[HttpEndpoint]` and no `[Handler]` was absent from the exported schema, and the documentation sent its
callers to the OpenAPI document and a third-party generator ([ADR-0026](0026-openapi-http-transport.md)). That advice
fits an API for strangers. It does not fit a first-party application that calls two hundred operations through the
generated client and three file downloads beside it: it would add a package, a second contract file, a second generator
with other error types and another call style for three functions. A consuming application did what people do instead:
it wrote the request type, the enum's values, the limit of 1,000 ids and the URL by hand.

Making these handlers operations is no way out. A file answer on the operation wire is a base64 envelope in JSON, a
streamed file cannot be an operation at all, and an endpoint left off MCP and the operation wire on purpose would be
callable there.

The generator already knows everything the client needs. It binds each member (ADR-0071), computes the requirements and
the declared errors of operations (ADR-0080, ADR-0085), and knows the name such a handler has, because the permission it
requires by default is that name (ADR-0141). Only the final route is unknown at compile time: a host maps modules under
a group.

## Decision

1. **The contract is inert endpoint metadata.** The generated mapping of an `[HttpEndpoint]` that the operation wire
   does not serve carries `.WithMetadata(new HttpEndpointContract { … })`: name, verb, request and response type, where
   each member travels, declared errors, and the client metadata operations have. Nothing dispatches on it, so a
   handler cannot become callable by being described. The type is in `Elarion.Abstractions`, without ASP.NET.
2. **The schema reads the routes the application mapped.** `HttpEndpointContracts.Read(app)` in `Elarion.AspNetCore`
   reads the contracts back from the endpoint data sources with each one's full route pattern, so a group prefix is in
   the schema and the application states it once. `OperationSchemaExporter` writes them to an `endpoints` block beside
   `methods`; the schema tool passes them, and a schema test passes them for a reference host.
3. **One name, no new property.** An endpoint's client name is its operation name had it been one
   (`{module}.{handler}`), the name of its permission. `[Handler("name", Transports = …)]` without the operation wire
   sets it. Two handlers with one name are `ELHTTP009`, a warning, because the server serves both; only the client
   cannot name both, so the export refuses them.
4. **A client beside the operation client, not inside it.** The generator writes `http-client.ts`, with its own name
   map, so an endpoint's name is not a method name and cannot be passed to the operation client. It uses the operation
   client's validation, errors, timeout and idempotency, imports no new dependency, and is written only when the schema
   has the block.
5. **OpenAPI stays what it was**: the contract for third parties, other languages and endpoints the application maps
   itself.

## Consequences

- An application gets the file after it regenerates its schema and client, without changing a handler. A schema
  without such endpoints, and everything generated from it, is byte for byte the same.
- The schema now lists routes of endpoints that were only in the OpenAPI document or nowhere. It ships with the client
  and names permissions, as it did for operations. Nothing in it grants access.
- The generated client re-implements what the server's binder reads: route templates, repeated query values, enum names
  in a query, multipart fields. An end-to-end test calls the mapped routes of a compiled application to keep the two
  together.
- An optional route member, a base URL and a path parameter no member carries are the client's to fill; the last is
  asked for at run time (`routeValues`), because the server reads it elsewhere (a tenant segment).
- A handler served by both transports appears as an operation only. Its route is in the OpenAPI document.
- Presets, sort keys, resource events and decisions are not projected for endpoints. They describe operations; a
  handler that needs them is one.

## Alternatives considered

- **Keep the advice: OpenAPI and a third-party generator.** It stays right for third parties. For a first-party
  application it means a second contract, a second error model and a build step per application, for a handful of
  functions, and the declared limits reach a form only as parts of a generated Zod schema.
- **List the handlers among `methods` with a flag.** Every reader of the schema would have to know the flag to avoid
  offering a call that answers 404, starting with generators of an earlier version.
- **`HandlerTransports.None`, or a `[ClientContract]` opt-in.** A second declaration on every such handler for something
  that costs nothing when unused, and the one nobody adds until the drift has happened.
- **A `Name` on `[HttpEndpoint]`.** The operation name is already where a handler's name is set, and a second one could
  differ from the permission.
- **Compute the route at compile time.** The group the host maps modules under is not known there; the client would
  have to be told, which is the URL written by hand again.
- **Generate `fetch` calls without validation.** The thousand-id limit is half of the request for this feature.
