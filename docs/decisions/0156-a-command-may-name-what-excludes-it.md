---
type: Architecture Decision Record
title: "ADR-0156: A command may name what excludes it"
description: "[Exclusive(scope, members…)] on a command handler makes commands that name the same scope and key values run one after another: the pipeline's exclusive stage takes the transaction-scoped advisory locks as the first statement of the command's unit of work, from a function over the request the generator writes; the unit of work takes the locks; a lock in a handler without a unit of work of its own is a build warning."
status: stable
---
# ADR-0156: A command may name what excludes it

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amends: [ADR-0146](0146-pipeline-stages-and-slots.md) (a stage between the transaction stage and the `Inner` slot),
  [ADR-0147](0147-transaction-declaration-and-repeated-runs.md) (a declared lock timeout of an `[Idempotent]` command
  bounds its exclusive wait, so `ELTX003` is not reported for one)
- Related: [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md) (the advisory locks and what a lock is on
  SQLite), [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) (`concurrency.locked`),
  [ADR-0087](0087-transaction-scoped-locks-and-one-advisory-key-scheme.md) (the key scheme),
  [Concurrency control](../concurrency.md) (sections 4.7 and 4.9, step 5 of section 6),
  [spec 0029](../../specs/0029-exclusive-commands.md)

## Context

Two mistakes of [Concurrency control](../concurrency.md) need no isolation level to cure: a handler that reads to keep
a rule over several rows (a number from a count, an overlap, a limit) and a check followed by an insert. Commands that
touch the same thing must run one after another. Four of the nine surveyed applications do this by hand, with an
advisory lock as the first statement of the handler. Since [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md)
the lock is one call on the session on both tiers, but the handler still has to remember it, take it first, and take
several keys in one order.

Section 4.7 proposes a declaration on the command, and section 4.9 a build-time check of a lock taken where no
transaction holds it, which ADR-0151 left to this step.

## Decision

**`[Exclusive(scope, keyMembers…)]` on a command handler** names what excludes the command: the scope, and the members
of the request whose values are the keys. `[Exclusive("settlement", nameof(Command.SettlementId))]` excludes every
command of the scope with the same settlement id; `[Exclusive("invoices.numbering")]`, without a member, is one
constant key. Several members are several keys of the scope, each locked (a transfer locks both accounts); several
attributes add their keys. Every key of a command is taken in one order, ordinal by `scope:key`, without duplicates,
so two commands that share keys never wait for each other in a circle.

**The lock is the advisory lock of ADR-0151**, on the one key scheme: `scope:key` hashed with `hashtextextended` on
PostgreSQL, so a handler or a job that takes `sql.AdvisoryLockAsync(scope, key)` excludes the command and the other way
round; a constant scope is the key `""`. On SQLite the command's write transaction already holds the database and
nothing more runs. The in-memory unit of work keeps a lock per key until its outermost scope ends, so a handler test
without a database still excludes, and a wait past the lock timeout fails with PostgreSQL's code for a lock that was
not available.

**The exclusive stage** takes the locks. It sits directly inside the stage that owns the command's unit of work: the
transaction stage, or the idempotency stage of an `[Idempotent]` command, so the lock is the first statement of the
transaction (after the claim of the idempotency key, which does not wait on it), and is taken again when an aborted
transaction runs again. The order of ADR-0146 becomes: … idempotency, preview, transaction, **exclusive**, `Inner`, …
A preview of an exclusive command excludes too.

**The keys come from a function the generator writes** over the request, so nothing reads the attribute or the members
at run time: constant keys are ordered at build time and kept in one array, member keys are formatted (a `Guid` in its
`D` form, an integral or an enum's underlying value in invariant digits, a string as it is) and ordered per call.

**The unit of work takes the locks**: `IUnitOfWork.AdvisoryLockAsync(keys, lockTimeout, ct)`, whose default throws
`NotSupportedException`, so a unit of work that cannot exclude never runs an exclusive command unexcluded. A host
without a unit of work refuses to build the command's pipeline. The SQL session runs `pg_advisory_xact_lock` per key
on PostgreSQL and nothing on SQLite, and refuses outside a transaction, as every lock on it does.

**The wait is bounded by the lock timeout.** Under the transaction stage it is the transaction's own (declared, or the
host's five seconds), which that stage set. The idempotency stage leaves the database's own setting behind its claim,
so there the stage passes the declared lock timeout, or else the host's, which bounds this wait only: the session reads
the transaction's setting, sets the bound, locks and sets the setting back. A wait past it answers `concurrency.locked`
(ADR-0138). A `LockTimeout` declared on an `[Idempotent]` exclusive command therefore has an effect, and `ELTX003` is
not reported for it.

**Diagnostics.** `[Exclusive]` on a handler without a unit of work of its own (a query, a domain-event consumer, a
`[NoTransaction]` command) is `ELTX004`; an empty scope, one with `:` or one starting with `elarion.` is `ELTX005`; a key
member the request does not have as a readable instance property or field is `ELTX006`; one of a type that cannot be a
key (anything but a non-nullable string, `Guid`, integral type or enum) is `ELTX007`. A lone argument that names a
member of the request is a warning, `ELTX008`: it is read as a constant scope, and every command of the handler runs
alone.

**The check of section 4.9** is `ELTX009`, a warning: a call of a lock API (`AdvisoryLockAsync`,
`TryAdvisoryLockAsync`, `AdvisoryLockAllAsync`, `LockRowAsync`, `LockRowsAsync`, or any call with a `RowLockMode`
argument, which is how the find by key with a lock is told apart, since another generator writes it) in the class of a
query handler or a `[NoTransaction]` command handler, unless the class also opens a transaction (`BeginAsync`,
`BeginTransactionAsync`). Detection stops at the handler's own class; a lock in a service it calls is not seen, and the
refusal at run time stays.

The following details are decided here as revisable:

- **The declaration is on the handler class**, beside `[Transaction]`, not on the request: it is a property of how the
  command runs, as the transaction is, and a request type stays a plain contract.
- **The scope comes first, always.** One argument is a constant scope. Rejected: reading a lone argument as a member
  when the request has one, which would make the meaning of `[Exclusive("Region")]` depend on the request type;
  `ELTX008` catches the mix-up instead.
- **Key types are closed.** Rejected: any type through `ToString()`, which for a record or a class gives the type name
  or every member and silently over- or under-excludes. A composite key is a computed property of the request.
- **Collections are not keys.** A batch command that must lock a set of keys takes them in the handler with
  `AdvisoryLockAllAsync`.
- **The key space is shared with hand-written advisory locks.** Rejected: a scope prefix of its own for exclusive
  commands, which would stop a job that locks the same key by hand from excluding the command.
- **`ELTX009` is a warning, not an error**: a query reached in process from a command runs in that command's
  transaction, and a `[NoTransaction]` command may open one in a way the check does not see.

## Consequences

- A command that reads to keep a rule, or checks before it inserts, declares one attribute and is correct under
  concurrency on both databases; the handler holds no lock code.
- Exclusive commands on the same key queue behind each other for at most the lock timeout, and the caller of the last
  one may get `concurrency.locked` under load. On SQLite every command already runs alone; the attribute changes
  nothing there but the meaning on PostgreSQL.
- Breaking for an implementer of `IUnitOfWork` only by its default: a unit of work of its own refuses an exclusive
  command until it implements `AdvisoryLockAsync`.
- An `[Idempotent]` exclusive command whose transaction waits for its key costs three more statements (read, set and
  set back the lock timeout); every other exclusive command costs one statement per key.

## Rejected alternatives

- **Taking the lock in the transaction stage itself**, from a key function passed with the transaction declaration.
  The idempotency stage would need the same code, and the preview stage too; a stage of its own is placed once.
- **A lock service per provider package beside the unit of work.** The lock belongs to the transaction the unit of work
  owns, and the in-memory unit of work must release it when its scope ends; one more seam adds a registration and
  nothing else.
- **Holding the lock in an in-process `SemaphoreSlim` on every database.** It excludes within one process only, and
  the target is ten nodes on one PostgreSQL.
- **`Serializable` for every command that keeps a rule.** It aborts instead of waiting, needs the repeated runs of
  ADR-0147 for every such command, and costs every transaction of the database its predicate locks; the exclusion
  names exactly what conflicts.
