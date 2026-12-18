---
type: Plan
title: "Plan 0075: the OpenAPI document says how each operation authenticates"
description: "How spec 0075 is built: AuthenticationSchemeDescription in Elarion.Abstractions, registered by the packages that add a scheme, the handler's client metadata on every route, and an operation transformer that derives each operation's requirement from it and from the route's effective authorization policy."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T02:00:00Z }
status: draft
---
# Plan 0075: the OpenAPI document says how each operation authenticates

How [spec 0075](0075-authentication-in-openapi.md) is built. The decision is
[ADR-0238](../docs/decisions/0238-the-openapi-document-says-how-each-operation-authenticates.md).

## Contract (`Elarion.Abstractions`, namespace `Elarion.Abstractions.Authorization`)

- `AuthenticationSchemeDescription`: `Scheme`, `Credential` (`ClientCredential`), `Name` (the header, query parameter
  or cookie of an API key), `BearerFormat`, `Description`, with factories `Bearer`, `Basic`, `ApiKeyInHeader`,
  `ApiKeyInQuery`, `ApiKeyInCookie` and `NotSentByClients`. A package or a host registers it as a singleton beside
  the scheme; `Elarion.Abstractions` has no DI reference, so there is no extension method. FR-008.
- `ClientCredential`: `None`, `Bearer`, `Basic`, `ApiKeyInHeader`, `ApiKeyInQuery`, `ApiKeyInCookie`.

## Registrations

- `Elarion.AppPasswords.AspNetCore`: `AddElarionAppPasswordAuthentication` registers HTTP Basic for its scheme. The
  feed token is read from the path by the same scheme and has no OpenAPI form. FR-007.
- `Elarion.AspNetCore.ProxyIdentity`: the proxy, fixed and development schemes register `NotSentByClients`, since
  no client of the document presents their credential. FR-010.

## The handler's requirement on the route

The transformer needs the handler's declared requirement on every route. The operation wire attaches the route's
`HandlerClientMetadata`; the generated `[HttpEndpoint]` mapping attaches the contract's client metadata (ADR-0235 made
the contract available for every handler). A route mapped by hand has none and is described by its ASP.NET
authorization alone.

## OpenAPI (`Elarion.AspNetCore.OpenApi`)

`ElarionSecurityOperationTransformer`, per operation:

1. `IAllowAnonymous` on the endpoint: the operation is open (FR-001).
2. The effective policy: `AuthorizationPolicy.CombineAsync` over the endpoint's `IAuthorizeData` and
   `AuthorizationPolicy` metadata, as the authorization middleware does, else the fallback policy.
3. The handler requires a caller when its client metadata says `RequiresAuthentication` and not `AllowAnonymous`.
4. No policy and no requirement: no `security`, except for an `[AllowAnonymous]` handler, which is open (FR-003).
5. The route's schemes: the policy's `AuthenticationSchemes`, else the default authenticate scheme (FR-004).
6. Each scheme is described by its registered `AuthenticationSchemeDescription`, else by its handler: the cookie
   handler (by type, with `CookieAuthenticationOptions.Cookie.Name`), the bearer-token handler and the JWT bearer
   handler (by full type name, since the first is internal and the second is in a package the OpenAPI package does not
   reference). FR-006.
7. One requirement per described scheme, as alternatives, with empty arrays (FR-002, FR-011); the scheme is added to
   `components.securitySchemes` on first use, under its name (FR-005). An undescribed scheme is logged once per
   document as a warning (FR-009); `NotSentByClients` is left out silently (FR-010).

An open operation is written as `security: []`, which Microsoft.OpenApi keeps when it writes the document; it overrides
a document-level default a host adds with a transformer of its own.

## Tests

`Elarion.Tests/AspNetCore/OpenApi/SecurityOpenApiTests`: one test per acceptance scenario of the spec, over the
operation wire and routes mapped by hand, plus the generator test that a generated route carries its client metadata.
