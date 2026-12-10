---
type: Specification
title: "Spec 0020: transaction declaration and repeated runs"
description: "A command declares its transaction with [Transaction] (isolation level, lock timeout, repeated runs); every unit of work has a lock timeout of five seconds by default; a transaction the database aborted with a serialization failure or a deadlock runs again, three runs in all, when it is safe to."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T09:00:00Z }
status: stable
---
# Spec 0020: transaction declaration and repeated runs

This spec changes what the published page [Persistence and transactions](../docs/concepts/persistence-and-transactions.mdx)
described before it, which is the baseline: a command's transaction at the provider's isolation level unless it
declares `[TransactionIsolation]`, no lock timeout unless idempotency sets one, and a serialization failure or a
deadlock answered with `concurrency.contended` at once ([spec 0011](0011-concurrency-failure-answers.md)). It builds
step 3 of [Concurrency control](../docs/concurrency.md) (sections 4.2, 4.3 and 4.8). Why it is shaped this way, and
what was rejected, is in [ADR-0147](../docs/decisions/0147-transaction-declaration-and-repeated-runs.md).

## Intent

A command that loses a race the database decided for it, a serialization failure or a deadlock, runs again by itself,
because the database has said that nothing of it was committed; its caller sees the outcome of the run that commits,
or `concurrency.contended` when three runs all lost. A command that waits for a lock waits five seconds at most, then
answers `concurrency.locked`. A command says what is different about its transaction in one attribute,
`[Transaction]`, and the host sets the defaults once.

## User scenarios

### An aborted transaction runs again (P1)

A command on PostgreSQL loses to a concurrent one: a deadlock makes it the victim, or at `Serializable` its commit is
refused.

- Given a command whose first run is the victim of a deadlock and whose second run meets no contention, when it is
  sent, then it succeeds, its writes are stored once and the handler ran twice.
- Given a command whose every run ends in a serialization failure, when it is sent, then the handler runs three times
  and the caller gets `Conflict` with the code `concurrency.contended`.
- Given a command declared `[Transaction(Retries = 0)]` whose run ends in a serialization failure, when it is sent,
  then the handler runs once and the caller gets `concurrency.contended`.
- Given a host that set `Retries = 4` with `ConfigureElarionTransactions`, when a command's runs all end in a
  serialization failure, then the handler runs five times.
- Given a command whose run ends in a stale row, an unavailable lock or any other exception, when it is sent, then the
  handler runs once.
- Given a command that enqueued after-commit work and wrote through an EF Core context in its failed run, when it runs
  again and commits, then the work of the failed run does not run and the context saves only what the committed run
  wrote.
- Given a command dispatched by another command on the same scope, whose transaction it joins, when its statement is
  the victim of a deadlock, then the outer command runs again from its first read, and the inner command is not run
  again on its own.
- Given the caller cancelled the request, when a run ends in a serialization failure, then it does not run again.

### Idempotency and the outbox stay exactly-once (P1)

- Given an `[Idempotent]` command whose first run is aborted and whose second commits, when it is sent with a key,
  then the second run claims the key, the outcome of the second run is stored under it, and the same key sent again
  replays that outcome.
- Given a command whose first run is aborted after it published an integration event through the outbox, when the
  second run commits, then the outbox holds one message for it.

### A wait has an end (P1)

- Given a host without configuration, when a command runs on PostgreSQL, then its transaction's `lock_timeout` is
  five seconds, and a statement that waits longer answers `concurrency.locked` ([spec 0011](0011-concurrency-failure-answers.md)).
- Given `[Transaction(LockTimeout = "200ms")]` on the command, when it runs, then its `lock_timeout` is 200 ms,
  whatever the host set.
- Given `[Transaction(LockTimeout = "0")]` on the command, when it runs, then its `lock_timeout` is `0`: it waits
  until the other transaction ends.
- Given a host that set the lock timeout to `null`, when a command runs, then the database's own setting applies.

### One declaration for the unit of work (P1)

- Given `[Transaction(IsolationLevel.Serializable)]` on a command, when it runs, then its transaction is at
  `Serializable`.
- Given `[Transaction(IsolationLevel.Serializable)]` on an `[Idempotent]` command, when it runs, then the
  idempotency stage opens its transaction at `Serializable`.
- Given `[Transaction]` on a query, a domain-event consumer or a `[NoTransaction]` command, when the assembly is
  built, then `ELTX001` is reported.
- Given `[Transaction(LockTimeout = "two seconds")]`, when the assembly is built, then `ELTX002` is reported.
- Given `[Transaction(LockTimeout = "2s")]` on an `[Idempotent]` command, when the assembly is built, then the
  warning `ELTX003` is reported.

## Requirements

- **FR-001**: The owner of a command's unit of work MUST run the handler and the commit again when the concurrency
  classifiers call the exception that ended the transaction a serialization failure or a deadlock, the scope owned the
  transaction, a run is left and the caller has not cancelled.
- **FR-002**: The owner MUST NOT run a command again for any other exception.
- **FR-003**: A command MUST run at most three times by default; `[Transaction(Retries = n)]` MUST allow `n + 1` runs
  and the host's `TransactionOptions.Retries` MUST set the default.
- **FR-004**: A scope that joined an open transaction MUST NOT run its handler again, and MUST NOT answer a
  serialization failure or a deadlock; the exception MUST reach the owner of the transaction.
- **FR-005**: Before a repeated run, the after-commit work of the failed run MUST be discarded and the enlisted EF Core
  contexts MUST forget what they tracked.
- **FR-006**: A repeated run SHOULD wait a short random delay first.
- **FR-007**: After the last run, the answer MUST be the one of spec 0011: the application's translators first, then
  `concurrency.contended`.
- **FR-008**: The idempotency stage of an `[Idempotent]` command and of an inboxed consumer MUST run again under the
  same conditions, claiming the key again; the outcome stored under the key MUST be the committed run's.
- **FR-009**: Every unit of work the transaction stage opens MUST carry a lock timeout of five seconds unless the host
  or the command declares another; `"0"` MUST wait without limit and a host value of `null` MUST leave the database's
  setting. Under idempotency the claim of the key sets its own lock timeout and then returns to the database's
  setting, as before.
- **FR-010**: `[Transaction]` MUST set the isolation level, the lock timeout and the repeated runs of the transaction
  stage, and the isolation level and the repeated runs of the idempotency stage.
- **FR-011**: The generator MUST report `ELTX001` for `[Transaction]` on a handler without a unit of work of its own,
  `ELTX002` for an unreadable `LockTimeout`, and the warning `ELTX003` for a `LockTimeout` under idempotency.
- **FR-012**: `[TransactionIsolation]` MUST be removed, with no obsolete alias.
- **FR-013**: Each repeated run MUST be counted per handler and kind.

## Success criteria

- **SC-001**: Two commands that deadlock each other both succeed, without either caller sending its command again.
- **SC-002**: A command blocked behind a held row answers within six seconds on a host without configuration.
- **SC-003**: A command whose failed run wrote an outbox message publishes one event for its committed run.

## Out of scope

- Bounding SQLite's wait for a busy database with the lock timeout.
- Running a preview or a checked commit of a previewable command again.
- Row locks on the SQL session, `[Exclusive]` and the concurrent test call (steps 4 to 6 of Concurrency control).
- Binding the transaction defaults from configuration.

## Decisions

- [ADR-0147](../docs/decisions/0147-transaction-declaration-and-repeated-runs.md): the declaration, the lock timeout
  and the repeated run.
- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md): the classification and the
  answers.
- [ADR-0146](../docs/decisions/0146-pipeline-stages-and-slots.md): the transaction stage.
