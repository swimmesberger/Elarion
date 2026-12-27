---
type: Architecture Decision Record
title: "ADR-0285: A small file states how it may be cached"
description: "ElarionFile gains CacheControl and becomes a record; its JSON envelope carries the value when it is set, because the stores that replay a response keep only the envelope, and a file that must not be stored would lose that on the second call."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T16:00:00Z }
status: stable
---
# ADR-0285: A small file states how it may be cached

- Status: Accepted
- Date: 2026-12-27
- Amends: [ADR-0039](0039-binary-file-responses.md) (`ElarionFile` was the bytes, a type and a name, "nothing else")
- Related: [ADR-0098](0098-streamed-files-for-http-only-endpoints.md) (`CacheControl` of a streamed file),
  [spec 0135](../../specs/0135-cache-header-of-a-small-file.md)

## Context

ADR-0039 kept `ElarionFile` free of response headers so that every transport can carry it. ADR-0098 then gave the streamed
file an entity tag, a date and `CacheControl`, because it only ever travels over HTTP. Left out was the small file that is
one person's own. Whether it may be cached is a fact about the file that the handler knows, not a choice of the host, and
the host could set the header only by finding the generated endpoint through its name.

`[Cacheable]` and `[Idempotent]` store a response as JSON. For `ElarionFile` that is the envelope, which is also what the
operation wire and MCP send.

## Decision

1. **`ElarionFile.CacheControl`**, a text sent as it is, like the one of `ElarionStreamedFile`.
2. **The envelope carries `cacheControl` when it is set.** Otherwise the first answer says `no-store` and the replayed one does
   not. The exported schema does not list the member: it is for the HTTP response, and a client has no use for it.
3. **`ElarionFile` is a record**, as the streamed file is, so `with` adds the value to a file from `ToElarionFileAsync` or
   `ToFileAsync` without copying the content.

## Consequences

- An envelope without the value is byte-identical, and an older reader skips the member as it skips any unknown one.
- An upload may carry `cacheControl`. It is what the client sent, like the name and the type, and matters only to a handler that
  answers the very file it received.
- Two `ElarionFile` values over the same memory with the same members are equal. They were equal only as the same instance.

## Rejected alternatives

- **Leaving the value out of the envelope and documenting it.** The failure shows only on the second call and only to somebody
  who looks at the headers.
- **An error for `CacheControl` with `[Cacheable]`**, as for a streamed file. The value is set at run time, and keeping a file on
  the server for a minute while no browser stores it is reasonable.
- **An attribute on the handler, `[ResponseCache("private, no-store")]`.** The value can depend on the file, and the streamed file
  already has the property.
- **`EntityTag` and `LastModified` as well.** They save sending bytes that are already in memory. A file worth that is a streamed
  one.
