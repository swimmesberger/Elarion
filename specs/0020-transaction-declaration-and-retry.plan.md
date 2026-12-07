---
type: Plan
title: "Plan 0020: transaction declaration and repeated runs"
description: "How spec 0020 is built: the [Transaction] attribute and its generated declaration, the host's TransactionOptions, the owner and reset members of the unit-of-work seam, the repeated run in the transaction and idempotency stages, the nested owner that lets the failure through, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T09:00:00Z }
status: draft
---
# Plan 0020: transaction declaration and repeated runs

How [spec 0020](0020-transaction-declaration-and-retry.md) is built. The decision and its rejected alternatives are
in [ADR-0147](../docs/decisions/0147-transaction-declaration-and-repeated-runs.md). Built on 2026-12-07.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `TransactionAttribute`; `IUnitOfWorkScope.OwnsTransaction` (default `false`); `IUnitOfWork.ResetAsync` (default no-op); `TransactionIsolationAttribute` removed |
| `src/Elarion` | `TransactionOptions`, `TransactionDeclaration`, `ConfigureElarionTransactions`; `UnitOfWorkRuns` (internal: when to run again, the reset and the delay); the run loop in `TransactionDecorator` and `IdempotencyDecorator`; `UnitOfWorkFailureAnswers.TryAnswer` lets an aborted transaction through a scope that does not own it; `PreviewDecorator` passes its scope's ownership; `HandlerTelemetry.TransactionRetryCount`; `TransactionOptionsCache` removed |
| `src/Elarion.Sql` | `ISqlSessionParticipant.ResetAsync` (default no-op); the session's root scope owns its transaction, and `ResetAsync` asks the participants |
| `src/Elarion.EntityFrameworkCore.UnitOfWork` | the context participant clears its change tracker on reset |
| `src/Elarion.Generators` | `[Transaction]` parsed into the handler model; the declaration emitted as a constant into the transaction and idempotency stages, with `TransactionOptions` resolved softly; `ELTX001`–`ELTX003` |
| `tests/Elarion.Tests` | the tests below |

## The run loop

Each owner runs a loop: mark the after-commit queue, begin the scope, note `scope.OwnsTransaction`, run the handler,
commit or roll back. Two exception filters follow, both synchronous: `UnitOfWorkRuns.RunAgain` (classified as a
serialization failure or a deadlock, the scope owns the transaction, a run is left, not cancelled), then the answer of
spec 0011. When the first filter matches, the scope is disposed (rolled back) and `UnitOfWorkRuns.PrepareAsync`
counts the run, discards the after-commit work since the mark, calls `IUnitOfWork.ResetAsync` and waits a random
delay up to `RetryDelay × 2^(run-1)`; then the loop begins again.

`TryAnswer` takes the scope's ownership: a scope that does not own the transaction returns `false` for an aborted
transaction, so the exception travels through the outer handler to the owner, which counts and answers it once.

The idempotency stage repeats its whole run, claim included. When the commit failed after the claim (the claim was
not given up on the handler path), it gives the claim up before the next run, which is a no-op on a transactional
store and frees the key on the in-memory one.

## The declaration

The generator reads `[Transaction]` from the handler class: the isolation level from the constructor argument, emitted
as a cast of its numeric value; `LockTimeout` parsed at build time (`^\d+(ms|s|min)$` or `0`, at most
`int.MaxValue` ms) into milliseconds; `Retries` when not negative. It emits
`new global::Elarion.Pipeline.TransactionDeclaration(level, TimeSpan.FromMilliseconds(n), retries)` and
`sp.GetService<global::Elarion.Pipeline.TransactionOptions>()` into the constructor of the transaction or idempotency
stage. `ELTX001` when the handler has neither stage; `ELTX003` when it has the idempotency stage and a lock timeout.

## Tests

| Scenario | Test |
|---|---|
| Deadlock victim runs again and succeeds | `ConcurrencyFailureAcceptanceTests.TwoCommandsThatDeadlock_BothSucceed_TheVictimRunningAgain`, `TransactionRunTests.AnAbortedRun_RunsAgain_AndTheCallerGetsTheOutcomeOfTheRunThatCommits` |
| Every run aborted | `ConcurrencyFailureAcceptanceTests.ASerializationFailureInEveryRun_RunsThreeTimes_ThenIsContended_AndNotAStaleRow`, `TransactionRunTests.EveryRunAborted_RunsThreeTimes_ThenAnswersContended_AskingTheTranslatorOnce` |
| `Retries = 0`, host `Retries` | `TransactionRunTests.ADeclarationWithoutRetries_RunsOnce`, `TheHostsRetries_SetTheNumberOfRuns_AndADeclarationWins`, `ConcurrencyFailureAcceptanceTests.TheVictimOfADeadlock_WithoutRetries_IsContended_AndTheOtherCommandCompletes` |
| Other exceptions | `TransactionRunTests.ALockOrAnotherException_RunsOnce`, `AStaleRow_RunsOnce` |
| Reset and after-commit | `TransactionRunTests.ARepeatedRun_DiscardsTheAfterCommitWorkOfTheFailedRun`, `ConcurrencyFailureAcceptanceTests.ASerializationFailure_RunsAgain_AndStoresOnlyWhatTheCommittedRunWrote` (a row the failed run's context tracked is not stored) |
| Nested scope | `TransactionRunTests.AJoinedScope_LetsTheAbortedTransactionThrough_AndTheOwnerRunsTheWholeOfItAgain`, `AScopeThatDoesNotSayItOwnsTheTransaction_IsNeverRunAgain_AndLetsTheFailureThrough` |
| Cancelled | `TransactionRunTests.ACancelledCaller_IsNotRunAgain` |
| Idempotency | `IdempotencyConcurrencyFailureTests.AnAbortedRun_RunsAgain_ClaimsTheKeyAgain_AndStoresTheCommittedOutcome`, `AnAbortedCommit_GivesTheClaimUp_SoTheRepeatedRunClaimsTheKeyAgain` |
| Outbox | `OutboxRepeatedRunTests.AnAbortedRun_WritesNoOutboxMessage_SoTheEventIsPublishedOnce` (with and without EF Core). The outbox inserts its message on the session, in the transaction, so the rollback removes it; the in-memory tier's buffer is discarded by the rollback an enlisted context replays. |
| Lock timeout | `AfterCommitIntegrationTests.WithoutADeclaration_TheProviderLevelAndTheDefaultLockTimeoutApply`, `ADeclaredLockTimeout_WinsOverTheHosts`, `AHostWithoutALockTimeout_LeavesTheDatabasesSetting`; the answer: `ConcurrencyFailureAcceptanceTests.ALockThatIsNotAvailableInTime_IsLocked` |
| Isolation level | `AfterCommitIntegrationTests.ADeclaredIsolationLevel_OpensTheUnitOfWorkAtThatLevel`; on an idempotent command `TransactionDeclarationGeneratorTests.OnAnIdempotentCommand_TheIdempotencyStageTakesTheLevelAndTheRuns_ButNotTheLockTimeout` |
| Counters | `TransactionRunTests.EveryRepeatedRun_IsCountedByHandlerAndKind` |
| Host options | `TransactionRunTests.ConfigureElarionTransactions_RefusesANegativeNumberOfRetries` |
| Diagnostics | `TransactionDeclarationGeneratorTests` |
