---
type: Architecture Decision Record
title: "ADR-0138: A concurrency failure has a default answer"
description: "The framework classifies the four failures a correct command produces under concurrent execution (a stale row, a serialization failure, a deadlock, a lock that was not available) and answers each with a conflict and a code of its own, where today each is an unexpected error unless the application wrote a translator."
status: stable
---
# ADR-0138: A concurrency failure has a default answer

- Status: Accepted
- Date: 2026-12-06
- Related: [Concurrency control](../concurrency.md) (section 4.1, and step 1 of its order),
  [Concurrency control in other frameworks](../research/2026-12-05-concurrency-control-in-other-frameworks.md)
  (sections 6 and 9), [ADR-0123](0123-after-commit-work.md) (the isolation level, and the retry it rejected),
  [ADR-0127](0127-a-failure-translator-sees-the-handler.md) (the translator this builds on),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the stale row as a value on the SQL tier),
  [spec 0011](../../specs/0011-concurrency-failure-answers.md)

## Context

Four failures are outcomes of a correct command when another command runs at the same time:

| Failure | What the database or the provider reports |
|---|---|
| A stale row | EF Core's `DbUpdateConcurrencyException`; on the SQL tier a value (ADR-0137) |
| A serialization failure | SQLSTATE `40001` |
| A deadlock | SQLSTATE `40P01` |
| A lock that was not available in time | SQLSTATE `55P03`; `SQLITE_BUSY` on SQLite |

Today each of them ends the unit of work as an exception. `TransactionDecorator` offers it to the registered
`IUnitOfWorkFailureTranslator`s; when none answers, the caller gets the unexpected-error answer: code `internal`,
an error in the log, a reference to quote. The published page shows how to write the translator. An
`[Idempotent]` command does not get even that: the idempotency decorator owns its unit of work and asks no
translator.

Three observations say that this default is wrong.

- **Nobody writes the translator.** None of the nine surveyed applications registers one. Two catch EF's
  concurrency exception inside handlers, one classifies a deadlock by hand, and the rest answer `internal`
  ([Concurrency control](../concurrency.md), section 1).
- **Every application would write the same one.** The codes are the database's, not the application's. Nothing
  in the mapping depends on a domain.
- **The exception type is no longer enough.** Since version 11.0 the Npgsql provider of EF Core reports a
  serialization failure and a deadlock from `SaveChanges` as `DbUpdateConcurrencyException`, the type of a stale
  row. A translator that reads the type gives a caller who should send the request again the answer "reload and
  decide again".

The frameworks read classify these failures and stop there: Spring maps SQLSTATE class `40` into its own
exception types, Rails has `SerializationFailure`, `Deadlocked`, `LockWaitTimeout` and `StaleObjectError`, Npgsql
marks three of the codes as transient. None answers the caller, because none has a result type that a failure
can become. This framework has one.

## Decision

**A concurrency failure is classified by the framework and answered as a conflict with a code of its own. An
application's translator is asked first and may answer otherwise.**

1. **Four kinds.** `ConcurrencyFailureKind` names them: `StaleRow`, `SerializationFailure`, `Deadlock`,
   `LockNotAvailable`. They are the framework's words for these failures on every provider.
2. **A classifier says what an exception means.** `IConcurrencyFailureClassifier` takes an exception and returns
   a kind or nothing. The framework registers the ones it can know: one that reads the SQLSTATE of any
   `DbException`, one for EF Core's stale row, one for SQLite's busy database. An application on another database
   registers its own.
3. **The database's code is read before the exception's type.** An exception that carries SQLSTATE `40001` or
   `40P01` is that failure, whatever type wraps it.
4. **The owner of a command's unit of work answers.** When no translator answered, a classified failure becomes
   a failed result of kind `Conflict` and the unit of work is rolled back:

   | Kind | Code | What the caller does |
   |---|---|---|
   | `StaleRow` | `concurrency.conflict` | reload and decide again |
   | `SerializationFailure`, `Deadlock` | `concurrency.contended` | send the request again |
   | `LockNotAvailable` | `concurrency.locked` | send the request again, later |

   The message is fixed text. It never contains the exception's, which names tables, columns and values.
5. **Both owners do this.** `TransactionDecorator` and the idempotency decorator. The second gives up its key as
   it does for any exception, and never stores the answer as the key's outcome: the same key sent again runs the
   command again. It also asks the translators from now on, which it did not.
6. **A translator sees the kind.** `UnitOfWorkFailureContext` carries it, so a translator answers a kind and
   does not have to read provider exceptions.
7. **The codes are part of a command's contract.** Every command that runs in a unit of work lists the three
   codes in its declared errors, so the generated client and the OpenAPI document know them.
8. **Each failure is counted and logged as a warning**, by kind and handler. It is not an error in the log and
   has no reference: it is not unexpected.
9. **Nothing is run again by this decision.** Whether a serialization failure or a deadlock is repeated before
   it is answered is its own decision ([Concurrency control](../concurrency.md), section 4.2). When it is made,
   the repeated run sits in front of this answer and uses the same classification.

A handler whose response is not a result keeps its exception, as with a translator today. An integration-event
consumer keeps it too, and with it the redelivery.

## Consequences

- The wire changes for existing applications: what was `internal` with status `500` becomes a `Conflict` with
  status `409` and one of three codes. A client that treats every `409` alike shows a conflict where it showed
  an error.
- A deadlock is often a mistake in the order of locks, and it no longer shows as an error. The counter and the
  warning are what keeps it visible; an application that wants to hear about every one alerts on the counter.
- On the EF tier a stale row cannot be told from a missing one, and `DbUpdateConcurrencyException` is also what
  EF raises for an update of a row that never existed. All three answer `concurrency.conflict`. The SQL tier
  tells a missing row from a changed one (ADR-0137).
- Every command's declared errors grow by three codes, also on a host whose unit of work can never produce them.
- The three codes are constants in `Elarion.Abstractions`, and the SQL tier's key statements use the same
  `concurrency.conflict`. The constant that the plan of spec 0010 kept in `Elarion.Sql` moves there.
- A translator an application already has keeps working and keeps winning, because it is asked first. It is
  now asked for `[Idempotent]` commands too, for every exception and not only these four: a translated unique
  violation answers there as it does elsewhere.
- A classification exists that the later steps of [Concurrency control](../concurrency.md) need: the repeated
  run, the default lock timeout's answer, and the counters.

## Rejected alternatives

- **Leave it to the application's translator.** It is the state today. Rejected for the three observations of
  the context.
- **Ship default translators and no kind.** Each provider package would register an
  `IUnitOfWorkFailureTranslator` that returns the conflict. It needs no new seam. Rejected: the result of a
  translator is an error for the caller, and the counter, an application's own translator and the later repeated
  run would all have to recognise a failure by the code of an error that was already built.
- **A method on `IUnitOfWork` that classifies.** One seam fewer. Rejected: the EF unit of work does not know its
  provider's codes, and one exception may need two classifiers, the provider's for the code and EF's for the
  type.
- **The exception's type first.** Simpler to read. Rejected: it is what the Npgsql provider's change broke.
- **One code for all four.** Rejected: "reload and decide again" and "send it again" are different actions of a
  client, and a person sees a different message.
- **A new error kind for "send it again"**, answered with status `503` and `Retry-After`. It says more exactly
  that nothing is wrong with the request. Rejected for now: a kind is a change on every transport and in every
  client, and a code already tells the two apart. Revisable when a second feature needs the kind.
- **The repeated run in this decision.** Rejected: ADR-0123 rejected a retry inside the transaction decorator,
  the reversal needs a clean start of the repeated run on the EF tier, and whether it is the default is the
  author's open question. The answer is useful without it and is what the caller gets when the runs are used up.
- **A switch that keeps the exceptions.** Rejected: a translator that answers the kind with any error it likes
  is the switch, and it exists.
