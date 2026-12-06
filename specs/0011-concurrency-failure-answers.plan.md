---
type: Plan
title: "Plan 0011: default answers to concurrency failures"
description: "How spec 0011 is built: the kind and the classifier in Abstractions, the three classifiers the framework registers, the change to the two owners of a command's unit of work, the declared errors, the counter, and the test seams."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-06T09:00:00Z }
status: draft
---
# Plan 0011: default answers to concurrency failures

How [spec 0011](0011-concurrency-failure-answers.md) is built. The decision and its rejected alternatives are in
[ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md). Built on 2026-12-06 (steps 2 to
7, in one change rather than a stack); where the build settles or departs from this plan is in
[As built](#as-built). Step 1, the spike, ran first; what it found is the last section of this plan and has been
worked into the sections above it. [Spec 0015](0015-sql-session-unit-of-work.md) later removed
`Elarion.EntityFrameworkCore.Sqlite` and the EF unit of work this plan names: the SQLite classifier lives in
`Elarion.Sql.Sqlite`, which an EF Core context on SQLite uses through the SQL session, and `AddElarionDbContext`
registers the stale-row classifier.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `ConcurrencyFailureKind` and `IConcurrencyFailureClassifier` in `Pipeline/`, beside `IUnitOfWorkFailureTranslator`; `UnitOfWorkFailureContext.ConcurrencyFailure` (nullable); three constants in `ErrorCodes` |
| `src/Elarion` | the SQLSTATE classifier; the classification and the default answer, shared by `TransactionDecorator` and `IdempotencyDecorator`; the counter in `HandlerTelemetry`; the registration |
| `src/Elarion.EntityFrameworkCore.UnitOfWork` | the classifier for `DbUpdateConcurrencyException`, registered with the EF unit of work |
| `src/Elarion.EntityFrameworkCore.Sqlite` (new) | the classifier for a busy SQLite database under EF Core, and its registration |
| `src/Elarion.Sql.Sqlite` | the classifier for a busy SQLite database, registered with the provider |
| `src/Elarion.Generators` | `ErrorContractDiscovery` yields the three codes where a unit of work is owned |
| `tests/Elarion.Tests` | unit tests of the classifiers and of both decorators; acceptance tests against PostgreSQL and SQLite |

`Elarion.Sql.PostgreSql` needs nothing: its codes arrive as `DbException.SqlState`, which the classifier in core
reads without a reference to Npgsql.

## The classifiers

- **SQLSTATE, in core.** Walks the whole chain of inner exceptions for a `System.Data.Common.DbException` and
  reads `SqlState`: `40001`, `40P01`, `55P03`. `DbException` is in the base library, so core gains no dependency.
  The codes are compared as strings; no provider type is named. The walk has to go three levels deep: EF Core 10
  on Npgsql delivers `InvalidOperationException` → `DbUpdateException` → `PostgresException`.
- **Stale row, in the EF unit of work package.** `DbUpdateConcurrencyException` is `StaleRow`. The package
  references `Microsoft.EntityFrameworkCore.Relational` and no provider.
- **Busy SQLite database.** `SqliteException` with `SqliteErrorCode` 5 (`SQLITE_BUSY`, also when the extended code
  is 517, `SQLITE_BUSY_SNAPSHOT`) or 6 (`SQLITE_LOCKED`). Nothing on `DbException` identifies it: `SqlState` is
  null, `ErrorCode` is the generic `E_FAIL` and `IsTransient` is false. The classifier therefore needs the
  `SqliteException` type, and with it a reference to `Microsoft.Data.Sqlite`.
- **`IsTransient` is used by none of them.** Npgsql reports `true` for a network timeout without a SQLSTATE, which
  is none of the four, and Microsoft.Data.Sqlite reports `false` for a busy database, which is one.

**Where the SQLite classifier lives.** Three of the nine surveyed applications run EF Core on SQLite. All three use
`Elarion.EntityFrameworkCore.UnitOfWork`, and none uses `Elarion.Sql.Sqlite`. A classifier only in the SQL tier's
package leaves them with the unexpected error. By the author's decision of 2026-12-06 a new package,
`Elarion.EntityFrameworkCore.Sqlite`, carries it for EF Core on SQLite, and FR-005 says so. It references
`Elarion.EntityFrameworkCore.UnitOfWork` and `Microsoft.Data.Sqlite.Core`, so an application on EF Core and
PostgreSQL carries no SQLite assembly. It is registered with one call beside the unit of work's, which the
documentation and the templates for SQLite show. The classifier is one source file, compiled into this package and
into `Elarion.Sql.Sqlite`; neither references the other.

The package is EF Core on SQLite and nothing else. The author expects applications to leave EF Core for the SQL
tier over time, so the package is not meant to grow; it is where a later SQLite-specific behaviour of the EF tier
would go, if one is needed before then. Rejected: the reference in the unit of work package (every EF application
carries SQLite), and a classifier each application writes (SQLite is a supported database).

**Order (FR-006).** The decorator asks every classifier and prefers a kind that came from a code. The simplest
form that gives this: the SQLSTATE classifier is asked first and the first answer wins. It is registered by core
before any provider's, and the resolution order of `IEnumerable<T>` is the registration order. A test pins the
case that made the rule: a `DbUpdateConcurrencyException` whose inner exception carries `40001` is a
serialization failure.

The test that pins the order is real, not hypothetical: on EF Core 11 a serialization failure and a deadlock in
`SaveChanges` arrive as `DbUpdateConcurrencyException` with the `PostgresException` inside, also within a
transaction the unit of work opened.

## The two owners

`TransactionDecorator` has the path already: `catch … when TryTranslate`. It changes in three ways.

1. The exception is classified once, before the translators are asked, and the kind goes into the context.
2. When no translator answers and a kind exists, the default error is built and returned through
   `ResultInspection.TryCreateFailure`, exactly as a translator's error is.
3. The filter no longer requires a registered translator: the default applies with none.

The `when` filter keeps the success path free of any of this (FR-023): classification runs only when an
exception is in flight. A cancellation is never classified.

The filter runs before the unit of work is rolled back, while the failed transaction still holds its locks. On
EF Core the transaction is even alive: after a failed `SaveChanges` in a transaction the unit of work opened, EF
rolls back to its own automatic savepoint, and the locks taken before stay held. A deadlock's victim therefore
blocks the other command until its owner rolls back. Classification and translation stay synchronous and free of
I/O, as `Translate` already is, and logging and counting happen after the rollback, in the `catch` body.

`IdempotencyDecorator` catches every exception of the handler, abandons the key, rolls back and rethrows. It
gains the same classification and answer, in place of the rethrow. The spike settled the two questions this plan
had about it:

- **The abandon runs no statement.** `AbandonAsync` is a no-op in the EF store and in-memory in the default store:
  the claim is a row in the same transaction and goes with the rollback. An aborted transaction is no obstacle.
- **The `try` has to grow.** After the handler, the decorator completes the key (`ExecuteUpdate`, a statement)
  and commits (`SaveChanges` and the commit). The spike produced a serialization failure at each of these points:
  at an `ExecuteUpdate`, at `SaveChanges` and at the commit. All three run outside the `try` today and would keep
  the unexpected error. The classification covers the whole block from the claim to the commit.

The claim's own lock timeout is not affected: the store catches `55P03` from `ExecuteSqlRaw`, which arrives
unwrapped on EF Core 10 and 11 alike, and answers `idempotency.in_progress` before any of this runs.

The decorator asks no translator today. No decision says why; it is an omission. With this change it asks them
as `TransactionDecorator` does, so that FR-014 holds for every command. An application that has a translator
for a unique violation then gets its answer for an idempotent command too, where it got the unexpected error.

The shared part (classify, ask the translators, pick the code, build the error, count, log) is one internal
helper in `src/Elarion/Pipeline/`, so the two decorators cannot drift.

## The answer

| Kind | Code | Message |
|---|---|---|
| `StaleRow` | `concurrency.conflict` | "The record was changed by someone else. Reload it and try again." |
| `SerializationFailure`, `Deadlock` | `concurrency.contended` | "The request could not be completed because of concurrent activity. Try again." |
| `LockNotAvailable` | `concurrency.locked` | "The record is in use. Try again in a moment." |

The messages are constants. An application that wants its own wording or a translation answers the kind in a
translator, or maps the code in the client.

## The declared errors

`ErrorContractDiscovery` already yields codes per decorator "exactly where the decorator attaches": the
idempotency codes for `[Idempotent]`, the preview codes for a previewable command. The three codes are yielded
for a handler that is `[Idempotent]`, or whose request is an `ICommand` without `[NoTransaction]` and whose
pipeline holds `TransactionDecorator`. The second condition mirrors `TransactionDecorator.AppliesTo`; the
generator has the mirror for the inbox already (`HandlerRegistrationGenerator.Discovery.cs`, near the comment
that names `AppliesTo`). The generator test asserts the schema of a command, a query and a `[NoTransaction]`
command.

## The counter and the log

`HandlerTelemetry` gains `RecordConcurrencyFailure(handler, kind)` on a counter named
`elarion.handler.concurrency_failures`, with the dimensions the other handler counters use plus
`elarion.concurrency.kind` (`stale_row`, `serialization_failure`, `deadlock`, `lock_not_available`). The current
activity gets the same tag. It is recorded for a classified failure whoever answers it. The warning is one
source-generated log message with kind and handler, and it is written only when the default answers.

## Order of work

1. **Spike** (done, 2026-12-06): the exceptions as they arrive through Npgsql, EF Core 10 and 11 and
   Microsoft.Data.Sqlite, for all four failures and for the commit; the two checks on the idempotency decorator;
   EF Core on SQLite. This plan is revised; FR-005 is amended.
2. **Kind, classifier, context member, codes** (FR-001, FR-002, FR-013, FR-015), with the SQLSTATE classifier
   (FR-003) and its unit tests.
3. **`TransactionDecorator`** (FR-007, FR-008, FR-011, FR-012, FR-014, FR-019, FR-020, FR-021).
4. **The EF and SQLite classifiers**, and the new package `Elarion.EntityFrameworkCore.Sqlite` (FR-004 to
   FR-006).
5. **`IdempotencyDecorator`** (FR-009, FR-010).
6. **Declared errors** (FR-016), **counter and log** (FR-017, FR-018), **AOT** (FR-022).
7. **Documentation.**

Steps 2 and 3 are one pull request, each later step its own, stacked.

## Tests

- **Unit tests** of each classifier with constructed exceptions, including the wrapped one of FR-006, and of
  both decorators with a unit of work that throws a classified exception from the handler and from the commit.
- **Acceptance tests**, one per scenario of the spec and named after it, against PostgreSQL in a container:
  - stale row: two contexts, the second save loses;
  - serialization failure: two transactions at `Serializable` that read and write each other's rows;
  - deadlock: two commands that lock two rows in opposite order, held at a barrier;
  - lock not available: one transaction holds a row, the command runs with a lock timeout of a few milliseconds.
  The busy database of SQLite is produced with a second connection that holds the write transaction.
- **Generator tests** for the declared errors.
- The tests that produce a failure on purpose need two commands in flight at once. They use the concurrent test
  call of [Concurrency control](../docs/concurrency.md), section 4.9, when it exists, and a local barrier until
  then.

## Documentation with the code

- `docs/concepts/persistence-and-transactions.mdx`: a section on concurrency failures before "Constraint
  violations as results"; the translator examples there lose their serialization and deadlock branches and show
  a translator that answers a kind; "Isolation level" no longer tells the reader to write a translator for
  `40001`.
- `docs/concepts/results-and-errors.mdx`: the three codes among the framework's codes; the `LeaveToHost` example
  no longer uses `DbUpdateConcurrencyException`.
- `docs/concepts/idempotency.mdx`: the answer of an idempotent command, and that it is not stored.
- `docs/reference/`: the codes, the counter, `IConcurrencyFailureClassifier`; `docs/reference/packages.mdx`: the
  new package, what it may depend on, and when an application adds it.
- `.github/instructions/framework.instructions.md`: the rule of ADR-0138 among the invariants of persistence: a
  concurrency failure is classified and answered by the framework, by the database's code before the exception's
  type, and a new owner of a unit of work does the same.
- `.agents/skills/elarion/SKILL.md`: a command's caller may receive the three codes; no translator is needed.
- `CHANGELOG.md`: the change of the answer from `internal` to a conflict, as a breaking change for clients.

## As built

Where the implementation settles or departs from the above:

- **The SQLSTATE classifier is not registered.** `SqlStateConcurrencyFailureClassifier` is internal to core and
  asked first by the shared helper, `UnitOfWorkFailureAnswers` in `src/Elarion/Pipeline/`; the registered
  classifiers follow in registration order and the first kind wins. Registering it would have made FR-006 depend
  on which `AddElarion…` call ran first, and core has no registration every application calls. It walks at most 16
  inner exceptions.
- **The EF stale-row classifier also gives way to a database code**: it answers nothing when the exception's chain
  carries a `DbException`. With the SQLSTATE classifier first this is redundant for PostgreSQL; it keeps a
  `DbUpdateConcurrencyException` around a SQLite busy error (or another provider's code) from being called a stale
  row, whatever the order of the registered classifiers.
- **EF Core on SQLite has its own registration**, `AddElarionSqliteUnitOfWork<TDbContext>()`, which calls
  `AddElarionUnitOfWork<TDbContext>()` and adds the classifier, in place of a second call beside it. One call cannot
  be forgotten. The classifier is `src/Shared/Sqlite/SqliteConcurrencyFailureClassifier.cs`, linked into both SQLite
  packages; it reads the primary code of `SqliteErrorCode` and of `SqliteExtendedErrorCode` (5 or 6).
- **The begin is inside the classified block** in every owner. SQLite reports a busy database at `BEGIN
  IMMEDIATE`, which EF Core issues; the spike's table shows it. The `when` filter runs before the `await using`
  disposes the scope (the rollback); the warning is logged in the code after the `catch`, after the rollback.
- **The idempotency decorator** asks translators and classifiers from the begin through the commit, gives the claim
  up (`AbandonAsync`) once, and never stores the answer, whoever gave it. Its new constructor parameters are
  optional, so a hand-built decorator (the tests) does not change.
- **Logging without a required registration.** `TransactionDecorator` takes `HandlerMetadata?` and
  `ILoggerFactory?` as optional parameters. The generator now resolves an optional reference-type parameter of a
  `[DecoratorList]` decorator (a `null` default) with `GetService` instead of `GetRequiredService`, so an
  application without logging still runs. The warning is a `LoggerMessage.Define` (event 1,
  `ConcurrencyFailureAnswered`, category `Elarion.Pipeline.ConcurrencyFailures`), not the logging source generator,
  which core does not reference.
- **The counter counts integration consumers too.** A classified failure of a consumer's unit of work is counted
  and tagged, then rethrown (FR-020); the counter answers "how often does this handler lose", whoever answers.
- **The declared errors** come from `ErrorContractDiscovery` (for `[Idempotent]`) and from `ErrorContractScopes`
  (for a resolved `[DecoratorList]` that holds `Elarion.Pipeline.TransactionDecorator<,>`, an `ICommand` request and
  no `[NoTransaction]` on the handler or a base), which is where the decorator list is resolved. A command whose
  pipeline does not hold the decorator declares nothing on this ground.
- **The TypeScript client** treats `concurrency.contended` and `concurrency.locked` as retryable in `isRetryable`
  and `concurrency.conflict` as final. Before, the three were `internal`, which was retryable, so a stale row now
  stops a query client's retries.
- **`[Resilient]` no longer runs such a command again**: the answer is a result, not an exception. FR-021 asks for
  it; the CHANGELOG names it as part of the breaking change.
- **A third owner: the preview decorator.** A previewable command's preview and checked commit run in the unit of
  work of `PreviewDecorator`, which is outside the `[DecoratorList]` (a `TransactionDecorator` there nests in it with
  a savepoint). Without it, a serialization failure at the real commit of a checked command would have stayed the
  unexpected error (FR-008). It uses the same helper, takes the same optional parameters, and the generator implies
  the three codes for a previewable command as it implies the preview codes. An ordinary call passes through as
  before.
- **Not covered**: EF Core 11's wrapping (`DbUpdateConcurrencyException` around `40001`) is covered by unit
  tests with constructed exceptions only, since the repository is on EF Core 10. FR-022 holds by construction (no
  reflection; core and the providers build `IsAotCompatible` without warnings); no NativeAOT publish was run in
  this change.

## What the spike found

Run on 2026-12-06 against PostgreSQL 17 in a container and SQLite in WAL mode, once with the versions the
repository ships (EF Core 10.0.15, Npgsql and its EF provider 10.0.3, Microsoft.Data.Sqlite 10.0.15) and once
with EF Core 11.0.0, Npgsql 11.0.0 and its EF provider 11.0.0. The probe code is throwaway and stays out of the
repository.

**How each failure arrives.** "Raw" is the exception itself; arrows go from outer to inner.

| Failure, and where | Npgsql (SQL tier) | EF Core 10 | EF Core 11 |
|---|---|---|---|
| Stale row, `SaveChanges` | not applicable | `DbUpdateConcurrencyException` | the same |
| `40001`, a statement (`Repeatable Read` after a concurrent update; `Serializable` after the other committed) | raw | `InvalidOperationException` → `DbUpdateException` → raw | `DbUpdateConcurrencyException` → raw |
| `40001`, the commit (`Serializable`, write skew) | raw | raw | raw |
| `40001`, `ExecuteUpdate` | | `InvalidOperationException` → raw | raw |
| `40P01`, a statement or `SaveChanges` | raw | `InvalidOperationException` → `DbUpdateException` → raw | `DbUpdateConcurrencyException` → raw |
| `55P03`, `lock_timeout` or `NOWAIT` | raw | `SaveChanges`: `InvalidOperationException` → `DbUpdateException` → raw; `ExecuteSqlRaw`: raw; a LINQ query: `InvalidOperationException` → raw | `SaveChanges`: `DbUpdateException` → raw; otherwise raw |
| SQLite busy, `BeginTransaction` | `SqliteException`, code 5 | the same, at `BeginTransaction` | the same |
| SQLite busy, a write | `SqliteException`, code 5 | `DbUpdateException` → `SqliteException` | the same |
| SQLite, a deferred read that turns into a write | `SqliteException`, code 5, extended 517 | | |

The `InvalidOperationException` of EF Core 10 comes from the Npgsql provider's default execution strategy, which
does not retry and wraps what it considers transient with the advice to enable retries. EF Core 11 no longer
wraps. A missing row in `SaveChanges` is the same `DbUpdateConcurrencyException` as a changed one.

**What else it showed.**

- **A serialization failure arrives at a statement or at the commit**, depending on the order of the two
  transactions, so a command meets it in its handler, in `SaveChanges` or in the commit. `TransactionDecorator`
  covers all three; the idempotency decorator covers only the first today.
- **After a failed statement on the SQL tier** the transaction refuses every further statement (`25P02`) until it is
  rolled back. **After a failed `SaveChanges` on EF Core** it does not: EF rolls back to its automatic savepoint, and
  the transaction is usable and keeps its earlier locks. With `AutoSavepointsEnabled = false` it behaves as on the
  SQL tier.
- **A deadlock's victim blocks the other command until its unit of work rolls back.** In the probe that held both
  transactions open, the surviving command waited thirty seconds and failed with a read timeout
  (`NpgsqlException`, no SQLSTATE, `IsTransient = true`), which none of the four kinds may claim. In the probe that
  rolled back at once, it completed after about one second, PostgreSQL's `deadlock_timeout`.
- **SQLite waits before it answers.** Microsoft.Data.Sqlite repeats a busy statement until its command timeout,
  thirty seconds by default, and does so even for a deferred transaction that can never succeed (extended code
  517). EF Core begins its transactions on SQLite as write transactions (`BEGIN IMMEDIATE`), so a busy database
  surfaces at the begin.
- **A statement timeout (`57014`) is none of the four** and is not transient by Npgsql's own account; it stays an
  unexpected error.

**The amendment of FR-005.** FR-005 named the SQL tier's SQLite provider only. It now also names the package
`Elarion.EntityFrameworkCore.Sqlite`, by the author's decision of 2026-12-06.

**Found in passing, for later steps of [Concurrency control](../docs/concurrency.md):**

- `EfCoreIdempotencyStore` resets the lock timeout to the session's default after the claim (`SET LOCAL
  lock_timeout TO DEFAULT`). With a default lock timeout per unit of work (section 4.3) it has to restore the unit
  of work's value instead.
- The repeated run (section 4.2) must start a new unit of work. On EF Core the failed transaction looks usable after
  the savepoint rollback, and continuing it would run on a stale snapshot or towards a second failure.
- On SQLite the lock timeout of section 4.3 is Microsoft.Data.Sqlite's command timeout, which the unit of work
  would have to set.
- `Directory.Packages.props` says the EF provider 11 for Npgsql is a release candidate; 11.0.0 is released. FR-006
  matters from the day the repository moves to it.

## Relies on

- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md), which must be accepted
  before step 2.
- [ADR-0127](../docs/decisions/0127-a-failure-translator-sees-the-handler.md) for the translator and its context.
- [ADR-0123](../docs/decisions/0123-after-commit-work.md) for the isolation level whose failure this answers.
