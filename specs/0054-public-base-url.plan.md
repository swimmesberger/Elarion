---
type: Plan
title: "Plan for spec 0054: the application's public base URL"
description: "How the public base URL is built: IPublicBaseUrl and its extensions in Abstractions, the configured default and start check in core, the Development request fallback in Elarion.AspNetCore, and the tus and cross-origin consumers."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Plan for spec 0054: the application's public base URL

Builds [spec 0054](0054-public-base-url.md) as decided in
[ADR-0205](../docs/decisions/0205-the-application-s-public-base-url.md).

## Packages and types

- **`Elarion.Abstractions`**, namespace `Elarion.Abstractions.Hosting`:
  - `IPublicBaseUrl` with `Uri? Find()`.
  - `PublicBaseUrl` (static): `ConfigurationKey = "PublicBaseUrl"`, `TryParse(string?, out Uri?, out string? error)`
    (the validation and normalization shared by core and the ASP.NET fallback, so both produce the same form), and the
    extension methods `GetRequired()` and `ToAbsoluteUrl(string path)` over `IPublicBaseUrl` (FR-002 to FR-004).
    Pure string work on `Uri`; no runtime dependency.
- **`Elarion` core**, `Hosting/`: `ConfiguredPublicBaseUrl` (internal, singleton state, registered scoped through a
  factory) reads `IConfiguration[PublicBaseUrl]` once. `AddFrameworkDefaults` adds `TryAddScoped<IPublicBaseUrl>`
  (FR-005, FR-006, FR-008) and a start check that refuses a malformed value (FR-007), through `CheckAtStart`.
- **`Elarion.AspNetCore`**, `Hosting/`: `HttpPublicBaseUrl` (internal): configured value first; else, when
  `IHostEnvironment.IsDevelopment()` and `IHttpContextAccessor.HttpContext` is set, `scheme://host` + `PathBase` of the
  request (FR-009). `AspNetCorePackageDefaults.Register` adds `AddHttpContextAccessor()` and
  `TryAddScoped<IPublicBaseUrl, HttpPublicBaseUrl>()`; it runs before the framework defaults, so core's `TryAdd` is a
  no-op on a web host.
- **`Elarion.Blobs.Tus`**: `BuildLocation` resolves `IPublicBaseUrl` from `RequestServices` (optional, `GetService`, so
  a host composed without `AddElarion` keeps working) and calls `ToAbsoluteUrl(PathBase-free route + id)` when `Find()`
  answers; otherwise the request form as today (FR-010).
- **`Elarion.AspNetCore` security**: `CrossOriginProtectionMiddleware.IsOwnOrigin` additionally accepts the
  normalized origin of `RequestServices.GetService<IPublicBaseUrl>()?.Find()` (FR-011).

## Data

None stored. The configured value is read once per process; the Development fallback reads the current request.

## Tests (in `tests/Elarion.Tests`)

- `Hosting/PublicBaseUrlTests`: `ToAbsoluteUrl` with and without a path base, trailing slash, query and fragment;
  refusal of relative and absolute paths; `GetRequired()` message names `PublicBaseUrl`; `TryParse` matrix of the
  malformed forms (spec scenarios of "Build an absolute URL in a module" and "Refuse a malformed value at start").
- `Hosting/PublicBaseUrlCompositionTests`: an `AddElarion` host with the value set answers it from a scope with no
  request; unset answers `null`, and `GetRequired()` throws; a malformed value fails the start; an application's own
  registration wins (scenarios "outside a request", "domain per tenant").
- `AspNetCore/PublicBaseUrlHttpTests`: a `WebApplication` on TestServer in Development answers the request's base with
  its path base; in Production unset answers none whatever `Host` says; set, it answers the configured value
  regardless of the request (scenario "Run without configuring it in Development", FR-006 in a request).
- `Blobs/TusEndpointsTests`: `Location` starts with the configured base URL; unchanged without one (FR-010).
- `AspNetCore/CrossOriginProtectionTests`: `Origin` equal to the public base URL's origin passes when the request's own
  origin differs; another origin is still refused (FR-011).

## Documentation

- `docs/capabilities/hosting.mdx`: a section "Public base URL" (setting, seam, Development fallback, tenant
  replacement), and the reverse-proxy note of the cross-origin protection.
- `docs/reference/configuration.mdx`: the `PublicBaseUrl` key.
- `docs/capabilities/blob-uploads.mdx`: the `Location` note names `PublicBaseUrl`.
- `src/Elarion.CalDav/CalDavFeeds.cs` doc example: `links.FeedUrl(publicBaseUrl.GetRequired(), feed)`.
- `GLOSSARY.md`: Public base URL. `CHANGELOG.md`: Added and Changed entries. `docs/decisions/index.md`, `docs/log.md`.
