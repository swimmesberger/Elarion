---
type: Architecture Decision Record
title: "ADR-0258: A store checks an expected digest, and copies and moves blobs itself"
description: "A save and the completion of a staged upload can state the SHA-256 their content must have, and other content is refused before it is visible; a staged upload may get its container and name when it completes; IBlobStore gains CopyAsync and MoveAsync, which carry over the content and its hash but never the state or the owner. In PostgreSQL a move hands the content rows over and a copy duplicates them; the hash of a staged upload is still read back once at completion."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T17:00:00Z }
status: stable
---
# ADR-0258: A store checks an expected digest, and copies and moves blobs itself

- Status: Accepted
- Date: 2026-12-23
- Amends: [ADR-0035](0035-protocol-neutral-staged-upload-seam.md) (the staged-upload seam: the place, the
  state and the expected digest at completion), [ADR-0099](0099-blob-stores-record-a-content-sha256.md) (the recorded
  hash can be checked, and the Azure staging store records one it was given)
- Related: [ADR-0254](0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md) (content rows and their
  hand-over), [ADR-0257](0257-a-blob-is-read-by-range-and-a-streamed-file-opens-the-part-it-answers.md) (the read side)
- Spec: [0097](../../specs/0097-checked-uploads-and-blob-copies.md)

## Context

A store records the SHA-256 of what it stored (ADR-0099), so a caller could compare it only afterwards, when the blob
already had its name and others could read it. An existing blob was overwritten by then. A caller that wanted to be sure
had to save under a temporary name, compare, read everything back and save it again.

A staged upload needed its container and name when it started. Content that is stored under its own hash has no name until
its last byte arrived. And a store had no copy: keeping a file in two places, or moving it to its final one, sent all of
it from the database to the application and back.

Completion also reads the staged bytes back once to hash them, because the hash could not be carried from one append to the
next (ADR-0099). The question whether that still holds is part of this decision.

## Measurements

The `blob-store` load runner (`tests/Elarion.Benchmarks`, parts `copy` and `staged`), through the store as an
application uses it: PostgreSQL 18.7 on the same machine (Apple Silicon, macOS), `fsync` on, content rows of 1 MiB,
pseudo-random content. The disk was shared with other work, so the times of everything that writes the content vary
several-fold between runs; the write-ahead log, the memory and the times of what does not write it are steady.

Copy and move, with `shared_buffers` of 16 MB, so that a backend's resident memory shows what the copy needs:

| Size | Through the application | Copy | WAL | Backend memory | Copy, then delete | Move | WAL |
|---|---|---|---|---|---|---|---|
| 16 MiB | 0.15 s | 0.11 s | 17 MiB | 27 MiB | 0.09 s | 6.1 ms | 5 KiB |
| 256 MiB | 1.53 s | 1.18 s | 274 MiB | 29 MiB | 3.86 s | 5.6 ms | 175 KiB |
| 512 MiB | 6.69 s | 3.77 s | 548 MiB | 28 MiB | 17.46 s | 10.0 ms | 337 KiB |

A second run with `shared_buffers` of 256 MB took 10.96 s for the 512 MiB copy, 18.13 s through the application, and
15.9 ms and 803 KiB of WAL for the move. A prototype of the copy in plain SQL took 1.9 to 11.1 s for 512 MiB over six
runs.

A staged upload in appends of 4 MiB, with `shared_buffers` of 256 MB:

| Size | Appends | WAL | Completion | WAL |
|---|---|---|---|---|
| 256 MiB | 6.30 s | 274 MiB | 0.15 s | 124 KiB |
| 512 MiB | 2.12 s | 548 MiB | 0.33 s | 285 KiB |
| 1024 MiB | 10.28 s | 1097 MiB | 0.80 s | 558 KiB |

Three things follow. A move costs milliseconds at any size, and a copy costs what writing the content costs. The database
server needs no more memory for a large copy than for a small one. And the read-back at completion runs at 1.3 to
1.6 GB/s, so it adds less than a second to an upload of 1 GiB, whose transfer takes far longer. That figure is for an
application next to its database; with a network between them the content crosses it once more.

## Decision

1. **The expected digest is a property of the write.** `BlobUploadRequest.ExpectedContentSha256` and
   `StagedUploadCompletion.ExpectedContentSha256` take 64 hexadecimal characters in either case, and refuse anything else
   when they are set. The store computes the hash as before and compares it before it makes the content visible. A
   mismatch is a `BlobDigestMismatchException` with `Expected` and `Actual`. In PostgreSQL it takes back the save's own
   transaction, or its savepoint in the caller's; in Azure the request that would make the content visible is not sent.
   The property carries the name of `BlobMetadata.ContentSha256`, so another algorithm would be another property.
2. **A staged upload survives a failed completion.** Nothing about it changes: the caller completes it again with the
   right digest, deletes it, or it expires.
3. **Place and state may be stated at completion.** `StagedUploadCreation.Container` and `Name` are optional, and
   `StagedUploadCompletion` has both; for each the completion's value counts. `StagedUploadCompletion.BlobState` asks for a
   committed blob, and stays `Pending` unless it does. In PostgreSQL the staged rows are handed over whatever the place is.
4. **A repeated completion confirms only what the first one did.** Another place is a `StagedUploadConflictException`,
   another digest a `BlobDigestMismatchException`, and a digest where none is recorded a conflict too. The session
   therefore records the hash. `StagedUploadCompletion.PlaceFor` and `EnsureRepeats` hold these rules for every store.
5. **`IBlobStore.CopyAsync(source, target)` and `MoveAsync(source, target)`** answer the new `BlobRef`, or `null` when
   the source does not exist. The content, the content type, the size and the recorded hash of one version come along. The
   state, the expiry and the owner do not: `BlobTarget` states them, with the defaults of a save. A blob at the target is
   replaced as a save replaces it. Onto itself, the content stays and the rest is taken from the target.
6. **A pending blob never takes the place of a committed one**, by completion, copy or move: application data refers to
   the committed one, and the collector would delete what replaced it.
7. **A move is an operation of its own**, because in PostgreSQL it is another operation: the content rows change their
   owner, and nothing is written again. In Azure it is a copy and then the deletion of the version that was copied.
8. **A PostgreSQL copy duplicates the content rows**, in one statement that reads the source's metadata and rows from one
   snapshot. The source can be saved meanwhile, but not deleted. It has no command timeout: the caller's token ends it.
9. **The read-back at completion stays.** It runs before anything is written, so a mismatch writes nothing.

## Consequences

- **Breaking for implementers.** A class that implements `IBlobStore` must add `CopyAsync` and `MoveAsync`, and must check
  `ExpectedContentSha256`; the compiler asks only for the first two. An `IStagedUploadStore` of one's own must handle a
  creation without a place, and call `PlaceFor` and `EnsureRepeats`. Code that only calls the stores compiles unchanged.
- Version 3 of the `Elarion.Blobs.StagedUploads` stream makes `container` and `name` nullable and adds `content_sha256`.
  It rewrites no row.
- A copy in PostgreSQL costs the storage and the write-ahead log of the content. An application whose records share a file
  that does not change refers to one blob from all of them.
- Azure gives less, and the published page says so. A copy that outlasts its request shows an empty blob at the target
  until it ends, and one that fails leaves an empty blob where the old one was. A move can leave both blobs. The service
  replaces a blob only with one of the same type, so a completed upload (an append blob) and a saved blob (a block blob)
  do not replace each other. A completion with an expected digest reads the staged bytes through the application, because
  the service computes no SHA-256.
- An Azure save of a pending blob still replaces a committed one, as it did before this decision. Point 6 does not cover
  saves there.

## Alternatives considered

- **A separate check after the save** (compare `ContentSha256`, then delete). This is what callers had to do. The wrong
  content is visible in between, and the blob it replaced is gone.
- **A result instead of an exception on a mismatch.** `SaveAsync` answers a `BlobRef`, and its other failures are
  exceptions. An exception also takes back the store's transaction without a second path, and a caller that ignores it
  does not go on with a reference to nothing.
- **An algorithm and a value** (`ExpectedDigest = ("sha256", …)`). The stores record SHA-256 only, so any other algorithm
  would have to be refused at run time. A property per algorithm keeps the contract open without that.
- **Delete the staged upload on a mismatch.** A client that sent the wrong digest would send several gigabytes again. Bytes
  nobody completes expire in any case.
- **Require a committed state for a place named at completion**, or make it the default. Naming a place late says nothing
  about who refers to the blob, and a default that keeps blobs for ever leaks abandoned ones.
- **Carry state and owner over on a copy.** A copied pending upload would be collected from its final place, and a copy
  would silently give the uploader rights on a blob the application made. Both are stated in one line when they are wanted.
- **Only a copy, with a move as copy and delete.** The contract would be smaller by one method, but the move of 512 MiB
  above would take 17 s in place of 10 ms and write the whole content to the log.
- **Only a rename that keeps the reference** (change `container` and `name` in place). A blob at the target would have to
  be deleted, and references to it would break, although a save keeps them. Azure has no such operation, since the
  reference is the name.
- **Share the content rows between copies.** A copy would cost as little as a move. The rows would need an owner of
  their own with a reference count or a collector, every deletion would have to find out whether it was the last, and a
  save would no longer own the rows it replaces. The numbers do not call for it: a copy is a few seconds per 512 MiB,
  and is rare. An application that needs one content in many places can already refer to one blob.
- **Copy only when the target is free** (a condition on the target). Nothing here needs it, and `SaveAsync` has no such
  condition either. It would be a property of `BlobTarget`.
- **Carry the hash across appends.** Four ways were looked at:
  - *Store the state of the hash with the session.* .NET does not export it. `IncrementalHash` can be cloned and read, but
    not written to bytes and restored in another process.
  - *An own SHA-256 whose state can be stored.* A managed implementation without processor instructions hashed 303 MB/s
    here, against 3,082 to 3,444 MB/s for the platform's. .NET exposes the SHA-256 instructions of Arm but not those of
    x86. Every upload would pay on each append for what completion now does once, faster, and the framework would own
    cryptographic code.
  - *Keep the running hash in memory between appends.* It helps only while one node sees every append. It also goes wrong
    silently: when the transaction of an append rolls back and the client sends other bytes of the same length, the hash
    in memory still covers the first ones.
  - *Hash inside PostgreSQL.* The built-in `sha256(bytea)` takes one value and has no running form, so it would need the
    whole content in one value, which ADR-0254 ended. `pgcrypto` is an extension and has no running form either.
- **A hash of the rows' hashes, computed at each append.** It is not the SHA-256 of the content, which is the only one a
  sender can compare.
