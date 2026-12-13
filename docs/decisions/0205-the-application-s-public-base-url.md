---
type: Architecture Decision Record
title: "ADR-0205: The application's public base URL"
description: "The public base URL (scheme, host, port and path base clients reach the application at) is the scoped seam `IPublicBaseUrl` in Abstractions; its default answers the configuration value `PublicBaseUrl`, in a request and outside one; unset, it answers none and building an absolute URL fails, except in Development, where a request supplies it; an application with a domain per tenant replaces the seam; the tus `Location` header and the cross-origin protection follow it; deriving it from every request, an options value without a seam, a tenant placeholder and a list of base URLs rejected."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# ADR-0205: The application's public base URL

- Status: Accepted (implemented 2026-12-13)
- Date: 2026-12-13
- Related: [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) (contracts in Abstractions, behavior
  in core), [ADR-0050](0050-role-holder-proxy.md) (the instance address, a node's internal address),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (package defaults and start checks),
  [spec 0054](../../specs/0054-public-base-url.md)

## Context

A packaged module maps its routes under its own path and leaves to the host where the application is reachable. A
module that shows or sends an absolute URL (a base URL to paste into a client, a link in a mail, an OAuth redirect URI,
a webhook it registers with another service, a calendar feed) needs the scheme, host, port and path base clients use:
the *public base URL*. Elarion has no notion of it. The tus endpoints build their `Location` header from the request;
`CalDavLinks.FeedUrl` takes the origin as an argument and leaves the question to the application; the cross-origin
protection compares `Origin` with the request's own scheme and host, and the Hosting page asks a host behind a proxy to
apply forwarded headers or list its public origin again in `AllowedOrigins`.

Reading the request fails in three ways. Behind a proxy whose forwarded headers the host does not apply, the request
shows the internal address. Outside a request (a scheduled job, an event consumer, a start-up task) there is none. And a
link sent to someone other than the caller (a password reset, an invitation) built from the request's `Host` is a link
to whatever host the caller wrote: host header poisoning, unless the host restricts `AllowedHosts`, which it does not by
default.

## Decision

1. **A seam in Abstractions.** `IPublicBaseUrl` (`Elarion.Abstractions.Hosting`) answers the public base URL for the
   current scope, or `null`. Extension methods beside it return the URL or fail with an `InvalidOperationException`
   that names the configuration key (`GetRequired()`), and return the absolute URL of an application-relative path
   (`ToAbsoluteUrl("/ai-gateway/v1")`): the base URL without a trailing slash, followed by the path as given. A path
   that does not start with `/` is refused, so a module cannot pass an absolute URL of another host through it.
2. **Scoped, replaceable.** The composition registers it as a scoped service with `TryAdd`, so an application's own
   registration wins. Scoped, because the strongest implementation answers per tenant and reads the scoped
   `ITenantContext`; the configured default is cheap to resolve per scope.
3. **Configured.** The default answers the configuration value `PublicBaseUrl`, in a request and outside one alike. A set
   value that is not an absolute `http` or `https` URL without user information, query or fragment refuses the start.
   A trailing slash is dropped; a path is kept as the path base.
4. **Unset fails closed, except in Development.** Unset, the default answers `null`, and `GetRequired()` and
   `ToAbsoluteUrl` throw. `Elarion.AspNetCore` adds one exception: in the Development environment, in a request, it
   answers the request's scheme, host and path base, so a local run needs no setting. Outside Development the request's
   `Host` never becomes a link.
5. **Framework URLs follow it.** The tus `Location` header starts with the public base URL when one is known and keeps
   building from the request when none is (it answers the caller, who chose the `Host`). The cross-origin protection
   treats the public base URL's origin as the request's own, so a host behind a proxy without forwarded headers need not
   repeat it in `AllowedOrigins`.
6. **A domain per tenant replaces the seam.** The application registers an `IPublicBaseUrl` that maps the scope's tenant
   to its domain; every module and the framework's own URLs follow it.

## Consequences

- A module builds absolute URLs with one call that answers the same in a request, a job and a consumer.
- A host in production that needs absolute URLs must set `PublicBaseUrl`; the first call that needs it says so. The
  start does not refuse an unset value, because most hosts never build one.
- A host that applies forwarded headers and sets `PublicBaseUrl` has two sources that can disagree; the configured one
  wins for anything built through the seam.
- `CalDavLinks.FeedUrl` keeps its argument; an application passes `publicBaseUrl.GetRequired()`.
- The instance address (ADR-0050) stays apart: it is a node's internal address for the role-holder proxy, not where
  clients reach the application.

## Rejected alternatives

- **Derive it from the current request everywhere, fail only outside one.** Simplest, and wrong where it matters:
  behind a proxy without forwarded headers it is the internal address, and a link sent to a third party carries the
  caller's `Host`. Revisable: a host that restricts `AllowedHosts` could opt into it.
- **An options value without a seam** (`IOptions<PublicBaseUrlOptions>`). One value for the process cannot answer a
  domain per tenant, and a module would read configuration where it should ask a contract.
- **A placeholder in the value** (`https://{tenant}.example.com`). Covers subdomains but not custom domains, and adds a
  template language to a URL; replacing the seam covers both with code the application already owns. Revisable if many
  applications write the same subdomain resolver.
- **Several base URLs** (internal and external, per transport). The seam answers the one address clients use; a second
  address is a different term (the instance address is one).
- **Refuse the start when unset.** Most hosts never build an absolute URL; a module that needs one fails at the first
  call with a sentence, and a module may declare the need at start in a later change.
