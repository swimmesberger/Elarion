---
type: Architecture Decision Record
title: "ADR-0264: A migration step waits a short time for a lock and runs again"
description: "On PostgreSQL every step of the migration plan has a lock timeout of two seconds by default (MigrationOptions.StepLockTimeout), longer than the second PostgreSQL needs to cancel an autovacuum and shorter than a command's five; a step that runs out or loses a deadlock is rolled back and runs again after a pause, ten runs in all, then the start fails; statements with CONCURRENTLY wait without limit because a timeout leaves an invalid index; a script overrides with PostgreSQL's own SET. Half a second, no repetition, endless repetition, a directive and settings for the runs rejected."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T21:10:00Z }
status: stable
---
# ADR-0264: A migration step waits a short time for a lock and runs again

- Status: Accepted
- Date: 2026-12-23
- Amends: [ADR-0057](0057-postgresql-sql-migration-runner.md) and [ADR-0081](0081-one-migration-plan.md), which run a
  step once per start and set no limit on its locks
- Related: [ADR-0147](0147-transaction-declaration-and-repeated-runs.md) (the lock timeout and the repeated run of a
  command), [ADR-0025](0025-distributed-scheduler-coordination.md) (the tier the default is for),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (SQLite),
  [the SQL tier](../sql-tier.md) (section 2.6, which proposed this),
  [the migration note](../research/2026-12-06-schema-migration-workflows.md),
  [spec 0106](../../specs/0106-step-lock-timeout.md)

## Context

Elarion migrates at start. In a rolling deployment the first new node changes the schema while the old nodes serve
requests.

`ALTER TABLE` needs a lock that excludes even reads. While a long query or an open transaction holds the table, the
`ALTER TABLE` waits, and PostgreSQL makes every later query on the table wait behind it. One forgotten report turns a
schema change of a millisecond into an outage of that table for as long as the report runs.

The runner sets no `lock_timeout`. `MigrationOptions.LockTimeout` bounds the wait for the migration lock only.

### What was checked

On PostgreSQL 17, on 2026-12-23, with `psql` and with the runner itself:

| Question | Result |
| --- | --- |
| Do the runner's steps wait without limit, with `LockTimeout` at one second? | Yes: a step in a transaction, one without, and an EF Core migration were still waiting after 5.5 s behind an open transaction that had read the table, and so was a plain `SELECT` sent after them. |
| What does a limit of 2 s change for a reader queued behind the `ALTER TABLE`? | It waited 1.9 s in place of 4.5 s, with the other transaction still open. |
| What does a limit do to `CREATE INDEX CONCURRENTLY`? | It ran out while it waited for an older transaction and left an **invalid index**; the same statement then failed with "already exists". |
| Does a waiting `CREATE INDEX CONCURRENTLY` hold up the application? | No: a read and a write of the table took about 1 ms meanwhile. |
| An `ALTER TABLE` on a table that autovacuum is working on? | With 500 ms it failed three times out of three. With 2 s it went through after 1.0 s: PostgreSQL cancels an autovacuum that blocks another session, but only once that session has waited for `deadlock_timeout`, one second by default. |
| Does a script's own `SET LOCAL` or `SET` win over a `SET LOCAL` sent before it? | Yes, both. The plain `SET` stays on the session after the commit. |
| Can a step lose a deadlock to the application before a limit of 2 s runs out? | Yes: it ended with `40P01` after a second. |

### What others do

- [pgroll](https://github.com/xataio/pgroll/tree/448b29ba2215da4619d2eb8ee543957c6acfa95a) sets `lock_timeout` to 500 ms
  by default (`--lock-timeout`) and repeats a statement or a transaction that ends with `55P03` without an end, with
  pauses that grow from one second to one minute. It looks for the invalid index a concurrent build left and drops it.
- [strong_migrations](https://github.com/ankane/strong_migrations/blob/master/README.md) recommends ten seconds, and
  can repeat, as an experimental feature: the whole migration inside a transaction, the statement outside one.
- [squawk](https://squawkhq.com/docs/require-lock-timeout) requires a `lock_timeout` in every file; its example is one
  second.
- PostgreSQL's manual advises against `lock_timeout` in `postgresql.conf`, since it
  [would affect all sessions](https://www.postgresql.org/docs/16/runtime-config-client.html).

## Decision

**Every step has a lock timeout, two seconds by default**, on PostgreSQL, for every kind of step. The value has a lower
and an upper limit:

- Longer than `deadlock_timeout` (one second). Below it, a step never gets a table that autovacuum is working on,
  because PostgreSQL cancels the autovacuum only after that second. A large table can be vacuumed for hours.
- Shorter than the five seconds a command waits by default
  ([ADR-0147](0147-transaction-declaration-and-repeated-runs.md)). A command that queues behind the step waits at most
  about two seconds for it, so it succeeds late and does not answer `concurrency.locked`.

**The option is `MigrationOptions.StepLockTimeout`.** It says whose wait it bounds. `LockTimeout` keeps its name and its
meaning, the wait for the migration lock. `null` sends nothing and zero waits without limit, as in ADR-0147.

**A step that does not get its lock runs again.** The transaction is rolled back, which releases every lock the step
holds, also the ones it did get. Then the runner pauses, so the queued queries run, and starts the step from its
beginning. Ten runs, with pauses of 1, 2, 4, 8 and 16 seconds and then 30 seconds each, last just under three minutes.
Then the start fails, with nothing applied, and the next start tries again.

Running a step again is no new demand on it. The next start already does it after any failure, and the published page
already asks for steps that bear it.

**A deadlock is treated the same.** The database rolled the step back, so repeating it is as safe. It also happens
first: PostgreSQL looks for a deadlock after one second, before the two seconds are over.

**Outside a transaction, the statement is the unit.** Statements before it are committed and are not repeated. When the
runs are used up and no statement of the script completed, nothing is half-applied, so no `failed` row is recorded and
nobody has to resolve one.

**A statement with `CONCURRENTLY` waits without limit.** A limit would harm here: it leaves an invalid index that
somebody has to drop, and the wait it cuts short does not hold up reads or writes.

**A script overrides with PostgreSQL's own statement**, `SET LOCAL lock_timeout = '10s'`, for that script only. An EF Core
migration does it with `migrationBuilder.Sql(…)`.

**The plan's own changes to tables follow the same rules**: the row-level security of tenant-scoped tables, the
ownership of module roles, a dropped stream. They take the same locks on the same live tables.

**SQLite ignores the option**, as it ignores `CommandTimeout`. It has no lock queue that a waiting schema change blocks,
and one process owns the file and serves nothing before its migrations are done. Refusing the option would refuse
every SQLite host, because the option has a default.

## Consequences

- A long query delays a deployment by up to three minutes and then fails it. Before, it blocked the table for as long as
  it ran. During the pauses the application works; in all ten runs together the table is held up for about 20 seconds.
- The runner holds the migration lock during the pauses, so other starting nodes wait behind it, as they do behind a
  long migration. An orchestrator that stops the node earlier does no harm; PostgreSQL rolls the step back.
- The limit is per lock, as PostgreSQL's is. A step that changes several tables holds the first while it waits for the
  next, for up to two seconds each. The published page advises one table per script.
- `lock_timeout` covers row locks too. A long backfill in one transaction that meets a row held for more than two
  seconds is rolled back and starts over. Such a step sets its own `lock_timeout`, or works in batches outside a
  transaction.
- A transactional code step may run several times in one start. Its writes through a connection of its own are not
  rolled back, which the page already warns about.
- A code step's own connections have no limit from the plan.
- A host that set `lock_timeout` on the role or in the connection string gets two seconds instead during a step;
  `StepLockTimeout = null` keeps its value.

The two seconds, the ten runs and the pauses are chosen here as revisable.

## Rejected alternatives

- **No default, only an option.** The application that needs it learns so in an outage.
- **Half a second, as pgroll.** Fails against a running autovacuum every time, as measured. pgroll copes by repeating
  without an end; a start that has to end cannot.
- **Ten seconds, as strong_migrations recommends.** Commands queued behind the step would fail after five.
- **No repetition; the orchestrator restarts the node.** It works, since a failed step leaves nothing behind. But a query
  of ten seconds would fail a deployment, and not every host has something that restarts it.
- **Repeating without an end, as pgroll.** Fine for a tool that a person watches. A host that never becomes ready and
  never fails is harder to notice than one that says which step waits.
- **Settings for the runs and the pauses.** Nobody has asked, and the default covers the tier. The step's own
  `lock_timeout` and the host's option cover the cases known.
- **A directive in the script**, `-- elarion: lock-timeout 10s`, as [the SQL tier](../sql-tier.md) proposed. PostgreSQL has
  the statement already, and it also works in an EF Core migration and a code step.
- **Using `LockTimeout` for both waits.** They need opposite defaults: waiting for another node's migration should take
  as long as that takes, waiting for a table should not.
- **Renaming `LockTimeout` to `MigrationLockTimeout`.** Clearer beside the new option, but it breaks every host that
  sets it, for a name the page can explain.
- **A limit for concurrent statements too, dropping the invalid index before the next run.** The runner would have to
  find out which index a statement was building and drop an object on its own, to cut short a wait that harms nobody.
- **Ending the sessions that hold the lock.** The runner cannot know whether that is a forgotten report or a payment run.
