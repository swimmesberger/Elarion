---
type: Architecture Decision Record
title: "ADR-0243: The events client reads its stream with fetch"
description: "The generated events client reads the client-event stream with fetch instead of EventSource, so a bearer token reaches the endpoint in a header; the server ends a stream when the sign-in that opened it expires."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-20T14:30:00Z }
status: stable
---
# ADR-0243: The events client reads its stream with fetch

- Status: Accepted (2026-12-20)
- Date: 2026-12-20
- Related: [ADR-0043](0043-client-events.md) (client events; its wire is kept),
  [ADR-0091](0091-query-sources-and-requery-hints.md) (re-query hints)

## Context

ADR-0043 delivers client events as server-sent events on a `GET`, read in the browser by `EventSource`. `EventSource`
cannot send a header. A web app that signs in with a bearer token, the shape of every app behind an identity provider
that is not a cookie, could not reach `/events`: the operation client sent `Authorization`, the events client could
not. Behind an authenticating proxy the same limit meant a stream that failed without a readable answer, which
`elarion-pwa` worked around with a probe request.

## Decision

1. **The generated events client reads the stream with `fetch`** and parses the server-sent-event format itself. It
   takes `headers` (a value, or a function read again on every connect), `credentials` and a `fetch` of the
   application's. The wire stays as ADR-0043 defines it, so a plain `EventSource` still works against the endpoint.
2. **The client reconnects** after a stream that ends, fails or is refused, with a backoff (1 s doubling up to 30 s,
   reset by `elarion.connected`), and sends `Last-Event-ID`. Delivery stays at most once; `elarion.connected` still
   means "re-query".
3. **The server ends a stream when the sign-in that opened it expires**, read from the authentication result's
   `ExpiresUtc` (a token's `exp`, a cookie ticket's end), at least a minute after the stream opened. The client then
   reconnects with the credential it holds, so a revoked or expired sign-in does not keep a stream open.
4. **Session renewal uses the same `fetch`.** `elarion-pwa`'s `session.fetch` serves the events client; its
   `eventSource` and probe are removed.

## Consequences

- One `headers` function serves the operation client, the events client and the shell's transport.
- Breaking for the generated client (`eventSource` option) and `elarion-pwa` (`session.eventSource`).
- The client owns parsing and reconnecting that the browser did before; both are tested in the generator's suite.

## Alternatives considered

- **The token in the query string.** Rejected: it lands in access logs, proxies and the browser's history.
- **A short-lived ticket from a `POST` endpoint, then `EventSource`.** Rejected: a second endpoint and a ticket store
  every node shares, for what a header does.
- **Cookies only.** Rejected: it forces a sign-in shape on the application.
- **WebSocket.** Rejected: the stream is one-way, and server-sent events pass proxies and HTTP/2 without an upgrade.
