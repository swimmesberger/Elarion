---
type: Plan
title: "Plan 0097: checked uploads and copies inside a blob store"
description: "Which types and tables change for expected digests, a place at completion, and copies and moves of blobs, and which test covers each requirement of spec 0097."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T17:00:00Z }
status: draft
---
# Plan 0097: checked uploads and copies inside a blob store

The plan for [spec 0097](0097-checked-uploads-and-blob-copies.md). The design, its measurements and the rejected
alternatives are in
[ADR-0258](../docs/decisions/0258-a-store-checks-an-expected-digest-and-copies-and-moves-blobs-itself.md).

## What changes

- `Elarion.Blobs`: `BlobUploadRequest.ExpectedContentSha256`, `BlobDigestMismatchException`; `IBlobStore.CopyAsync` and
  `MoveAsync` with `BlobTarget`; the optional place of `StagedUploadCreation`; `Container`, `Name`, `BlobState`,
  `ExpectedContentSha256`, `PlaceFor` and `EnsureRepeats` of `StagedUploadCompletion`; the in-memory staging store.
- `Elarion.Blobs.PostgreSql`: the check before a save records its content; completion hashes the staged rows before it
  writes anything; a copy as one statement over the content rows; a move as an update of their owner; version 3 of the
  staged-upload migration stream.
- `Elarion.Blobs.Azure`: the check before the request that makes content visible; copy and move with the service's copy,
  bound to the version of the source; a completion that reads the staged bytes when a digest is expected.
- The tus and direct upload endpoints do not change.

## Tests

PostgreSQL and the Azure emulator run in containers. The PostgreSQL tests run in a host with EF Core and in one without.
A copy is stopped midway by a trigger that waits for a lock the test holds.

| Requirement | Tests |
|---|---|
| FR-001 | `SaveAsync_WithTheExpectedDigest_StoresTheBlob`, `CompleteAsync_IntoAPlaceNamedOnlyThen_ChecksTheDigest_AndWritesNoContentAgain` (PostgreSQL), `CompleteAsync_IntoAPlaceNamedOnlyThen_ChecksAndRecordsTheDigest` (Azure), `CompleteAsync_NamesPlaceStateAndDigest_ThatTheCreationLeftOpen` (in memory) |
| FR-002 | `SaveAsync_WithAnotherDigest_FailsByName_AndLeavesWhatWasThere` (both stores), `CompleteAsync_WithAnotherDigest_KeepsTheUploadAndTheBlobAtThePlace_AndCanBeRepaired` |
| FR-003 | the tests of FR-002, in and outside the caller's unit of work |
| FR-004 | `AValueThatIsNo64HexCharacters_IsRefused`, `UpperAndLowerCase_AreTheSameDigest` |
| FR-005 | `CompleteAsync_WithAnotherDigest_KeepsTheUploadAndTheBlobAtThePlace_AndCanBeRepaired`, `CompleteAsync_WithAnotherDigest_TheUploadCanBeDeletedInstead`, `CompleteAsync_WithAnotherDigest_KeepsTheUpload_WhichCompletesWithTheRightOne`, `CompleteAsync_FailsAfterTheRowsWereHandedOver_KeepsTheUploadAndTheBlobAtThePlace` |
| FR-006 | `CompleteAsync_NamesAnotherPlaceThanTheCreation_TheCompletionCounts_AndNoPlaceIsRefused`, the completion tests of FR-001, `Version3_KeepsUploadsInProgressAndCompletedOnes_AndLetsNewOnesOpenWithoutAPlace` |
| FR-007 | the completion tests of FR-001 (committed), `CompleteAsync_NamesAnotherPlaceThanTheCreation_TheCompletionCounts_AndNoPlaceIsRefused` (pending) |
| FR-008 | `CompleteAsync_PendingOverACommittedBlob_IsRefused_AndKeepsBoth`, `CopyOrMove_OverAnExistingBlob_ReplacesIt_ButNeverACommittedOneWithAPendingOne` (both stores) |
| FR-009 | `CompleteAsync_Repeated_ConfirmsOnlyWhatTheFirstCompletionDid`, `CompleteAsync_IntoAnotherBlobStore_HandsItTheDigestAndThePlace_AndConfirmsNoOther`, `CompleteAsync_RepeatedWithADigestNobodyChecked_IsAConflict` |
| FR-010 | `CompleteAsync_IntoAPlaceNamedOnlyThen_ChecksTheDigest_AndWritesNoContentAgain` |
| FR-011 | `CopyAsync_CarriesTheContentItsTypeSizeAndHash_AndLeavesTheSource`, `CopyAsync_ALargeBlob_SendsNothingOfItToTheApplication`, `CopyOrMove_CarriesTheContentItsTypeAndHash_AndTakesTheRestFromTheTarget` (Azure) |
| FR-012 | the tests of FR-011, `CopyOrMove_TakesStateExpiryAndOwnerFromTheTarget_NotFromTheSource`, `CopyAsync_SourceIsSavedAgainMeanwhile_HoldsOneVersionWhole`, `CopyAsync_ABlobKeptInOneLongRow_WithoutAHash_IsCutIntoRows_AndHasNoHashEither`, `CopyAsync_SourceIsSavedAgainAfterItsMetadataWasRead_CopiesTheNewVersionWithItsHash` (Azure) |
| FR-013 | `CopyOrMove_OfNoBlob_AnswersNone_AndLeavesTheTarget`, `CopyOrMove_OfNoBlob_AnswersNone_AndOntoItself_KeepsTheContent` (Azure) |
| FR-014 | `CopyOrMove_OntoItself_KeepsTheContent_AndTakesTheTargetsLifecycleAndOwner`, the Azure test of FR-013 |
| FR-015 | `CopyAsync_CancelledOrFailingMidway_KeepsTheTargetAsItWas`, `CopyOrMove_InAUnitOfWorkThatRollsBack_LeavesBothPlacesAsTheyWere`, `MoveAsync_FailsAfterItReplacedTheTarget_InTheCallersTransaction_KeepsBoth_WhenTheCallerCommits`, `CopyAsync_TargetIsSavedAndSourceDeletedMeanwhile_BothWait_AndTheLastWriterWins`, `MoveAsync_HandsTheRowsOver_WithoutWritingTheirBytesAgain_AndTheOldReferenceFindsNothing` |
| FR-016 | the memory column of the `blob-store` benchmark (`--part copy`); both packages are `IsAotCompatible`, so their analyzers run in every build |
| FR-017 | the published page Blob storage; `MoveAsync_SourceIsSavedAgainAfterItWasCopied_LeavesTheNewBlobThere` |
| SC-001 | the `blob-store` benchmark (`--part staged`, `--part copy`), in the ADR |
| SC-002 | `CopyAsync_ALargeBlob_SendsNothingOfItToTheApplication` |
| SC-003 | the `blob-store` benchmark (`--part copy`), in the ADR |
