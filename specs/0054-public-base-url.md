---
type: Specification
title: "Spec 0054: the application's public base URL"
description: "A host states the absolute URL clients reach the application at once (`PublicBaseUrl`); any module reads it through `IPublicBaseUrl` to build absolute URLs, in a request or outside one; in Development a request supplies it when unset, elsewhere an unset value fails closed; an application with a domain per tenant replaces the seam; the tus `Location` header and the cross-origin protection use it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Spec 0054: the application's public base URL

The published [Hosting](../docs/capabilities/hosting.mdx) page is the baseline: today a host that runs behind a reverse
proxy applies forwarded headers so each request sees its public scheme and host, and nothing outside a request knows
them. The decision and its rejected alternatives are in
[ADR-0205](../docs/decisions/0205-the-application-s-public-base-url.md). How it is built is in the
[plan](0054-public-base-url.plan.md).

## Intent

A module maps its routes under its own path, such as `/ai-gateway`, and the host decides where the application is
reachable. A module that shows or sends an absolute URL (the base URL an administrator pastes into a client, a link in a
mail, an OAuth redirect URI, a webhook it registers elsewhere, a calendar feed) needs the *public base URL*: the scheme,
host, port and path base clients reach the application at. Today every such module reads it from the current request,
which is wrong behind a proxy without forwarded headers, unavailable in a scheduled job or an event consumer, and unsafe
for a link sent to someone else, because the request's `Host` is whatever its caller wrote. With this change the host
states the public base URL once, in configuration; any module asks the framework for it, or for the absolute URL of an
application-relative path, through one seam in `Elarion.Abstractions`, and gets the same answer in a request and outside
one. When the host states none, a module gets a clear refusal instead of a link to the wrong host, except in Development,
where the request it serves supplies it. An application whose tenants each have a domain replaces the seam once, and
every module follows.

## User scenarios

### Build an absolute URL in a module (P1)

A packaged module shows the URL a client reaches one of its routes at.

- Given a host with `PublicBaseUrl` set to `https://gateway.example.com`, when a handler of the module asks
  `IPublicBaseUrl` for the absolute URL of `/ai-gateway/v1`, then it gets `https://gateway.example.com/ai-gateway/v1`.
- Given `PublicBaseUrl` set to `https://example.com/suite/` (a path base, with a trailing slash), when the handler asks
  for `/ai-gateway/v1?x=1`, then it gets `https://example.com/suite/ai-gateway/v1?x=1`.
- Given `PublicBaseUrl` set, when a request arrives through a proxy whose forwarded headers the host does not apply, then
  the handler gets the configured URL, not the internal address the request shows.
- Given a path that does not start with `/`, such as `ai-gateway/v1` or `https://other.example/x`, when the handler asks
  for its absolute URL, then the call is refused with an argument error.

### Build an absolute URL outside a request (P1)

A scheduled job or an event consumer sends a mail with a link.

- Given `PublicBaseUrl` set, when a scheduled job asks for the absolute URL of `/invitations/42`, then it gets the
  configured base URL followed by the path.
- Given `PublicBaseUrl` not set, when a scheduled job asks for an absolute URL, then the call fails with an error that
  names `PublicBaseUrl` and how to set it.
- Given `PublicBaseUrl` not set, when a module asks whether a public base URL is known, then it gets none and can leave
  the absolute URL out.

### Run without configuring it in Development (P2)

A developer runs the host locally and has not set `PublicBaseUrl`.

- Given the Development environment and `PublicBaseUrl` not set, when a handler serving a request to
  `http://localhost:5080` asks for the absolute URL of `/ai-gateway/v1`, then it gets
  `http://localhost:5080/ai-gateway/v1`, with the request's path base included.
- Given an environment other than Development and `PublicBaseUrl` not set, when a handler serving a request asks for an
  absolute URL, then the call fails as it does outside a request, whatever the request's `Host` says.

### Refuse a malformed value at start (P2)

An operator sets `PublicBaseUrl` wrongly.

- Given `PublicBaseUrl` set to `gateway.example.com`, `ftp://gateway.example.com`, `https://gateway.example.com/?a=1` or
  `https://user@gateway.example.com`, when the host starts, then it refuses to start with a sentence that names
  `PublicBaseUrl` and the expected form.

### Give each tenant its own domain (P3)

An application serves each tenant on a domain of its own.

- Given an application that registers its own `IPublicBaseUrl` answering the current tenant's domain, when a handler in
  tenant A's scope asks for an absolute URL, then it gets tenant A's domain, and the framework's own absolute URLs (the
  tus `Location` header, the cross-origin protection) follow the same registration.

### Framework URLs follow the public base URL (P2)

The framework's own absolute URLs and origin checks use the same answer.

- Given `PublicBaseUrl` set to `https://files.example.com/app`, when a client creates a resumable upload through a proxy
  that sends no forwarded headers, then the `Location` header starts with `https://files.example.com/app/`.
- Given `PublicBaseUrl` not set and no Development fallback, when a client creates a resumable upload, then the
  `Location` header is built from the request, as before.
- Given `PublicBaseUrl` set to `https://app.example.com`, when a browser without Fetch Metadata posts with
  `Origin: https://app.example.com` to a host that sees itself as `http://internal:8080`, then the cross-origin
  protection lets it pass.

## Requirements

- FR-001: `Elarion.Abstractions` MUST publish the seam `IPublicBaseUrl`, which answers the public base URL for the
  current scope, or none.
- FR-002: `Elarion.Abstractions` MUST publish, over `IPublicBaseUrl`, a call that returns the public base URL or fails
  with an `InvalidOperationException` that names `PublicBaseUrl`, and a call that returns the absolute URL of an
  application-relative path.
- FR-003: The absolute URL of a path MUST be the public base URL's scheme, host, port and path, without a trailing
  slash, followed by the path as given, its query and fragment included.
- FR-004: A path that is empty, does not start with `/`, or starts with `//` MUST be refused with an `ArgumentException`.
- FR-005: Every host composed with `AddElarion` MUST register `IPublicBaseUrl` as a scoped service, with a registration
  of the application's own taking precedence.
- FR-006: The default MUST answer the configuration value `PublicBaseUrl` when it is set, in a request and outside one
  alike.
- FR-007: A host whose `PublicBaseUrl` is set and is not an absolute `http` or `https` URL without user information,
  query or fragment MUST refuse to start with a sentence that names `PublicBaseUrl`.
- FR-008: With `PublicBaseUrl` unset, the default MUST answer none outside a request, and in a request outside the
  Development environment.
- FR-009: With `PublicBaseUrl` unset, a host that references `Elarion.AspNetCore` MUST, in the Development environment
  and in a request, answer the request's scheme, host and path base as the host sees them.
- FR-010: The tus `Location` header MUST start with the public base URL when one is known, and MUST be built from the
  request when none is.
- FR-011: The cross-origin protection MUST treat the origin of the public base URL, when one is known, as the request's
  own origin.
- FR-012: The published Hosting page and the configuration reference MUST describe `PublicBaseUrl`, the seam, the
  Development fallback and how to replace the seam for a domain per tenant.

## Success criteria

- SC-001: A module builds the absolute URL of one of its routes with one call, and the same call gives the same URL in a
  request, in a scheduled job and in an event consumer.
- SC-002: Outside Development, no absolute URL the framework or a module builds through the seam carries a host taken
  from a request's `Host` header.
- SC-003: A host that sets `PublicBaseUrl` serves correct upload `Location` headers and passes same-origin browser writes
  behind a proxy without forwarded headers.
- SC-004: A local run needs no setting for absolute URLs to point at the address the developer opened.

## Out of scope

- A public base URL per module, or the host mounting a module's routes under a prefix of its choosing: a module's path
  is application-relative.
- Deriving the public base URL from forwarded headers by the framework itself; `UseForwardedHeaders` stays the host's
  choice, and only the Development fallback reads the request.
- A placeholder in `PublicBaseUrl` (such as `https://{tenant}.example.com`); an application with a domain per tenant
  replaces the seam.
- Several public base URLs for one scope (an internal and an external address); the seam answers the one clients use.
- Changing `CalDavLinks.FeedUrl`, which already takes the base URL as an argument, the WebDAV `href`s, which are
  relative, and a Web Push message's URL, which may be relative.
- The OpenAPI document's `servers`, the TypeScript client's base URL and the UI: they run in or for a request.

## Decisions

- [ADR-0205](../docs/decisions/0205-the-application-s-public-base-url.md): the public base URL is a scoped seam in
  Abstractions with a configured default, a Development-only request fallback, and a fail-closed unset value.
- [ADR-0050](../docs/decisions/0050-role-holder-proxy.md): the instance address, a node's own internal address,
  which this does not replace.
