---
type: Specification
title: "Spec 0076: HTTP APIs, named sets of endpoints the host maps"
description: "A handler or a module declares the HTTP API its [HttpEndpoint] routes belong to; the host maps each HTTP API under a prefix with conventions of its own, and the OpenAPI package serves one document per HTTP API."
status: stable
---
# Spec 0076: HTTP APIs, named sets of endpoints the host maps

## Intent

The baseline is the published page [HTTP endpoints](../docs/capabilities/transports/http-endpoints.mdx): `MapElarion`
maps every module's `[HttpEndpoint]` routes into one group, a module puts its routes in a group of its own with a
`ConfigureEndpointGroup` hook, and the OpenAPI package serves one document. A developer who publishes part of an
application's routes to third parties, under `/api/v1`, with a policy of its own and a document of its own, gets after
this change an **HTTP API**: the handlers or their module declare `[HttpApi("public")]`, the host maps the API once
with `MapElarionHttpApi("public", "/api/v1")` and puts its policy on the returned group, and the OpenAPI package serves
a document with exactly those routes
([ADR-0233](../docs/decisions/0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md)).

## User scenarios

### A module publishes its routes under a prefix with a policy (P1)

Given a module class with `[HttpApi("public")]` and two `[HttpEndpoint("invoices/{id}")]` and
`[HttpEndpoint("invoices")]` handlers, and a host that calls
`app.MapElarionHttpApi("public", "/api/v1").RequireAuthorization("api")`,

- When a caller sends `GET /api/v1/invoices/7`, then the handler answers.
- And when a caller sends `GET /invoices/7`, then no route matches.
- And a caller the `api` policy refuses gets `401` or `403` before the handler runs.

### One handler of a module is published (P1)

Given a module without `[HttpApi]` and one of its handlers with `[HttpApi("public")]`,

- When the host maps the HTTP API and calls `MapElarion`, then that handler's route is under the API's prefix and the
  module's other routes are where `MapElarion` maps them.

### Each HTTP API has its own document (P1)

Given handlers in the HTTP API `public`, others in no HTTP API, and `Elarion.AspNetCore.OpenApi`,

- When `/openapi/public.json` is requested, then the document lists the routes of `public`, under the API's prefix, and
  no other route.
- And the default document lists the routes of no HTTP API and the operation wire, and no route of `public`.

### A declared HTTP API the host forgets (P1)

Given a handler with `[HttpApi("public")]` and a host that does not call `MapElarionHttpApi("public", …)`,

- When the host starts, then the start fails with a message that names `public` and `MapElarionHttpApi`.

Given a host that calls `MapElarionHttpApi("pubic", …)` and no handler declares `pubic`,

- When the host starts, then the start fails with a message that names `pubic`.

### The module's group hook applies inside the API (P2)

Given a module with `[HttpApi("public")]` and a `ConfigureEndpointGroup` hook that returns `root.MapGroup("/billing")`,

- When the host maps the HTTP API under `/api/v1`, then the module's routes are under `/api/v1/billing`.

### The generated client calls the mapped route (P2)

Given an HTTP-only endpoint in the HTTP API `public` mapped under `/api/v1`,

- When `rpc-schema.json` is exported, then the endpoint's route starts with `/api/v1`, and the generated client calls
  that URL.

## Requirements

- FR-001: `[HttpApi(name)]` on a handler MUST put the handler's `[HttpEndpoint]` routes into the HTTP API of that name.
- FR-002: `[HttpApi(name)]` on a module class MUST apply to every `[HttpEndpoint]` handler of the module that has no
  `[HttpApi]` of its own.
- FR-003: A handler MUST belong to at most one HTTP API.
- FR-004: An analyzer MUST report an HTTP API name with a character other than a letter, a digit, `-`, `_` or `.`, and
  an `[HttpApi]` on a handler without `[HttpEndpoint]`.
- FR-005: `MapElarionHttpApi(name, prefix)` MUST map the routes of the HTTP API under the prefix and MUST return the
  route group, so the host's conventions on it apply to every route of the API.
- FR-006: `MapElarion` MUST NOT map a route that belongs to an HTTP API.
- FR-007: A module's `ConfigureEndpointGroup` hook MUST receive the HTTP API's group for the module's routes in that API.
- FR-008: The handler pipeline's authorization MUST apply to a route in an HTTP API as to any other route.
- FR-009: The host MUST fail to start when the application declares an HTTP API that the host does not map, and when
  the host maps an HTTP API that no handler declares.
- FR-010: With `Elarion.AspNetCore.OpenApi`, each HTTP API MUST have a document named after it that lists its routes
  and no other route.
- FR-011: The default document MUST NOT list a route that belongs to an HTTP API.
- FR-012: The host MUST fail to start when an HTTP API's name equals the default document's name.
- FR-013: The exported schema MUST write an HTTP-only endpoint's route with its HTTP API's prefix.
- FR-014: A host without an HTTP API MUST map its routes and serve its document as before.

## Success criteria

- SC-001: An application publishes a set of routes under a prefix, with a policy and a document of their own, with one
  attribute per module or handler and one call per HTTP API in the host, and no OpenAPI code.
- SC-002: No route appears in two documents.

## Out of scope

- A handler in several HTTP APIs, and versioning beyond separate HTTP APIs.
- HTTP APIs for the operation wire or MCP; the operation wire keeps its own prefix and group.
- The security schemes of each document: that is [spec 0075](0075-authentication-in-openapi.md).
- A prefix or a policy declared in a module.

## Decisions

- [ADR-0233](../docs/decisions/0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md): an HTTP API is a named
  set of endpoints the host maps (this spec).
- [ADR-0040](../docs/decisions/0040-host-declared-module-endpoints.md): host-declared module endpoint hooks.
- [ADR-0026](../docs/decisions/0026-openapi-http-transport.md): OpenAPI for the HTTP transport (amended).
