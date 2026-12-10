---
type: Research note
title: "Concurrency control in other frameworks: locks, isolation levels, versions and retries"
description: "What Rails, Laravel, Django, Ecto, Spring, Hibernate, jOOQ and EF Core, the PostgreSQL and SQLite manuals, CockroachDB, the HTTP RFCs and several stores with an expected-version write document about row locks, advisory locks, isolation levels, automatic retry and optimistic versions, and which of them make the unchecked write the explicit choice."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T23:59:00Z }
status: draft
---

# Concurrency control in other frameworks: locks, isolation levels, versions and retries

This note collects precedents for one design question: how a SQL data layer with plain SQL and generated key
statements (find, update and delete by primary key), on PostgreSQL and SQLite, with the transaction opened by a
decorator around a request handler, can make concurrency control a stated part of every write. It reports what the
sources say. Its only synthesis is the section "What the precedents agree on".

Each claim carries the key of the source that owns it; the keys resolve in "Sources". Statements read from source
code rather than from documentation are marked "(source)". Where a statement rests on something not being on a page,
the text says so and the item is repeated under "Could not verify".

Versions read: Rails 8.1 (`8-1-stable`) and the Active Record changelogs of 8.0 and 7.1; Laravel 13.x (documentation
and framework); Django 6.1 (`stable/6.1.x`); Ecto on `master` and `ecto_sqlite3` on `main`; the EF Core documentation
and source on `main`; the Npgsql EF provider on `main` (its pages describe version 11.0) and Npgsql on `main`;
Microsoft.Data.Sqlite on `main`; PostgreSQL 19.0; the SQLite website as of the access date; jOOQ 3.21; Spring
Framework on `main` (7.1.1-SNAPSHOT), Spring Retry and Spring Data JPA on `main`; Hibernate ORM on `main`
(8.1.0-SNAPSHOT); Jakarta Persistence on `main` (4.0.0-SNAPSHOT); CockroachDB v26.3; RFC 9110 (2022) and RFC 6585
(2012); Marten 10 (release candidate); the KurrentDB .NET client 1.4. The other pages state no version.

## 1. Pessimistic row locks in frameworks

| Framework | API | What it emits by default | Options | Transaction required | Lock on a load by key |
|---|---|---|---|---|---|
| Rails [rails-pessimistic] [rails-querying] | `Model.lock`, `record.lock!`, `record.with_lock { }` | `FOR UPDATE` (`lock` and `lock!` default to `true`) | any SQL locking clause as a string, for example `lock("FOR UPDATE NOWAIT")` | not enforced; the guide says such relations are usually wrapped in a transaction | yes: `Account.lock.find(1)`; `lock!` reloads one loaded record by id with the lock |
| Laravel [laravel-queries] [laravel-builder] [laravel-pg-grammar] | `lockForUpdate()`, `sharedLock()`, `lock($value)` | `for update`; `sharedLock()` gives `for share` on PostgreSQL (source) | `lock()` takes a raw string; `lockForNoKeyUpdate()` exists in the builder and gives `for no key update` on PostgreSQL (source, not on the documentation page) | the page calls it not obligatory but recommended | yes: `DB::table('users')->lockForUpdate()->find(1)` is the page's example |
| Django [django-querysets] | `select_for_update(nowait=False, skip_locked=False, of=(), no_key=False)` | `SELECT ... FOR UPDATE` | `nowait`, `skip_locked` (mutually exclusive, `ValueError`), `of`, `no_key` (PostgreSQL only) | yes: evaluating it in autocommit mode raises `TransactionManagementError` | yes, as any queryset: `select_for_update().get(pk=...)` |
| Ecto [ecto-query] | `lock(query, expr)` in a query | whatever string is given, for example `"FOR SHARE NOWAIT"` | the string is the option | not stated on the page | through a query; the page's example filters by id and pipes the query into `lock(...)` |
| Jakarta Persistence [jpa-lockmodetype] | `find`, `lock`, `refresh` and queries with a `LockModeType` | `PESSIMISTIC_READ`, `PESSIMISTIC_WRITE`, `PESSIMISTIC_FORCE_INCREMENT` | lock timeout hint, lock scope | see Hibernate | yes: `find(Class, id, LockModeType)` |
| Hibernate [hibernate-locking] | the Jakarta API plus `LockMode`, `Timeout`, `PessimisticLockScope` | the dialect's locking clause or table hint | `Timeouts.NO_WAIT` (hint value `0`), `Timeouts.SKIP_LOCKED` (`-2`, a Hibernate extension), `Timeouts.WAIT_FOREVER` (`-1`), `jakarta.persistence.lock.timeout` in milliseconds | yes: explicit transactional lock requests need an active transaction | yes |
| Spring Data JPA [spring-data-jpa-locking] | `@Lock(LockModeType.…)` on a query method | the JPA lock mode | none on the page | not stated on the page | yes, by redeclaring a CRUD method in the repository interface and annotating it |
| jOOQ [jooq-for-update] [jooq-select-for-update-step] [jooq-wait-step] | `forUpdate()`, `forNoKeyUpdate()`, `forShare()`, `forKeyShare()` | the clause as written | `.of(...)`, `.noWait()`, `.wait(seconds)`, `.skipLocked()` | not stated | through a query with a key predicate |
| EF Core [ef-concurrency] [ef-issue-26042] | none | — | — | — | no |

Details and documented caveats:

- **Rails.** `lock!` refuses a record with unsaved changes and raises `ReadOnlyError` when writes are prevented.
  `with_lock` opens a transaction, calls `lock!` and yields; it passes `requires_new:`, `isolation:` and `joinable:`
  to that transaction [rails-pessimistic]. Nothing in the module checks that a transaction is open (source).
- **Laravel.** Calling `lock()` switches the query to the write connection (source) [laravel-builder]. The
  documentation page names neither `NOWAIT` nor `SKIP LOCKED` [laravel-queries].
- **Django.** With `nowait=True` a conflicting lock raises `DatabaseError`. By default the rows of `select_related`
  tables are locked too; `of=` narrows that. An option the backend does not support raises `NotSupportedError`, which
  the page explains as preventing code from blocking unexpectedly. The autocommit error is explained as protection
  against calling code that expects a transaction and is run outside one. On SQLite the call has no effect and raises
  nothing. Inside `TestCase` the autocommit error does not appear, because each test already runs in a transaction;
  the page tells you to use `TransactionTestCase` to test locking [django-querysets] [django-databases].
- **Hibernate.** A shared request may get an exclusive lock where the database has no shared row locks. A lock
  timeout concerns the wait for the lock, not the query or the transaction. Skip-locked is not legal for `lock()` on an
  already managed entity. The default scope covers the entity's own rows, not everything reachable from it. Failures
  are classified: a failure that aborts the transaction is `PessimisticLockException`, a statement-level timeout is
  `LockTimeoutException` and does not by itself mark the transaction rollback-only. Unsupported combinations may fail
  rather than fall back silently [hibernate-locking] [jpa-lockmodetype].
- **jOOQ.** The manual page describes `NOWAIT`, `WAIT n` and `SKIP LOCKED` as Oracle extensions and names queue
  tables as the use of `SKIP LOCKED` [jooq-for-update]. `forNoKeyUpdate()` and `forKeyShare()` are in the API
  (source) and not on the page read.
- **EF Core.** The concurrency page describes concurrency tokens and, as the alternative, transaction isolation
  levels; it names no row-lock API [ef-concurrency]. The issue "Support SELECT FOR UPDATE / UPDLOCK (pessimistic
  concurrency)" is open in the Backlog milestone [ef-issue-26042]. The page does not recommend raw SQL for row locks;
  it does not mention them.

Which of them lock on a load-by-key call specifically: Rails (`lock.find`, `lock!`, `with_lock`), Jakarta
Persistence and Hibernate (`find` with a lock mode), Spring Data JPA (redeclared CRUD method). Laravel, Django, Ecto
and jOOQ attach the lock to a query, which may be a query by key.

## 2. PostgreSQL row-lock facts

All from the PostgreSQL 19 manual.

**The four strengths** [pg-locking] [pg-select]:

| Clause | Blocks | Taken implicitly by |
|---|---|---|
| `FOR UPDATE` | every other row lock, `UPDATE` and `DELETE` on the row | `DELETE`; an `UPDATE` that changes a column with a unique index usable by a foreign key |
| `FOR NO KEY UPDATE` | everything except `FOR KEY SHARE` | any other `UPDATE` |
| `FOR SHARE` | `UPDATE`, `DELETE`, `FOR UPDATE`, `FOR NO KEY UPDATE` | — |
| `FOR KEY SHARE` | `DELETE`, an `UPDATE` that changes key values, `FOR UPDATE` | foreign-key checks [pg-93] |

- A plain `UPDATE` that does not touch key columns takes `FOR NO KEY UPDATE`, not `FOR UPDATE` [pg-locking].
- Foreign-key checks take `KEY SHARE` on the referenced row, which does not conflict with `NO KEY UPDATE`; the
  release notes of 9.3, which introduced both modes, say this improves concurrency and lowers the chance of deadlocks
  on tables in a foreign-key relation [pg-93]. An explicit `SELECT ... FOR UPDATE` on a parent row therefore blocks
  inserts of child rows that reference it, where `FOR NO KEY UPDATE` would not. The second half of that sentence is
  derived from the conflict table, not stated as an example in the manual.
- Row locks do not block plain reads. They are released at transaction end or on rollback to a savepoint. There is no
  limit on the number of locked rows, but locking a row can cause a disk write [pg-locking].
- `NOWAIT` raises an error instead of waiting; `SKIP LOCKED` skips rows that cannot be locked at once. The manual says
  skipping gives an inconsistent view of the data, is not suitable for general purpose work, and can be used to avoid
  contention among several consumers of a queue-like table. Both apply to the row lock only; the table-level
  `ROW SHARE` lock is still taken the ordinary way [pg-select].
- `lock_timeout` aborts a statement that waits longer than the given time for any one lock, explicit or implicit;
  the default `0` disables it. The manual advises against setting it in `postgresql.conf` because it would affect all
  sessions [pg-client-config]. The error for an unavailable lock is `55P03` `lock_not_available` [pg-errcodes].
- **Deadlocks.** The server detects them and aborts one transaction; which one should not be relied on. The check
  runs after `deadlock_timeout` (default one second) of waiting [pg-locks-config]. The error is `40P01`
  `deadlock_detected` [pg-errcodes]. Deadlocks arise from plain `UPDATE` statements too, not only from explicit locks.
  The manual's defences: take locks on several objects in one consistent order; take the most restrictive mode needed
  first; otherwise retry the aborted transaction. Without a detected deadlock a lock wait is indefinite, which is the
  manual's reason not to hold transactions open for long periods, for example while waiting for user input
  [pg-locking].
- **Advisory locks.** The application defines their meaning; the server does not enforce their use. Session-level
  locks are held until released or the session ends, survive a rollback, and must be released once per acquisition.
  Transaction-level locks are released at transaction end and have no unlock. Both kinds block each other on the same
  key. `pg_advisory_xact_lock(key bigint)` (or two `integer` keys) waits; `pg_try_advisory_xact_lock` returns `false`
  at once instead of waiting. The lock table is shared memory bounded by `max_locks_per_transaction` and
  `max_connections`. A query that calls a lock function over a `LIMIT` may lock rows the limit then discards
  [pg-locking] [pg-advisory-functions].
- **`FOR UPDATE` under Read Committed.** The statement finds rows committed as of statement start. If a found row is
  being changed by another transaction, it waits; after the other commits it re-evaluates the `WHERE` clause against
  the new row version and locks and returns that version, or skips the row if it was deleted or no longer matches
  [pg-iso] [pg-locking]. With `ORDER BY` the returned rows may be out of order for the same reason [pg-select].
- **`FOR UPDATE` under Repeatable Read or Serializable.** If the row was changed by a transaction that committed
  after this transaction's snapshot, the statement fails with a serialization failure (`40001`) [pg-iso] [pg-select].
- A row lock held and released does not prevent a later change: once the holder ends, a blocked transaction
  proceeds with its conflicting operation unless the holder actually updated the row [pg-applevel].

## 3. PostgreSQL isolation levels

| Level | Prevents | Still possible | Retry required |
|---|---|---|---|
| Read Committed (default) | dirty reads | non-repeatable reads, phantoms, serialization anomalies | no |
| Repeatable Read | the above plus non-repeatable reads and phantoms | serialization anomalies | yes |
| Serializable | all four | — | yes |

Source: [pg-iso]. Read Uncommitted behaves as Read Committed.

- **Read Committed** takes a new snapshot for each statement. Two `SELECT`s in one transaction can see different
  data. An updating statement can see an inconsistent snapshot: the new versions of rows it is updating, but not
  other effects of the transaction that changed them. The manual calls the level unsuitable for commands with complex
  search conditions and right for simple cases where each statement touches a predetermined row; its example of a
  safe form is `SET balance = balance + 100`, an update relative to the stored value [pg-iso]. The application-level
  chapter says it is very difficult to enforce business rules with Read Committed transactions because the view of the
  data shifts with each statement [pg-applevel].
- **Read-modify-write under Read Committed.** A transaction that reads a row, computes a new value in the
  application and writes it back as an absolute value is not stopped: the second writer waits for the first, the
  `WHERE` clause is re-evaluated, and the write is applied to the new row version. The manual states this mechanism;
  it does not use the term "lost update" on the pages read. Its remedies are `SELECT ... FOR UPDATE` or a higher
  level [pg-iso] [pg-applevel].
- **Repeatable Read** is snapshot isolation: one snapshot from the first statement of the transaction. A
  transaction that tries to modify or lock a row changed after its snapshot is rolled back with
  `could not serialize access due to concurrent update`. The level does not guarantee a result consistent with some
  serial order. The manual's example: two transactions each sum one class of rows and insert the result into the
  other class; under Repeatable Read both commit, under Serializable one is rolled back. The manual adds that
  enforcing business rules at this level is not likely to work without explicit locks [pg-iso].
- **Serializable** is Repeatable Read plus monitoring of read/write dependencies (Serializable Snapshot
  Isolation). The monitoring adds no blocking and its predicate locks cannot cause a deadlock [pg-iso].
- **Retry.** Applications using Repeatable Read or Serializable must be prepared to retry transactions that fail
  with `40001`. The manual also calls it advisable to retry `40P01`. Unique and exclusion violations (`23505`,
  `23P01`) are sometimes serialization failures in disguise and may be retried with more care, because they can also
  be permanent [pg-serfail].
- **What must be retried.** The complete transaction, including all logic that decides which SQL to issue and which
  values to use. For that reason PostgreSQL offers no automatic retry. A retry is not guaranteed to succeed; several
  may be needed [pg-serfail]. Data read in a Serializable transaction must not be treated as valid until the
  transaction has committed [pg-iso].
- **Read-only deferrable.** `DEFERRABLE` has an effect only together with `SERIALIZABLE` and `READ ONLY`: the
  transaction may block while acquiring its snapshot and then runs without the Serializable overhead and without any
  risk of a serialization failure. The manual names long reports and backups as its use [pg-set-transaction]
  [pg-iso]. Read-only transactions never have serialization conflicts under Repeatable Read [pg-iso].
- **Setting the level.** It cannot be changed after the first query or data-modification statement of the
  transaction [pg-set-transaction]. The server default is `default_transaction_isolation`, initially Read Committed
  [pg-client-config].
- **Performance notes for Serializable** [pg-iso]: declare transactions `READ ONLY` when possible; limit active
  connections with a pool; keep transactions no larger than integrity needs; do not leave sessions idle in a
  transaction; drop explicit locks and `SELECT FOR UPDATE` that Serializable makes unnecessary; raise the predicate
  lock limits if page locks get combined into relation locks; note that a sequential scan takes a relation-level
  predicate lock and raises the failure rate. The manual says Serializable is the best performance choice for some
  environments when weighed against explicit locks.
- **Advice aimed at frameworks.** The application-level chapter says that with Serializable for all writes, it
  avoids an unnecessary burden on application programmers if the software goes through a framework that
  automatically retries transactions rolled back with a serialization failure. It suggests setting
  `default_transaction_isolation` to `serializable` and checking the level in triggers so no other level is used by
  accident. It warns that Serializable protection does not extend to hot standby or logical replicas [pg-applevel].
- Unique violations can still appear under Serializable for a key the transaction checked first, unless every
  transaction that inserts such keys performs the same check [pg-iso].

## 4. SQLite facts

- **One writer.** Many read transactions at once, one write transaction at a time, across connections and processes
  [sqlite-transaction] [sqlite-isolation].
- **`BEGIN DEFERRED`** (the default) starts nothing until the first statement. A first `SELECT` starts a read
  transaction; a later write statement tries to upgrade it and fails with `SQLITE_BUSY` if another connection has
  modified or is modifying the database. **`BEGIN IMMEDIATE`** starts a write transaction at once and may itself fail
  with `SQLITE_BUSY`. **`EXCLUSIVE`** equals `IMMEDIATE` in WAL mode and otherwise also keeps readers out
  [sqlite-transaction].
- **Why `IMMEDIATE`.** `SQLITE_BUSY` can occur at the start, during a write or at commit. If `BEGIN IMMEDIATE`
  succeeds, no later operation up to the next `COMMIT` returns `SQLITE_BUSY` [sqlite-rescode].
- **`SQLITE_BUSY_SNAPSHOT`** occurs in WAL mode when a connection tries to promote a read transaction to a write
  transaction after another connection has written, so that what it read is obsolete [sqlite-rescode].
- **Busy timeout.** `sqlite3_busy_timeout()` and `PRAGMA busy_timeout` install a busy handler that sleeps and
  retries until the given time has accumulated. The default is no handler: `SQLITE_BUSY` is returned at once. A
  connection has one handler. A handler is not guaranteed to be invoked: when invoking it could result in a deadlock,
  as when one connection holds a read lock it wants to promote and another holds the lock it needs, SQLite returns
  `SQLITE_BUSY` to the first at once so that it releases its read lock [sqlite-busy-handler] [sqlite-busy-timeout]
  [sqlite-pragma]. The page read does not name `SQLITE_BUSY_SNAPSHOT` in this passage.
- **Isolation.** All transactions are serializable, except between shared-cache connections with
  `PRAGMA read_uncommitted` on. SQLite gets there by actually serializing the writes [sqlite-isolation].
- **No row locks.** `FOR UPDATE` does not occur on the `SELECT` syntax page [sqlite-select]. Django states that
  SQLite does not support the syntax and that `select_for_update()` does nothing there [django-databases].
- **Microsoft.Data.Sqlite.** Transactions are serializable by default. The `IsolationLevel` passed to
  `BeginTransaction` is treated as a minimum and promoted to read uncommitted or serializable [mds-transactions]. In
  the source, `ReadCommitted`, `RepeatableRead` and `Unspecified` become `Serializable`; `ReadUncommitted` is kept
  only with a shared cache and a deferred transaction. `BeginTransaction()` and `BeginTransaction(IsolationLevel)`
  issue `BEGIN IMMEDIATE` unless the level is `ReadUncommitted`; `deferred: true` issues plain `BEGIN`
  [mds-transaction-source] [mds-connection-source]. The documentation warns that commands in a deferred transaction
  can fail when they upgrade it while the database is locked, and that the application then needs to retry the entire
  transaction. Deferred transactions exist since version 5.0 [mds-transactions]. On a busy or locked error the library
  retries by itself until the command timeout, 30 seconds by default; `SqliteConnection.DefaultTimeout` covers the
  implicit commands such as the one in `BeginTransaction` [mds-errors].
- **Rails.** The Active Record 8.0 changelog says transactions on the SQLite3 adapter default to `IMMEDIATE` mode
  to improve concurrency support and avoid busy exceptions; the adapter sets `default_transaction_mode: :immediate`
  (source). The same release replaced the busy timeout with a busy handler that does not block the interpreter lock
  and has a fair retry interval, and translates the busy exception into `ActiveRecord::StatementTimeout`
  [rails-80-changelog] [rails-sqlite-adapter] [rails-sqlite-statements]. Rails 7.1 added a `retries` setting in
  `database.yml` for a busy handler that retries without backoff [rails-71-changelog]. The `IMMEDIATE` default is
  therefore 8.0, not 7.1.
- **Django.** Version 5.1 added the `transaction_mode` option for SQLite [django-51]. The default stays `DEFERRED`.
  The page says that to make transactions wait until `timeout` before raising "database is locked", the mode must be
  `IMMEDIATE`; that with `IMMEDIATE` or `EXCLUSIVE` transactions should be as short as possible; and that
  `ATOMIC_REQUESTS` is discouraged in that case. It also says a longer timeout does not really solve lock errors
  [django-databases].
- **Ecto.** The `ecto_sqlite3` adapter defaults to `DEFERRED`, accepts `mode: :immediate` per transaction and
  `default_transaction_mode` per repository, and sets a busy timeout of 2000 ms [ecto-sqlite3].

## 5. Isolation level APIs in frameworks

| Framework | Where the level is set | Inside an existing transaction |
|---|---|---|
| Rails [rails-dbstatements] [rails-errors] | `transaction(isolation: :serializable)`; levels `:read_uncommitted`, `:read_committed`, `:repeatable_read`, `:serializable` | `TransactionIsolationError` |
| Laravel [laravel-database] [laravel-pg-connector] | not per transaction on the page read; connection option `isolation_level` (source) | — |
| Django [django-databases] | per database connection, `OPTIONS["isolation_level"]` | — |
| Ecto [ecto-repo] | none in the options read | inner call runs inside the outer transaction |
| Spring [spring-transactional] [spring-aptm] | `@Transactional(isolation = …)` | ignored by default; rejected when `validateExistingTransaction` is on |
| EF Core [ef-relational-facade] | `Database.BeginTransaction(IsolationLevel)` | not read |
| jOOQ [jooq-transactions] | not on the transaction page; jOOQ runs on JDBC, Spring or JTA transactions | nested call creates a savepoint |
| Hibernate [hibernate-transactions] | `hibernate.connection.isolation`, only for connection providers that support it | — |

- **Rails.** The documentation lists three cases that raise `TransactionIsolationError`: the adapter does not
  support setting the level, the call joins an existing open transaction, the call creates a nested (savepoint)
  transaction. The mysql2, trilogy and postgresql adapters support it [rails-dbstatements] [rails-errors]. In the
  8.1 source the joining case raises only when the requested level differs from the level the open transaction was
  started with, and a level requested inside the single transaction that test fixtures open is validated, recorded
  and not applied (source). `with_lock` accepts `isolation:` [rails-pessimistic]. The 8.1 source also has
  `ActiveRecord.default_transaction_isolation_level` and `with_pool_transaction_isolation_level`, which raises when a
  transaction is already open (source) [rails-transactions]. The SQLite adapter accepts only `read_uncommitted`, and
  only in shared-cache mode (source) [rails-sqlite-statements].
- **Laravel.** The word "isolation" does not occur on the database page [laravel-database]. The PostgreSQL
  connector runs `set session characteristics as transaction isolation level …` on connect when the connection
  configuration has `isolation_level` (source) [laravel-pg-connector].
- **Django.** Defaults to Read Committed, like PostgreSQL. A higher level is set in the database `OPTIONS`; the
  note under it says the application should be prepared to handle exceptions raised on serialization failures and
  that the option is designed for advanced uses. For MySQL the page says Django works best with Read Committed and
  that data loss is possible with Repeatable Read [django-databases].
- **Spring.** The `isolation` attribute is designed for `REQUIRED` and `REQUIRES_NEW` because it applies only to
  newly started transactions [spring-transactional]. When a method joins an existing transaction, the outer
  transaction's characteristics apply; by default the inner settings are leniently ignored. With
  `validateExistingTransaction` set to `true` the transaction manager throws `IllegalTransactionStateException` for an
  incompatible isolation level, and for a read-write definition inside a read-only transaction (source)
  [spring-aptm].
- **Hibernate.** `hibernate.transaction.concurrency` declares the isolation Hibernate should expect; it does not
  set it. A known contradiction between the declaration and observed behaviour fails bootstrap. All connections of a
  factory must have the same concurrency configuration, and there is no session-specific override
  [hibernate-transactions] [hibernate-locking].
- **Microsoft.Data.Sqlite** accepts any `IsolationLevel` and promotes it (section 4).

## 6. Automatic retry

| Framework | Built-in retry of a transaction | Trigger | Retry boundary |
|---|---|---|---|
| Laravel [laravel-database] [laravel-manages-transactions] [laravel-concurrency-detector] | `DB::transaction($callback, attempts: n)`, default `1` | SQLSTATE `40001`, or a message matching a list of deadlock and lock texts | the closure, at the outermost transaction only |
| Rails [rails-errors] [rails-dbstatements] | none found | — | — |
| Django [django-transactions] [django-databases] | none found | — | — |
| Ecto [ecto-repo] | none found | — | — |
| Spring [spring-resilience] | `@Retryable` (core since 7.0), default 3 retries with 1 s delay, for any exception | configured exception types | outside the transaction: each attempt starts a new transaction |
| EF Core [ef-resiliency] | execution strategy, `EnableRetryOnFailure()` | provider's list of transient errors | each query and each `SaveChanges`; a user transaction only through `strategy.Execute` around the whole unit |
| Npgsql EF provider [npgsql-ef-other] [npgsql-ef-retry] [npgsql-ef-transient] [npgsql-postgres-exception] | `NpgsqlRetryingExecutionStrategy`, default 6 retries | `NpgsqlException.IsTransient`, `TimeoutException`, extra codes | as EF Core |
| jOOQ [jooq-transactions] | none on the page | — | — |
| Hibernate [hibernate-transactions] [hibernate-locking] | none; guidance only | — | the unit of work, with a fresh persistence context |
| CockroachDB [crdb-transactions] [crdb-retry-reference] | server retries single statements and single batches; client loop otherwise | `40001` | the whole transaction |

- **Laravel.** The documentation presents the second argument as the number of times a transaction is retried
  when a deadlock occurs [laravel-database]. In the source the loop begins the transaction, runs the closure, and on a
  concurrency error rolls back and runs the closure again; the commit is inside the loop; no delay between attempts is
  visible in the loop. The detector accepts a `PDOException` with code `40001` or a message containing one of ten
  strings, among them `deadlock detected`, `database is locked` and `Lock wait timeout exceeded`. When the failing
  transaction is nested, a `DeadlockException` is thrown outward instead of retrying, with the comment that the
  database rolls back the entire transaction so the query cannot simply be retried (source)
  [laravel-manages-transactions] [laravel-concurrency-detector].
- **Rails.** `SerializationFailure` and `Deadlocked` are subclasses of `TransactionRollbackError`. Its
  documentation says these exceptions should not generally be rescued in nested transaction blocks, because they have
  side effects on the enclosing transaction and on internal Active Record state; they can be rescued above the root
  transaction block. Transactional tests wrap each test in a transaction, which makes that hard to test
  [rails-errors]. `transaction` has no retry option in its signature (`requires_new:`, `isolation:`, `joinable:`)
  [rails-dbstatements]. `LockWaitTimeout` is a separate class under `StatementInvalid` [rails-errors].
- **Django.** `atomic(using, savepoint, durable)` has no retry parameter. `durable=True` raises `RuntimeError` when
  the block is nested in another, which pins a block to be the outermost [django-transactions].
- **Spring.** Spring AOP applies retry outside the transaction: each attempt starts a fresh transaction, and the
  transaction has been rolled back by the time the retry interceptor sees the exception. The page says retry advice
  is always applied outside `@Transactional`, whatever order is configured. Its example retries
  `TransientDataAccessException`. It strongly recommends narrowing the retried exceptions to `DataAccessException`
  and excluding `TransactionSystemException`, because a transaction may have committed while the reply was lost and
  would otherwise run again [spring-resilience]. Spring's SQLSTATE translation maps class `40` to
  `PessimisticLockingFailureException` and `40001` to `CannotAcquireLockException` (source) [spring-sqlstate].
  Spring Retry (the separate project) adds stateful retry for the case where a failure invalidated a transactional
  resource, which it says applies to database updates "especially when using Hibernate": the exception is rethrown so
  the transaction rolls back, and the retry happens in a new one [spring-retry].
- **EF Core.** With retries enabled, each query and each `SaveChanges` is its own retriable unit. A transaction
  started with `BeginTransaction` defines a group that would have to be replayed as a whole; the strategy throws
  `InvalidOperationException` and tells you to run all operations of the transaction through the strategy as one
  retriable unit. Enabling retries makes EF buffer result sets. A separate section covers the case where the
  connection drops during commit and the outcome is unknown: retrying may then duplicate work, and the page offers
  four ways out, among them client-generated keys, discarding the `DbContext` and rebuilding state, a verification
  callback (`ExecuteInTransaction` with `verifySucceeded`), and a transaction-tracking table [ef-resiliency]
  [ef-transactions].
- **Npgsql.** `PostgresException.IsTransient` returns `true` for `40001` (serialization failure), `40P01`
  (deadlock) and `55P03` (lock not available), next to resource and connection errors (source)
  [npgsql-postgres-exception]. So `40001` is in the retrying strategy's set. Since provider version 11.0, `40001` and
  `40P01` raised during `SaveChanges` surface as `DbUpdateConcurrencyException` with the `PostgresException` inside,
  including failures of the automatic commit but not of a commit the application calls itself. The release notes say
  these changes do not enable automatic retries [npgsql-ef-concurrency] [npgsql-ef-11].
- **CockroachDB.** The default level is Serializable. The server retries individual statements and transactions
  sent as one batch by itself while the result fits a buffer (16 KiB by default) and nothing has been streamed to the
  client. A transaction sent statement by statement needs client-side retry handling; Read Committed transactions do
  not. Every retry error has SQLSTATE `40001` and a message starting with `restart transaction`. The first
  recommendation is to use the retry method of the database library or framework if it has one. The example loop has
  a maximum number of retries, retries only `40001`, commits inside the `try` block, and uses exponential backoff
  [crdb-transactions] [crdb-retry-reference] [crdb-retry-example]. For driver and ORM authors there is a protocol:
  `SAVEPOINT cockroach_restart` right after `BEGIN`, `ROLLBACK TO SAVEPOINT` on a retry error followed by issuing the
  statements again, `RELEASE SAVEPOINT` before `COMMIT`; the release can itself fail with a retry error. The stated
  benefit is that the transaction keeps its place in line between attempts [crdb-advanced-retries].

What each says about side effects inside a retried block:

- PostgreSQL: retry the whole transaction including the decision logic; nothing read before a failed commit is valid
  [pg-serfail] [pg-iso].
- Hibernate: after a failure discard the persistence context, because rollback does not undo changes to Java
  objects; when retrying, consider external side effects and whether the operation is safe to repeat
  [hibernate-transactions].
- EF Core: the idempotency section above [ef-resiliency].
- Spring: a lost commit reply can make a committed transaction run again [spring-resilience].
- Django: `transaction.on_commit()` registers callbacks that run after a successful commit and never run if the
  transaction rolls back; the page uses sending mail as its example [django-transactions].
- Laravel: a job dispatched inside a transaction may be processed before the transaction commits; the
  `after_commit` option delays dispatch until then [laravel-queues].
- CockroachDB and Laravel's `transaction` page: nothing about side effects on the pages read.

## 7. Optimistic concurrency

| Framework | Declaration | Check | On conflict |
|---|---|---|---|
| Rails [rails-optimistic] [rails-querying] | an integer column `lock_version` (or `locking_column`) | `UPDATE`/`DELETE` with the previous version in `WHERE`; version incremented | `ActiveRecord::StaleObjectError` |
| Django | none found | — | — |
| Laravel | none found | — | — |
| Ecto [ecto-changeset] [ecto-repo] | `Ecto.Changeset.optimistic_lock(changeset, :lock_version)` per changeset | version in the filter, incremented on write | `Ecto.StaleEntryError`, or a changeset error with `stale_error_field` |
| Jakarta Persistence, Hibernate [jpa-version] [hibernate-locking] [hibernate-entity] | `@Version` on a field | previous version in the SQL predicate | `OptimisticLockException` |
| EF Core [ef-concurrency] | concurrency token: `[Timestamp]`/`IsRowVersion()` or `[ConcurrencyCheck]`/`IsConcurrencyToken()` | token in the `WHERE` of `UPDATE`/`DELETE`; zero rows affected | `DbUpdateConcurrencyException` |
| jOOQ [jooq-optimistic] [jooq-settings-optimistic] | setting `executeWithOptimisticLocking` (default `false`); version or timestamp column named in code generation | see below | `DataChangedException` |

- **Rails.** The feature is on whenever the column exists and `lock_optimistically` is `true`, its default.
  Destroy is checked as well. The class documentation says that to make it work across web requests the recommended
  approach is a hidden `lock_version` field in the form [rails-optimistic]. Reading the 8.1 source: `update_all` with
  a hash adds an increment of the locking column unless the hash sets it, and performs no check; `update_all` with a
  string does neither; `update_columns` builds its `WHERE` from the same constraints as a normal update, which
  include the current lock value, does not increment the column, and returns `false` instead of raising when no row
  matched; `touch` includes the locking column in what it writes; `update_counters` increments it
  [rails-relation] [rails-persistence] [rails-optimistic]. The documentation of `update_columns` says only that the
  regular update procedures are bypassed.
- **Ecto.** The lock is applied per changeset, not per schema. The default incrementer is for integers; another
  function can be given, for example for a UUID. Deletes are covered by passing the struct through
  `optimistic_lock/3`. A `nil` current value is logged as a warning and not used as a filter (source).
  `stale_error_field` turns the exception into a changeset error; `allow_stale: true` suppresses it
  [ecto-changeset] [ecto-repo].
- **Jakarta Persistence.** Version types are `int`, `short`, `long` and their wrappers, `java.sql.Timestamp`,
  `Instant` and `LocalDateTime`. The provider must update the version on every write of the entity and must compare
  [jpa-version]. `OPTIMISTIC` validates the version of an entity that was only read; `OPTIMISTIC_FORCE_INCREMENT`
  also increments it without a change to the entity. Optimistic lock modes usually require a version; a provider may
  reject them on a non-versioned entity with `PersistenceException` [jpa-lockmodetype].
- **Hibernate.** Numeric versions are generally preferable: finite timestamp precision or repeated clock values
  can give two changes the same version. Application code must not assign the version. Not every change increments
  it: excluded attributes and inverse-side relationship changes do not. An entity that was only read is not validated
  unless an explicit optimistic lock is requested. Bulk `update` and `delete` statements bypass the per-entity
  checks; `update versioned` increments versions without comparing them. A versioned root can serve as the conflict
  marker for a graph of objects when writers request `OPTIMISTIC_FORCE_INCREMENT` on it [hibernate-entity]
  [hibernate-locking].
- **EF Core.** A database-generated token (`rowversion` on SQL Server) or an application-managed one, which the
  application must assign on every save or through an interceptor. SQLite has no auto-updating type. Inserts are not
  covered: a duplicate key raises a provider exception, not the concurrency exception. The page's resolution loop is:
  catch, take the database values, refresh the original token value, retry until no conflict [ef-concurrency].
- **Npgsql and `xmin`.** PostgreSQL has no auto-updating column type; the provider maps a `uint` property marked
  `[Timestamp]` or `IsRowVersion()` to the `xmin` system column. `UseXminAsConcurrencyToken` was made obsolete in
  version 7.0 in favour of that standard configuration [npgsql-ef-concurrency] [npgsql-ef-7].
- **jOOQ.** With the setting on and no version column, `store()` and `delete()` first run `SELECT ... FOR UPDATE`
  on the record, compare the fetched values with the values the record was loaded with, and then write; that is a
  pessimistic lock used to implement an optimistic check. With a `TIMESTAMP` or `VERSION` column configured in the
  code generator, jOOQ instead adds a predicate to the `UPDATE` or `DELETE` and maintains the column. Inserts are not
  affected. `executeWithOptimisticLockingExcludeUnversioned` turns the fallback off for unversioned records
  [jooq-optimistic] [jooq-settings-optimistic].
- **Microsoft.Data.Sqlite** documents the "Optimistic Offline Lock" pattern inside a savepoint as its savepoint
  example [mds-transactions].

**The version on the wire.**

- `If-Match` makes a request conditional on the current entity tag being one of those listed. The server must use
  strong comparison and must not perform the method when the condition is false. The RFC names preventing the "lost
  update" problem with state-changing methods as its most common use [rfc9110-if-match].
- **412 Precondition Failed** is the status for a failed request precondition; with `If-Match` the server MAY send
  it, or MAY answer 2xx when the change appears to be already applied. For resources where colliding requests would
  lose state transitions, the RFC says the server is better off sending 412 for every failed precondition on an
  unsafe method [rfc9110-if-match] [rfc9110-412].
- **409 Conflict** is for a conflict with the current state of the resource that the user might resolve and
  resubmit. The RFC's example is a `PUT` whose representation, under versioning, conflicts with an earlier change;
  no precondition header is involved [rfc9110-409].
- **428 Precondition Required** means the server requires the request to be conditional. The RFC gives the lost
  update as its typical use and says the response should explain how to resubmit; its example text suggests
  `If-Match` [rfc6585-428].
- Azure Cosmos DB follows this: a system `_etag` per item, `if-match`, and 412 on mismatch [cosmos-occ].
- Google AIP-154 puts a string `etag` field on the resource or the request and answers a mismatch with `ABORTED`;
  its changelog says this was changed from `FAILED_PRECONDITION`, which maps to HTTP 400, to `ABORTED`, which maps to
  409 [aip-154]. Kubernetes answers a `resourceVersion` mismatch with 409 and requires clients to treat the value as
  opaque [k8s-conventions].
- Marten documents the round trip: the version read earlier comes back from the client, "an ETag for example", and
  is passed to `UpdateExpectedVersion` [marten-concurrency].

## 8. Making concurrency a declared concern

How far each source goes in making a write state its concurrency behaviour, from weakest to strongest:

| Source | Default write | What turns the check on | Unchecked write |
|---|---|---|---|
| Laravel, Django | unchecked | nothing built in was found | the only form |
| EF Core [ef-concurrency] | unchecked | a concurrency token on the entity | the default |
| Ecto [ecto-changeset] | unchecked | a call per changeset | the default |
| Marten documents [marten-concurrency] | unchecked | per document type: `[UseOptimisticConcurrency]`, `UseNumericRevisions`, `IRevisioned`, `[Version]` | the default, except projected aggregate documents, which are revisioned automatically |
| Marten events [marten-appending] | plain `Append()` is unchecked | `Append(streamId, expectedVersion, events)`; the page strongly recommends `FetchForWriting` | the default |
| jOOQ [jooq-settings-optimistic] | unchecked | one global setting; then every `UpdatableRecord` write is checked, versioned or not | the default; with the setting on, unversioned records can be excluded by a second setting |
| Jakarta Persistence, Hibernate [hibernate-locking] | unchecked without `@Version` | `@Version`; then every entity update and delete is checked | `@OptimisticLocking(NONE)`, excluded attributes, bulk statements |
| Rails [rails-optimistic] | checked when the table has `lock_version` | the column's existence | `lock_optimistically = false`, `update_all` |
| DynamoDB [dynamodb-conditions] [dynamodb-optimistic] | `PutItem` overwrites | a condition expression; in the Java mapper a version attribute, after which every save is conditional | `SaveBehavior.CLOBBER`, which is not supported for `transactionWrite` |
| Cosmos DB [cosmos-occ] | unchecked | `if-match` in the request options, which must be given explicitly for a replace | the default |
| Kubernetes [k8s-conventions] | checked if `resourceVersion` is included in the `PUT` | sending the value | omitting it |
| Google AIP-154 and AIP-134 [aip-154] [aip-134] | permitted without an etag | sending the etag | the default; a service may require etags always and reject with `INVALID_ARGUMENT`; declarative-friendly resources must have the field |
| HTTP [rfc6585-428] | — | — | 428 lets a server refuse every unconditional request |
| KurrentDB [kurrent-appending] | every append on the page passes a stream state or a revision | — | `StreamState.Any`, written out |
| Datomic [datomic-cas] | unchecked assertion | `:db/cas` with the expected value | the default |

Mechanisms that force or nudge, beyond the version check itself:

- **Django** makes a row lock outside a transaction an error, and makes an unsupported lock option an error
  instead of ignoring it [django-querysets]. `atomic(durable=True)` makes "this block must be the outermost
  transaction" an error when violated [django-transactions].
- **Rails** and **Spring** each have a rule for an isolation level requested inside an existing transaction: Rails
  raises, Spring ignores it unless `validateExistingTransaction` is set [rails-dbstatements] [spring-aptm].
- **Jakarta Persistence** ties the optimistic lock modes to a version attribute [jpa-lockmodetype].
- **Hibernate** has four declared strategies: `VERSION` (default), `NONE`, `ALL` (compare all loaded column
  values) and `DIRTY` (compare the changed ones). `ALL` and `DIRTY` need dynamic updates, cannot be combined with
  `@Version`, depend on the loaded state in the current context and so do not survive detachment; the guide prefers a
  version attribute when detection must survive a transfer between requests. `DIRTY` lets non-overlapping changes
  through and does not protect invariants across attributes. Hibernate also resolves a "concurrency baseline" at
  bootstrap from the connection's isolation, lets it be declared when it cannot be observed, fails bootstrap on a
  known contradiction, and rejects an optimistic validation it cannot guarantee rather than rely on a possibly stale
  snapshot [hibernate-locking] [hibernate-transactions].
- **PostgreSQL** suggests triggers that check the isolation level, so that no transaction runs below Serializable
  by accident [pg-applevel].
- **EF Core** throws when a user-started transaction meets a retrying strategy, which forces the retry boundary to
  be declared around the whole unit [ef-resiliency].
- **rubocop-rails** has `Rails/UniqueValidationWithoutIndex` (enabled: a uniqueness validation needs a unique
  index), `Rails/SkipsModelValidations` (enabled, marked unsafe: flags methods that skip validations, among them
  `update_all`, `touch`, `insert_all` and `increment!`) and `Rails/TransactionExitStatement` (pending: no `return`,
  `break` or `throw` in a transaction block). The descriptions of the cops whose names were searched mention neither
  locking nor versions [rubocop-rails].
- **strong_migrations** is about schema changes: it calls a short lock timeout for migrations extremely important,
  so that other statements do not queue behind a migration waiting for a lock, and has an experimental option to retry a
  statement or a migration when the lock timeout is reached [strong-migrations].

Which make the unchecked write the explicit opt-out rather than the default: KurrentDB's append (the state argument
is present in every example, and "no check" is the named value `Any`); the DynamoDB Java mapper and Rails, but only
after the version attribute or column has been added; jOOQ and Hibernate, after one setting or one annotation; a
Google API or an HTTP server that chooses to require the etag. In EF Core, Ecto, Marten documents, Laravel, Django,
Cosmos DB, plain DynamoDB and Datomic the unchecked write is the default.

## 9. Common traps documented in primary sources

| Trap | What the source says |
|---|---|
| Read-modify-write under Read Committed without a lock | The second writer waits, re-evaluates its `WHERE` clause and applies its write to the new row version. PostgreSQL calls business rules under Read Committed very difficult to enforce and names `SELECT FOR UPDATE` or a higher level [pg-iso] [pg-applevel]. Django shows the relative update (`F()` expression) as the way to avoid the race for a counter [django-instances]. RFC 6585 and RFC 9110 describe the same problem across requests [rfc6585-428] [rfc9110-if-match]. |
| `SELECT ... FOR UPDATE` outside a transaction | Row locks are released at transaction end [pg-locking]; in autocommit that is the end of the statement (derived, not stated). Django raises `TransactionManagementError` and says that allowing it would facilitate data corruption; its test-case caveat means the error may not show in tests [django-querysets]. Rails and Laravel only recommend the transaction [rails-querying] [laravel-queries]. |
| A lock taken on SQLite | Silently nothing in Django [django-querysets] [django-databases]. |
| Believing a lock protects after it is released | A waiter proceeds once the holder ends, unless the holder updated the row [pg-applevel]. |
| Locking after the snapshot under Repeatable Read | The snapshot may predate committed changes; take locks before the first query, or use Read Committed [pg-applevel]. |
| Lock ordering and deadlocks | Acquire locks in a consistent order, take the strongest needed mode first, otherwise retry. Plain updates of two rows in opposite order deadlock too [pg-locking]. Hibernate lists deadlocks and lock timeouts as costs of pessimistic locking that may need retries [hibernate-locking]. |
| Holding row locks or transactions across slow work | Lock waits are indefinite, so holding a transaction open while waiting for user input is called a bad idea [pg-locking]. EF Core says the isolation approach is appropriate only when the transaction does not depend on external input [ef-concurrency]. Django discourages `ATOMIC_REQUESTS` with SQLite `IMMEDIATE` [django-databases]. PostgreSQL offers `idle_in_transaction_session_timeout` and `transaction_timeout` [pg-client-config]. |
| `SKIP LOCKED` as a general read | Inconsistent view; for queue-like tables with several consumers only [pg-select]. Hibernate: an empty result does not prove that no matching rows exist [hibernate-locking]. |
| Advisory locks | Session-level locks survive rollback and must be released explicitly; a lock function evaluated before `LIMIT` leaves locks the application did not expect [pg-locking]. |
| Retrying only the failing statement | PostgreSQL: retry the complete transaction including the logic that chose the SQL and the values [pg-serfail]. Laravel's source comment: after a deadlock the database rolled back the whole transaction, so the query cannot simply be retried, and a nested transaction rethrows outward [laravel-manages-transactions]. EF Core refuses a user transaction under a retrying strategy for the same reason [ef-resiliency]. Microsoft.Data.Sqlite: retry the entire deferred transaction [mds-transactions]. |
| Rescuing a serialization failure inside a nested block | Rails: do not; rescue above the root transaction block [rails-errors]. Ecto: an error rescued in an inner transaction still aborts the whole outer transaction [ecto-repo]. |
| Stale objects across a retry | Hibernate: discard the persistence context, rollback does not undo Java object changes [hibernate-transactions]. EF Core: discard the `DbContext` and rebuild state as one option [ef-resiliency]. Spring Retry: stateful retry exists because a failed transactional resource cannot be reused [spring-retry]. Rails: these errors have side effects on internal Active Record state [rails-errors]. |
| Retrying after a commit whose reply was lost | Spring: exclude `TransactionSystemException` from retry [spring-resilience]. EF Core: the idempotency section, with a verification callback or a tracking table [ef-resiliency]. RFC 9110 allows a 2xx for a change that was already applied [rfc9110-if-match]. |
| Side effects inside the transaction | Django `on_commit` [django-transactions]; Laravel `after_commit` for jobs [laravel-queues]; Hibernate: consider external side effects before repeating a unit of work [hibernate-transactions]. |
| A deferred SQLite transaction that reads and then writes | `SQLITE_BUSY` on the upgrade, `SQLITE_BUSY_SNAPSHOT` in WAL mode; avoided by `BEGIN IMMEDIATE` [sqlite-transaction] [sqlite-rescode]. Rails changed its default for this reason [rails-80-changelog]. |
| A longer timeout as the cure for lock errors | Django: it does not really solve them [django-databases]. SQLite: the busy handler is not always invoked [sqlite-busy-handler]. |
| Check, then insert | Rails: a uniqueness validation creates no constraint, two connections can insert the same value, a unique index is required [rails-validations]. Django: `get_or_create` is atomic only if the database enforces uniqueness of the lookup fields [django-querysets]. Rails `create_or_find_by` inserts first and relies on the constraint, with its own listed drawbacks [rails-relation]. PostgreSQL: `ON CONFLICT DO UPDATE` guarantees an atomic insert-or-update outcome under concurrency; `MERGE` does not and can raise a uniqueness violation; version 19 adds `ON CONFLICT DO SELECT` for an atomic insert-or-select [pg-insert] [pg-iso]. A key chosen after reading existing keys can fail with `23505`, which the server does not report as a serialization failure [pg-serfail]. |
| Bulk statements next to a version column | Hibernate: bulk statements bypass the check [hibernate-locking]. Rails: `update_all` increments but does not check [rails-relation]. |
| Timestamps as versions | Hibernate: two changes can get the same value [hibernate-entity]. |
| A version check as a guard for data that was only read | Hibernate: an entity that was only read is not validated unless an optimistic lock is requested explicitly [hibernate-locking]. |
| An isolation level requested inside a joined transaction | Rails raises; Spring ignores it by default [rails-dbstatements] [spring-aptm]. PostgreSQL cannot change the level after the first statement [pg-set-transaction]. |
| Serializable on a replica | Not protected on hot standby or logical replicas [pg-applevel]. |

## What the precedents agree on

**Where they agree.**

- A row lock is an explicit request on a read; no framework read takes one by default. The default clause is
  `FOR UPDATE` everywhere. Rails, Jakarta Persistence and Spring Data JPA offer it on the load-by-key call itself.
- Optimistic locking, where it exists, is a version column compared in the `WHERE` clause of the `UPDATE` or
  `DELETE`, a row count check, and one exception type. Numeric versions are the documented preference over
  timestamps. Bulk statements are outside the check in every framework that says anything about them.
- The retry unit is the whole transaction including the application logic that chose its statements, run again on
  fresh state. PostgreSQL, CockroachDB, Laravel's source, EF Core, Spring, Hibernate and Microsoft.Data.Sqlite all
  say this in their own words. Retry therefore sits outside the transaction boundary and at the outermost
  transaction only.
- The codes to retry are `40001` and, with less emphasis, `40P01`. Npgsql, Laravel and Spring classify both as
  transient or as concurrency failures.
- A retried block must be safe to repeat. The frameworks do not solve this; they provide after-commit hooks (Django,
  Laravel) and warnings (Hibernate, Spring, EF Core).
- Uniqueness is the database's job: a constraint, plus `ON CONFLICT` where an upsert is meant.
- On SQLite a transaction that will write should start as a write transaction. Rails 8.0 and Microsoft.Data.Sqlite
  default to `BEGIN IMMEDIATE`; Django and `ecto_sqlite3` keep `DEFERRED` and document `IMMEDIATE` as the fix for
  lock errors.

**Where they split.**

- *A lock outside a transaction.* Django makes it an error; Rails and Laravel recommend the transaction; Hibernate
  requires an active transaction.
- *An isolation level inside an existing transaction.* Rails raises; Spring ignores it unless a flag is set; Django
  and Laravel have no per-transaction level at all, only a per-connection setting.
- *Automatic retry.* Laravel has it as a parameter of the transaction call, off by default (`attempts = 1`).
  Spring has it as a separate annotation that wraps the transaction. EF Core has it as a connection-resiliency
  feature that refuses user transactions unless the whole unit is passed to it. Rails, Django, Ecto and jOOQ have
  none. PostgreSQL declines to retry in the server and recommends that a framework does; CockroachDB retries in the
  server whenever it has the whole transaction in one batch.
- *How a version check is switched on.* By schema convention (Rails), by an annotation on the entity (JPA, EF Core,
  Marten), by a call per write (Ecto, Datomic, Cosmos DB, DynamoDB), by a global setting (jOOQ).
- *The HTTP status for a stale version.* RFC 9110 gives 412 for a failed `If-Match`, and Cosmos DB follows; Google
  AIP-154 and Kubernetes answer 409 for a version carried in the body.
- *`NOWAIT`, `SKIP LOCKED` and the weaker lock strengths.* First-class in Django, jOOQ and Hibernate; a raw string
  in Rails, Ecto and Laravel (which has a method for `FOR NO KEY UPDATE` in its source).
- *Serialization failures and the optimistic exception.* The Npgsql EF provider 11.0 reports `40001` and `40P01`
  from `SaveChanges` as the same exception as a version mismatch; Rails and Spring keep them as separate types.

**Defaults that are documented traps.**

- An unchecked update by key is the default in every SQL framework read, and Read Committed is the default level
  of PostgreSQL and of Django. Together they permit the overwrite described in section 3.
- `select_for_update()` doing nothing on SQLite, and passing in transactional tests where it would fail in
  production.
- Spring's lenient default for an inner isolation level: the declaration is silently not applied.
- `DEFERRED` as the SQLite default for transactions that write.
- A busy or lock timeout presented as a fix.
- Laravel's retry counting as "deadlock handling" while also matching `40001` and SQLite lock messages, with one
  attempt as the default.
- `FOR UPDATE` as the universal default strength, although a plain PostgreSQL `UPDATE` takes the weaker
  `FOR NO KEY UPDATE` and `FOR UPDATE` additionally blocks foreign-key checks from other transactions.

## Could not verify

- **Whether a busy handler is invoked for `SQLITE_BUSY_SNAPSHOT`.** The result-code page describes the cause (the
  snapshot read is obsolete) and the busy-handler page describes a case in which the handler is skipped, but that
  case is written for lock promotion in general. No page read states that a busy timeout has no effect on
  `SQLITE_BUSY_SNAPSHOT`. The claim that a timeout does not cure it rests on the description of the cause and on
  Microsoft.Data.Sqlite's instruction to retry the entire transaction.
- **"Lost update" and "write skew" in the PostgreSQL manual.** The pages read describe both mechanisms and give an
  example of the second, but use neither term.
- **`FOR UPDATE` on a parent row blocking child inserts.** Derived from the conflict table and the 9.3 release
  note; the manual gives no such example. Django's `no_key` text says the same thing.
- **Django and Laravel without optimistic locking.** The word does not occur on the pages read
  (`ref/models/instances`, `ref/models/querysets`, `topics/db/transactions`, `ref/databases`; `eloquent`, `queries`,
  `database`). A feature elsewhere is not excluded.
- **Rails, Django, Ecto and jOOQ without transaction retry.** No retry option is in the signatures and option
  lists read. Rails' internal statement-level reconnect retry (`allow_retry`) was seen and not examined.
- **Ecto and isolation levels.** `Repo.transact`/`Repo.transaction` point to the shared options, which were
  searched for "isolation" without a match. The adapter-level options of Postgrex were not read.
- **Ecto `lock` outside a transaction.** Nothing was found on the page.
- **Rails `touch` and the version check.** The source adds the locking column to the touched columns; whether the
  touch statement also fails on a stale version was not traced.
- **Rails `update_columns`.** The behaviour described in section 7 is a reading of the 8.1 source; no documentation
  states it and no test was run.
- **Laravel's retry loop.** Only the first part of `ManagesTransactions.php` was read; the commit-failure handler
  was not. "No delay between attempts" rests on that part.
- **Laravel `lockForNoKeyUpdate`.** In the 13.x source; not on the 13.x documentation page; the version that
  introduced it was not checked.
- **EF Core and row locks.** No page states that EF Core has no row-lock API; the statement rests on the
  concurrency page not mentioning one and on the open issue. What EF Core does when `BeginTransaction` is called with
  a level while a transaction is open was not read.
- **Whether `NpgsqlRetryingExecutionStrategy` retries the `DbUpdateConcurrencyException` that version 11.0 now
  throws for `40001`.** The release notes say the change does not enable automatic retries; how the base strategy
  unwraps the exception before calling `ShouldRetryOn` was not read.
- **`xmin` in practice.** Wrap-around, several updates in one transaction and logical replication were not
  examined.
- **Spring Data JPA lock timeouts.** The locking page shows only `@Lock`; the timeout hint was read in the
  Hibernate guide, not in Spring Data's.
- **Spring's `40P01` mapping.** Class `40` maps to `PessimisticLockingFailureException` in the SQLSTATE translator;
  the PostgreSQL entries of `sql-error-codes.xml` beyond the first lines were not read.
- **Hibernate and Jakarta Persistence versions.** Read on `main` (8.1.0-SNAPSHOT and 4.0.0-SNAPSHOT). The
  concurrency baseline, `Timeouts`, `@ExcludedFromVersioning` and the stateless-session behaviour may not exist in
  released versions; this was not checked.
- **jOOQ and isolation levels.** The transaction page does not mention them; the `TransactionProvider` SPI was not
  read.
- **KurrentDB.** Every example passes a stream state or revision; the method signature was not read, so whether the
  argument is mandatory is an inference. The Java, Node, Python and Rust client pages were not read.
- **CockroachDB.** Read in the documentation repository for v26.3; the site lists v26.4 as current, whose source
  files were not found at the same path. Nothing about side effects in a retried block was found.
- **DynamoDB.** The mapper page describes the AWS SDK for Java version 1 mapper; the enhanced client of version 2
  was not read.
- **Marten.** The pages describe version 10, a release candidate at the time of reading.
- **rubocop-rails.** Only the cop list in `config/default.yml` was searched, for the words lock, transaction, race
  and uniq. A cop under another name is not excluded.
- **Datomic.** Only the `:db/cas` paragraph was read.

## Sources

All accessed 2026-12-05.

[rails-pessimistic]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/locking/pessimistic.rb
[rails-optimistic]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/locking/optimistic.rb
[rails-dbstatements]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/connection_adapters/abstract/database_statements.rb
[rails-transactions]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/transactions.rb
[rails-errors]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/errors.rb
[rails-relation]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/relation.rb
[rails-persistence]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/persistence.rb
[rails-sqlite-adapter]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/connection_adapters/sqlite3_adapter.rb
[rails-sqlite-statements]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/connection_adapters/sqlite3/database_statements.rb
[rails-querying]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_querying.md
[rails-validations]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_validations.md
[rails-80-changelog]: https://github.com/rails/rails/blob/8-0-stable/activerecord/CHANGELOG.md
[rails-71-changelog]: https://github.com/rails/rails/blob/7-1-stable/activerecord/CHANGELOG.md
[laravel-queries]: https://github.com/laravel/docs/blob/13.x/queries.md
[laravel-database]: https://github.com/laravel/docs/blob/13.x/database.md
[laravel-queues]: https://github.com/laravel/docs/blob/13.x/queues.md
[laravel-manages-transactions]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Concerns/ManagesTransactions.php
[laravel-concurrency-detector]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/ConcurrencyErrorDetector.php
[laravel-pg-connector]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Connectors/PostgresConnector.php
[laravel-pg-grammar]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Query/Grammars/PostgresGrammar.php
[laravel-builder]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Database/Query/Builder.php
[django-querysets]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/querysets.txt
[django-transactions]: https://github.com/django/django/blob/stable/6.1.x/docs/topics/db/transactions.txt
[django-databases]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/databases.txt
[django-instances]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/instances.txt
[django-51]: https://github.com/django/django/blob/stable/6.1.x/docs/releases/5.1.txt
[ecto-query]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/query.ex
[ecto-changeset]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/changeset.ex
[ecto-repo]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/repo.ex
[ecto-sqlite3]: https://github.com/elixir-sqlite/ecto_sqlite3/blob/main/lib/ecto/adapters/sqlite3.ex
[ef-concurrency]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/concurrency.md
[ef-transactions]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/transactions.md
[ef-resiliency]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/miscellaneous/connection-resiliency.md
[ef-issue-26042]: https://github.com/dotnet/efcore/issues/26042
[ef-relational-facade]: https://github.com/dotnet/efcore/blob/main/src/EFCore.Relational/Extensions/RelationalDatabaseFacadeExtensions.cs
[npgsql-ef-concurrency]: https://github.com/npgsql/efcore.pg/blob/main/docs/modeling/concurrency.md
[npgsql-ef-other]: https://github.com/npgsql/efcore.pg/blob/main/docs/misc/other.md
[npgsql-ef-7]: https://github.com/npgsql/efcore.pg/blob/main/docs/release-notes/7.0.md
[npgsql-ef-11]: https://github.com/npgsql/efcore.pg/blob/main/docs/release-notes/11.0.md
[npgsql-ef-retry]: https://github.com/npgsql/efcore.pg/blob/main/src/EFCore.PG/NpgsqlRetryingExecutionStrategy.cs
[npgsql-ef-transient]: https://github.com/npgsql/efcore.pg/blob/main/src/EFCore.PG/Storage/Internal/NpgsqlTransientExceptionDetector.cs
[npgsql-postgres-exception]: https://github.com/npgsql/npgsql/blob/main/src/Npgsql/PostgresException.cs
[mds-transactions]: https://github.com/dotnet/docs/blob/main/docs/standard/data/sqlite/transactions.md
[mds-errors]: https://github.com/dotnet/docs/blob/main/docs/standard/data/sqlite/database-errors.md
[mds-transaction-source]: https://github.com/dotnet/efcore/blob/main/src/Microsoft.Data.Sqlite.Core/SqliteTransaction.cs
[mds-connection-source]: https://github.com/dotnet/efcore/blob/main/src/Microsoft.Data.Sqlite.Core/SqliteConnection.cs
[pg-locking]: https://www.postgresql.org/docs/current/explicit-locking.html
[pg-iso]: https://www.postgresql.org/docs/current/transaction-iso.html
[pg-select]: https://www.postgresql.org/docs/current/sql-select.html
[pg-serfail]: https://www.postgresql.org/docs/current/mvcc-serialization-failure-handling.html
[pg-applevel]: https://www.postgresql.org/docs/current/applevel-consistency.html
[pg-client-config]: https://www.postgresql.org/docs/current/runtime-config-client.html
[pg-locks-config]: https://www.postgresql.org/docs/current/runtime-config-locks.html
[pg-advisory-functions]: https://www.postgresql.org/docs/current/functions-admin.html
[pg-set-transaction]: https://www.postgresql.org/docs/current/sql-set-transaction.html
[pg-insert]: https://www.postgresql.org/docs/current/sql-insert.html
[pg-errcodes]: https://www.postgresql.org/docs/current/errcodes-appendix.html
[pg-93]: https://www.postgresql.org/docs/release/9.3.0/
[sqlite-transaction]: https://www.sqlite.org/lang_transaction.html
[sqlite-isolation]: https://www.sqlite.org/isolation.html
[sqlite-rescode]: https://www.sqlite.org/rescode.html
[sqlite-busy-handler]: https://www.sqlite.org/c3ref/busy_handler.html
[sqlite-busy-timeout]: https://www.sqlite.org/c3ref/busy_timeout.html
[sqlite-pragma]: https://www.sqlite.org/pragma.html
[sqlite-select]: https://www.sqlite.org/lang_select.html
[jooq-for-update]: https://www.jooq.org/doc/latest/manual/sql-building/sql-statements/select-statement/for-update-clause/
[jooq-optimistic]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/optimistic-locking/
[jooq-settings-optimistic]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-optimistic-locking/
[jooq-transactions]: https://www.jooq.org/doc/latest/manual/sql-execution/transaction-management/
[jooq-select-for-update-step]: https://github.com/jOOQ/jOOQ/blob/main/jOOQ/src/main/java/org/jooq/SelectForUpdateStep.java
[jooq-wait-step]: https://github.com/jOOQ/jOOQ/blob/main/jOOQ/src/main/java/org/jooq/SelectForUpdateWaitStep.java
[spring-transactional]: https://github.com/spring-projects/spring-framework/blob/main/spring-tx/src/main/java/org/springframework/transaction/annotation/Transactional.java
[spring-aptm]: https://github.com/spring-projects/spring-framework/blob/main/spring-tx/src/main/java/org/springframework/transaction/support/AbstractPlatformTransactionManager.java
[spring-resilience]: https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/resilience.adoc
[spring-sqlstate]: https://github.com/spring-projects/spring-framework/blob/main/spring-jdbc/src/main/java/org/springframework/jdbc/support/SQLStateSQLExceptionTranslator.java
[spring-retry]: https://github.com/spring-projects/spring-retry/blob/main/README.md
[spring-data-jpa-locking]: https://github.com/spring-projects/spring-data-jpa/blob/main/src/main/antora/modules/ROOT/pages/jpa/locking.adoc
[hibernate-locking]: https://github.com/hibernate/hibernate-orm/blob/main/documentation/src/main/asciidoc/userguide/chapters/locking/Locking.adoc
[hibernate-entity]: https://github.com/hibernate/hibernate-orm/blob/main/documentation/src/main/asciidoc/userguide/chapters/domain/entity.adoc
[hibernate-transactions]: https://github.com/hibernate/hibernate-orm/blob/main/documentation/src/main/asciidoc/userguide/chapters/transactions/Transactions.adoc
[jpa-lockmodetype]: https://github.com/jakartaee/persistence/blob/main/api/src/main/java/jakarta/persistence/LockModeType.java
[jpa-version]: https://github.com/jakartaee/persistence/blob/main/api/src/main/java/jakarta/persistence/Version.java
[crdb-transactions]: https://github.com/cockroachdb/docs/blob/main/src/current/v26.3/transactions.md
[crdb-retry-reference]: https://github.com/cockroachdb/docs/blob/main/src/current/v26.3/transaction-retry-error-reference.md
[crdb-retry-example]: https://github.com/cockroachdb/docs/blob/main/src/current/v26.3/transaction-retry-error-example.md
[crdb-advanced-retries]: https://github.com/cockroachdb/docs/blob/main/src/current/v26.3/advanced-client-side-transaction-retries.md
[rfc9110-if-match]: https://www.rfc-editor.org/rfc/rfc9110.html#section-13.1.1
[rfc9110-409]: https://www.rfc-editor.org/rfc/rfc9110.html#section-15.5.10
[rfc9110-412]: https://www.rfc-editor.org/rfc/rfc9110.html#section-15.5.13
[rfc6585-428]: https://www.rfc-editor.org/rfc/rfc6585.html#section-3
[aip-154]: https://google.aip.dev/154
[aip-134]: https://google.aip.dev/134
[dynamodb-conditions]: https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/Expressions.ConditionExpressions.html
[dynamodb-optimistic]: https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/DynamoDBMapper.OptimisticLocking.html
[cosmos-occ]: https://learn.microsoft.com/en-us/azure/cosmos-db/database-transactions-optimistic-concurrency
[marten-concurrency]: https://martendb.io/documents/concurrency.html
[marten-appending]: https://martendb.io/events/appending.html
[kurrent-appending]: https://docs.kurrent.io/clients/dotnet/v1.4/appending-events
[datomic-cas]: https://docs.datomic.com/transactions/transaction-functions.html
[k8s-conventions]: https://github.com/kubernetes/community/blob/master/contributors/devel/sig-architecture/api-conventions.md
[rubocop-rails]: https://github.com/rubocop/rubocop-rails/blob/master/config/default.yml
[strong-migrations]: https://github.com/ankane/strong_migrations/blob/master/README.md
