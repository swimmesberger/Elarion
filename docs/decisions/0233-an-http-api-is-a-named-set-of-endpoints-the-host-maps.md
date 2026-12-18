---
type: Architecture Decision Record
title: "ADR-0233: An HTTP API is a named set of endpoints the host maps"
description: "A handler or a module declares the HTTP API its [HttpEndpoint] routes belong to with [HttpApi] in Elarion.Abstractions; the host maps each HTTP API under a prefix with MapElarionHttpApi and puts its conventions on the returned group, the OpenAPI package serves one document per HTTP API, and a declared HTTP API the host does not map fails the start."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T23:30:00Z }
status: stable
---
# ADR-0233: An HTTP API is a named set of endpoints the host maps

- Status: Accepted
- Date: 2026-12-17
- Amends: [ADR-0026](0026-openapi-http-transport.md) (one document per HTTP API)
- Related: [ADR-0040](0040-host-declared-module-endpoints.md) (the host owns route conventions),
  [ADR-0072](0072-per-endpoint-customization-and-created-envelope.md) (the per-endpoint hook),
  [ADR-0219](0219-the-first-party-client-covers-http-only-endpoints.md) (the client calls HTTP-only endpoints by route),
  [ADR-0238](0238-the-openapi-document-says-how-each-operation-authenticates.md) (each document's security),
  [spec 0076](../../specs/0076-http-apis.md)

## Context

`MapElarion` maps every module's `[HttpEndpoint]` routes into one route group. Each route carries its full template,
and a host puts conventions on the returned group for all routes at once. A module can put its routes in a group of its
own with a `ConfigureEndpointGroup` hook, which needs an ASP.NET reference in the module's assembly, and a handler can
add conventions to its own route with `CustomizeEndpoint` (ADR-0072).

An application that publishes part of its routes to third parties needs that part to be one thing: a prefix such as
`/api/v1`, an authorization policy that accepts tokens and not the UI's cookie, its own rate limit, and its own OpenAPI
document that lists those routes and nothing else. None of the hooks gives it: the host repeats the prefix in every
module's group hook or in every template, and filters a second document by path prefix in a transformer of its own.
The OpenAPI package serves one document, and ASP.NET puts an endpoint without a group name into every document.

Which routes belong to a published API is part of what the module publishes: removing a route from it breaks its
callers. Where the API is served (its prefix) and how it is guarded (its policy) are the host's decisions, as for every
route (ADR-0040).

## Decision

1. **A handler declares its HTTP API.** `[HttpApi("public")]` in `Elarion.Abstractions` puts a handler's
   `[HttpEndpoint]` routes into the HTTP API of that name. On a module class it applies to every `[HttpEndpoint]`
   handler of the module; on a handler it wins over its module's. A handler belongs to at most one HTTP API. A name is
   letters, digits, `-`, `_` and `.`; an analyzer reports any other name and an `[HttpApi]` on a handler without
   `[HttpEndpoint]`.
2. **The host maps each HTTP API.** `app.MapElarionHttpApi("public", "/api/v1")` maps the routes of the HTTP API under
   the prefix and returns the route group, on which the host puts the API's conventions: `RequireAuthorization("api")`,
   a rate limit, CORS. `MapElarion` maps the routes of no HTTP API, as today. A module's `ConfigureEndpointGroup` hook
   receives the API's group for the module's routes in the API, so its conventions apply inside it. The handler
   pipeline's authorization is unchanged: the group's policy is a host condition in front of it.
3. **A declared HTTP API that the host does not map fails the start.** The start check names the API and the call
   that maps it. A host that should not serve a module's API disables the module, as for any of its routes. Mapping an
   HTTP API that no handler declares also fails, since it is a misspelled name.
4. **Each HTTP API has its own OpenAPI document.** The OpenAPI package registers one document per declared HTTP API,
   named after it and served where the default document is served, and gives each route of the API the API's name as
   its group name, so it appears in that document only. The default document keeps the routes of no HTTP API and the
   operation wire. A host configures an API's document as it configures the default one. A name equal to the default
   document's name fails the start.
5. **The exported schema writes a route as the host mapped it.** For an HTTP-only endpoint in an HTTP API,
   `rpc-schema.json` carries the route under the API's prefix, so the generated client calls the URL the host serves.

## Consequences

- A published API is one declaration per module or handler and one line per API in the host, with its document, its
  prefix and its policy, and no transformer.
- A module that publishes routes has no ASP.NET reference for it: `[HttpApi]` is in `Elarion.Abstractions`.
- The generated mapping changes for every host with an HTTP API; a host without one maps as today.
- Microsoft's build-time document export writes one file per document, so a host with HTTP APIs gets one file each.
- Versions are separate HTTP APIs (`public-v1`, `public-v2`). A handler that serves both versions unchanged is not
  possible yet: a second handler, or a route mapped by hand, serves the other version.

## Rejected alternatives

- **The host selects an API's handlers by module, tag or operation**, as an agent selects its tools. The selection
  would sit in `Program.cs`, far from the handlers it publishes, and a handler added to a module would join a public
  API without anyone deciding it. An agent picks tools among operations that already exist; an HTTP API is a contract
  its handlers make.
- **A prefix on the attribute** (`[HttpApi("public", Prefix = "/api/v1")]`). The prefix is where the host serves the
  API, a deployment choice like every other prefix, and it would put an ASP.NET concern in the module.
- **Keep the module group hooks.** They repeat the prefix in every module, need an ASP.NET reference in each module's
  assembly, and give no document.
- **A handler in several HTTP APIs.** Route names and operation ids would collide across the APIs, and versioning has
  more to it than mapping a route twice. Revisit when an application versions a published API.
- **`Asp.Versioning`.** It brings a dependency and a versioning model the framework would have to follow; a host that
  wants it can still apply it to the group `MapElarionHttpApi` returns.
