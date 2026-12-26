---
type: Architecture Decision Record
title: "ADR-0273: The pages of the web UI come with a content security policy"
description: "MapElarionWebUi sends a strict content security policy with every HTML page by default, held as directives the host changes one by one; it allows inline styles and no inline script."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:30:00Z }
status: stable
---
# ADR-0273: The pages of the web UI come with a content security policy

- Status: Accepted
- Date: 2026-12-26
- Amends: [ADR-0259](0259-the-web-ui-is-one-resource-inside-the-application.md)
- Implemented by: [spec 0117](../../specs/0117-headers-of-the-web-ui.md)

## Context

`MapElarionWebUi` serves a built single-page application and sends `nosniff`, but nothing that limits what a page may load
or who may frame it. A policy only helps when it is there by default. A policy that is too strict breaks an application,
and only in production, because the dev server does not send it.

## Decision

1. **On by default**, for HTML pages only, on `304` too, so that a browser with an unchanged page gets a changed policy.
2. **Only what the application serves**, with three allowances: inline styles, because UI component libraries place menus
   and dialogs with them; `data:` images and fonts, because bundlers inline small files that way; and `blob:` images,
   which the page's own code makes. Inline scripts are not allowed.
3. **The application may frame itself** (`frame-ancestors 'self'`): silent sign-in renewal does it, and it protects against
   other sites equally. `X-Frame-Options` is not sent; every current browser prefers `frame-ancestors`.
4. **A dictionary of directives** in the options, filled with the defaults, as the asset and API paths are lists filled
   with theirs. A header the host set before stays.

## Consequences

- An application that loads from another origin (operations on a host of their own, uploads straight to a storage service,
  map tiles, analytics) breaks until it names the origin. The changelog says so, and the browser's console names
  the blocked address.
- An inline script in `index.html`, such as one that sets the theme before the first paint, has to move into a file.
- A library that probes whether `eval` is allowed, as the validation library of the UI packages does, works without it,
  and the browser may report one refused attempt in its console.
- A sign-in form that is answered with a redirect to another site needs that site in `form-action`.

## Alternatives considered

- **Opt-in.** Nobody misses a header that is not there.
- **One string.** Shorter to implement, but a host that needs one origin would copy the whole policy and miss later
  changes to it.
- **Hashes of the inline scripts, computed by the build.** It would spare the move into a file, at the price of an HTML
  parser in the build. May be added later without a change for anybody.
- **A middleware for every response.** It would change the answers of the application's other endpoints, some of which
  serve stored files under rules of their own.
