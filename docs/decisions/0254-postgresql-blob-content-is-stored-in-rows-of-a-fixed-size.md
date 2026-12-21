---
type: Architecture Decision Record
title: "ADR-0254: PostgreSQL blob content is stored in rows of a fixed size"
description: "The PostgreSQL blob store keeps content as bytea rows of at most 1 MiB (configurable) keyed by byte offset in one blob_contents table that blobs and staged uploads share, so a write needs no length, memory stays at one row, there is no 1 GiB limit, an append inserts rows under the offset guard and a completion hands the rows to the blob without copying them; existing one-value blobs stay where they are as one row at offset 0."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T17:00:00Z }
status: draft
---
# ADR-0254: PostgreSQL blob content is stored in rows of a fixed size

- Status: Proposed
- Date: 2026-12-21
- Related: [ADR-0035](0035-protocol-neutral-staged-upload-seam.md) (the staged-upload seam),
  [ADR-0041](0041-blob-streaming-connections-clone-the-context-connection.md) (the streaming read's own connection),
  [ADR-0099](0099-blob-stores-record-a-content-sha256.md) (the hash recorded while saving),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md), [ADR-0143](0143-module-migration-streams.md),
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md)

## Context

`Elarion.Blobs.PostgreSql` kept a blob as one `bytea` value, `blob_contents (blob_id, data)`, and a staged upload as one
`bytea` column of `staged_uploads` that every append extended with `data = data || chunk`. That shape has three limits
that no setting removes. They were measured on PostgreSQL 18.7 on macOS (`fsync` and `synchronous_commit` on,
`max_wal_size = 1GB`), with the backend's resident set sampled with `ps` every 10 ms:

- **Size.** PostgreSQL refuses a field over 1 GiB. A 1,100 MiB value broke the connection (`invalid message length`).
  Container images and package archives can be larger.
- **Memory per request, in the database server.** Writing one value took about four times its size in the backend
  (768 MiB: 3.1 GiB), and reading it twice its size (1.6 GiB). This happens per request, so a few concurrent downloads
  of one large blob exhaust a small server.
- **Appends rewrite everything.** `data || chunk` writes a new copy of the whole value on every append: 64 MiB in
  1 MiB chunks took 37 s and 3.1 GiB of WAL, and 256 MiB was not feasible on the test disk.

The write path also needed the length up front, because one `bytea` bind declares its length, so a non-seekable source
without a `ContentLength` hint was buffered in memory first. A read inside an open transaction ran on the session's
connection and was buffered too.

The same benchmark measured the alternatives. With 1 MiB rows, `STORAGE EXTERNAL` and one prepared `INSERT` per row, the
backend stayed at about 35 MiB whatever the blob's size. Binary `COPY` was faster for small blobs, but the backend's
memory grew with the blob (768 MiB: 814 MiB). Row sizes from 64 KiB to 8 MiB cost the same storage and WAL. The research
also showed that an `UPDATE` that leaves a toasted `bytea` unchanged keeps its TOAST value, so moving 64 rows wrote 11 to
13 kB of WAL. `INSERT … SELECT` copies the bytes: 64 MiB cost 69 MB of WAL.

## Decision

**Content is a sequence of rows, each holding at most `ContentRowSize` bytes, keyed by its owner and the byte offset it
starts at.** One table holds the rows of blobs and of staged uploads:

```sql
blob_contents (
    id          bigint PRIMARY KEY,                       -- from a sequence; a row's identity, for replica identity
    blob_id     text REFERENCES stored_blobs ON DELETE CASCADE,
    upload_id   text REFERENCES staged_uploads ON DELETE CASCADE,
    byte_offset bigint NOT NULL,
    data        bytea NOT NULL,                           -- STORAGE EXTERNAL: uncompressed, out of line
    CHECK (num_nonnulls(blob_id, upload_id) = 1))
UNIQUE (blob_id, byte_offset) WHERE blob_id IS NOT NULL
UNIQUE (upload_id, byte_offset) WHERE upload_id IS NOT NULL
```

- **The row size** is `PostgreSqlBlobStoreOptions.ContentRowSize`: 1 MiB by default, from 1 KiB to 64 MiB, checked when
  the options are built. It only shapes new writes. A reader goes by each row's offset and length, never by the setting,
  so rows of different sizes, rows of an earlier setting and the one-value rows of an earlier version all read alike.
  `STORAGE EXTERNAL` stores the rows uncompressed, because uploaded files are mostly compressed already, and it lets a
  range read fetch only the TOAST pieces it needs.
- **A write** cuts the source into rows as it reads it, with one buffer from the pool and one prepared `INSERT` per row.
  It hashes the bytes as they pass and records the size and the SHA-256 in the same transaction (ADR-0099). It needs no
  length. A `ContentLength` hint is still checked when a caller gives one: the write reads at most one byte past it,
  and a mismatch fails the write and rolls it back. Saving over a blob deletes its old rows in the same transaction.
- **A streaming read** (no transaction open) is one ordered `SELECT` in sequential mode on a connection of its own
  (ADR-0041). Each row becomes a stream of the reader, so one row is in memory at a time in both processes. The
  statement joins `stored_blobs` and checks that the size and hash it read as metadata still hold. If the blob was saved
  again in between, the read opens again, up to three times. The statement's snapshot keeps the content consistent
  while it is read.
- **A read inside a transaction** must see the transaction's own writes, so it runs on the session's connection, one
  short statement per row. Between rows the connection is free for the scope's other statements. Each statement uses
  the transaction current when it runs, so the read goes on after a commit. That case is normal: a streamed file
  response writes its content after the handler's transaction has committed. Each statement repeats the size and hash
  check, and a row that is missing, moved or overwritten ends the read with an `IOException`. The read never quietly
  mixes two versions.
- **An append** inserts its rows under the upload's offset guard. Each row is one statement: a data-modifying CTE
  advances `upload_offset` only where it still equals the row's offset, and the `INSERT` takes its owner from the CTE's
  result. A stale or concurrent append therefore inserts nothing and fails with `StagedUploadConflictException`, even
  in the middle of a chunk. Outside a transaction each row commits on its own, so an append that breaks off keeps the
  rows it finished. The committed offset says so, and a tus client resumes from it.
- **Completion moves the rows to the blob and copies nothing.** It locks the upload row (`FOR UPDATE`), writes the blob's
  metadata and deletes the blob's old rows. One `UPDATE` then sets `blob_id` and clears `upload_id` on the upload's
  rows, which leaves `data` untouched and keeps the TOAST values. The hash is computed by reading the rows once, and the
  size and hash are recorded, all in one transaction. When the configured `IBlobStore` is not this package's store, the
  staged rows are streamed into its `SaveAsync` and then deleted.
- **The surrogate `id`** exists because logical replication needs a replica identity on every table it publishes. A
  natural key would need a non-null owner column. The migration fills `id` with an `UPDATE` from a sequence, not a
  default that rewrites the table, because a table rewrite copies every TOAST value.

### Existing data

Blob content **stays where it is.** Migration step 2 of the `Elarion.Blobs` stream adds the columns, turns each one-value
blob into one row at offset 0, and sets `STORAGE EXTERNAL` for new rows. It runs no `INSERT … SELECT`, no rewrite and no
rehash. The existing TOAST values are untouched: a test checks the TOAST relation's file and size before and after.
Moving existing blobs into 1 MiB rows was rejected. Every byte would be copied and logged at once while the migration
holds its lock, and the reader handles a long first row anyway. A blob that is saved again is cut into rows like any new
one.

Content still being uploaded is **moved**. Step 2 of the `Elarion.StagedUploads` stream copies each open upload's bytes
into one row at offset 0, then drops `staged_uploads.data` and adds the foreign key. Upload content is small and short
lived, and the column it lives in has to go. That stream now depends on `Elarion.Blobs`, because its rows live in the
blob table. The current callers keep working: `IBlobStore`, `IBlobLifecycle`, `IStagedUploadStore`, the tus endpoint
and the upload and download endpoints. Applications that created the tables with EF Core migrations have the stream's
baseline adopted; their step 2 runs the same way.

## Consequences

- No size limit but the database's. The database server's memory per read or write is about one row, 15 to 20 MiB above
  an idle backend, whatever the blob's size. Measured through the store, 1 MiB rows, `shared_buffers = 16MB`:

  | Size | Save | Streaming read | Read in a transaction |
  |---|---|---|---|
  | 16 MiB | 32 MiB | 27 MiB | 27 MiB |
  | 256 MiB | 33 MiB | 28 MiB | 28 MiB |
  | 768 MiB | 34 MiB | 28 MiB | 28 MiB |
  | 1,100 MiB | 33 MiB | 28 MiB | 28 MiB |

  An idle backend was 12 MiB. The figures include the shared buffers the backend touched, so they are measured with
  small shared buffers.
- Throughput, pooled connections, `shared_buffers = 256MB`, MB/s, one save and read after another:

  | Blobs | Save | Streaming read | Read in a transaction |
  |---|---|---|---|
  | 1 MiB × 32 | 263 | 1,115 | 1,007 |
  | 16 MiB × 8 | 191 | 2,308 | 1,341 |
  | 256 MiB × 2 | 201 | 1,745 | 1,080 |
  | 768 MiB × 1 | 219 | 2,146 | 1,104 |

  Under the same settings the one-value layout managed 146, 135, 126 and 101 MB/s to save and 1,006, 1,824, 1,189 and
  802 MB/s to read. A read inside a transaction costs about half the streaming read, because each row is a round trip
  and is copied once into a pooled buffer.
- A staged upload of 256 MiB in 64 appends of 4 MiB took 0.67 s and 274 MiB of WAL, the content and about 7 % more. Its
  completion took 0.12 s and 122 KiB of WAL, most of the time spent hashing.
- A 1 MiB range read at offset 300 MiB of a 512 MiB blob takes 0.6 ms on either read path. The store can read a range
  today (see below); the contract cannot ask for one yet.
- Each appended row commits on its own, one WAL flush per row. The appends above still ran at about 380 MB/s, so
  grouping rows per commit is not done. It would trade flushes against the bytes a broken-off append loses, and is left
  until a production disk shows the flushes matter.
- A streaming read that keeps losing the race against saves of new content to the same blob ends with an `IOException`
  after three attempts, and the caller opens the blob again. Before this change such a read could return the new
  content under the old metadata's size and hash.
- The row count grows with the content: about 1,000 rows per GiB at the default size. A blob's rows sit next to each
  other in the `(blob_id, byte_offset)` index, so a read is one index range scan.
- `ContentRowSize` is one more option, but it has a default that needs no tuning and a range the options check.
- The `staged_uploads.data` column is gone. SQL that read it directly breaks; the store's contract does not change.

## Proposed: range reads in the contract

The store already reads a range internally (`OpenReadAsync(BlobRef, long offset, long? length, …)`); the tests and the
benchmark use it. Exposing it changes `Elarion.Abstractions`, every `IBlobStore` and the HTTP file tier, so it gets an
ADR of its own when it is built. The proposal:

- An options bag on the seam, with a default implementation so that no store has to change at once:
  `Task<BlobDownload?> OpenReadAsync(BlobRef blobRef, BlobReadOptions options, CancellationToken cancellationToken)`,
  where `BlobReadOptions` holds `long Offset` and `long? Length`. The default implementation opens the whole blob and
  skips to the offset. The PostgreSQL store reads only the rows it needs, and Azure passes an `HttpRange`.
- `BlobDownload` says which range it holds, because a request past the end is cut short, while `Metadata.Size` keeps
  the whole size that a `Content-Range` header reports.
- HTTP `Range` and `If-Range` for blob downloads and streamed files (ADR-0039, ADR-0098) come afterwards, with
  `206 Partial Content` and the entity tag from the recorded hash. Registries and resumable downloads need them.

## Rejected alternatives

- **Binary `COPY` for writes.** It was faster for small blobs, but the backend's memory grew with the blob, which is
  the problem this decision removes. Bounded `COPY` batches would bring back a batch-size setting and two write paths.
- **Large objects (`pg_largeobject`).** They are outside the row model: transaction-scoped descriptors, their own
  permissions, no cascade, and `vacuumlo` to collect orphans. Logical replication does not carry them, and they do not
  fit the one-table, one-migration-stream shape of ADR-0145.
- **A separate table for staged content, copied into the blob at completion.** Completion would copy every byte again,
  writing the content to the WAL twice. One table whose rows change owner keeps completion at a few kilobytes.
- **Reserving a `stored_blobs` row for an upload and appending to the blob directly.** A blob would exist before its
  content was complete. Listings, the lifecycle collector and `GetMetadataAsync` would all have to filter it out.
- **A server-side cursor for reads inside a transaction.** A cursor dies with the transaction, but a streamed file is
  written after the handler commits. A `WITH HOLD` cursor would materialize the whole blob at commit.
- **Sequence numbers instead of byte offsets.** A seek or a range would have to sum lengths or rely on every row being
  full. Appends of arbitrary sizes and rows of earlier settings would break that.
- **No surrogate key, `(blob_id, byte_offset)` as the primary key.** Upload rows have no `blob_id`, and logical
  replication of the table would need `REPLICA IDENTITY FULL`.
- **Moving existing blobs into new rows during the migration.** Rejected under Existing data: it copies everything
  while the migration lock is held, for no gain the reader needs.
