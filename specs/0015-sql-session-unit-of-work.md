---
type: Specification
title: "Spec 0015: the SQL session is the unit of work"
description: "What a developer gets when one scoped SQL session is the unit of work of a request scope on both host tiers: a handler on an EF Core context, a handler on the session and the framework stores commit and roll back together, several contexts share one database, and the generated context method applies the framework's tables."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: stable
---
# Spec 0015: the SQL session is the unit of work

This spec changes what the published pages
[Persistence and transactions](../docs/concepts/persistence-and-transactions.mdx),
[EF Core](../docs/capabilities/entity-framework.mdx) and [SQL mapping](../docs/capabilities/sql-mapping.mdx)
describe, which is the baseline: an EF host registers a unit of work on one context
(`AddElarionUnitOfWork<TDbContext>()`), an EF-free host registers one on the SQL session
(`AddElarionSqlUnitOfWork()`), and the last registration wins. It is slice E of
[Next generation](../docs/next-gen.md) (decision 12). Why, and what was rejected, is in
[ADR-0142](../docs/decisions/0142-the-sql-session-is-the-unit-of-work.md).

## Intent

A request scope has one unit of work, and it is the scoped SQL session. A developer registers the database once,
and an EF Core context on it, and from then on a handler that writes through the context, a handler that writes
through the session and the framework's stores commit together and roll back together, whichever of them runs
first. Several context types share one database and one transaction. The EF host and the EF-free host have the
same unit of work, so code and stores move between the tiers without a change to the transaction they ride.

## User scenarios

### A handler on a context and a handler on the session commit together (P1)

A developer registers `AddElarionPostgreSql` or `AddElarionSqlite`, and a context with `AddElarionDbContext`.

- Given a transactional command whose handler adds a row through the context and sends a transactional command
  whose handler inserts a row through the session, when both succeed, then both rows are stored, also when the
  first handler never saved its context.
- Given the same commands, when the outer handler fails after the inner one succeeded, then neither row is stored.
- Given a command whose handler writes through the session and sends a command whose handler saves a row through
  the context and then fails, when the outer handler succeeds, then the session's row is stored and the context's
  row is not.
- Given a command whose handler saves through the context, writes through the session and then throws, then
  neither row is stored.
- Each of these holds on PostgreSQL and on SQLite.

### Several contexts share one transaction (P1)

- Given two context types registered on the session, when a unit of work commits, then the writes of both are
  stored; when it rolls back, then neither is, and neither context keeps the ended transaction.
- Given a unit of work opened before a context is first resolved, when the context is resolved inside it, then the
  context reads the session's uncommitted writes and its own writes commit with the unit of work.

### The framework's EF features keep observing the transaction (P1)

- Given an interceptor on a context that listens to transaction events, when the session commits, rolls back,
  creates a savepoint, rolls back to one or releases one, then the interceptor observes each, in order.
- Given the EF audit trail, when the command's commit fails, then the business write and the success record roll
  back and the failure record is written.

### Running work item by item on an enlisted context (P2)

- Given a context on the session and `RunEachInTransactionAsync` whose work writes through the context and the
  session, when one item fails, then that item's writes on both roll back and every other item's commit.
- Given two contexts on the session, when an item leaves an unsaved change in the second one and fails, then no later
  item's commit saves it.

### Running work item by item on the session (P2)

A job marked `[NoTransaction]` calls `RunEachInTransactionAsync` on the injected `IUnitOfWork` and needs no context.

- Given work that writes through the session, when one item throws and one answers `false`, then the writes of those two
  roll back, every other item's are stored, the result counts committed, skipped and failed items, and the failure is
  logged with its item.
- Given a run, when its token is cancelled inside an item, then that item rolls back, the items before it stay stored,
  no later item runs, and the cancellation reaches the caller without a logged error.
- Given a unit of work that is open already, when the method is called, then it fails before any item runs and leaves
  the open transaction as it was.
- Given PostgreSQL, when the connection is lost inside an item, then only that item fails.

### A wrong registration says what to do (P2)

- Given a context registered with `AddElarionDbContext` and no database registered, when the context is resolved,
  then the error names the registrations that provide a session.
- Given a context type already registered, when `AddElarionDbContext` registers it again, then the registration
  fails.

### The generated context method applies the framework's tables (P2)

- Given a context with `[GenerateDbSets]` and `[GenerateElarion{Feature}]` attributes, when `OnModelCreating` calls
  `ConfigureElarion(modelBuilder)`, then the model holds the application's entities and the feature's tables, and
  nothing else needs calling.

## Requirements

- **FR-001**: Registering a database for the SQL tier (`AddElarionSqlDatabase`, `AddElarionPostgreSql`,
  `AddElarionSqlite`) MUST register one scoped SQL session that is resolved as `ISqlSession`,
  `ISqlSessionEnlistment` and `IUnitOfWork`, and it MUST replace an in-memory unit of work registered before or
  after it.
- **FR-002**: `AddElarionDbContext<TContext>` MUST register a scoped context created on the session's connection
  that uses the session's transaction while one is open, also when the context is resolved after it began.
- **FR-003**: A commit of the unit of work, root or nested, MUST save the tracked changes of every enlisted context
  before it commits.
- **FR-004**: A rollback of the unit of work, root or nested, MUST discard the writes of the session and of every
  enlisted context made since it began.
- **FR-005**: An enlisted context's transaction interceptors MUST observe the session's commit, rollback, savepoint
  creation, rollback to a savepoint and release of a savepoint, in the order they happened.
- **FR-006**: After the session's transaction ends, an enlisted context MUST hold no transaction.
- **FR-007**: Resolving a context registered with `AddElarionDbContext` when no session is registered MUST fail with
  an error naming the registrations that provide one; registering a context type twice MUST fail.
- **FR-008**: `RunEachInTransactionAsync` on an enlisted context MUST run each item in its own unit of work on the
  session.
- **FR-009**: `AddElarionDbContext` MUST register the stale-row classifier of spec 0011 once, however many contexts
  are registered, and `AddElarionSqlite` MUST register the busy-database classifier for EF Core on SQLite as well.
- **FR-010**: `[GenerateDbSets]` MUST generate `ConfigureElarion(ModelBuilder)`, which applies the application's
  entity configurations and the tables of every `[GenerateElarion{Feature}]` attribute on the context.
- **FR-011**: The packages MUST NOT keep `AddElarionUnitOfWork`, `AddElarionSqlUnitOfWork`, `AddElarionSqlSession`,
  `AddElarionSqliteUnitOfWork` or the package `Elarion.EntityFrameworkCore.Sqlite`.
- **FR-012**: An EF-free host's behaviour MUST NOT change beyond the removed registration call.
- **FR-013**: `RunEachInTransactionAsync` on `IUnitOfWork` MUST run each item in its own unit of work, commit it when the
  work answers `true`, roll it back when the work answers `false`, throws or is cancelled, and refuse a unit of work that
  is open already.
- **FR-014**: `RunEachInTransactionAsync` on `IUnitOfWork` and on a context MUST count, log and end a run alike.
- **FR-015**: After every item, both methods MUST discard what the contexts on the session track.

## Success criteria

- **SC-001**: Every scenario of the first two stories passes on PostgreSQL and on SQLite with the same test code.
- **SC-002**: The EF-free sample's tests pass with its registration reduced by one call and nothing else changed.
- **SC-003**: The EF sample builds and its tests pass with its context registered on the session and its
  `OnModelCreating` reduced to the generated method and its own naming convention.
- **SC-004**: Spec 0011's acceptance tests pass unchanged in what they assert.

## Out of scope

- Moving a framework store onto the session (slice G); until then a store writes through the application's
  context, which is on the session.
- Removing the `modelBuilder.UseElarion{Feature}()` extensions (slice G, with each EF store).
- Removing the in-memory unit of work (slice C).
- Pooled contexts and context factories on the session.
- `System.Transactions` and distributed transactions.

## Decisions

- [ADR-0142](../docs/decisions/0142-the-sql-session-is-the-unit-of-work.md), created by this spec; it amends
  [ADR-0015](../docs/decisions/0015-ef-core-transaction-participation.md).
- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md), whose classifiers the
  registrations bring.
