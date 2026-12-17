---
type: Research note
title: "Durable work in Oban and Oban Pro: one jobs table, and workflows as graphs of jobs"
description: "How Oban runs background jobs on the PostgreSQL of an Elixir application and what Oban Pro adds: the table and claim statement, crash rescue, uniqueness, concurrency limits, chains, batches, workflows with signals and compensations, operation, testing and the decision table in the documentation, and what Elarion should take from them."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in Oban and Oban Pro: one jobs table, and workflows as graphs of jobs

Scope: Oban, a job library for Elixir that stores its jobs in the application's database, its commercial extension
Oban Pro, and the dashboard Oban Web. It is input for the design of a durable job queue and durable workflows in
Elarion and decides nothing. Notes with the same sections cover [Laravel for
Rust](2026-12-16-laravel-rust-durable-work.md), [Rails](2026-12-16-rails-durable-work.md) and
[River](2026-12-16-river-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the guides, source code and changelog of the open-source
repositories, and the published documentation of Oban Pro, whose source is not public. Nothing was run. Each claim
carries the key of its source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a
conclusion of this note, not a statement of a source. "Could not verify" lists what was looked for and not
confirmed.

Versions read: **Oban** 2.24.3 (2026-12-14), **Oban Pro** 1.8.7 (2026-12-10) [pro-changelog], **Oban Web** 2.13.4
(2026-12-16) [web].

## 1. What it is

- Oban and Oban Web are Apache-2.0 [readme] [web]. Oban runs on PostgreSQL, MySQL and SQLite [readme]; this note
  describes PostgreSQL.
- Oban Pro is commercial: 150 USD a month, or 1,620 USD a year, for one application with unlimited nodes [pricing].
- **What is paid** is the part this research asks about: workflows, chains, batches, signals, limits across nodes,
  rate limits and partitioned queues [pricing] [composition].
- Nothing runs beside the application. Oban starts in the application's supervision tree, so every node can enqueue
  and work [readme].

## 2. Programming model

A worker is a module with `perform/1`; a job is a row built from its arguments [worker]. A workflow is a set of
named jobs with dependencies, inserted together [pro-workflow]. Adapted from both documents:

```elixir
defmodule MyApp.SendInvoice do
  use Oban.Worker, queue: :mail, max_attempts: 5, unique: [period: 60]

  @impl Oban.Worker
  def perform(%Oban.Job{args: %{"invoice_id" => id}}) do
    case MyApp.Mail.send_invoice(id) do
      :ok -> :ok
      {:error, :busy} -> {:snooze, {5, :minutes}}   # later, without using up an attempt
      {:error, :no_address} -> {:cancel, :no_address}
      {:error, reason} -> {:error, reason}          # recorded, then retried
    end
  end
end

%{invoice_id: 7} |> MyApp.SendInvoice.new() |> Oban.insert()

# Oban Pro: named steps with dependencies, results passed on through a context, optional undo
Workflow.new(name: "order")
|> Workflow.put_context(%{order_id: 7})
|> Workflow.add_cascade(:hold, &Inventory.reserve/1, compensate: &Inventory.release/1)
|> Workflow.add_cascade(:charge, &Billing.charge/1, deps: :hold, compensate: &Billing.refund/1)
|> Workflow.add_cascade(:ship, &Shipping.ship/1, deps: :charge)
|> Oban.insert_all()
```

The return value carries the decision: success, retry, cancel or snooze. No exception type has that role [worker].

## 3. Storage and delivery

One table holds every job in every state [migrations]:

| Columns of `oban_jobs` | Use |
| --- | --- |
| `id`, `worker`, `queue`, `args` (jsonb), `meta` (jsonb), `tags` | what to run; Pro keeps batch, chain and workflow data in `meta` |
| `state` | available, scheduled, suspended, executing, retryable, completed, discarded, cancelled |
| `priority`, `attempt`, `max_attempts`, `errors` | order and retries; every failure is appended to `errors` with time and attempt |
| `attempted_by` | node and producer that took the job |
| `inserted_at`, `scheduled_at`, `attempted_at`, `completed_at`, `discarded_at`, `cancelled_at` | one time per transition |

- Indexes: one on (`state`, `queue`, `priority`, `scheduled_at`, `id`) for the claim, GIN indexes on `args` and
  `meta`. A small table `oban_peers` elects a leader. The migrations are numbered, V1 to V14, and the application
  calls them from a migration of its own [migrations].
- **Claim.** A common table expression selects the available rows of a queue by priority, time and id, `LIMIT` the
  free slots, `FOR UPDATE SKIP LOCKED`; an `UPDATE` joined to it sets `executing`, raises `attempt` and records the
  node. The source explains that the expression must be a planner fence, since PostgreSQL could otherwise update
  more rows than the limit [basic-engine].
- **Wake-up.** `LISTEN`/`NOTIFY` by default, sent by the application and no longer by a trigger. The leader moves
  due scheduled and retryable jobs to available every second and notifies the queues [stager] [clustering]. Where
  notifications cannot arrive, as behind a pooler in transaction mode without distributed Erlang, each queue polls
  by itself [clustering].
- **Enqueue in the transaction.** A job is inserted through the application's own repository, alone or as a step of
  an `Ecto.Multi`, so data and job commit or roll back together [readme] [oban-module]. The README lists this first
  among the advantages over tools with a separate store.
- **Crash rescue, open source.** There is no lease and no heartbeat per job. `Oban.Lifeline` moves jobs back that
  have been executing for longer than `rescue_after`, one hour by default. It looks only at the time, so it can
  start a second copy of a job that still runs [lifeline].
- **Crash rescue, Pro.** Pro compares the job with records of the live producers, so it rescues only orphans. It
  discards jobs whose attempts are used up, so that a job that kills its node does not return for ever, and it
  repairs stuck workflows and chains [pro-lifeline].

## 4. Retries, delays, priorities, queues, limits

| Concern | Open source | Pro |
| --- | --- | --- |
| Retries | 20 attempts; exponential backoff with jitter, about 13 days in all; `backoff/1` can read the error [worker] | the same |
| Timeout | none by default; `timeout/1` per worker [worker] | a deadline after which a job is cancelled at its next run, or on request also while it runs [pro-worker] |
| Priority | integer, 0 first [worker] | the same |
| Concurrency | per queue and node [queues] | `global_limit`, `rate_limit`, both also per partition by worker, argument or meta field [pro-engine] |
| Order per key | not available | chain: strict order for a key such as an account; `on_discarded: :hold` stops the rest of the chain [pro-chain] |
| Uniqueness | checked at insert by period (60 seconds), fields, keys and states, with a query under an advisory lock [basic-engine]; the guide calls it prone to races [unique] | a unique index, without locks [pro-engine] |
| Debounce | a unique job in the states `:scheduled` with `replace: [:scheduled_at]` pushes the time forward [unique] | the same |

The guide stresses two points: a unique job restricts what is inserted, not how many run at once, and a conflict
returns the existing job with a flag [unique].

## 5. Long-running jobs

- On shutdown a queue stops taking jobs and waits `shutdown_grace_period`, 15 seconds by default [config]. What
  still runs is an orphan for the rescue [lifeline].
- `Oban.cancel_job` cancels a job in any unfinished state and stops it when it runs [oban-module].
- Open source has no cursor. The recipe for a backfill is a job that enqueues its successor with the last id
  [recipes]. Pro 1.8 made this a feature: `Oban.Pro.Backfill` is a chain of small jobs, each with a page of records
  and a cursor [pro-changelog].
- Progress is not a concept; a recipe broadcasts it from the job over the application's own messaging [recipes]. A
  Pro job can record its result, which other jobs read [pro-worker].

## 6. Multi-step work

All of it is Pro.

- **Model.** A workflow is a graph of ordinary jobs, tied by `workflow_id`, `name` and `deps` in `meta`. Code is
  not replayed. Each step has its own queue, retries and timeout, and steps run in parallel on all nodes
  [pro-workflow].
- **Data between steps.** A cascade step is a function that receives the shared context and the results of the
  steps before it. Other workers fetch recorded results by step name [pro-workflow].
- **Dynamic shape.** `add_many` fans out over a list, sub-workflows nest, a graft attaches a sub-workflow when its
  data is known at run time, and `append` adds jobs to a running workflow [pro-workflow].
- **Failure.** When a step is cancelled, discarded or deleted, the steps that depend on it are cancelled, unless an
  `ignore_*` option says otherwise [pro-workflow].
- **External events.** `await_signal(wait_for: {24, :hours})` inside a job waits 5 seconds in place and then
  snoozes the job; `Workflow.signal(id, :approval, payload)` wakes it. Signals are stored, so one that arrives
  early is consumed later [pro-workflow].
- **Compensation**, new in 1.8. A step names a function that undoes it. After the whole workflow has ended as
  cancelled or discarded, the compensations of the completed steps run as a linked workflow in reverse order, at
  least once, with retries. They must be idempotent [pro-workflow].
- **Unique workflow.** `unique: true` with a name allows one active workflow of that name [pro-workflow].
- **Batch, chain, chunk.** A batch has callbacks for "all completed", "first discarded" and similar events; a chunk
  hands many jobs to one call [composition].

## 7. Deploying a changed version while work is stored

- The worker's module name is in the row. A job whose module no longer exists fails like any other attempt
  [executor], so it retries until the module is back or the attempts are used up (inferred). Pro workers list
  former names in `aliases` [pro-worker].
- The graph is fixed in rows when it is inserted. A deploy changes the code of a step, not the order of a workflow
  in flight, so there are no rules about deterministic code; the price is that a fix to the order does not reach
  stored workflows (inferred).
- The compensation of a step is stored with its job, so a later deploy does not change which function undoes it
  [pro-workflow].

## 8. Operating it

- **Oban Web** is a page inside the application, or a Docker image beside it: live charts, filters by worker,
  queue, arguments and tags, cancel, retry and delete in bulk, queue control, read-only access for some users, and
  a log of who did what. Views of workflows and compensations need Pro [web].
- **From code:** `Oban.retry_job`, `retry_all_jobs`, `cancel_job`, `pause_queue`, `scale_queue` [oban-module]. A
  workflow has `status/1`, `retry_jobs`, `cancel_jobs` and `to_mermaid` [pro-workflow].
- **Retention.** Finished jobs are deleted after 60 seconds by default; the guide advises a longer time, regular
  index rebuilds and vacuum settings for busy tables [maintenance]. Pro keeps rules per queue, worker and state in
  the database and can archive [pro-changelog].
- **Telemetry.** Start, stop and exception events for jobs, engine calls, plugins and leader election [telemetry].

## 9. Testing

- Two modes: `:manual` stores jobs for assertions, `:inline` runs them at once. `perform_job` runs a worker and
  checks its arguments and return value; `assert_enqueued`, `refute_enqueued` and `drain_queue` cover the rest
  [testing].
- Pro names helpers by what they touch: `perform_*` uses no database, `drain_*` runs stored jobs, `run_*` inserts
  and runs, as in `run_workflow` and `run_batch` [pro-testing]. The sandbox transaction of a test also holds its
  jobs (inferred).

## 10. Teaching: which primitive to choose

The composition guide has a "When to use" list for each tool and closes with a decision table: many similar jobs
and code after all of them, a batch; strict order for one resource, a chain; highest throughput, a chunk;
dependencies, shared results, mixed sequence and parallel work, a workflow [composition]. The unique guide explains
what uniqueness is not [unique]. It is the clearest guidance of the four projects (inferred).

## 11. What Elarion should take, what it should not, and why

All of this section is (inferred).

**Take**
- The insert in the caller's transaction as the first selling point, and one table with one row per job.
- The result of a job as a value: done, retry, cancel, snooze. It suits handlers that already return results, and a
  snooze must not cost an attempt.
- Generous retries with growing delays: a broken deploy can be repaired before the job gives up.
- The unique index instead of a lock and a query. Debounce is then "insert, or move the time of the waiting one".
- Order per key and limits across nodes as part of the base. Elixir developers pay for them, which shows the
  demand.
- Compensation declared beside the step, and signals that are stored when they come early.
- The decision table in the documentation.

**Do not take**
- Rescue by elapsed time. A lease with renewal finds a dead worker in a minute and never doubles a healthy job.
- A graph as the only form of multi-step work. It is easy to draw and to run in parallel, but a loop, an `if` on a
  result or a wait needs grafts, flags and snoozes; code with steps states them directly.
- 60 seconds of retention as default: the history is gone before anybody looks.

## Could not verify

- How Pro claims jobs under a global or partitioned limit, and the columns and indexes it adds; the source is not
  public and no statement was read.

## Sources

[readme]: https://github.com/oban-bg/oban/blob/v2.24.3/README.md
[oban-module]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban.ex
[worker]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/worker.ex
[config]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/config.ex
[basic-engine]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/engines/basic.ex
[executor]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/queues/executor.ex
[stager]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/stager.ex
[lifeline]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/lifeline.ex
[telemetry]: https://github.com/oban-bg/oban/blob/v2.24.3/lib/oban/telemetry.ex
[migrations]: https://github.com/oban-bg/oban/tree/v2.24.3/lib/oban/migrations/postgres
[unique]: https://github.com/oban-bg/oban/blob/v2.24.3/guides/learning/unique_jobs.md
[queues]: https://github.com/oban-bg/oban/blob/v2.24.3/guides/learning/defining_queues.md
[clustering]: https://github.com/oban-bg/oban/blob/v2.24.3/guides/learning/clustering.md
[maintenance]: https://github.com/oban-bg/oban/blob/v2.24.3/guides/learning/operational_maintenance.md
[recipes]: https://github.com/oban-bg/oban/tree/v2.24.3/guides/recipes
[testing]: https://github.com/oban-bg/oban/tree/v2.24.3/guides/testing
[web]: https://github.com/oban-bg/oban_web
[pricing]: https://oban.pro/pricing
[composition]: https://oban.pro/docs/pro/composition.html
[pro-workflow]: https://oban.pro/docs/pro/Oban.Pro.Workflow.html
[pro-worker]: https://oban.pro/docs/pro/Oban.Pro.Worker.html
[pro-engine]: https://oban.pro/docs/pro/Oban.Pro.Engine.html
[pro-chain]: https://oban.pro/docs/pro/Oban.Pro.Chain.html
[pro-lifeline]: https://oban.pro/docs/pro/Oban.Pro.Lifeline.html
[pro-testing]: https://oban.pro/docs/pro/Oban.Pro.Testing.html
[pro-changelog]: https://oban.pro/docs/pro/changelog.html
