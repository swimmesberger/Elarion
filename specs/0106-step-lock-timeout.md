---
type: Specification
title: "Spec 0106: a migration step waits a short time for a lock"
description: "On PostgreSQL a step of the migration plan waits at most two seconds for each lock, so a schema change that meets a long query does not hold up the application; a step that does not get its lock is rolled back and runs again after a pause, ten runs in all, before the start fails; a concurrent index build waits without limit; SQLite is unchanged."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T21:10:00Z }
status: stable
---
# Spec 0106: a migration step waits a short time for a lock

This spec changes what the published page [Migrations](../docs/capabilities/migrations.mdx) describes, which is the
baseline: `MigrationOptions.LockTimeout` bounds the wait for the migration lock, and nothing bounds the wait for the
locks a step's own statements take. Why it is shaped this way, the measurements and what was rejected are in
[ADR-0264](../docs/decisions/0264-a-migration-step-waits-a-short-time-for-a-lock-and-runs-again.md).

## Intent

During a rolling deployment the first node of the new version changes the schema while the nodes of the old version
serve requests. An `ALTER TABLE` that meets a long query waits for it, and every later query on that table, a plain
read included, waits behind the `ALTER TABLE`. With this change a step of the migration plan gives up a lock it does
not get within two seconds, releases everything it holds, lets the waiting queries through, and tries again after a
pause. A long query delays the deployment and no longer stops the application. It works without configuration, for SQL
scripts, code steps and EF Core migrations alike.

## User scenarios

### The application goes on while a schema change waits (P1)

A node of the new version starts while another session holds the table a pending step changes.

- Given a pending script with an `ALTER TABLE` and a host without configuration, when another session has read the
  table in a transaction that is still open, then the script stops waiting after two seconds, and a query on the table
  that queued behind it is answered then, while the other transaction is still open.
- Given the same, when the other transaction ends during one of the pauses, then the next run of the script applies
  it, its history row is recorded once, and the host starts.
- Given a script that changes table A and then waits for table B, when its wait runs out, then its change to A is
  rolled back and A is free during the pause.
- Given an EF Core migration, a code step, or required data in the place of the script, when it waits for the same
  table, then the same happens.
- Given a script that the database ends as the victim of a deadlock with the application, when the deadlock is gone,
  then the script runs again and is applied.
- Given a step that waited, when it is about to run again, then the log holds a warning that names the step, the run
  that ended and the pause.

### A table that stays busy fails the start and leaves nothing behind (P1)

- Given another session that holds the table for longer than all runs together, when the plan runs, then the start
  fails after the tenth run, with a message that names the step, says that it waited for a lock and that nothing of it
  was applied.
- Given that failure, when the host starts again and the table is free, then the step is applied without a call to
  `ResolveFailedAsync`.
- Given a step that fails for any other reason, a syntax error for example, when the plan runs, then the step runs
  once and the start fails as before.
- Given a host that is stopped during a pause, when it stops, then the run ends at once and releases the migration
  lock.

### Scripts outside a transaction (P1)

- Given a `-- elarion: no-transaction` script with `CREATE INDEX CONCURRENTLY` and a transaction that wrote to the
  table and is still open, when the plan runs, then the index build waits for that transaction without a limit, reads
  and writes of the table go on meanwhile, and the index is valid at the end.
- Given a `no-transaction` script of two statements whose second does not get its lock at first, when the table
  becomes free, then only the second statement runs again, and the script is recorded as applied.
- Given a `no-transaction` script whose first statement never gets its lock, when the start fails, then no `failed`
  history row is recorded and the next start runs the script.
- Given a `no-transaction` script whose second statement never gets its lock, when the start fails, then a `failed`
  history row is recorded as before, because the first statement stays applied.

### A script or a host decides for itself (P2)

- Given a script that starts with `SET LOCAL lock_timeout = '10s'` or `SET lock_timeout = '10s'`, when it waits, then
  each run waits ten seconds, and the step after it waits two seconds again.
- Given `StepLockTimeout = TimeSpan.FromSeconds(5)` on the host, when a step waits, then each run waits five seconds.
- Given `StepLockTimeout = TimeSpan.Zero`, when a step waits, then it waits until it gets the lock.
- Given `StepLockTimeout = null`, when a step waits, then the setting of the connection, the role or the server
  applies.

### SQLite (P2)

- Given a host on SQLite, when `StepLockTimeout` has any value, then its migrations run as before.

## Requirements

### The wait

- **FR-001**: On PostgreSQL every step of the migration plan MUST run with a limit on the wait for each lock its
  statements request on the plan's connection, whatever the kind of the step: a versioned, repeatable or baseline SQL
  script, a code step, required data, or an EF Core migration.
- **FR-002**: `MigrationOptions.StepLockTimeout` MUST set the limit, with a default of two seconds.
- **FR-003**: `StepLockTimeout` MUST read `null` as "send no setting; the connection's applies", and zero or a
  negative value as "wait without limit".
- **FR-004**: A positive `StepLockTimeout` below one millisecond MUST be sent as one millisecond, never as zero.
- **FR-005**: A `lock_timeout` a script sets itself MUST apply to the rest of that step instead of the host's, and,
  unless `StepLockTimeout` is `null`, MUST NOT apply to any later step.
- **FR-006**: `StepLockTimeout` MUST NOT change the wait for the migration lock, which `LockTimeout` alone bounds.

### Running again

- **FR-007**: A transactional step that ends because a lock was not available in time (SQLSTATE `55P03`) or as the
  victim of a deadlock (`40P01`) MUST be rolled back, release its locks, and run again from its beginning after a pause,
  with a fresh service scope.
- **FR-008**: A step MUST run at most ten times in one start, with pauses of 1, 2, 4, 8 and 16 seconds and then 30
  seconds each.
- **FR-009**: Outside a transaction, a statement that ends for one of these two reasons MUST run again by itself under
  the same rules, and a statement of the script that completed MUST NOT run again.
- **FR-010**: Outside a transaction, a statement that can leave part of its work behind (one with `CONCURRENTLY`,
  `CALL`, `DO`) MUST NOT run again within the same start.
- **FR-011**: A step that fails for any other reason MUST NOT run again within the same start.
- **FR-012**: A cancelled start MUST end a pause at once.
- **FR-013**: Before each pause the runner MUST log a warning that names the step, its stream, the run, the reason and
  the length of the pause.

### Outside a transaction

- **FR-014**: A statement with `CONCURRENTLY` outside a transaction MUST wait without limit, unless its script sets a
  `lock_timeout` itself.
- **FR-015**: A versioned `no-transaction` script whose runs are used up MUST NOT leave a `failed` history row when no
  statement of it other than `SET` completed, and MUST leave one, as before, when another statement did.

### Giving up

- **FR-016**: When the runs are used up, the run MUST fail with a `MigrationExecutionException` that names the step,
  says that it waited for a lock another session held and how many times it ran, and says whether anything of it was
  applied; no later step runs.

### What the plan does to tables itself

- **FR-017**: The statements a run sends to existing tables beside its steps (row-level security for tenant-scoped
  tables, the ownership and the grants of module roles, the schema of a stream dropped by `db drop-stream`) MUST have
  the same limit and run again under the same rules.

### SQLite

- **FR-018**: On SQLite `StepLockTimeout` MUST have no effect, and the published page MUST say so and why.

## Success criteria

- **SC-001**: While another session holds the table a schema change needs, a query on that table waits at most about
  two seconds for the schema change, at any number of pending steps that change one table each; today it waits until the
  other session is done.
- **SC-002**: A deployment that meets a query of up to two minutes on a table it changes completes without a person
  acting.
- **SC-003**: No start that failed on a busy table needs a person to repair the migration history when nothing was
  applied.
- **SC-004**: An application gets this without a change to its code, its scripts or its configuration.

## Out of scope

- Serving two versions of the schema at once, as pgroll does.
- A check for unsafe migrations, such as an index built without `CONCURRENTLY`. A step that has its lock and rewrites
  a large table for minutes blocks the application as before.
- The connections a code step opens itself, through a `DbContext` or an `ISqlSession` of `context.Services`.
- A setting for the number of runs or the pauses, and a directive in the script beside PostgreSQL's own `SET`.
- Ending the session that holds the lock, or naming it in the message.
- One limit for all locks of a step together. The limit applies to each lock, as PostgreSQL's does.

## Decisions

- [ADR-0264](../docs/decisions/0264-a-migration-step-waits-a-short-time-for-a-lock-and-runs-again.md): the
  default and its value, running again, the name, and what was rejected.
- [ADR-0147](../docs/decisions/0147-transaction-declaration-and-repeated-runs.md): the lock timeout of a command, five
  seconds, which the two seconds stay below.
- [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): PostgreSQL first.
