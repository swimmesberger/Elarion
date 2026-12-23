---
type: Specification
title: "Spec 0097: checked uploads and copies inside a blob store"
description: "What an application gets when a save and the completion of a staged upload can be held to an expected SHA-256, a staged upload can get its container and name when it completes, and a blob can be copied or moved inside its store without its bytes passing through the application."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T16:00:00Z }
status: stable
---
# Spec 0097: checked uploads and copies inside a blob store

This spec changes the blob store contract described on the published
[Blob storage](../docs/capabilities/blob-storage.mdx) page and the staged uploads of
[Blob uploads](../docs/capabilities/blob-uploads.mdx). Those pages are the baseline. How it is built is in the
[plan](0097-checked-uploads-and-blob-copies.plan.md).

## Intent

A client that sends a large file often knows its SHA-256, and sometimes names it only with the last request. Today a
caller can compare the hash only after the blob is stored, when others may already read it, and it must name the blob's
place before the first byte arrives. Moving a file from a temporary place to its final one, or keeping it in two places,
means reading all of it into the application and writing it again. After this change a caller states the hash it expects
and content that does not match never becomes visible; a staged upload gets its place when it completes; and a store
copies or moves a blob itself.

## User scenarios

### Refuse content that is not what was announced (P1)

- Given content and its SHA-256, when a blob is saved with that expected hash, then it is stored and the hash is
  recorded.
- Given content with another hash, when it is saved with an expected hash, then the save fails with an error that names
  both hashes and that a caller can tell apart from every other failure, and no blob exists under the name.
- Given a blob under the name, when a save over it fails on the expected hash, then the stored blob keeps its content
  and its metadata.
- Given a unit of work of the caller, when a save in it fails on the expected hash and the caller catches the error and
  commits, then the caller's other writes are kept, the stored blob is as it was, and nothing of the refused content
  stays.
- Given an expected hash that is not 64 hexadecimal characters, when the request is created, then it is refused before
  a store is asked; upper and lower case are the same hash.

### Check a staged upload when it completes (P1)

- Given a staged upload received in several parts, when it is completed with the hash of the whole, then the blob is
  there with that hash recorded.
- Given a staged upload, when it is completed with another hash, then the completion fails with the same error as a
  save, no blob appears, a blob already at the place stays as it was, and the staged upload is kept with all its bytes.
- Given a staged upload whose completion failed on the hash, when it is completed again with the right one, then it
  completes; when it is deleted instead, then its bytes are gone.
- Given a completed staged upload, when the completion is repeated with the same hash and place or without them, then
  the answer is the first one; when it is repeated with another hash, then it fails as a mismatch, and with another
  place as a conflict.

### Give an upload its place at the end (P1)

- Given a staged upload created without a container or a name, when both are given at completion, then the blob is
  stored there.
- Given a staged upload created with a place, when the completion gives another container or name, then the completion's
  value counts.
- Given a staged upload without a place, when it is completed without one, then the completion is refused and the
  upload is kept.
- Given a completion that asks for a committed blob, when it succeeds, then the blob is permanent at once, also when it
  replaces a committed blob.
- Given a committed blob at the place, when a completion asks for a pending blob, then it is refused, because a
  committed blob would become collectable, and both the blob and the upload stay.

### Copy a blob (P1)

- Given a stored blob, when it is copied to another container and name, then a blob with the same content, content type,
  size and recorded hash is there, and the source is unchanged.
- Given a pending blob with an owner, when it is copied without saying more, then the copy is committed, has no owner
  and does not expire; state, expiry and owner are those the caller names for the copy.
- Given a blob at the target, when another is copied there, then it is replaced as a save replaces it; a pending copy
  over a committed blob is refused.
- Given a reference to no blob, when it is copied, then the answer is none and the target is unchanged.
- Given a blob, when it is copied onto itself, then its content stays and its state, expiry and owner become those named
  for the copy.
- Given a source that is saved again while it is copied, when the copy ends, then it holds one of the two versions whole
  and the hash of that version.
- Given a copy that fails or is cancelled midway, when the caller looks at the target, then what was there before is
  there, also when it catches the error in its own unit of work and commits.
- Given the original and its copy, when one of them is deleted, then the other is still readable.

### Move a blob (P2)

- Given a stored blob, when it is moved to another container and name, then it is there with the same content, content
  type, size and hash, and the old reference finds nothing.
- Given a unit of work that rolls back, when it moved a blob, then the blob is where it was.
- Given a target that exists, a missing source, or a target that is the source, when a blob is moved, then the same
  rules hold as for a copy, and a blob moved onto itself is not deleted.

## Requirements

- FR-001: A save and the completion of a staged upload MUST accept the SHA-256 the content is expected to have.
- FR-002: On a mismatch they MUST fail with an error of its own type that carries the expected and the actual hash.
- FR-003: After a mismatch nothing MUST be visible at the target, and a blob already there MUST be unchanged. This MUST
  hold inside the caller's unit of work as well, when the caller catches the error and commits.
- FR-004: An expected hash that is not 64 hexadecimal characters MUST be refused when it is set. Case MUST NOT matter.
- FR-005: A staged upload whose completion fails MUST be kept, with its bytes, until it is completed, deleted or
  expires.
- FR-006: The container and the name of a staged upload MUST each be accepted when it is created, when it completes, or
  both; the completion's value counts. A completion that ends up without one of them MUST be refused.
- FR-007: A completion MUST be able to produce a committed blob; without being asked it MUST produce a pending one.
- FR-008: A completion, a copy and a move MUST refuse to turn a committed blob into a pending one.
- FR-009: Repeating a completion MUST answer the first result, and MUST fail when it names a hash or a place that the
  completed upload does not have, or a hash the first completion had no way to confirm.
- FR-010: On the PostgreSQL store, a completion MUST NOT write the content again, whatever place it is given.
- FR-011: A store MUST copy and move a blob within itself, across containers, without the content passing through the
  application.
- FR-012: A copy and a move MUST carry over the content, the content type, the size and the recorded hash of one version
  of the source, and MUST take state, expiry and owner from the caller, with the defaults of a save.
- FR-013: A copy or a move of a blob that does not exist MUST answer that there is none and MUST change nothing.
- FR-014: A copy or a move onto itself MUST keep the content.
- FR-015: On the PostgreSQL store a copy and a move MUST join the caller's unit of work, and MUST take back only
  themselves when they fail. A move MUST NOT write the content again.
- FR-016: No store MUST hold a whole blob in memory for any of this, and all of it MUST work under Native AOT. The
  in-memory staging store, which holds the uploads themselves in memory, is the exception.
- FR-017: Where the Azure store gives a weaker guarantee, the documentation MUST say so.

## Success criteria

- SC-001: Completing a 512 MiB upload into a place named only then, or moving a 512 MiB blob, writes less than 1 MiB to
  the database's log.
- SC-002: Copying a blob makes the application receive less than 16 KiB, whatever the size of the blob.
- SC-003: The database server's memory for copying a blob does not grow with the size of the blob.

## Out of scope

- Finding a blob by its hash, and storing equal content once.
- Digest algorithms other than SHA-256.
- Copies between two stores.
- Copying only when the target is free.
- New storage providers, and a checksum in the tus endpoints.

## Decisions

- [ADR-0258](../docs/decisions/0258-a-store-checks-an-expected-digest-and-copies-and-moves-blobs-itself.md): a store
  checks an expected digest, and copies and moves blobs itself.
