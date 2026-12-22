---
type: Research note
title: "Absurd: durable tasks in one PostgreSQL SQL file"
description: "How Absurd keeps tasks, runs, checkpoints, events and waits in PostgreSQL functions: steps keyed by name only, leases swept by the workers themselves, claim tokens, first-write-wins events that may arrive early, and what it leaves out."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---

# Absurd: durable tasks in one PostgreSQL SQL file

Scope: input for designing durable multi-step workflows and a durable job queue in Elarion, which runs on one to
ten nodes and the one PostgreSQL the application already has. Absurd has the smallest design of the projects read
for this, and all of its logic is in SQL, so this note describes the SQL file itself. The companion notes cover
[DBOS](2026-12-16-dbos-durable-work.md), [Restate](2026-12-16-restate-durable-work.md) and
[Inngest](2026-12-16-inngest-durable-work.md).

Method: primary sources only, all read on 2026-12-16: `sql/absurd.sql` in full, the TypeScript and Python SDKs, the
tests, the documentation, and two posts by the author, Armin Ronacher. Each claim carries the key of its source;
the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note. Three
behaviours were also tried against PostgreSQL 17 with the SQL file of `main`, in a throwaway container; those
sentences say "run for this note".

Versions read: `main` at commit 126533a (2026-12-12). The latest release is 0.5.1 (2026-10-20) [absurd-changelog].
Claim tokens and the Go `SpawnTx` are on `main` and not yet released [absurd-changelog].

## 1. What it is

- One SQL file of about 3,300 lines that creates a schema `absurd` with functions, plus thin SDKs that call them
  [absurd-sql] [absurd-readme]. License Apache-2.0 [absurd-license].
- SDKs: TypeScript, Python and Go, all called experimental by the project [absurd-readme]. **No .NET SDK.** Since
  each operation is a SQL function, another language needs only a driver and the replay loop (inferred).
- Beside the application only PostgreSQL is needed: no server, no coordinator and **no extension**; `pg_cron` is
  optional [absurd-readme] [absurd-cron].
- Workers pull; nothing pushes work to them [absurd-concepts].

## 2. Programming model

A *task* is registered by name and consists of steps. The context object has the durable operations:

```ts
app.registerTask({ name: "fulfil-order" }, async (params, ctx) => {
  const payment = await ctx.step("charge", () => charge(params.orderId));
  await ctx.sleepFor("cooling-off", 3600);                      // seconds
  const approval = await ctx.awaitEvent(`approved:${params.orderId}`, { timeout: 86400 });
  await ctx.step("ship", () => ship(params.orderId, payment, approval));
});

await app.spawn("fulfil-order", { orderId: 42 });
await app.emitEvent("approved:42", { by: "kim" });
```

Code between steps runs again on every resume and need not be deterministic, as long as the step names still line
up [absurd-concepts]. `beginStep` and `completeStep` split a step for code that does not fit in one callback
[absurd-ts-src].

## 3. Storage and execution

**Tables.** `absurd.queues` holds one row per queue with its storage mode and cleanup policy. Each queue then has
its own set of tables, created with dynamic SQL [absurd-sql]:

| Table | Key and the columns that matter |
| --- | --- |
| `t_<queue>` tasks | `task_id` PK; `task_name`, `params`, `headers`, `retry_strategy`, `max_attempts`, `cancellation`, `state`, `attempts`, `last_attempt_run`, `completed_payload`, `idempotency_key` UNIQUE |
| `r_<queue>` runs | `run_id` PK; `task_id`, `attempt`, `state`, `claimed_by`, `claim_token`, `claim_expires_at`, `available_at`, `wake_event`, `event_payload`, `result`, `failure_reason` |
| `c_<queue>` checkpoints | PK (`task_id`, `checkpoint_name`); `state` jsonb, `owner_run_id`, `updated_at` |
| `e_<queue>` events | `event_name` PK; `payload`, `emitted_at` |
| `w_<queue>` waits | PK (`run_id`, `step_name`); `task_id`, `event_name`, `timeout_at` |

- A *task* is the logical job, a *run* is one attempt. States of both: `pending`, `running`, `sleeping`,
  `completed`, `failed`, `cancelled` [absurd-sql].
- Checkpoints belong to the task, so every later run sees them. A failure inserts a new run row; a sleep or a wait
  continues on the same row [absurd-sql].
- Indexes: runs on (`state`, `available_at`) and on `task_id`, and a partial one on `claim_expires_at` for running
  rows [absurd-sql].
- Since 0.4.0 a queue can be partitioned by week; an extra table `i_<queue>` then keeps idempotency keys unique
  [absurd-storage] [absurd-sql].

**Claim** is one function, `claim_task`, that does three things in each call [absurd-sql]:

1. cancels tasks that are past their maximum delay or duration;
2. sweeps runs whose lease has expired, at most as many as it was asked to claim, by failing them with the reason
   `$ClaimTimeout`;
3. takes due `pending` and `sleeping` runs, in order of `available_at`, with `FOR UPDATE SKIP LOCKED`, and sets
   `claimed_by`, a new random `claim_token` and `claim_expires_at`.

**Recovery is therefore done by any worker that polls.** There is no reaper process and no registry of workers. A
crash costs one attempt and the retry delay [absurd-sql].

**Lease.** The SDK default is 120 seconds. Every checkpoint extends it, and so does an explicit `ctx.heartbeat()`;
there is **no heartbeat in the background** [absurd-ts-src]. A worker that overruns its lease warns, and at twice
the lease ends its own process, unless that is switched off [absurd-ts-src].

**Fencing.** Completing, failing, suspending, checkpointing and extending all compare the claim token under a row
lock, and a mismatch raises a dedicated SQLSTATE (`AB004`) [absurd-sql] [absurd-test-claim]. An expired lease alone
does not revoke a run; being swept does [absurd-sql].

**Polling only**, every 0.25 seconds by default; the file contains no LISTEN/NOTIFY [absurd-ts-src] [absurd-sql].

## 4. Step identity and determinism

- **The key is the name alone.** A name used again in the same execution gets a suffix: `charge`, `charge#2`,
  `charge#3`, counted by the SDK in memory [absurd-ts-src].
- **Nothing is checked on replay.** Checkpoints are loaded by task and looked up by name; there is no ordinal and
  no comparison of order or arguments [absurd-ts-src] [absurd-sql].
- Adding, removing or moving a step is therefore tolerated; a renamed step runs again, and a removed one leaves an
  ignored row (inferred). The weak spot is a name repeated in a loop over data whose order changes: `#2` then means
  another item, and no error says so (inferred).

## 5. Retries, timeouts, cancellation, compensation

- **Only the task is retried, never a step.** An error ends the run, a new run starts after the delay, and finished
  steps are skipped [absurd-concepts].
- Strategies: none, fixed, exponential (base 30 seconds, factor 2), capped at one day [absurd-sql]. The SDK default
  is 5 attempts; in SQL a null maximum means no limit [absurd-ts-src] [absurd-sql].
- A task can be cancelled automatically by `max_duration`, since its first start, and `max_delay`, while it has not
  started [absurd-sql]. The concepts page describes `max_delay` differently, as time without a checkpoint
  [absurd-concepts].
- A running task notices its cancellation at the next checkpoint or heartbeat [absurd-sql].
- There is no compensation or saga feature in the SQL, the SDKs or the documentation read.
- A worker that claims a task name it does not know puts it back for 15 to 30 seconds instead of failing it, which
  helps during a deploy [absurd-ts-src] [absurd-deploy].

## 6. Waiting

- **Sleep** stores the absolute wake time as a checkpoint, sets the run to `sleeping` with `available_at`, and ends
  the execution. The worker slot is free while it sleeps [absurd-ts-src].
- **Events** are named strings, global within a queue, and immutable: **the first emit wins** and later ones are
  ignored [absurd-sql] [absurd-concepts]. Correlation is part of the name (`approved:42`).
- **An early event is kept.** `await_event` first looks in the event table and returns at once if the row is there
  [absurd-sql]. Run for this note: with two emits before the wait, the wait returned the first payload immediately.
- The race between a wait and an emit is closed by a lock: `await_event` inserts a placeholder row for the event if
  none exists and locks it before it registers the wait [absurd-sql] [absurd-test-events].
- `emit_event` writes the payload as the checkpoint of every waiting run and makes them `pending`, so one event can
  wake many tasks [absurd-sql].
- **A timeout is not remembered.** It raises `TimeoutError`, and no checkpoint is written. Run for this note: after
  a timed-out wait and a later sleep, the same wait suspended again with a new timeout. Replayed code can thus take
  another branch than the first time (inferred).
- Events are removed by the same cleanup as tasks, so an event that is very early can be gone before its wait
  (inferred from [absurd-cleanup]).
- Waiting for another task's result polls, holds the slot, and must target another queue, to avoid a deadlock
  [absurd-ts-src]. Approval is an event.

## 7. Versioning running workflows on deploy

There is no mechanism, only advice: keep changes additive; give a step whose meaning changed a new name
(`process-payment:v2`); accept the old result shape; use a new task name for a rewrite; deploy workers before
producers; avoid very long workflows [absurd-changes] [absurd-deploy]. Old tasks continue on new code (inferred).

## 8. Queues

| Feature | Absurd |
| --- | --- |
| Concurrency | per worker process only; no limit across processes |
| Rate limit, priority, per key, debounce | none; the order is `available_at` |
| De-duplication | `idempotency_key`, unique as long as the task row exists, finished tasks included; a repeated spawn returns the existing task with `created = false` |
| Cron | none built in; one idempotency key per slot, or `pg_cron` |

From [absurd-sql], [absurd-ts-src] and [absurd-cron]. Separate queues are separate tables, which isolates one
workload from another [absurd-storage].

## 9. Transactions

- **Start in the application's transaction: yes**, because spawning is a function call on a connection. TypeScript
  has `bindToConnection`, Go `SpawnTx` (unreleased) [absurd-ts-docs] [absurd-changelog]. Run for this note: a spawn
  in a transaction that rolled back left no task. Emitting an event can join in the same way.
- **Step and data together: not by default.** The SDK runs the step and writes the checkpoint in a separate
  statement afterwards, so a crash in between repeats the step [absurd-ts-src]. The SQL function would allow both
  in one transaction on one connection, but the SDK has no call for it (inferred).

## 10. Operating and testing

- `absurdctl` installs and migrates the schema and lists, dumps, spawns, cancels and retries tasks. `Habitat` is a
  separate web UI in Go, without authentication of its own [absurd-ctl] [absurd-habitat].
- A failed task can be retried in place, keeping its checkpoints, or as a new task. There is no resume from a
  chosen step [absurd-sql] [absurd-ctl].
- Cleanup is a function with a per-queue age (30 days) and a limit per call (1,000); somebody must schedule it
  [absurd-cleanup] [absurd-sql]. Weekly partitions can be detached instead of deleted [absurd-storage].
- Telemetry: hooks around spawn and execution plus task headers can carry a trace context; OpenTelemetry itself is
  not built in [absurd-ts-docs].
- For tests, every SQL function reads the time from `absurd.current_time()`, which a session setting can replace
  [absurd-sql] [absurd-conftest]. A test moves the clock instead of waiting.

## 11. What production use taught its author

From the post of April 2026, about five months after the announcement [absurd-prod] [absurd-ann]:

- The core model held. Changes went into claim handling, a watchdog that ends broken workers, deadlocks, leases and
  event races.
- Two additions proved necessary: steps split into begin and complete, and reading a task's result.
- Cron stays simple: the scheduler only spawns, with a key that removes duplicates.
- The command that dumps one task with its state and history proved valuable when a task is stuck.
- Missing at that time: a built-in scheduler, push, and partitioning (since added).
- He contrasts about 1,400 lines of TypeScript SDK with about 170,000 for Temporal's Python SDK.

## 12. What Elarion should take, and what not

All inferred.

Take:

- The split into task, run, checkpoint, event and wait. It answers "which attempt" and "why did it fail" without a
  log.
- Recovery inside the claim. It needs no extra process and no node identity, and it is correct on one node and on
  ten.
- The claim token, checked under the row lock by every write of a run.
- Suspending by ending the execution, so waits cost a row and no memory.
- First-write-wins events that may arrive early, with the placeholder row that closes the race. It is the safest
  answer found in the four projects to "the approval came before the wait".
- A clock that tests can set, and putting back an unknown task name during a rolling deploy.

Do not take:

- The name as the only identity with no check. Keep names as keys, but record the order as well, report duplicate
  constant names at compile time, and require a key for steps in a loop.
- Forgetting a timeout. Record it as the result of the wait.
- The checkpoint apart from the step's writes. Elarion's unit of work can commit both.
- No background heartbeat. A handler that is slow but healthy should not lose its lease.
- Tables per queue with dynamic SQL. Elarion generates its SQL and schema at build time, and one set of tables with
  a queue column is enough at this scale.
- The missing flow control: a concurrency limit across nodes and a limit per key are ordinary needs.

## Could not verify

- Which meaning of `max_delay` is intended; the SQL and the concepts page disagree, and this note follows the SQL.
- Throughput: no published figures were found, and none were measured.
- Whether a retry after a timed-out wait waits again. The experiment showed it after a sleep; for a retry it is
  inferred.
- How many installations run it in production beyond the author's own account.

## Sources

All accessed 2026-12-16.

[absurd-sql]: https://github.com/earendil-works/absurd/blob/main/sql/absurd.sql
[absurd-readme]: https://github.com/earendil-works/absurd/blob/main/README.md
[absurd-changelog]: https://github.com/earendil-works/absurd/blob/main/CHANGELOG.md
[absurd-license]: https://github.com/earendil-works/absurd/blob/main/LICENSE
[absurd-concepts]: https://github.com/earendil-works/absurd/blob/main/docs/concepts.md
[absurd-storage]: https://github.com/earendil-works/absurd/blob/main/docs/storage.md
[absurd-cleanup]: https://github.com/earendil-works/absurd/blob/main/docs/cleanup.md
[absurd-changes]: https://github.com/earendil-works/absurd/blob/main/docs/patterns/living-with-code-changes.md
[absurd-deploy]: https://github.com/earendil-works/absurd/blob/main/docs/patterns/deployments.md
[absurd-cron]: https://github.com/earendil-works/absurd/blob/main/docs/patterns/cron.md
[absurd-ts-docs]: https://github.com/earendil-works/absurd/blob/main/docs/sdks/typescript.md
[absurd-ts-src]: https://github.com/earendil-works/absurd/blob/main/sdks/typescript/src/index.ts
[absurd-ctl]: https://github.com/earendil-works/absurd/blob/main/docs/tools/absurdctl.md
[absurd-habitat]: https://github.com/earendil-works/absurd/blob/main/docs/tools/habitat.md
[absurd-test-events]: https://github.com/earendil-works/absurd/blob/main/tests/test_events.py
[absurd-test-claim]: https://github.com/earendil-works/absurd/blob/main/tests/test_claim_tokens.py
[absurd-conftest]: https://github.com/earendil-works/absurd/blob/main/tests/conftest.py
[absurd-ann]: https://lucumr.pocoo.org/2025/11/3/absurd-workflows/
[absurd-prod]: https://lucumr.pocoo.org/2026/4/4/absurd-in-production/
