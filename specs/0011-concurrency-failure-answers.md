---
type: Specification
title: "Spec 0011: default answers to concurrency failures"
description: "What a developer and a caller get when a command loses to a concurrent one: a stale row, a serialization failure, a deadlock and an unavailable lock are answered as a conflict with a code of their own, without a translator the application has to write."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-06T09:00:00Z }
status: stable
---
# Spec 0011: default answers to concurrency failures

This spec changes what the published pages
[Persistence and transactions](../docs/concepts/persistence-and-transactions.mdx) ("Constraint violations as
results", "Isolation level") and [Results and errors](../docs/concepts/results-and-errors.mdx) describe, which is
the baseline: today an exception that ends a command's unit of work is offered to the application's
`IUnitOfWorkFailureTranslator`s, and when none answers the caller gets the unexpected-error answer. Why this
changes, and what was rejected, is in
[ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md). It is step 1 of
[Concurrency control](../docs/concurrency.md).

## Intent

A command that loses to another command running at the same time answers its caller with a conflict the caller
can act on, and the developer writes nothing for it. The framework recognises four concurrency failures of a
unit of work on the databases it supports: a stale row, a serialization failure, a deadlock and a lock that was
not available in time. Each gets a code that tells the caller whether to reload and decide again or to send the
request again. An application's failure translator still answers first when it wants another answer, and it is
told which failure it is looking at.

## User scenarios

### A command that lost is answered as a conflict (P1)

A developer writes a command and no failure translator.

- Given a command on the EF tier that saves an entity with a concurrency token, and a stored row that another
  command changed since it was read, when the command saves, then the caller receives a failed result of kind
  `Conflict` with the code `concurrency.conflict`, and nothing the command wrote is stored.
- Given a command that runs at `Serializable` on PostgreSQL, when the database aborts its transaction with a
  serialization failure, during a statement or during the commit, then the caller receives a failed result of
  kind `Conflict` with the code `concurrency.contended`, and nothing the command wrote is stored.
- Given two commands on PostgreSQL that wait for each other's locks, when the database ends one of them as the
  victim of the deadlock, then that command's caller receives `concurrency.contended` and the other command
  completes.
- Given a command whose unit of work has a lock timeout, when a statement waits for a lock longer than that,
  then the caller receives a failed result of kind `Conflict` with the code `concurrency.locked`.
- Given a command on SQLite, when the database stays busy for longer than the driver waits, then the caller
  receives `concurrency.locked`; on the SQL tier and on EF Core alike.
- Given a command on PostgreSQL and the EF tier, when a serialization failure or a deadlock surfaces from saving
  as EF's concurrency exception, then the caller receives `concurrency.contended` and not
  `concurrency.conflict`.
- Given any of these answers, when the caller reads the error's message, then it contains no text of the
  database's exception.
- Given any of these failures, when the application's log is read, then the failure is a warning that names the
  kind and the handler, and no unexpected error with a reference was logged for it.

### An idempotent command that lost is answered the same way (P1)

- Given a command marked `[Idempotent]`, when one of the four failures ends its unit of work, then the caller
  receives the same answer a command without the attribute gets.
- Given that answer, when the caller sends the request again with the same idempotency key, then the command
  runs again; the conflict was not stored as the key's outcome.
- Given a registered failure translator that answers an exception, when that exception ends the unit of work of
  a command marked `[Idempotent]`, then the caller receives the translator's error, as for any other command.

### A client tells "reload" from "send again" (P2)

- Given a command that runs in a unit of work, when its declared errors are read from the schema, the OpenAPI
  document or the generated TypeScript client, then `concurrency.conflict`, `concurrency.contended` and
  `concurrency.locked` are among them, each of kind `Conflict`.
- Given a query, or a command marked `[NoTransaction]`, when its declared errors are read, then the three codes
  are not among them.

### An application answers a failure its own way (P2)

- Given a registered `IUnitOfWorkFailureTranslator` that returns an error for a deadlock, when a command is the
  victim of a deadlock, then the caller receives the translator's error and not `concurrency.contended`.
- Given a translator, when it is asked about one of the four failures, then the context it receives names the
  kind, and the translator needs no provider exception type to recognise it.
- Given a translator that returns nothing for a failure, when the failure is one of the four, then the caller
  receives the default answer.
- Given an exception that is none of the four and that no translator answers, when it ends a command's unit of
  work, then the caller receives the unexpected-error answer as today.

### An application on another database is covered by one registration (P2)

- Given a registered `IConcurrencyFailureClassifier` that recognises a database's deadlock exception, when a
  command meets that exception, then the caller receives `concurrency.contended`.

### An operator sees how often commands lose (P2)

- Given a running application, when commands meet concurrency failures, then a counter reports them by kind and
  by handler, whether the default or a translator answered.

### What keeps its exception (P3)

- Given a handler whose response is not a result, when one of the four failures ends its unit of work, then the
  exception propagates as today.
- Given an integration-event consumer, when one of the four failures ends its unit of work, then the exception
  propagates and the event is delivered again as today.

## Requirements

- **FR-001**: `Elarion.Abstractions` MUST offer `ConcurrencyFailureKind` with the values `StaleRow`,
  `SerializationFailure`, `Deadlock` and `LockNotAvailable`.
- **FR-002**: `Elarion.Abstractions` MUST offer `IConcurrencyFailureClassifier`, which takes an exception and
  returns a `ConcurrencyFailureKind` or nothing, and an application MUST be able to register one or several.
- **FR-003**: Without any registration by the application, the framework MUST classify an exception that
  carries SQLSTATE `40001` as `SerializationFailure`, `40P01` as `Deadlock` and `55P03` as `LockNotAvailable`,
  also when another exception wraps it.
- **FR-004**: With the EF Core unit of work registered, the framework MUST classify EF Core's concurrency
  exception as `StaleRow`, unless FR-003 classifies the same exception.
- **FR-005**: With the SQLite provider of the SQL tier registered, or with the package
  `Elarion.EntityFrameworkCore.Sqlite` registered for EF Core on SQLite, the framework MUST classify SQLite's busy
  and locked database as `LockNotAvailable`.
- **FR-006**: When several classifiers recognise one exception, a kind that comes from the database's code MUST
  win over a kind that comes from the exception's type.
- **FR-007**: When an exception ends the unit of work of a command whose response is a result, no failure
  translator answers it and it is classified, the caller MUST receive a failed result of kind `Conflict` whose
  code is `concurrency.conflict` for `StaleRow`, `concurrency.contended` for `SerializationFailure` and
  `Deadlock`, and `concurrency.locked` for `LockNotAvailable`.
- **FR-008**: FR-007 MUST hold for an exception thrown by the handler and for one thrown by the commit.
- **FR-009**: FR-007 MUST hold for a command marked `[Idempotent]`.
- **FR-010**: An answer of FR-007 MUST NOT be stored as the outcome of an idempotency key.
- **FR-011**: Nothing a command wrote MUST remain stored after an answer of FR-007.
- **FR-012**: The message of an answer of FR-007 MUST be fixed text and MUST NOT contain text of the exception.
- **FR-013**: `ErrorCodes` MUST offer the three codes as constants.
- **FR-014**: Registered failure translators MUST be asked before the default answer is given, and the first
  error one returns MUST be the caller's answer; this MUST hold for a command marked `[Idempotent]` as for any
  other.
- **FR-015**: `UnitOfWorkFailureContext` MUST carry the kind of a classified failure, and nothing for an
  exception that is not classified.
- **FR-016**: The declared errors of every command that runs in a framework-owned unit of work MUST include the
  three codes with the kind `Conflict`; the declared errors of a query and of a command marked `[NoTransaction]`
  MUST NOT include them on this ground.
- **FR-017**: The framework MUST count every classified failure that ends a command's unit of work, with the
  kind and the handler as dimensions.
- **FR-018**: A failure answered by FR-007 MUST be logged as a warning with the kind and the handler, and MUST
  NOT be reported as an unexpected error.
- **FR-019**: An exception that is not classified and that no translator answers MUST be handled as today.
- **FR-020**: A handler whose response is not a result, and an integration-event consumer, MUST keep the
  exception as today.
- **FR-021**: The framework MUST NOT run a command again because of a classified failure.
- **FR-022**: Classification and the default answer MUST work in an application published with NativeAOT and
  trimming, without a trim or AOT warning.
- **FR-023**: Classification SHOULD cost nothing on the path of a command that succeeds.

## Success criteria

- **SC-001**: An application that registers nothing for it answers each of the four failures with a conflict
  and never with an unexpected error.
- **SC-002**: A client can tell from the answer alone whether to reload and decide again or to send the same
  request again.
- **SC-003**: No answer to a concurrency failure reveals a name of a table, a column or a stored value.
- **SC-004**: An operator can see, per operation, how often commands lose to concurrent ones, without reading
  logs.
- **SC-005**: An application that already answers these failures itself gets the same answers as before.

## Out of scope

- Running a command again after a serialization failure or a deadlock. It is its own decision
  ([Concurrency control](../docs/concurrency.md), section 4.2) and would sit in front of these answers.
- A default lock timeout, `[Transaction]` and `[Exclusive]` (the same page, sections 4.3, 4.7 and 4.8).
- Row and advisory locks on the SQL tier, and the version of a SQL record. The stale row of a key statement is
  a value with the same code and is specified in [spec 0010](0010-sql-key-statements.md).
- A violated unique or foreign-key constraint. It stays with the application's translator, because its meaning
  depends on the constraint.
- A connection that is lost, a timeout of a command, and a commit whose outcome is unknown. None of them says
  that nothing was committed.
- Queries. They run in no unit of work.
- Telling a missing row from a changed one on the EF tier.
- A new error kind or another HTTP status for "send it again".

## Decisions

- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md): four kinds, a classifier,
  the database's code before the exception's type, a conflict with three codes, translators first.
- [ADR-0127](../docs/decisions/0127-a-failure-translator-sees-the-handler.md): the translator and its context,
  which this spec extends.
