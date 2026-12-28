---
type: Plan
title: "Plan 0015: the SQL session is the unit of work"
description: "How spec 0015 is built: the session absorbs the SQL unit of work and gains an enlistment seam, the EF package registers contexts that join it and replay its transaction, the SQLite EF package goes, the generator emits ConfigureElarion, and the tests that pin it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: draft
---
# Plan 0015: the SQL session is the unit of work

How [spec 0015](0015-sql-session-unit-of-work.md) is built. The decision and its rejected alternatives are in
[ADR-0142](../docs/decisions/0142-the-sql-session-is-the-unit-of-work.md). Built on 2026-12-06 in one change.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlSession` implements `ISqlSession`, `ISqlSessionEnlistment` and `IUnitOfWork`; `SqlUnitOfWork` is merged into it and deleted. New: `ISqlSessionParticipant`, `SqlSavepointAction`, `ISqlSessionEnlistment`. Every `AddElarionSqlDatabase` overload ends in the session registration; `AddElarionSqlSession` and `AddElarionSqlUnitOfWork` are removed |
| `src/Elarion.Sql.Sqlite` | the busy-database classifier moves in from `src/Shared/Sqlite` (namespace `Elarion.Sql.Sqlite`) |
| `src/Elarion.EntityFrameworkCore.UnitOfWork` | references `Elarion.Sql`. `AddElarionDbContext<TContext>`, `DbContextSessionParticipant`, the scoped `SessionTransactionReplay` interceptor and `SqlSessionOptionsExtension`; `EfUnitOfWork<TDbContext>` and `AddElarionUnitOfWork` are deleted; `RunEachInTransactionAsync` begins on the session when the context carries the extension |
| `src/Elarion.EntityFrameworkCore.Sqlite` | deleted, with its entry in `Elarion.slnx`, the test project and `Directory.Packages.props` (`Microsoft.Data.Sqlite.Core`) |
| `src/Elarion.EntityFrameworkCore.Generators` | `DbContextGenerator` emits `ConfigureElarion`; the store generators' seams and the `[GenerateElarion{Feature}]` docs follow the rename |
| `src/Elarion.Idempotency.EntityFrameworkCore` | no longer registers a unit of work; drops the reference to the unit-of-work package |
| `samples/Billing` | `AddElarionPostgreSql` plus `AddElarionDbContext<BillingDbContext>`; the context takes `[GenerateElarionOutbox]`, `[GenerateElarionAuditing]` and `[GenerateElarionActorSnapshots]` and calls `ConfigureElarion` |
| `samples/EdgeTelemetry` | drops `AddElarionSqlUnitOfWork()` |

## The session and its participants

`SqlSession` keeps what `SqlUnitOfWork` did: the root scope begins a transaction on the scope's connection (with
the requested isolation level), a scope begun while one is open is a savepoint `elarion_uow_nested_N`, a requested
lock timeout is `SET LOCAL` on Npgsql and the nested commit restores the ambient value. Around those operations it
calls the participants:

| Session operation | Participant call |
|---|---|
| root begin | `Join(transaction)` on every participant |
| `Enlist` while a transaction is open | `Join(transaction)` on the new participant |
| commit (root or nested) | `FlushAsync` on every participant, before the physical commit or release |
| root commit, rollback, dispose without commit | `LeaveAsync(committed)` on every participant, each even when one fails; the first failure is rethrown |
| savepoint created, rolled back to, released | `SavepointAsync(action, name)` |

The connection is created lazily (`ISqlSessionEnlistment.Connection`), so a context can be configured with it
before anything opened it; EF Core opens and closes it around its own commands outside a transaction, and
`GetConnectionAsync` opens it when it is closed.

## The EF participant

- `AddElarionDbContext` registers the context with a factory that creates it with `ActivatorUtilities` and enlists
  a `DbContextSessionParticipant`, and calls `AddDbContext` for the options (the context registration made first is
  kept, because `AddDbContext` adds its own with `TryAdd`). The options delegate passes the session's connection to
  the caller's provider call, adds the scoped `SessionTransactionReplay` and the `SqlSessionOptionsExtension` with
  the scope's `IUnitOfWork`.
- `Join` is `Database.UseTransaction`. `FlushAsync` is `SaveChangesAsync`. `LeaveAsync` and `SavepointAsync` call
  the same operation on `Database.CurrentTransaction` inside `replay.Suppress()`, and the interceptor answers
  `InterceptionResult.Suppress()` to the `…ing` events while suppressing. EF Core still raises the `…ed` events
  and, on commit and rollback, clears `CurrentTransaction`.
- EF Core's own savepoint around `SaveChanges` in an external transaction is not suppressed: the replay depth is 0
  outside a replay.

## Tests

| Spec | Test |
|---|---|
| Story 1, FR-002 to FR-004 | `SqlSessionUnitOfWorkOracleTests` (abstract), run by `PostgreSqlSessionUnitOfWorkOracleTests` and `SqliteSessionUnitOfWorkOracleTests`: commit together, the outer failure, the nested failure, the exception |
| Story 2, FR-002, FR-006 | the same classes: `TwoContextTypes_ShareTheSessionsTransaction`, `AContextResolvedInsideAnOpenTransaction_JoinsIt` |
| Story 3, FR-005 | `TheContextsTransactionInterceptors_ObserveWhatTheSessionDid`; `EfCoreAuditTrailIntegrationTests` on the session (the commit failure now staged on the unit of work) |
| Story 4, FR-008 | `RunEachInTransaction_OnAnEnlistedContext_CommitsEachItemWithTheSessionsWrites` |
| Story 4, FR-015 | `RunEachInTransaction_AFailedItem_LeavesNothingInAnotherContextForTheNextItemToSave`, `RunEachInTransaction_ARetriedItem_StartsFromWhatIsCommitted`, `RunEachInTransaction_OnTheUnitOfWork_CommitsAContextsWritesWithTheItem` |
| Items on the session, FR-013, FR-014 | `SqlRunEachInTransactionTests` (abstract), run by `PostgreSqlRunEachInTransactionTests` and `SqliteRunEachInTransactionTests`; `RunEachInTransactionIntegrationTests` for the method on a context |
| Story 6, FR-007 | `DbContextSessionRegistrationTests` |
| FR-001 | `SqlPostgreSqlServiceCollectionExtensionsTests`: the session is the unit of work and the enlistment, and replaces the in-memory unit of work in either order |
| FR-009 | `ConcurrencyFailureClassifierTests`: one context, two contexts, EF Core on SQLite |
| FR-010 | the `DbContextGenerator` and store generator snapshot tests, renamed |
| FR-012, SC-002 | the EdgeTelemetry tests |
| SC-004 | `ConcurrencyFailureAcceptanceTests`, `ConcurrencyFailureSqliteAcceptanceTests` on the session |

The EF unit-of-work tests moved to the session host (`SqlSessionTestHost<TContext>` in
`tests/Elarion.Tests/Infrastructure`), which disposes every scope it hands out so a test that keeps a decorator
returns the session's connection to the pool.

## As built

- **The audit trail's commit-failure test** staged the failure with an EF interceptor that threw from
  `TransactionCommitting`. That event now follows the session's physical commit, so the test wraps the unit of work
  instead (ADR-0142, Consequences).
- **Billing's schema-generation run** builds the host without a connection string, and `AddElarionPostgreSql`
  validates its argument. The host passes a placeholder only while `JsonRpcSchemaGeneration.IsRunning`.
- **The slim data source.** `AddElarionPostgreSql` builds an `NpgsqlSlimDataSourceBuilder` source with arrays
  enabled. EF Core's Npgsql provider over a connection from it is covered by the PostgreSQL oracle and the ported
  integration tests. A context that needs a mapping the slim builder leaves out enables it on the source, through
  the `configure` callback of `AddElarionPostgreSql`, because the connection comes from there. Billing's tests do
  not open a database, so its own mappings are not exercised at runtime by this change.
- **No benchmark** covers the unit of work, so none was run.
