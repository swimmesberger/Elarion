---
type: Plan
title: "Plan 0095: large blobs in the PostgreSQL blob store"
description: "Which types of Elarion.Blobs.PostgreSql change, what the two migration steps do, and which test covers each requirement of spec 0095."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-21T21:10:00Z }
status: draft
---
# Plan 0095: large blobs in the PostgreSQL blob store

The plan for [spec 0095](0095-large-blobs-in-postgresql.md). The design, its measurements and the rejected alternatives
are in [ADR-0254](../docs/decisions/0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md).

## What changes

Everything is inside `Elarion.Blobs.PostgreSql`; no interface changes.

- `BlobContentRows` holds the statements on the content rows, and the one loop that cuts a stream into rows, which saves
  and appends share.
- `ContentReadStream` is the base of the two read streams: `RowReaderContentStream` over one statement on a connection of
  its own, and `SessionContentStream`, one statement per piece on the scope's session.
- `SessionTransactions.RunAtomicallyAsync` runs a save or a completion in a unit of work of its own, or behind a savepoint
  in the caller's transaction.
- `PostgreSqlBlobStoreOptions.ContentRowSize` is the row size.
- Version 2 of the `Elarion.Blobs` stream turns `blob_contents` into content rows. Version 2 of
  `Elarion.Blobs.StagedUploads` moves the bytes of uploads in progress into them and depends on the first.

## Tests

The tests run on PostgreSQL in a container, once with an EF Core context enlisted in the session and once without EF
Core. `PostgreSqlBlobContentRowsIntegrationTests` uses rows of 1 KiB; `PostgreSqlBlobStoreMigrationStreamTests` runs the migrations.

| Requirement | Tests |
|---|---|
| FR-001, FR-002 | the `blob-store` benchmark (`--part memory`, `--part one-value`); `Version2_ReadsABlobStoredBefore_InPieces_InsideATransaction` |
| FR-003 | `SaveAsync_SourceOfUnknownLength_IsCutIntoRowsOfTheRowSize_AndRoundTrips`, `SaveAsync_EmptyOrAWholeNumberOfRows_WritesNoEmptyRow` |
| FR-004 | `SaveAsync_SeekableSource_IgnoresAWrongContentLength_AndRecordsTheActualSize`, `SaveAsync_FromNonSeekableStream_WithAWrongHint_FailsAndPersistsNothing` |
| FR-005 | `SaveAsync_OverwriteFailsInsideTheCallersTransaction_KeepsTheStoredBlob_WhenTheCallerCommits`, `SaveAsync_NewBlobIsCancelledInsideTheCallersTransaction_LeavesNothingBehind_WhenTheCallerCommits`, `CompleteAsync_FailsInsideTheCallersTransaction_KeepsTheUploadAndTheStoredBlob_WhenTheCallerCommits` |
| FR-006 | `SaveAsync_ABlobOverItself_KeepsItsContent` |
| FR-007 | `OpenReadAsync_Streaming_KeepsReadingTheContentItStartedWith_WhenTheBlobIsSavedAgain`, `OpenReadAsync_InsideTransaction_FailsInsteadOfMixingContents_WhenTheBlobIsSavedAgain`, `OpenReadAsync_BlobChangesBetweenItsMetadataAndItsContent_ReadsBothAgain`, `OpenReadAsync_BlobChangesOnEveryAttempt_FailsAfterThree` |
| FR-008 | `OpenReadAsync_InsideTransaction_ReadsRowByRow_AndLeavesTheSessionFreeBetweenRows`, `OpenReadAsync_InsideTransaction_GoesOnAfterTheCommit`, `OpenReadAsync_ReadSynchronously_ReturnsTheSameBytes_OnBothPaths` |
| FR-009 | `OpenReadAsync_Streaming_ClosedEarly_DoesNotReadTheRestOfTheBlob` |
| FR-010 | `AppendAsync_CutsEachChunkIntoRows_AndCompletionRecordsSizeAndHash`, `AppendAsync_AnotherAppendAdvancesTheOffsetMidChunk_TheRestOfTheChunkIsAConflict`, `AppendAsync_ChunkBreaksOff_KeepsTheRowsItFinished_AndTheUploadResumesThere` |
| FR-011 | `CompleteAsync_HandsTheRowsToTheBlob_WithoutWritingTheirBytesAgain` |
| FR-012 | `Version2_KeepsStoredContentWhereItIs_AndTheStoresReadWriteAndResumeIt`, `TablesAnEfCoreModelCreated_AreTakenOver_AndTheStoresServeTheirRows` |
| FR-013 | `Version2_MigratesTablesWhoseKeysANamingConventionNamed`, `Version2_MigratesTablesThatAPublicationPublishes` |
| FR-014 | `Version2_ANodeOfTheReleaseBefore_FailsInsteadOfReadingOrWritingPartOfABlob` |
| FR-015 | `Version2_KeepsStoredContentWhereItIs_AndTheStoresReadWriteAndResumeIt` (rows of two sizes), the registration tests |
