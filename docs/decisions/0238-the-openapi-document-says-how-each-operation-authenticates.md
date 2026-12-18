---
type: Architecture Decision Record
title: "ADR-0238: The OpenAPI document says how each operation authenticates"
description: "The OpenAPI package lists the authentication schemes that can authenticate the document's routes as security schemes, and gives each operation a security requirement derived from its handler's declared requirement and the route's authorization metadata; a scheme describes itself through a record in Elarion.Abstractions that the package registering it adds."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T23:00:00Z }
status: stable
---
# ADR-0238: The OpenAPI document says how each operation authenticates

- Status: Accepted
- Date: 2026-12-17
- Amends: [ADR-0026](0026-openapi-http-transport.md) (the OpenAPI package adds what Microsoft's generator cannot know)
- Related: [ADR-0111](0111-caldav.md) (CalDAV, which brought app passwords and their scheme),
  [ADR-0233](0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md) (each HTTP API's policy and document),
  [spec 0075](../../specs/0075-authentication-in-openapi.md)

## Context

The OpenAPI document has no `securitySchemes` and no operation has a `security` requirement. A reader of the document
cannot tell which credential to send, a documentation viewer offers no "authorize" step, and a generated client has
nowhere to put a token. A host adds both by hand with a document transformer, and repeats the knowledge that is already
in the application:

- Each handler declares its requirement: `[AllowAnonymous]`, or `[RequirePermission]`, `[RequireRole]` and the
  operation permission, which the generator records for the client (`AllowAnonymous`, `RequiresAuthentication`).
- The host's routes carry ASP.NET authorization metadata: a group's `RequireAuthorization(…)`, a policy that names its
  authentication schemes, and `IAllowAnonymous`, which the generator adds for `[AllowAnonymous]`.
- The registered authentication schemes say how a caller authenticates: the scheme's handler type, and for a cookie
  the cookie's name.

Microsoft's generator reads none of it: ASP.NET Core 10 and 11 emit no security scheme by themselves.

## Decision

1. **Each operation's requirement follows from what decides it.** A route with `IAllowAnonymous` gets an empty
   requirement (`security: []`), which says that it is open even where the document has a default. A route whose
   handler requires a caller, or whose endpoint carries authorization metadata (a policy, a group's
   `RequireAuthorization`, the host's fallback policy), gets a requirement that offers each of its schemes as an
   alternative. A route with neither gets no requirement.
2. **A route's schemes are the ones that authenticate it.** They are the authentication schemes its authorization
   metadata names, and the default authenticate scheme where it names none. The document lists, under
   `components.securitySchemes`, the schemes its operations use, and no other.
3. **A scheme describes itself.** `Elarion.Abstractions` holds a record that names an authentication scheme and the
   credential a client sends for it: a bearer token (with its format), HTTP Basic, an API key in a header, a query
   parameter or a cookie, or nothing a client sends (a scheme only a trusted proxy or a path can satisfy). A package
   that registers a scheme registers its description beside it: the app-password scheme describes HTTP Basic, and its
   feed token, which is read from the path and has no OpenAPI form, nothing; the proxy identity scheme describes
   nothing, since the proxy, not the client, presents its token. The OpenAPI package describes the handlers of the shared framework
   itself (the cookie handler, with its cookie's name, and the bearer-token handler), and the JWT bearer handler by its
   type name, which needs no reference to its package. A host describes any other scheme with the same record.
4. **A scheme without a description is left out and reported.** The document is generated without it, and a warning
   names the scheme and the record that describes it. A scheme described as nothing a client sends is left out without
   a warning. The operation keeps the schemes that are described.
5. **The requirement lists no scopes.** A permission is not an OAuth scope a token is granted: listing permissions in
   the requirement would make a generated client ask an authorization server for them. Roles are left out for the same
   reason. The requirement's arrays stay empty.

## Consequences

- A documentation viewer offers the scheme's sign-in step, and a client generated from the document has a place for
  the credential, with no document transformer in the host.
- A host whose routes rely on a default scheme gets that one scheme in the document. A host that accepts a second
  credential on some routes names it in their policy, as ASP.NET requires anyway for it to be tried.
- An Elarion package that registers an authentication scheme also registers its description. A scheme the framework
  does not know costs a host one registration, and the warning says which.
- A route that a host protects with middleware outside ASP.NET's authorization (a header check of its own) has no
  requirement in the document. Authorization that is not on the endpoint is not visible to the document.

## Rejected alternatives

- **A list of schemes in the OpenAPI settings.** It is the hand-written transformer as configuration, and it drifts from
  the policies that actually authenticate the routes.
- **Every registered scheme in every document.** A host with a cookie for its own UI and a bearer token for its public
  API would offer the cookie to API clients, which is wrong and invites cross-site request forgery.
- **Permissions as scopes.** See decision 5. The permissions stay in `rpc-schema.json`, where the first-party client
  reads them.
- **Recognizing Elarion's own handlers by type name** in the OpenAPI package. The package would depend, without a
  reference, on the internals of every package with a scheme; the record keeps each package's knowledge in that
  package.
