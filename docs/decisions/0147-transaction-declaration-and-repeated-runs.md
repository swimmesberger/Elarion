---
type: Architecture Decision Record
title: "ADR-0147: A command declares its transaction, and an aborted one runs again"
description: "[Transaction] replaces [TransactionIsolation] and declares a command's isolation level, lock timeout and repeated runs; every unit of work has a lock timeout of five seconds by default; a transaction the database aborted with a serialization failure or a deadlock runs again, three runs in all, when the scope owns it."
status: stable
---
# ADR-0147: A command declares its transaction, and an aborted one runs again

- Status: Accepted
- Date: 2026-12-07
- Amends: [ADR-0123](0123-after-commit-work.md) (which rejected a retry inside the transaction decorator: reversed
  for a serialization failure and a deadlock only), [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md)
  (`concurrency.contended` is now the answer after the last run, not after the first)
- Related: [ADR-0146](0146-pipeline-stages-and-slots.md) (the transaction stage),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the session and its participants),
  [ADR-0022](0022-inbox-idempotent-event-consumers.md) (the inbox), [Concurrency control](../concurrency.md) (sections 4.2,
  4.3, 4.8 and 7, step 3), [spec 0020](../../specs/0020-transaction-declaration-and-retry.md)

## Context

A serialization failure (SQLSTATE `40001`) and a deadlock (`40P01`) both mean that the database rolled the
transaction back so another could finish, and that nothing of it was committed. PostgreSQL's manual asks an
application that uses `Repeatable Read` or `Serializable` to be ready to run such a transaction again, from its first
read. Since [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) the framework answered both with
`concurrency.contended` at once, so the caller had to send the command again, and a command at `Serializable` failed
for its callers under any contention.

A statement that waits for a lock waited as long as the server let it: on PostgreSQL without limit by default, so a
command blocked behind a long transaction held a pooled connection until the HTTP timeout. The unit of work could set
`lock_timeout`, but only idempotency did.

What a command could say about its transaction was its isolation level, with `[TransactionIsolation]`, read by
reflection when the pipeline was built.

## Decision

**`[Transaction]` declares a command's unit of work** and replaces `[TransactionIsolation]`:
`[Transaction(IsolationLevel.Serializable, LockTimeout = "2s", Retries = 5)]`. Each part is optional; what it does not
name comes from the host. The generator reads it and passes it to the owner of the unit of work as a constant, so
nothing reads attributes at run time. It applies to every owner of a command's unit of work: the transaction stage,
and the idempotency stage of an `[Idempotent]` command or an inboxed consumer, which takes the isolation level and the
runs but not the lock timeout: the claim of the key sets a short one and then returns the transaction to the
database's setting, as before. On a handler without a unit of work of its own (a query, a domain-event consumer, a `[NoTransaction]`
command) it is `ELTX001`; an unreadable `LockTimeout` is `ELTX002`; a `LockTimeout` under idempotency is `ELTX003`.

**Every unit of work has a lock timeout**, five seconds by default, set on the host with
`services.ConfigureElarionTransactions(o => o.LockTimeout = …)`. A statement that waits longer fails, and the command
answers `concurrency.locked`. The SQL session applies it with `SET LOCAL lock_timeout` on PostgreSQL. Five seconds
because it must be longer than any legitimate wait of a command at the target scale (a row held by another command
for the length of its transaction, typically milliseconds; a batch of a few seconds) and shorter than the usual HTTP
and proxy timeouts of 30 to 60 seconds, so the caller gets a code it can act on rather than a gateway timeout.
`TimeSpan.Zero` (`LockTimeout = "0"`) waits without limit; `null` leaves the server's setting.

**A transaction the database aborted runs again.** The owner of a command's unit of work runs the handler and the
commit again when all of these hold:

1. The concurrency classifiers of spec 0011 call the exception a serialization failure or a deadlock. A stale row, an
   unavailable lock, a lost connection and every other exception are never repeated: the first is the caller's to
   resolve, the second already waited its timeout, and the outcome of the third is unknown.
2. The scope owned the transaction (`IUnitOfWorkScope.OwnsTransaction`). A handler that joined an open transaction
   with a savepoint leaves the failure to the owner, which repeats the whole transaction from its first read; a nested
   owner does not answer it either, so the exception reaches the owner.
3. A run is left: three runs in all by default (`TransactionOptions.Retries = 2`), `[Transaction(Retries = n)]` per
   command, `0` for none.
4. The caller has not cancelled.

Before a repeated run, the failed run's after-commit work is discarded, the unit of work is reset
(`IUnitOfWork.ResetAsync`: the SQL session asks its participants, and an EF Core context clears its change tracker),
and a random delay of up to `RetryDelay × 2^(n-1)` (20 ms by default) passes. The audit scope already starts each run
afresh. An application's `IUnitOfWorkFailureTranslator` is asked only after the last run.

**Idempotency and the outbox.** Both are writes in the same transaction, so both roll back with it: an outbox
message of the failed run was never committed and is written again by the run that commits, so an event is published
once; an idempotency key claimed by the failed run is gone with the rollback (and given up explicitly on a store that
is not transactional), so the repeated run claims it again and stores the outcome of the run that committed. A
duplicate that arrives meanwhile waits on the claim or answers `idempotency.in_progress` as before. The idempotency
stage repeats its whole run, claim included, under the same conditions. An integration-event consumer is repeated in
place before its message would be delivered again.

**What a repeated run repeats is everything the handler did.** A handler that calls another system inside its
transaction calls it again; it declares `Retries = 0`, and should not make the call there at all.

The following details are decided here as revisable:

- **The preview decorator does not run a preview or a checked commit again**; it answers `concurrency.contended`,
  and the caller previews again. A preview is interactive and cheap to send again.
- **SQLite's wait for a busy database is not bounded by the lock timeout.** Microsoft.Data.Sqlite waits up to the
  command timeout, which the session does not own; and a command's unit of work on SQLite is a write transaction from
  its begin, so the wait happens at the begin, once.
- **The counters**: each aborted run counts on `elarion.handler.concurrency_failures`, and each repetition on the new
  `elarion.handler.transaction_retries`, tagged with the handler and the kind.
- **Defaults on the host only.** Options are registered by `ConfigureElarionTransactions`, not bound from
  configuration.

## Consequences

- A command at `Serializable` works under contention without its callers sending it again, up to three runs.
- A command blocked behind a lock answers `concurrency.locked` after five seconds instead of holding a connection.
- A handler that is not safe to repeat (a call to another system in its transaction) must say so with
  `[Transaction(Retries = 0)]`; one that does not repeats the call.
- The unit-of-work seam grows two members with defaults: `IUnitOfWorkScope.OwnsTransaction` (false, so an
  implementation that does not say so is never repeated) and `IUnitOfWork.ResetAsync` (nothing to discard);
  `ISqlSessionParticipant` grows `ResetAsync`.
- A nested handler's aborted transaction is no longer answered by the nested owner as a result; the exception
  reaches the outer handler. Code that opened `IUnitOfWork` by hand and dispatches a command in it sees the exception
  and answers it itself.

## Rejected alternatives

- **Running again only when declared**, as Laravel's `DB::transaction($callback, attempts)` does. A command at
  `Serializable` would have to remember to ask, and PostgreSQL's manual asks every such application to be ready.
- **`[Resilient]` for the repetition.** It runs outside the transaction and repeats on any exception, a timeout
  included, where the first attempt may still commit; here the database has said that nothing committed.
- **Repeating a nested handler on its savepoint.** The outer transaction's reads are part of the aborted snapshot; only
  a run from the first read is safe.
- **No default lock timeout.** A command blocked behind another holds a connection until the HTTP timeout, which at
  ten nodes on one PostgreSQL exhausts the pool first.
