---
type: Architecture Decision Record
title: "ADR-0142: The SQL session is the unit of work"
description: "One scoped SQL session owns the connection and the transaction of a request scope on both host tiers and is its unit of work; EF Core contexts are created on the session's connection and enlist in its transaction, so a handler on a context, a handler on the session and the framework stores commit and roll back together. The unit of work per DbContext is removed."
status: stable
---
# ADR-0142: The SQL session is the unit of work

- Status: Accepted (implemented 2026-12-06)
- Date: 2026-12-06
- Amended by: [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (a context on the session begins no transaction of its own)
- Amends: [ADR-0015](0015-ef-core-transaction-participation.md) (the transaction a store rides is the session's,
  which the context joined, and no longer one the context began)
- Related: [Next generation](../next-gen.md) (decision 12, slice E),
  [ADR-0058](0058-aot-sql-row-mapping.md) (the SQL tier and its session),
  [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) (the classifiers the registrations bring),
  [ADR-0123](0123-after-commit-work.md) (a joining scope cannot change the isolation level),
  [spec 0015](../../specs/0015-sql-session-unit-of-work.md)

## Context

A request scope had two units of work, and a host picked one.

- **The EF unit of work** (`AddElarionUnitOfWork<TDbContext>()`) began the transaction on one `DbContext` and
  registered itself as the scope's `IUnitOfWork`. A second context type was a second registration, and the last
  one won: the other context wrote outside the transaction the decorators committed. Two contexts on one database
  could not share a transaction at all.
- **The SQL unit of work** (`AddElarionSqlUnitOfWork()`) began it on the scoped `ISqlSession`. An EF host that
  also used the session for a raw statement had two connections and two transactions in one command: the context's
  and the session's. Nothing joined them, so a rollback undid one and kept the other.

[Next generation](../next-gen.md) makes the generated SQL tier the main path and keeps EF Core as a tier an
application may stay on. Slice G moves the framework's stores onto the session one at a time; until a store
moves, it writes through the application's context. Both kinds of writer must therefore meet in one transaction,
whatever a handler injects. The session already owned a connection per scope and the nested scopes on
savepoints; the EF unit of work had the same nesting on the context.

EF Core can run on a connection and a transaction it did not open: `UseNpgsql(DbConnection)`,
`UseSqlite(DbConnection)` and `Database.UseTransaction(DbTransaction)` exist for this. What EF Core does not do
on its own is tell the context's transaction interceptors about a commit it did not perform, and three framework
features listen to those interceptors: the in-memory integration events dispatch on `TransactionCommitted`,
settings change notifications likewise, and the audit trail's tests pin that a record commits atomically with the
business write.

## Decision

**One scoped SQL session owns the connection and the transaction of a request scope, on both host tiers, and it
is the scope's `IUnitOfWork`. An EF Core context is created on the session's connection and enlists in the
session's transaction.**

1. **The session is registered with the database.** Every `AddElarionSqlDatabase` overload, and with them
   `AddElarionPostgreSql` and `AddElarionSqlite`, registers one scoped instance as `ISqlSession`,
   `ISqlSessionEnlistment` and `IUnitOfWork`. It replaces a unit of work registered before it (the in-memory one
   that `AddElarionIdempotency` adds with `TryAdd`). `AddElarionSqlSession`, `AddElarionSqlUnitOfWork` and the
   `SqlUnitOfWork` type are removed.
2. **A context is registered on the session.** `AddElarionDbContext<TContext>((options, connection) => …)`
   (`Elarion.EntityFrameworkCore.UnitOfWork`) registers the context scoped, hands the delegate the session's
   connection to choose the provider with, and enlists every instance in the session. The context type must not be
   registered otherwise; the call fails when it is, and resolving the context fails with the registrations to make
   when no session is registered. `AddElarionUnitOfWork<TDbContext>()` and `EfUnitOfWork<TDbContext>` are removed.
3. **Enlistment is a seam in `Elarion.Sql`.** `ISqlSessionParticipant` receives four calls: *join* the
   transaction the session just began (or the one open when the participant enlists), *flush* before every commit
   (a root commit and a nested one), *leave* after the transaction ended (committed or not), and every savepoint
   the session *created, rolled back to or released*. `ISqlSessionEnlistment` gives a participant the session's
   connection and the `Enlist` call. EF Core is one participant; the seam knows nothing of it.
4. **A context replays what the session did.** The EF participant joins with `UseTransaction`, flushes with
   `SaveChangesAsync`, and on leave and on each savepoint calls the same operation on its own
   `IDbContextTransaction` while a scoped interceptor suppresses the physical operation. EF Core then raises its
   `TransactionCommitted`, `TransactionRolledBack` and savepoint events to the context's interceptors and lets go
   of the transaction, so the in-memory events, settings notifications and the audit trail keep working unchanged.
5. **`RunEachInTransactionAsync` begins each item on the session** when the context is enlisted, so the item's
   statements on the session and on every other context commit with it.
   *Amended 2026-12-27:* it is also a method of `IUnitOfWork`, in `Elarion.Sql`, so work that writes through the
   session needs no context. One loop serves both: what counts as committed, skipped and failed, what is logged and what
   ends a run is decided once. The method on a context stays, because it does what a unit of work cannot: it runs on a
   context that is not on the session, refuses unsaved changes and uses the context's execution strategy. The items share
   the handler's scope. See the last three rejected alternatives.
6. **The generated context method is `ConfigureElarion(modelBuilder)`.** `[GenerateDbSets]` emits it in place of
   `ConfigureEntities`. It applies the application's entity configurations and the tables of every
   `[GenerateElarion{Feature}]` attribute on the context, so an application's `OnModelCreating` is one call. The
   `modelBuilder.UseElarion{Feature}()` extensions remain for a context that does not use the generator; slice G
   removes each with its EF store.
7. **EF Core on SQLite needs no package of its own.** `AddElarionSqlite` registers the busy-database classifier
   (spec 0011) for the session, and a context on it is `AddElarionDbContext<T>((o, c) => o.UseSqlite(c))`.
   `Elarion.EntityFrameworkCore.Sqlite` and `AddElarionSqliteUnitOfWork<TDbContext>()` are removed.

## Consequences

**Positive**

- A handler on a context, a handler on the session and a framework store commit and roll back together, whichever
  opens the transaction and whichever is resolved first. Several context types share one database and one
  transaction. The oracle tests run the same scenarios on PostgreSQL and SQLite.
- An EF host and an EF-free host have the same unit of work, so slice G can move a store onto the session without
  an application noticing, and a test of a store runs against either host.
- Spec 0011 holds unchanged: the session classifies its own failures, and each context registration adds the
  stale-row classifier once.

**Negative / accepted**

- A context's `TransactionCommitting` and `TransactionRollingBack` interceptors run after the session's physical
  operation, and suppressing it changes nothing. An interceptor that vetoed or replaced a commit (none in the
  framework does) no longer can; an exception it throws surfaces after the commit. A test that staged a failed
  commit with such an interceptor now stages it on the unit of work.
- The context's options are scoped and capture the session's connection, so `AddDbContextPool` and
  `AddDbContextFactory` do not combine with enlistment. A context created outside the scope (a context factory, a
  background job's own context) is not on the session and has its own transactions, as before.
- A host that registers a context needs a database registration for the session first, even when it uses no
  SQL-tier statement. The failure says so at the first resolution.
- The commit flushes every enlisted context, also one only a nested handler touched. A nested handler that fails
  without saving leaves its tracked changes in the context, and the outer commit saves them, as the EF unit of
  work did before.

## Rejected alternatives

- **A unit of work per `DbContext`, as before.** The last registration won, and a second context could not join.
  This is what decision 12 replaces.
- **The context as the owner and the session as its guest.** The session would read the context's
  `CurrentTransaction`. An EF-free host has no context, so the two tiers would keep two units of work, and the
  owner would depend on which context happened to be registered.
- **`System.Transactions` (`TransactionScope`).** Ambient and implicit; Npgsql escalates a second connection to a
  distributed transaction, which PostgreSQL does not support, and SQLite has no enlistment. Two connections per
  scope also remain two connections.
- **Committing through the first enlisted context.** Its `Committing` interceptors could then veto, but the
  session's statements would depend on a context being resolved, and a second context would still need the replay.
  The replay is uniform for every context. Revisable if an interceptor that vetoes a commit is ever needed.
- **Keeping `Elarion.EntityFrameworkCore.Sqlite` for its classifier.** The busy-database classifier belongs to the
  database, not the ORM; with the session owning the transaction on both tiers, the SQLite provider registers it
  once.
- **`RunEachInTransactionAsync` on `ISqlSession`** (2026-12-27). It would read like the method on a context and spare the
  handler a second injected service. But only the scope's session can begin a unit of work; the one-shot sessions are
  `ISqlSession` too and would fail at run time, and the session has no commit on purpose. On `IUnitOfWork` the wrong
  call does not compile.
- **A service scope per item** (2026-12-27). The work is a lambda over the services the handler injected. With a scope per
  item it would have to resolve every service again from an argument, and work that used the injected session by mistake
  would commit outside the item's transaction, silently. Nothing is gained for it: the items run one after another, the
  session opens a lost connection again, and what the contexts track is discarded after each item. Work that needs a
  scope of its own is a job per item.
- **Only the method on `IUnitOfWork`, without the one on a context** (2026-12-27). A context of a factory has no session
  to begin on, and nothing would refuse unsaved changes that the first item then commits.
- **A `DbContext` base class that knows the session.** It would take the application's base class and do nothing
  the registration cannot.
