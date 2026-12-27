---
type: Specification
title: "Spec 0117: the pages of the web UI are protected in the browser"
description: "MapElarionWebUi sends a content security policy with every page, which limits it to what the application serves and keeps other sites from framing it; the host changes single directives."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:30:00Z }
status: stable
---
# Spec 0117: the pages of the web UI are protected in the browser

## Intent

A page of an application holds a signed-in person's session. A content security policy tells the browser to run only the
application's own scripts, so text that somebody smuggled into the page does not run, and to refuse to show the page
inside another site. Every host has to write that policy today, and most forget it. The
[embedded web UI](../docs/capabilities/embedded-web-ui.mdx) knows that it serves an application built into static files,
so it can send a policy that fits, and the host changes only what its application needs beyond that.

## User scenarios

### A page is protected without any setup (P1)

1. **Given** a host that calls `app.MapElarionWebUi()`, **When** a browser opens the application, **Then** the page runs
   the scripts and styles the application serves, and calls its operations.
2. **Given** that page, **When** a script from another site, or one written into the page's text, tries to run, **Then**
   the browser refuses it.
3. **Given** another site that frames the page, **When** it is opened, **Then** the browser shows nothing of it.
4. **Given** a browser that holds the page and asks again, **When** the answer is `304`, **Then** it carries the current
   policy.

### An application needs more (P1)

1. **Given** an application that uploads to a storage service, **When** the host sets
   `options.ContentSecurityPolicy["connect-src"] = "'self' https://storage.example.com"`, **Then** the page may call
   that address, and every other directive stays.
2. **Given** a host that clears the policy, **When** a page is served, **Then** it carries none.
3. **Given** a host whose middleware set a policy for the request, **When** the page is served, **Then** that policy is
   the one that is sent.

## Requirements

- **FR-001** Every answer of `MapElarionWebUi` with an HTML page, the start page included, MUST carry a
  `Content-Security-Policy`, on `200`, `206` and `304`, unless the host cleared it.
- **FR-002** The default policy MUST be: `default-src 'self'`, `script-src 'self'`, `style-src 'self' 'unsafe-inline'`,
  `img-src 'self' data: blob:`, `font-src 'self' data:`, `object-src 'none'`, `base-uri 'none'`,
  `form-action 'self'`, `frame-ancestors 'self'`.
- **FR-003** `ElarionWebUiOptions.ContentSecurityPolicy` MUST let the host replace, add and remove single directives, and
  clear all.
- **FR-004** A directive name or value that would break the header (a semicolon, a comma, a line break) MUST be refused
  when the web UI is mapped.
- **FR-005** A `Content-Security-Policy` the response already has MUST stay as it is.
- **FR-006** The answers of the application's other endpoints MUST NOT change.
- **FR-007** The components of `@swimmesberger/elarion-ui` MUST work under the default policy.
- **FR-008** The existing `X-Content-Type-Options: nosniff` of every file MUST stay (spec 0098, FR-012).

## Success criteria

- **SC-001** An application built with Vite's defaults works under the default policy without a change.
- **SC-002** A host that needs one more origin writes one line.

## Out of scope

- Inline scripts in `index.html`: move them into a file, or name their hash in `script-src`.
- A nonce per request; the page is a static file.
- The policy of pages the application renders itself, and of the dev server.
- `Strict-Transport-Security`, which belongs to whatever ends TLS.

## Decisions

- [ADR-0273](../docs/decisions/0273-the-pages-of-the-web-ui-come-with-a-content-security-policy.md)
