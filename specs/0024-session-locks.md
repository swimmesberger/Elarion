---
type: Specification
title: "Spec 0024: locks on the SQL session, and the concurrent test call"
description: "What a developer gets once the SQL session takes row and advisory locks under the names of the EF Core helpers, on PostgreSQL and SQLite alike, with the mode always written and every misuse refused; and the test call that sends a command many times at once so a test can state what concurrent writers get."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Spec 0024: locks on the SQL session, and the concurrent test call

This spec changes the locks described on the published [Coordination](../docs/capabilities/coordination.mdx#row-and-advisory-locks)
page, which is the baseline: today the row and advisory locks exist on an EF Core context and on PostgreSQL only, and
a handler on the SQL session writes them into its statements. It builds steps 4 and 6 of
[Concurrency control](../docs/concurrency.md) (sections 4.6 and 4.9, and the open question of section 7 on the EF Core
helpers and SQLite). Why, and what was rejected, is in
[ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md).

## Intent

A developer on the SQL session holds one row while changing it by asking the find by key for a row lock, and
serializes commands on a key no row holds with an advisory lock, under the names the EF Core helpers use. The mode of
a row lock is always written. The same handler runs on PostgreSQL and on SQLite, where a lock is the command's write
transaction. A lock never silently protects nothing: outside a transaction, and on a database without locks, it is
refused. A developer tests what concurrent writers get with one call that sends a command many times at once and
returns every result.

## User scenarios

### Hold one row while changing it (P1)

A handler loads an order by its key, decides and writes it back, while other commands do the same.

- Given a stored order and a transaction on the session, when the handler calls
  `FindAsync(Order.ByKey(id), mode)` with any of the four modes, then it receives the order.
- Given no order with that id, when the handler calls the same find, then it receives nothing and no error.
- Given a stored order at version 3, when eight commands at once each find it with `RowLockMode.NoKeyUpdate`, change
  it and update it, then every update succeeds and the stored version is 11: no change was lost.
- Given a stored order at version 3, when a handler calls `FindAsync(Order.ByKey(id), 3, mode)`, then it receives
  the order; with version 2 it receives a conflict error with the code `concurrency.conflict`; for an id no order has
  it receives a not-found error.
- Given an order another transaction holds on PostgreSQL, when a command finds it with a row lock and waits longer
  than its lock timeout, then the command is answered with a conflict error with the code `concurrency.locked`; once
  the other transaction ends, the same command succeeds.
- Given an order another transaction holds with `RowLockMode.Share` on PostgreSQL, when a second transaction finds it
  with `Share`, then it receives the order; when it finds it with `NoKeyUpdate`, then it waits.

### Serialize on a key no row holds (P1)

- Given a counter row and eight commands at once that each take `AdvisoryLockAsync("counter", name)`, read the
  counter and write it back incremented, then the counter is 8.
- Given a transaction on the session, when a handler takes `AdvisoryLockAsync`, `AdvisoryLockAllAsync` with a
  duplicate key and `TryAdvisoryLockAsync`, then each returns, and the try answers `true`.
- Given an advisory lock on `(scope, key)` held by one transaction on PostgreSQL, when another transaction tries it,
  then the try answers `false`, a lock on `hashtextextended('scope:key', 0)` from outside the framework fails, and a
  waiting lock gives up after the lock timeout; once the holder commits, the try answers `true`.
- Given `AdvisoryLockAllAsync` over a set of keys on PostgreSQL, then every key of the set is held.
- Given a scope that starts with `elarion.` or contains `:`, when a handler locks it, then the call throws
  `ArgumentException`, also for an empty set of keys.

### Refuse a lock that would protect nothing (P1)

- Given a session without a transaction, when a handler calls the find with a row lock, with or without a version,
  or any advisory lock, then the call throws `InvalidOperationException`.
- Given a session whose database is neither PostgreSQL nor SQLite, when a handler locks, then the call throws
  `NotSupportedException` and no statement is sent.
- Given a mode that is not one of the four, when a handler finds with it, then the call throws
  `ArgumentOutOfRangeException`.
- Given a SQLite transaction the session began at `ReadUncommitted`, which holds no write lock, when a handler locks,
  then the call throws `InvalidOperationException`.

### Run the same handler on SQLite (P1)

- Given a transaction on the session on SQLite that found an order with a row lock, when another command writes to
  the database and waits longer than the driver's busy timeout, then that command is answered `concurrency.locked`;
  once the first transaction ends, the other command succeeds.
- Given an EF Core context on SQLite, when a handler locks outside a transaction, then every lock helper throws
  `InvalidOperationException`.
- Given an EF Core context on SQLite in a transaction, when a handler locks a row in any mode, then a stored row
  answers `true`, a missing one `false`, and `LockRowsAsync` answers the keys found.
- Given an EF Core context on SQLite in a transaction, when a handler takes the advisory locks, then each returns and
  the try answers `true`.
- Given an EF Core context on SQLite that locked a row in a transaction, when another context begins a transaction,
  then it finds the database busy until the first one commits.

### Write the mode (P2)

- Given the EF Core helpers, when a call names no mode, then it does not build: no parameter of type `RowLockMode`
  has a default, and `RowLockOptions.Mode` is required.
- Given the find by key of a record with or without a version, a struct record included, when code calls it with a
  mode, then it builds; a call with a version and a mode for a record without a version does not.

### Test what concurrent writers get (P1)

- Given a host on a database, an order at version 3 and a command that edits it from the version it carries, when a
  test sends the command eight times at once with `ConcurrentCalls.SendAsync`, then exactly one result succeeds, every
  other one is a conflict with the code `concurrency.conflict`, and the stored order is the one that succeeded.
- Given eight copies of a call, when a test runs them with `ConcurrentCalls.RunAsync`, then every copy is running
  before any ends, and the results come back in the order of the copies.
- Given a provider, when a test runs copies with it, then every copy gets its own scope.
- Given a host, when a test sends a command with `SendAsync`, then every copy goes through the handler in its own
  scope.
- Given a copy that throws, when the call returns, then it fails with that exception, and every other copy has ended.
- Given a copy whose request cannot be made, when a test sends, then the other copies are not kept waiting and the
  call fails with that exception.
- Given a host whose unit of work does not roll back, when a test sends with `SendAsync`, then the call throws
  `InvalidOperationException`.
- Given a count below one, when a test runs or sends, then the call throws `ArgumentOutOfRangeException`.

## Requirements

- **FR-001**: A record with a key MUST offer a find by key that takes a `RowLockMode` and holds the found row with
  that mode until the session's transaction ends; it MUST answer the row, or nothing when no row has the key.
- **FR-002**: A record with a version MUST also offer that find with an expected version, answering the row, a
  conflict error with the code `concurrency.conflict`, or a not-found error, as the find with a version does.
- **FR-003**: `RowLockMode` MUST be in `Elarion.Abstractions` with the four modes `Update`, `NoKeyUpdate`, `Share`
  and `KeyShare`, and MUST be the one enum of both tiers.
- **FR-004**: No lock call of either tier MUST default the mode; `RowLockOptions.Mode` MUST be required.
- **FR-005**: The session MUST offer `AdvisoryLockAsync`, `TryAdvisoryLockAsync` and `AdvisoryLockAllAsync` with the
  key scheme, the reserved scopes, the ordering and the answers of the EF Core helpers.
- **FR-006**: On PostgreSQL the row lock MUST be the mode's row-lock clause, and the advisory lock MUST be the
  transaction-scoped advisory lock on `hashtextextended('scope:key', 0)`.
- **FR-007**: A wait for a lock past the lock timeout MUST be answered with the code `concurrency.locked`.
- **FR-008**: Every lock on the session MUST throw `InvalidOperationException` when the session has no transaction.
- **FR-009**: Every lock on the session MUST throw `NotSupportedException` on a database other than PostgreSQL and
  SQLite, before any statement is sent.
- **FR-010**: On SQLite a lock MUST hold through the session's write transaction: the call MUST check for the
  transaction and MUST NOT send a statement of its own; the try-form MUST answer `true`.
- **FR-011**: On SQLite a lock MUST be refused in a transaction the session began deferred.
- **FR-012**: The EF Core lock helpers MUST accept SQLite inside an EF Core transaction under FR-010, and MUST keep
  refusing every provider other than PostgreSQL and SQLite.
- **FR-013**: `NOWAIT` and `SKIP LOCKED` MUST NOT be offered on the find by key.
- **FR-014**: The package `Elarion.Testing` MUST offer `ConcurrentCalls.SendAsync`, which sends a request a given
  number of times at once, each in its own seeded dispatch scope through the handler's full pipeline, and returns
  every result in the order of the copies.
- **FR-015**: `ConcurrentCalls.RunAsync` MUST run any call a given number of times at once, with or without a scope
  per copy, and return every result in the order of the copies.
- **FR-016**: No copy MUST start its call before every copy has prepared; a copy that fails before that point MUST
  NOT keep the others waiting.
- **FR-017**: A copy that throws MUST fail the call with its exception, after every copy has ended.
- **FR-018**: `SendAsync` MUST throw `InvalidOperationException` for a host whose unit of work does not roll back.
- **FR-019**: The locks and the test call MUST work in an application published with NativeAOT and trimming, without
  a trim or AOT warning.
- **FR-020**: Every scenario of this spec that does not name PostgreSQL MUST hold on PostgreSQL and on SQLite.

## Success criteria

- **SC-001**: A handler that holds a row while changing it, or serializes on a key, contains no statement text and
  runs unchanged on both supported databases.
- **SC-002**: When many callers change one row at once under a row lock, no change is lost.
- **SC-003**: No lock call returns without holding the lock it names, unless it threw.
- **SC-004**: A test that states what eight concurrent senders of one command get takes one call and one assertion.

## Out of scope

- Locking several rows by their keys on the SQL session; it comes with rows by keys (gap 2.5 of the SQL tier page; built by [spec 0030](0030-sql-related-rows.md)).
- `[Exclusive]`, the lock a command declares (step 5 of Concurrency control).
- The default lock timeout, `[Transaction]` and the repeated run of an aborted transaction (step 3).
- The build-time check that a lock is not taken in a handler without a transaction (section 4.9); at run time the
  refusal of FR-008 holds.
- A lock that spans databases, processes or nodes beyond what the database's locks do; roles and leases exist.

## Decisions

- [ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md): the shape of the locks on the
  session, the mode always written, what a lock is on SQLite, and the test package.
- [ADR-0087](../docs/decisions/0087-transaction-scoped-locks-and-one-advisory-key-scheme.md): the EF Core helpers and
  the one key scheme this extends.
- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md): the answer `concurrency.locked`.
