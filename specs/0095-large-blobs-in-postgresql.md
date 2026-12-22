---
type: Specification
title: "Spec 0095: large blobs in the PostgreSQL blob store"
description: "What an application gets when the PostgreSQL blob store stops keeping a blob in one value: blobs of any size at a bounded memory cost, staged uploads whose cost grows with their size, a failed save that leaves the stored blob alone, a download that can be given up, and an upgrade that keeps every stored blob."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-21T21:10:00Z }
status: stable
---
# Spec 0095: large blobs in the PostgreSQL blob store

This spec changes the PostgreSQL blob store and staged-upload store described on the published
[Blob storage](../docs/capabilities/blob-storage.mdx) and [Blob uploads](../docs/capabilities/blob-uploads.mdx) pages,
which are the baseline. It was written after the first implementation, from the task that asked for it and from the
review that found where the implementation broke the baseline. How it is built is in the [plan](0095-large-blobs-in-postgresql.plan.md).

## Intent

An application stores files through the blob store on the PostgreSQL it already runs, without a second storage service.
Today that works for documents and images only: a blob over 1 GiB is refused, each read or save of a large blob costs
the database server several times the blob's size in memory, and each append to a staged upload writes everything received
before it again. After this change a blob may have any size, a read or save costs a small fixed amount of memory in the
application and in the database server, and a staged upload costs what its bytes cost. The interfaces stay as they are,
and what the baseline promises about transactions, lengths and existing data still holds.

## User scenarios

### Save and read a blob of any size (P1)

- Given a source of unknown length, when it is saved, then its content, size and SHA-256 are stored, and the source was
  not buffered to learn its length.
- Given a stored blob, when it is read outside a unit of work, then its bytes arrive in order while the save of a new
  version of the same blob does not change them.
- Given an open unit of work that saved a blob, when the same unit of work reads it, then it sees its own bytes, the
  scope's other statements can run between two reads, and the read goes on after the commit.
- Given a read inside a unit of work, when the blob is deleted or saved again before the read ends, then the read fails
  and never returns bytes of two versions.
- Given a blob that changes between the read of its metadata and the read of its content, when it is opened, then the
  store opens it again, and gives up with an error after three attempts.
- Given a consumer that reads synchronously, when it reads a blob in or outside a unit of work, then it gets the same
  bytes.

### A failed save leaves what was stored (P1)

- Given a stored blob and an open unit of work, when a save over the blob fails, the caller catches the error and commits,
  then the blob has its old content, metadata and hash, the caller's other writes are stored, and nothing of the failed
  save remains.
- Given an open unit of work, when the save of a new blob is cancelled and the caller commits, then no blob and no
  content is stored.
- Given a staged upload and an open unit of work, when completing the upload fails and the caller commits, then the
  upload and the blob stored under its name are as they were.
- Given a seekable source and a content length that does not match it, when it is saved, then the save succeeds and the
  stored size is the actual one.
- Given a non-seekable source that ends before or after the length it was declared with, when it is saved, then the save
  fails and stores nothing.
- Given a stored blob, when its own download is saved over it, in or outside a unit of work, then its content is kept.

### Give up a download (P1)

- Given a download of a large blob outside a unit of work, when it is closed after its first bytes, then the rest of the
  blob is not read, and the connection is free again.

### Upload in parts (P1)

- Given a staged upload, when a chunk is appended at the current offset, then only the chunk is written.
- Given two appends that race, when the other one moves the offset in the middle of a chunk, then the rest of the chunk is
  refused as a conflict and the upload holds no byte twice.
- Given a chunk that breaks off, when the client asks for the offset, then it can resume behind the part that was kept.
- Given a finished upload, when it is completed, then the blob has its bytes and hash without the bytes being written
  again.

### Upgrade a database with content (P1)

- Given blobs and uploads stored by the release before, when the new release starts, then every blob reads as before
  without having been copied, and every upload in progress resumes and completes.
- Given a blob stored by the release before, when it is read in or outside a unit of work, then it is fetched in pieces.
- Given tables an EF Core model created, with the default names or with those of a naming convention, when the new
  release starts, then it takes them over.
- Given tables that a publication publishes for logical replication, when the new release starts, then the upgrade
  succeeds.
- Given a node of the release before that is still running after the upgrade, when it reads, saves or appends, then it
  fails with an error and never serves part of a blob as the whole.

## Requirements

- FR-001: The store MUST save, and read back, a blob larger than 1 GiB.
- FR-002: The memory a save or a read costs, in the application and in the database server, MUST NOT grow with the
  blob's size. A blob the release before stored compressed MAY be read whole until it is saved again.
- FR-003: A save MUST accept a source of unknown length without buffering it, and MUST record the size and SHA-256 of the
  bytes it stored.
- FR-004: A save MUST ignore a declared content length for a seekable source, and MUST fail when a non-seekable source
  does not match it.
- FR-005: A save or a completion that fails MUST leave the stored blob, the staged upload and the caller's own writes as
  they were, whether or not the caller's unit of work commits afterwards.
- FR-006: A save MUST accept the blob's own download as its source.
- FR-007: A read MUST return the bytes of one version of the blob or fail.
- FR-008: A read inside a unit of work MUST see that unit of work's writes, MUST leave the connection free between two
  reads, and MUST go on after the commit.
- FR-009: A download closed before its end outside a transaction MUST NOT read the rest of the blob.
- FR-010: An append MUST write only its own bytes, and only while the upload is at the offset it was sent for.
- FR-011: Completing an upload MUST NOT write the content again.
- FR-012: The upgrade MUST keep every stored blob readable and every upload in progress resumable, and MUST NOT copy
  stored blobs.
- FR-013: The upgrade MUST run on tables created by the migration stream or by an EF Core model, whatever their keys are
  named, and on tables a publication publishes.
- FR-014: A node of the release before MUST fail with an error on the upgraded database, and the published page and the
  changelog MUST state the order of the upgrade.
- FR-015: The size of the pieces content is stored in MUST have a default that suits every blob size and MUST be
  configurable; content stored with another setting MUST stay readable.

## Success criteria

- SC-001: The database server's memory for one read or save of a 768 MiB blob is within 10 MiB of that for a 16 MiB blob.
- SC-002: 256 MiB uploaded in 64 parts writes less than 1.2 times its size to the write-ahead log, and completing it
  less than 1 MiB.
- SC-003: Saves and reads are at least as fast as in the baseline.

## Out of scope

- Range reads in the public interface and over HTTP.
- Nodes of the release before and of this one on the same database at the same time.
- Cutting blobs stored by the release before into pieces without saving them again.

## Decisions

- [ADR-0254](../docs/decisions/0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md): content is stored in
  rows of a fixed size.
