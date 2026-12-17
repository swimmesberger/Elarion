---
type: Specification
title: "Spec 0075: the OpenAPI document says how each operation authenticates"
description: "The OpenAPI document lists the authentication schemes its routes use as security schemes and gives each operation the security requirement its handler and its route's authorization decide, with no document transformer in the host."
status: stable
---
# Spec 0075: the OpenAPI document says how each operation authenticates

## Intent

The baseline is the published page [OpenAPI for the HTTP transport](../docs/capabilities/transports/openapi.mdx): the
document it produces has no security schemes and no operation states a security requirement, so a host that wants
either writes a document transformer. After this change, a developer who adds `Elarion.AspNetCore.OpenApi` gets a
document that lists, as security schemes, the authentication schemes its routes use, and gives each operation the
requirement that its handler's declaration (`[AllowAnonymous]`, `[RequirePermission]`, `[RequireRole]`, the operation
permission) and its route's authorization decide. A documentation viewer then offers the sign-in step and a generated
client has a place for the credential ([ADR-0238](../docs/decisions/0238-the-openapi-document-says-how-each-operation-authenticates.md)).

## User scenarios

### A public API on JWT bearer tokens (P1)

Given a host that registers the JWT bearer handler as its default authenticate scheme and a handler with
`[RequirePermission("invoices.read")]` and `[HttpEndpoint]`,

- When the OpenAPI document is generated, then `components.securitySchemes` holds one HTTP bearer scheme, named after
  the authentication scheme, with bearer format `JWT`.
- And the operation's security requirement names that scheme with an empty array.

### An anonymous handler stays open (P1)

Given the same host with a group `RequireAuthorization()` and a handler with `[AllowAnonymous]`,

- When the document is generated, then the operation's security is an empty list.

### A cookie for the UI and a token for the API (P1)

Given a host whose default scheme is a cookie and whose public routes are mapped in a group with a policy that names
only the bearer-token scheme,

- When the document is generated, then the public operations require the bearer scheme only.
- And the cookie scheme is listed only if a documented operation uses it, as an API key in a cookie named after the
  cookie handler's cookie.

### App passwords (P2)

Given a host that registers `AddElarionAppPasswordAuthentication` and routes whose policy names its scheme,

- When the document is generated, then the scheme is listed as HTTP Basic.

### A scheme the framework does not know (P2)

Given a host that registers a custom authentication handler for its routes and does not describe it,

- When the document is generated, then the scheme is not listed, the operations keep their other schemes, and a warning
  names the scheme.
- When the host registers a description of the scheme as an API key in the header `X-Api-Key`, then the scheme is
  listed as that API key.

## Requirements

- FR-001: An operation whose route allows anonymous callers MUST have an empty security list.
- FR-002: An operation whose handler requires a caller, or whose route carries authorization metadata, MUST have a
  security requirement that offers each of the route's authentication schemes as an alternative.
- FR-003: An operation that neither allows anonymous callers, nor requires a caller, nor carries authorization metadata
  MUST NOT have a security requirement.
- FR-004: A route's authentication schemes MUST be the schemes its authorization metadata names, or the default
  authenticate scheme when it names none.
- FR-005: The document MUST list under `components.securitySchemes` every described scheme one of its operations uses,
  and no other scheme.
- FR-006: The cookie handler MUST be described as an API key in a cookie with the handler's cookie name, the
  bearer-token handler as HTTP bearer, and the JWT bearer handler as HTTP bearer with the format `JWT`.
- FR-007: The app-password scheme MUST be described as HTTP Basic.
- FR-008: A host MUST be able to describe any other authentication scheme as a bearer token, HTTP Basic, an API key in
  a header, a query parameter or a cookie, or as nothing a client sends, without a reference to the OpenAPI package.
- FR-009: A scheme with no description MUST be left out of the document, and the document's generation MUST log a
  warning that names it.
- FR-010: A scheme described as nothing a client sends MUST be left out of the document without a warning.
- FR-011: A security requirement MUST NOT list permissions or roles.

## Success criteria

- SC-001: A host that authenticates its API with a JWT bearer token or an app password gets a document whose security a
  documentation viewer and a client generator understand, with no line of OpenAPI code in the host.
- SC-002: No operation in the samples' documents is offered a scheme its route does not accept.

## Out of scope

- OAuth 2 and OpenID Connect flows (`authorizationUrl`, `tokenUrl`, scopes): a host that needs them describes them with
  a transformer of its own.
- Permissions and roles in the document; they stay in `rpc-schema.json`.
- Authentication that is not ASP.NET authorization metadata, such as a middleware's header check.
- Choosing which routes a document covers: that is [spec 0076](0076-http-apis.md).

## Decisions

- [ADR-0238](../docs/decisions/0238-the-openapi-document-says-how-each-operation-authenticates.md): the document says how
  each operation authenticates (this spec).
- [ADR-0026](../docs/decisions/0026-openapi-http-transport.md): OpenAPI for the HTTP transport (amended).
