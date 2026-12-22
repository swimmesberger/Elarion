---
type: Architecture Decision Record
title: "ADR-0257: A blob is read by range, and a streamed file opens the part it answers"
description: "IBlobStore has one read method that takes the part to open, settled alike by every store; ElarionStreamedFile.FromRanges is a file whose content is opened by range after the answer is decided, so ranges, If-Range, preconditions and HEAD work for content that is not seekable; several ranges in one request are answered with the whole file."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-22T09:06:00Z }
status: stable
---
# ADR-0257: A blob is read by range, and a streamed file opens the part it answers

- Status: Accepted
- Date: 2026-12-21
- Amends: [ADR-0098](0098-streamed-files-for-http-only-endpoints.md) (streamed files: a file opened by range, own
  handling of `Range` and preconditions, `HEAD` for handlers)
- Related: [ADR-0254](0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md) (content rows, and the proposal
  for range reads this decision takes up), [ADR-0099](0099-blob-stores-record-a-content-sha256.md) (the recorded hash),
  [ADR-0039](0039-binary-file-responses.md) (the staged-blob tier and its download endpoint)

## Context

`IBlobStore.OpenReadAsync(blobRef, ct)` opens a blob from its start. A caller that wants the middle or the end of a large
blob reads and discards everything before it. The content rows of ADR-0254 make a part cheap to find in PostgreSQL, and
Azure Blob Storage serves parts itself, but the contract offered no way to ask.

Over HTTP the same gap was larger. A download that breaks off at 90 % started again, a video could not be sought, and a
registry client that resumes a layer got the whole layer. The streamed file response had three defects of its own, found
while writing the tests for this decision:

- A seekable stream answered a `Range` request with the whole file, although the code said that it served ranges.
- A seekable stream handed over at a position other than its start got the wrong `Content-Length`, and the download
  broke.
- A handler that answers with a streamed file answered `HEAD` with `405`, so a client could not ask for the size first.

ASP.NET Core serves ranges in its own file results. They need a seekable stream that is already open, while a blob read
is forward-only and costs a database connection. The range must therefore be known before the content is opened.

## Decision

### One read method that takes the part

```csharp
Task<BlobDownload?> OpenReadAsync(BlobRef blobRef, BlobReadOptions options, CancellationToken cancellationToken);
```

`BlobReadOptions` has `Offset` and `Length` (`null`: to the end). `BlobReadOptions.Within(size)` settles them into a
`ByteRange` inside the blob, and every store uses it, so all of them answer alike: a part that reaches past the end is cut
there; an offset at or past the end, a length of zero and an empty blob give a download with metadata and no bytes. A
negative value is refused when the options are built. `BlobDownload.Metadata` always describes the whole blob, and
`BlobDownload.Range` says which bytes the stream holds.

The method is required, without a default implementation. The two-argument `OpenReadAsync(blobRef, ct)` is now an
extension method, so calling code compiles unchanged; an application with a store of its own adds the parameter.

- **PostgreSQL** finds the rows that hold the part and cuts the first and the last of them in the server, on both read
  paths. It reads only the TOAST chunks it needs and sends only the part's bytes.
- **Azure** sends one ranged download for a part and keeps the SDK's seekable stream for a whole blob. Both are bound to
  the version whose metadata was read (`If-Match`); when the blob is saved again in between, the store reads both again,
  three times at most, as the PostgreSQL store does.

### A streamed file that is opened by range

`ElarionStreamedFile.FromRanges(open, contentType, length)` is a file whose content can be opened at any byte. The
response decides the answer from the request's headers and what the file states, and only then calls `open` with the
range to send, or not at all: a `HEAD`, a `304`, a `412`, a `416` and an empty file open nothing. A refusal of the open is
an ordinary error response without the file's headers.

`blobs.ToStreamedFileAsync(blobRef, ct)` makes that file from a stored blob, with its size, its content type and its
recorded hash as the entity tag. When the content opened is not the version the headers describe, it answers `409`. The
built-in download endpoint, a handler and an endpoint the host maps all use it and answer alike.

The file states no modification time for a blob, because `CreatedAt` does not change with the content in every store. It
states no file name, because a storage name can hold an owner's id.

### The HTTP rules are the framework's own

`FileRequestDecision` evaluates the preconditions in the order of RFC 9110, section 13.2.2, then `Range` and `If-Range`.
Its choices where the RFC leaves room:

- **`If-Range`** allows the part only when it names the file's strong entity tag, or exactly its modification time. A
  value that cannot be read, or that the file has no counterpart for, does not match. The client gets the whole file:
  slower, never wrong.
- **Several ranges in one request** (`multipart/byteranges`) are answered with the whole file and `200`. Each range would
  open the content once more, so one small request could cause many reads, which is how range requests have been used
  against servers. The RFC allows ignoring the header, and clients that ask for several ranges must handle a `200`. The
  known client that does so for blobs, a container engine's partial pull, falls back to the whole layer.
- **A seekable stream** offers ranges only when its file states an entity tag or a modification time. The handler runs
  again for each request, so without one nobody has said that the bytes are the same as last time.
- **`HEAD`** answers what a `GET` for the whole file would, and ignores `Range`, which the RFC defines for `GET` alone.
- **Other methods** answer the whole file: a query sent by `POST` may respond with one.

### HEAD for handlers

The generator maps a `GET` handler that answers with a streamed file for `GET` and `HEAD`. The handler runs with all its
checks, and the response opens no content. The OpenAPI document of `AddElarionOpenApi` describes the `get` alone.

## Measurement

The repository's benchmark (`-- blob-store "<connection>" --part range`) reads parts of a 512 MiB blob in rows of 1 MiB.
The first version of this change sent the whole rows that hold a part. Measuring small parts showed what that costs, and
the statements now cut the part out in the server. Bytes the server sends, on PostgreSQL 18.7, counted between the store
and the server:

| Part | Streaming, whole rows | Streaming, cut | In a transaction, whole rows | In a transaction, cut |
| --- | --- | --- | --- | --- |
| 4 KiB from the middle of a row | 1,024.6 KiB | 4.6 KiB | 512.6 KiB | 4.6 KiB |
| 64 KiB from the middle of a row | 1,024.5 KiB | 64.5 KiB | 512.3 KiB | 64.3 KiB |
| 4 KiB across two rows | 2,048.5 KiB | 4.5 KiB | 1,026.4 KiB | 4.4 KiB |
| 1 MiB, one row | 1,024.5 KiB | 1,024.5 KiB | 1,024.3 KiB | 1,024.3 KiB |
| 16 MiB from the middle of a row | 17,408.9 KiB | 16,384.9 KiB | 16,896.8 KiB | 16,384.8 KiB |

In the server, 4 KiB from the middle of a row now reads 2 pages of content instead of 132. With the pages in memory and
the server on the same machine, the parts up to 1 MiB took about a millisecond or less in both versions, and the 16 MiB
3 to 15 ms. The machine was busy with other work, so the times do not rank the versions; bytes and pages do not depend
on that.

[How PostgreSQL stores a blob and serves a part of it](../research/2026-12-22-how-postgresql-serves-a-part-of-a-blob.md)
explains the numbers and lists what else the layout could be used for.

## Consequences

- A download can be resumed and sought at the cost of the part, from both stores and for any content whose author can
  open it at a byte.
- An application with its own `IBlobStore` must implement the new parameter (breaking, a compile error that says so).
- A handler that streams a file now also answers `HEAD`. An application that mapped `HEAD` for the same route itself has
  two endpoints for it and must remove its own.
- `Elarion.Blobs.AspNetCore` references `Elarion.AspNetCore`, as the other ASP.NET packages do.
- When a blob disappears between the check of the download endpoint and the open of its content, the `404` now has a
  problem body. The endpoint's rules are otherwise unchanged and run before `Range`, a condition or the method counts.
- `BlobReadOptions` leaves room for a later condition, such as opening only a given version.

## Alternatives considered

- **`OpenReadAsync(blobRef, offset, length, ct)` as a second method**, the proposal of ADR-0254. The smallest change, and
  the other reasonable shape. Rejected because a store would then implement two reads that must agree at the edges, and
  the next option would be a third overload.
- **A default interface implementation** that skips to the offset. No implementer would break, but a store that forgot to
  override it would read a whole blob for its last bytes, silently, which is what this decision removes.
- **A callback that picks the range from the metadata**, one round trip fewer. Rejected: it saves a lookup by primary key
  and makes every call harder to read.
- **A seekable stream over range reads**, handed to ASP.NET's file results. Every seek and read would become a statement
  of its own, on a connection of its own, and the results have two gaps: they serve the part when `If-Range` names a tag
  and the file has none, and when the date in it is later than the file's, not only equal. Both can join parts of two
  versions.
- **A type of its own for a part** in the open callback. The answer to an open is a stream with an owner, or a writer,
  which is what a streamed file already is; a second type would repeat its factories and its disposal.
- **`multipart/byteranges`**: see above. It can be added behind the same open callback if a client needs it.
