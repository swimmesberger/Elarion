---
type: Plan
title: "Plan 0106: a migration step waits a short time for a lock"
description: "Which types of Elarion.Migrations and Elarion.Sql.PostgreSql change for spec 0106, where the limit is set and where a step runs again, and which test covers each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T21:10:00Z }
status: stable
---
# Plan 0106: a migration step waits a short time for a lock

The plan for [spec 0106](0106-step-lock-timeout.md). The design and the rejected alternatives are in
[ADR-0264](../docs/decisions/0264-a-migration-step-waits-a-short-time-for-a-lock-and-runs-again.md).

## What there is today

- `PostgreSqlMigrationDatabase.AcquireLockAsync` applies `LockTimeout` as the command timeout of
  `SELECT pg_advisory_lock`. Nothing in the migration path sends `lock_timeout`.
- `MigrationRunner.RunStepAsync` opens one transaction per step. No transaction holds several scripts, so a repeated
  run repeats one step only.
- Scripts, EF Core migrations and `MigrationStepContext.ExecuteSqlAsync` all reach
  `PostgreSqlMigrationSession.ExecuteSqlAsync`. Outside a transaction it sends a script statement by statement.

Run on 2026-12-23 against PostgreSQL 17 with `LockTimeout = 1s` and another session that had read the table in an open
transaction: a script-shaped step, the same step without a transaction and an EF Core migration were all still waiting
after 5.5 seconds, and so was a plain `SELECT` sent after them. All of them went through when the other transaction ended.

## What changes

`Elarion.Migrations` (neutral):

- `MigrationOptions.StepLockTimeout`, `TimeSpan?`, two seconds.
- `IMigrationSession` gets three members with defaults that do nothing, so SQLite and any other provider stay as they
  are: `BeginStepAsync` prepares a step's lock timeout (with the step's transaction, or for the session when there is
  none), `EndStepAsync` takes the session's back, and `FindLockConflict` says whether an exception means "not available in
  time, or a deadlock".
- `MigrationRunner.ApplyAsync` holds the loop for transactional steps: run, dispose the transaction, dispose the scope,
  log, pause, run again. `IsAlreadySatisfiedAsync` runs again with it. The pauses go through a `TimeProvider`, an
  internal property of the options, which the runner and the provider share, so tests do not wait.
- `RepeatedRuns` holds the ten runs and the pauses; the runner and the PostgreSQL session both use it.
- `FindLockConflict` answers with a `MigrationLockConflict`: how often the statement ran and whether the step may have
  left changes. The runner decides on the `failed` row (FR-015) and the message (FR-016) from it. The provider's own
  exception reaches a code step unwrapped, as before.

`Elarion.Sql.PostgreSql`, all in `PostgreSqlStepLocks`, one per session:

- In a transaction: `SET LOCAL lock_timeout = <ms>` before the step. PostgreSQL lets a later `SET LOCAL` or `SET` of the
  script win, and the next step's own `SET LOCAL` covers what a script's `SET` leaves on the session (both checked).
- Outside one: `SET lock_timeout` before the step and `RESET lock_timeout` after it, also when it fails.
  `ExecuteSqlAsync` runs a statement again by itself. For a statement with the keyword `CONCURRENTLY`, the session reads
  `current_setting('lock_timeout')`: when it is still the value the runner set and the script sent no `SET lock_timeout`,
  the statement runs with `0` and the value is set back after it; otherwise the script set its own, and it stays.
- A script may open a transaction with `BEGIN` itself. A statement that failed inside one is not run again, because
  everything before it in that transaction is gone.
- `SqlStatementSplitter` already skips comments, strings and dollar quotes; it also reports the keywords of each statement
  the rules need (`CONCURRENTLY` anywhere outside those; `CALL`, `DO` and `SET` at the start), so nothing matches inside
  a comment or a string.
- `TenantRowPolicyProvisioner.AsOwnerAsync`, `ModuleRoleProvisioner` (its transactions, and dropping a role's objects and
  grants) and `PostgreSqlMigrationSession.DropStreamAsync` run through one helper with the same limit and the same loop.
- The timeout is set after `pg_advisory_lock` was granted: `lock_timeout` applies to advisory locks too.

`Elarion.Sql.Sqlite`: nothing.

## Tests

On PostgreSQL in a container, in `StepLockTimeoutTests`, with a second connection that holds the table. `PauseClock` ends
each pause when the test has acted in it, so the test releases the holder, never a delay. The rules read from a statement's
words are in `SqlStatementSplitterTests`, FR-017 is also in `PostgreSqlTenantRowPolicyTests` and `PostgreSqlModuleRoleTests`,
and FR-018 in `SqliteMigrationRunnerIntegrationTests`.

| Requirement | Test |
|---|---|
| FR-001, FR-002, SC-001 | the regression test: a reader holds the table, the step stops waiting, and a `SELECT` queued behind it is answered while the holder is still open; once per step kind |
| FR-003, FR-004 | the value the step reads from `current_setting('lock_timeout')`, per option value |
| FR-005 | a script with `SET LOCAL`, one with `SET`, each followed by a step that records its setting |
| FR-006 | a runner that waits behind another's migration lock for longer than `StepLockTimeout`, without `LockTimeout` |
| FR-007, FR-008, FR-013 | release in the third pause: one history row, the earlier change to another table rolled back, a scope per run, the warnings; a unit test for the pauses; a step made the victim of a deadlock |
| FR-009, FR-010 | a `no-transaction` script whose first statement is not idempotent; a `DO` block that commits and then times out; a script with its own `BEGIN` |
| FR-011, FR-012 | a syntax error runs once; cancel in a pause, then take the migration lock from another session |
| FR-014 | `CREATE INDEX CONCURRENTLY` behind an open writer for longer than the limit: valid index; with a limit of the script's own, equal to the host's too; the splitter with the word in a comment, a string and a name |
| FR-015, FR-016 | ten runs used up, on the first and on the second statement: history rows, message, and the next start |
| FR-017 | a policy replaced on a held table; an ownership transfer of a held table; a dropped stream with a held table |
| FR-018 | the SQLite runner with `StepLockTimeout` set |

## Documentation

- `docs/capabilities/migrations.mdx`: a section under "Execution model", the option's row beside `LockTimeout`, the
  sentence about one change per script, and the difference on SQLite.
- `CHANGELOG.md`: the new default, what a host sees in the log, and how to get the old behavior (`TimeSpan.Zero`).
- `docs/sql-tier.md` section 2.6 marks the proposal as built.
