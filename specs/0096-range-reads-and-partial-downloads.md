---
type: Specification
title: "Spec 0096: range reads and partial downloads"
description: "What an application gets when a part of a blob can be read from any store without the rest, and when file downloads over HTTP answer Range, If-Range, If-None-Match and HEAD requests as RFC 9110 describes them."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-22T09:06:00Z }
status: stable
---
# Spec 0096: range reads and partial downloads

This spec changes the blob store contract described on the published
[Blob storage](../docs/capabilities/blob-storage.mdx) page, the streamed files of
[HTTP endpoints](../docs/capabilities/transports/http-endpoints.mdx) and the download endpoint of
[Blob uploads](../docs/capabilities/blob-uploads.mdx). Those pages are the baseline. How it is built is in the
[plan](0096-range-reads-and-partial-downloads.plan.md).

## Intent

Large files are read in parts. A client resumes a download that broke off, a video player seeks, a document viewer
fetches the pages it shows, and application code reads the index at the end of an archive. Today a blob store opens a
blob only from its start, and a streamed file answers every request with the whole content, so each of these reads the
file from the beginning. After this change a caller reads any part of a blob from any store, and the store neither
reads nor sends the rest. A file served over HTTP says that it can be read in parts, answers a request for one part by
opening only that part, and never joins parts of two versions of a file. Who may read a file does not change.

## User scenarios

### Read a part of a blob (P1)

- Given a stored blob, when a part is opened by offset and length, then exactly those bytes arrive, the metadata states
  the size of the whole blob, and the download says which bytes it holds.
- Given a stored blob, when it is opened from an offset without a length, then the rest of the blob arrives.
- Given a length that reaches past the end, when the part is opened, then it ends where the blob ends.
- Given an offset at or past the end, a length of zero, or an empty blob, when the part is opened, then the download has
  its metadata and no bytes, and nothing fails.
- Given a negative offset or length, when the part is described, then it is refused before a store is asked.
- Given a reference to no blob, when a part is opened, then the answer is the same as for the whole blob: none.
- Given a large blob, when a small part from its middle is opened, then the store sends that part and not the rest.
- Given an open unit of work that saved a blob, when the same unit of work opens a part of it, then it reads its own
  bytes.

### Resume a download (P1)

- Given a file served over HTTP, when a request asks for one range (`bytes=0-499`, `bytes=500-` or `bytes=-500`), then
  the answer is `206` with exactly one `Content-Range`, the `Content-Length` of the part and only its bytes, and only
  that part was opened.
- Given a range that starts at or past the end, or a suffix of zero bytes, when it is requested, then the answer is
  `416` with `Content-Range: bytes */<size>`, and no content was opened.
- Given a client that holds a part, when it sends its entity tag in `If-Range` and the file is unchanged, then it gets
  the range it asked for.
- Given a file that has changed, has no entity tag, or is compared with a weak tag, when a request carries `If-Range`,
  then it gets the whole file with `200`.
- Given a `Range` that is malformed, names another unit or lists several ranges, when it is requested, then the answer
  is the whole file with `200`.
- Given a client that leaves in the middle of a download, when the connection closes, then the store stops reading and
  has its connection back.

### Ask before downloading (P1)

- Given a file whose hash is known, when it is requested, then the answer carries `Content-Length`,
  `Accept-Ranges: bytes` and the hash as a strong `ETag`.
- Given a client that has the file, when it sends its tag in `If-None-Match`, with or without a `Range`, then the answer
  is `304`, and no content was opened.
- Given a file, when it is requested with `HEAD`, then the answer has the status and headers of a `GET` for the whole
  file and no body, and no content was opened, also when the request carries a `Range`.

### Serve a blob from an endpoint of one's own (P1)

- Given a handler that answers with a stored blob, when it is requested in any of the ways above, then it answers like
  the built-in download endpoint, and the content is opened after the handler's unit of work has ended.
- Given an endpoint the host maps itself, when it returns the same file, then it answers the same way.
- Given content that is not a blob but can be opened at any byte, when its author says how to open a part and how long
  it is, then it answers the same way.
- Given a file that is gone when its content is opened, then the answer is `404`; given a blob whose content was
  replaced in between, then it is `409`. Neither carries a header of the file.
- Given a seekable stream with an entity tag or a modification time, when a range is requested, then it is answered;
  given one without, then the whole content is answered and no ranges are offered.

### The rules of the built-in download endpoint stay (P1)

- Given a blob of somebody else, of nobody, of another container, committed or missing, when it is requested with a
  `Range` or with `HEAD`, then the answer is `404`, as for a plain `GET`.
- Given a caller who is not authenticated, when it requests a range or sends `HEAD`, then the answer is `401`.

## Requirements

- FR-001: Every blob store MUST open a part of a blob by offset and optional length, and MUST NOT read the bytes before
  the part to get to it. A value that an earlier release left compressed in PostgreSQL is the exception.
- FR-002: A store MUST NOT send content bytes outside the part.
- FR-003: A part MUST end at the end of the blob when it reaches past it, and MUST be empty, not a failure, when it
  starts at or past the end, has length zero, or the blob is empty.
- FR-004: A negative offset or length MUST be refused.
- FR-005: The download of a part MUST carry the metadata of the whole blob and the offset and length it holds.
- FR-006: The metadata and the bytes of one download MUST be of the same version of the blob.
- FR-007: Reading a whole blob MUST NOT need a change in calling code.
- FR-008: A streamed file MUST be able to open only the part an answer sends, and MUST NOT open anything for an answer
  without a body.
- FR-009: A store MUST offer a blob as a streamed file, with its size, its content type and, when recorded, its hash as
  the entity tag.
- FR-010: A `GET` with one satisfiable byte range MUST be answered with `206`, exactly one `Content-Range` and the
  `Content-Length` of the part.
- FR-011: A `GET` whose one byte range is not satisfiable MUST be answered with `416` and `Content-Range: bytes */<size>`.
- FR-012: A `Range` that is malformed, names another unit or lists several ranges MUST be answered as if it were absent.
- FR-013: A `Range` MUST be ignored when `If-Range` does not match the file's strong entity tag or its exact
  modification time, or cannot be read.
- FR-014: The preconditions `If-Match`, `If-Unmodified-Since`, `If-None-Match` and `If-Modified-Since` MUST be evaluated
  before `Range`, in the order of RFC 9110, section 13.2.2.
- FR-015: `HEAD` MUST be answered with the headers of the `GET` without a body, and MUST ignore `Range`. This holds for
  the built-in download endpoint and for every `GET` handler that answers with a streamed file.
- FR-016: A streamed file MUST offer ranges when its content can be opened at any byte. A seekable stream MUST offer them
  only when the file states an entity tag or a modification time.
- FR-017: A failure to open the content MUST be answered before any header of the file is sent.
- FR-018: The built-in download endpoint MUST apply its rules on who may read a blob before it looks at `Range`, a
  precondition or the method.
- FR-019: A store and an answer MUST NOT hold a whole blob in memory to serve it or a part of it, and all of this MUST
  work under Native AOT.

## Success criteria

- SC-001: Reading 1 MiB from the middle of a 512 MiB blob makes the storage read less than 4 MiB.
- SC-002: Reading 4 KiB of a large blob makes the store receive less than 16 KiB.
- SC-003: A client that resumes a download at any byte receives, together with what it had, the exact file.

## Out of scope

- Several ranges in one answer (`multipart/byteranges`).
- Copying or renaming a blob inside a store, checking an expected digest when an upload completes, finding a blob by its
  hash, and new storage providers.
- Ranges for files held in memory (`ElarionFile`) and for content that can only be written from its start.

## Decisions

- [ADR-0257](../docs/decisions/0257-a-blob-is-read-by-range-and-a-streamed-file-opens-the-part-it-answers.md): a blob is
  read by range, and a streamed file opens the part it answers.
- [ADR-0254](../docs/decisions/0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md): the content rows that
  make a range read cheap in PostgreSQL.
