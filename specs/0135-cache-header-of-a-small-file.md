---
type: Specification
title: "Spec 0135: A cache header on a small file"
description: "ElarionFile takes the Cache-Control of its HTTP response, as ElarionStreamedFile does; a file another package built takes it too, and a cached or replayed file keeps it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T16:00:00Z }
status: stable
---
# Spec 0135: A cache header on a small file

## Intent

The baseline is [Files: downloads and uploads](../docs/capabilities/transports/http-endpoints.mdx#files-downloads-and-uploads).
A statement, a payslip or a plan made for one tenant is a small file, and it must not stay in a cache. A handler can say so
for a streamed file only. For an `ElarionFile` the host has to find the generated endpoint by its name and wrap it, far from
the handler that knows whose file it is, and a renamed handler loses the header without a word.

After this change the handler states it on the file.

## User scenarios

### One person's document is kept by no cache (P1)

Given a handler that answers a PDF with `CacheControl = "private, no-store"`:

- When a browser fetches it, then the response has `Cache-Control: private, no-store` next to `X-Content-Type-Options: nosniff`.
- When the handler states no value, then the response has no `Cache-Control`, as before.
- When a package built the file, then the handler adds the value without copying the content.

### A replayed file keeps its header (P1)

Given the same handler with `[Cacheable]` or `[Idempotent]`:

- When a second call is answered from the store, then its response has the same `Cache-Control`.

## Requirements

- FR-001: `ElarionFile` MUST take an optional `CacheControl`, and its HTTP response MUST send the value as `Cache-Control`
  unchanged. Without one the framework MUST NOT add the header.
- FR-002: The contract MUST stay in `Elarion.Abstractions` without a web dependency.
- FR-003: The JSON envelope MUST carry the value as `cacheControl` when it is set, and MUST be unchanged when it is not. Reading
  the envelope MUST restore it, and a `cacheControl` that is not a text MUST be invalid input like a wrong `fileName`.
- FR-004: An application MUST be able to add the value to a file it did not build, without copying the content.

## Success criteria

- SC-001: No host code names a handler to set the cache header of its file.

## Out of scope

- `ETag`, `Last-Modified`, ranges and an inline file with a name. A streamed file has them.
- A header on a refusal. It is a problem response, not the file.
- A default for files behind authorization.

## Decisions

- [ADR-0285](../docs/decisions/0285-a-small-file-states-how-it-may-be-cached.md): why the envelope carries an HTTP header, and
  why the file is a record.
