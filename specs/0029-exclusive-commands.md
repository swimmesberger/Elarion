---
type: Specification
title: "Spec 0029: exclusive commands"
description: "What a developer gets once a command can name what excludes it with [Exclusive]: commands with the same scope and key values run one after another inside their transactions, on PostgreSQL, SQLite and the in-memory unit of work, bounded by the lock timeout; misuse is a build error, and a lock taken where no transaction of the handler holds it is a build warning."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T18:00:00Z }
status: stable
---
# Spec 0029: exclusive commands

This spec builds step 5 of [Concurrency control](../docs/concurrency.md) (section 4.7) and the build-time check of its
section 4.9. The baseline is the published [Coordination](../docs/capabilities/coordination.mdx#row-and-advisory-locks)
page and [spec 0024](0024-session-locks.md): today a handler that must not run beside another takes an advisory lock as
its first statement by hand, and nothing at build time notices a lock where no transaction holds it. Why, and what was
rejected, is in [ADR-0156](../docs/decisions/0156-a-command-may-name-what-excludes-it.md).

## Intent

A developer declares on a command handler what excludes the command: a scope, and the members of the request whose
values are the keys. Commands that name the same scope and carry the same key values run one after another, each
inside its own transaction; commands on other keys do not wait. The handler contains no lock code, the exclusion is
taken before the handler reads anything, the same handler runs on PostgreSQL and on SQLite, and a handler test on the
in-memory unit of work still excludes. A wait has the end the transaction's lock timeout gives it. A declaration that
cannot work is a build error, and a lock a handler takes without a transaction of its own is a build warning.

## User scenarios

### Run commands on the same key one after another (P1)

A command reads a counter and writes it back incremented; eight callers send it at once.

- Given a command handler with `[Exclusive("counter", nameof(Command.Name))]` and eight commands at once for the same
  name, when they run, then at most one handler runs at a time, every command succeeds, and the counter is 8.
- Given eight such commands at once for eight different names on PostgreSQL, when they run, then all eight handlers
  run at the same time.
- Given the same eight commands on SQLite, when they run, then they run one after another, as every command there does.
- Given `[Exclusive("invoices.numbering")]` without a member, when two commands run at once, then they run one after
  another whatever their requests carry.
- Given a command with `[Exclusive("account", nameof(Command.From), nameof(Command.To))]`, when it runs, then both
  keys are held, and two commands that share a key run one after another whatever the order of their members.

### Bound the wait (P1)

- Given a key held by another transaction and a command whose lock timeout is 200 ms, when the command is sent, then it
  is answered with a conflict error with the code `concurrency.locked`; once the other transaction ends, the same
  command succeeds.
- Given an `[Idempotent]` exclusive command, when its key is held longer than the declared or the host's lock timeout,
  then it is answered `concurrency.locked`, and the transaction's own lock timeout is unchanged after the lock.
- Given an `[Idempotent]` exclusive command with `[Transaction(LockTimeout = "2s")]`, when it builds, then no
  `ELTX003` warning is reported.

### Share the key with hand-written locks (P2)

- Given a command with `[Exclusive("settlement", nameof(Command.SettlementId))]` holding settlement `s`, when another
  transaction takes `AdvisoryLockAsync("settlement", s)` on PostgreSQL, then it waits; the key is
  `hashtextextended('settlement:s', 0)`.

### Exclude in a handler test without a database (P2)

- Given the in-memory unit of work and a key held by one scope, when another scope takes the same key, then it waits
  until the first scope ends; with a lock timeout it fails with a lock that was not available, which the transaction
  stage answers `concurrency.locked`.
- Given the in-memory unit of work, when a nested command of the same scope takes a key the scope holds, or another
  scope takes another key, then neither waits.

### Refuse what cannot exclude (P1)

- Given `[Exclusive]` on a query handler, a domain-event consumer or a `[NoTransaction]` command handler, when the
  application builds, then the build fails with `ELTX004`.
- Given an empty scope, a scope with `:` or a scope starting with `elarion.`, when the application builds, then the
  build fails with `ELTX005`.
- Given a key member the request does not have, or one that is private, when the application builds, then the build
  fails with `ELTX006`.
- Given a key member of a nullable type, or of a type other than a string, `Guid`, integral type or enum, when the
  application builds, then the build fails with `ELTX007`.
- Given `[Exclusive(nameof(Command.SettlementId))]`, a lone argument that names a member of the request, when the
  application builds, then the build reports the warning `ELTX008`, and the command is excluded on the constant scope.
- Given a host without a unit of work, when an exclusive command's handler is resolved, then it throws
  `InvalidOperationException`.
- Given a unit of work that cannot take advisory locks, when an exclusive command is sent, then it throws
  `NotSupportedException`.
- Given a request whose string key member is null at run time, when the command is sent, then it throws
  `InvalidOperationException`.

### Notice a lock without a transaction (P2)

- Given a query handler or a `[NoTransaction]` command handler whose class calls `AdvisoryLockAsync`,
  `TryAdvisoryLockAsync`, `AdvisoryLockAllAsync`, `LockRowAsync`, `LockRowsAsync` or a find with a `RowLockMode`, when
  the application builds, then the build reports the warning `ELTX009` at the call.
- Given the same call in a command handler with a transaction, an `[Idempotent]` command handler, a domain-event
  consumer, or a `[NoTransaction]` command handler whose class opens a transaction, when the application builds, then
  no warning is reported.

## Requirements

- **FR-001**: `[Exclusive(scope, keyMembers…)]` MUST be declarable on a command handler class, more than once.
- **FR-002**: Commands that name the same scope with the same key values MUST NOT run their handlers at the same time;
  commands on other keys MUST NOT wait for each other on PostgreSQL.
- **FR-003**: The exclusion MUST be taken inside the command's unit of work, before the handler runs, and MUST be held
  until the unit of work's transaction ends; it MUST be taken again when an aborted transaction runs again.
- **FR-004**: Every key of a command MUST be taken in one order that does not depend on the order of the members or
  attributes, and each key once.
- **FR-005**: On PostgreSQL the exclusion MUST be the transaction-scoped advisory lock on
  `hashtextextended('scope:key', 0)`, the key of `AdvisoryLockAsync(scope, key)`; a scope without members MUST be the
  key `""`.
- **FR-006**: On SQLite the exclusion MUST be the command's write transaction, and no statement of its own MUST run.
- **FR-007**: The in-memory unit of work MUST exclude per key between scopes until the outermost scope ends, and MUST
  let the scope that holds a key take it again.
- **FR-008**: A wait past the lock timeout MUST be answered with the code `concurrency.locked`; the lock timeout MUST be
  the transaction's own under the transaction stage, and the declared or the host's under idempotency, without
  changing the transaction's own afterwards.
- **FR-009**: A key MUST be a non-nullable string, `Guid`, integral type or enum member of the request; any other
  declaration MUST be a build error (`ELTX004` to `ELTX007`) and MUST NOT be read at run time.
- **FR-010**: A lone argument that names a member of the request MUST be reported as the warning `ELTX008`.
- **FR-011**: A host or a unit of work that cannot exclude MUST refuse an exclusive command instead of running it
  unexcluded.
- **FR-012**: A call of a lock API in the class of a query handler or of a `[NoTransaction]` command handler that opens
  no transaction MUST be reported as the warning `ELTX009`.
- **FR-013**: An exclusive command MUST work in an application published with NativeAOT and trimming, without a trim
  or AOT warning.

## Success criteria

- **SC-001**: A command that keeps a rule over rows other commands change states it in one attribute and contains no
  lock code.
- **SC-002**: When many callers send exclusive commands on one key at once, no change is lost.
- **SC-003**: No exclusive command runs its handler without holding its keys, unless it was refused.

## Out of scope

- A key taken from something other than the request (the caller's identity, a tenant); a computed property of the
  request is the way.
- A collection member as a set of keys; the handler takes them with `AdvisoryLockAllAsync`.
- `[Exclusive]` on a stream handler or a query.
- Static detection of a lock taken in a service the handler calls.

## Decisions

- [ADR-0156](../docs/decisions/0156-a-command-may-name-what-excludes-it.md): the declaration, the stage, the seam and
  the diagnostics.
- [ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md): the advisory locks and SQLite.
- [ADR-0147](../docs/decisions/0147-transaction-declaration-and-repeated-runs.md): the lock timeout and the repeated
  runs.
