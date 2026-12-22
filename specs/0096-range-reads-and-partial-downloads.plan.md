---
type: Plan
title: "Plan 0096: range reads and partial downloads"
description: "Which types change for range reads of blobs and partial downloads over HTTP, and which test covers each requirement of spec 0096."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-22T09:06:00Z }
status: draft
---
# Plan 0096: range reads and partial downloads

The plan for [spec 0096](0096-range-reads-and-partial-downloads.md). The design, its measurement and the rejected
alternatives are in
[ADR-0257](../docs/decisions/0257-a-blob-is-read-by-range-and-a-streamed-file-opens-the-part-it-answers.md).

## What changes

- `Elarion.Abstractions`: `ByteRange`; `ElarionStreamedFile.FromRanges`, `IsRanged` and `OpenRangeAsync`.
- `Elarion.Blobs`: `BlobReadOptions`; the parameter of `IBlobStore.OpenReadAsync`; `BlobDownload.Range`; the extensions
  `OpenReadAsync(blobRef, ct)`, `ToStreamedFileAsync` and `ToStreamedFile`.
- `Elarion.Blobs.PostgreSql`: the range read it had internally becomes the public one. No statement changes.
- `Elarion.Blobs.Azure`: a ranged download for a part, and a read bound to the version whose metadata was read.
- `Elarion.AspNetCore`: `FileRequestDecision` decides the answer to a request for a file; the streamed file response
  opens what the decision names.
- `Elarion.Blobs.AspNetCore`: the download endpoint answers through the streamed file response and maps `HEAD`.
- `Elarion.Generators`: `GET` and `HEAD` for a `GET` handler that answers with a streamed file.
- `Elarion.AspNetCore.OpenApi`: the `head` operation of such an endpoint is left out.

## Tests

HTTP runs over a real Kestrel host, PostgreSQL and the Azure emulator in containers. `RangedFileEndToEndTests` holds the
HTTP rules on a file of ten bytes that records what it opened; `BlobRangeDownloadIntegrationTests` runs both endpoints on
PostgreSQL.

| Requirement | Tests |
|---|---|
| FR-001 | `OpenReadAsync_ARange_ReadsOnlyThoseBytes_OnBothPaths` (PostgreSQL), `OpenReadAsync_ARange_ReadsThoseBytes` (Azure), `OpenReadAsync_ARangeOfABlobSavedInTheSameUnitOfWork_ReadsItsOwnBytes` |
| FR-002 | `OpenReadAsync_ASmallRange_ReceivesNothingBesideIt`, `OpenReadAsync_ARange_AsksTheServiceForThoseBytesOnly`, `AClientThatLeaves_EndsTheReadOnTheServer` |
| FR-003 | `Within_CutsThePartAtTheEndOfTheBlob`, `OpenReadAsync_AnEmptyBlob_HasEveryRange_AndNoBytes`, `OpenReadAsync_AnEmptyOrMissingBlob_HasNoRangeToFailOn`, the store tests of FR-001 |
| FR-004 | `ANegativeOffsetOrLength_IsRefused` |
| FR-005 | the store tests of FR-001, `Range_IsTheWholeBlob_UnlessAPartIsStated` |
| FR-006 | `OpenReadAsync_BlobChangesBetweenItsMetadataAndItsContent_ReadsBothAgain` and `OpenReadAsync_BlobChangesOnEveryAttempt_FailsAfterThree` (both stores) |
| FR-007 | the existing store tests, whose calls did not change |
| FR-008 | `OneRange_IsAnsweredWith206_AndOnlyThatPartIsOpened`, `ASmallPartOfALargeBlob_ReceivesThatPart_AndTheOtherAnswersNoContentAtAll`, `AnEmptyFile_IsAnsweredWithoutOpeningIt` |
| FR-009 | `ToStreamedFileAsync_StatesWhatTheStoreKnows_AndOpensOnlyWhatIsAskedFor`, `ToStreamedFile_ABlobGoneOrReplacedSinceItsMetadata_IsRefused` |
| FR-010 | `OneRange_IsAnsweredWith206_AndOnlyThatPartIsOpened`, `ADownloadThatBrokeOff_IsResumedToTheExactFile` |
| FR-011 | `ARangeOutsideTheFile_IsAnsweredWith416_AndNothingIsOpened` |
| FR-012 | `ARangeThatIsNotOneByteRange_IsIgnored` |
| FR-013 | `IfRange_AllowsTheRange_OnlyForExactlyThisVersion`, `IfRange_ForAFileThatStatesNoVersion_AnswersTheWholeFile`, `ABlobSavedAgain_IsNotJoinedToAPartOfTheOldOne` |
| FR-014 | `APrecondition_DecidesBeforeTheRange`, `ATagCondition_OutranksTheTimeCondition` |
| FR-015 | `AHead_AnswersTheHeadersOfTheGet_AndOpensNothing`, `Download_AnswersARange_AndAHead`, `Bootstrapper_MapsStreamedFileResponseEndpointThroughStreamedTranslation`, `AStreamedFile_IsDescribedUnderGetAlone_AndAHeadOfItsOwnIsKept` |
| FR-016 | `AGet_AnswersTheWholeFile_AndOffersRanges`, `SeekableFile_AnswersARange`, `SeekableFile_WithoutAVersion_OffersNoRanges` |
| FR-017 | `ARefusedOpen_IsAnOrdinaryFailure_WithoutTheHeadersOfTheFile` |
| FR-018 | `Download_ItsRulesHoldForEveryFormOfTheRequest` |
| FR-019 | the received bytes in the tests of FR-002; the NativeAOT publish of the samples in CI |
| SC-001 | the `blob-store` benchmark (`--part range`), in the ADR |
| SC-002 | `OpenReadAsync_ASmallRange_ReceivesNothingBesideIt` |
| SC-003 | `ADownloadThatBrokeOff_IsResumedToTheExactFile` |
