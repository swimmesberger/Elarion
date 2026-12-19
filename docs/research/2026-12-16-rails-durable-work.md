---
type: Research note
title: "Durable work in Rails 8.1: Active Job, continuations, Solid Queue and Mission Control"
description: "How Rails 8.1 stores and runs background jobs on the application's SQL database: Active Job and its continuations, the tables and claim of Solid Queue, crash handling, concurrency controls, batches, the Mission Control dashboard and the test helpers, and what Elarion should take from them."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in Rails 8.1: Active Job, continuations, Solid Queue and Mission Control

Scope: the job framework of Rails (Active Job with its continuations), its default SQL backend (Solid Queue) and
the dashboard (Mission Control Jobs). It is input for the design of a durable job queue and durable workflows in
Elarion and decides nothing. Three notes with the same sections cover [Laravel for
Rust](2026-12-16-laravel-rust-durable-work.md), [Oban](2026-12-16-oban-durable-work.md) and
[River](2026-12-16-river-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the Rails guides and source code, and the README and source
code of the two gems. Nothing was run. Each claim carries the key of its source; the keys resolve to the URLs under
Sources. A sentence marked "(inferred)" is a conclusion of this note, not a statement of a source. "Could not
verify" lists what was looked for and not confirmed.

Versions read: **Rails** 8.1.4.1 (tag of 2026-11-03; continuations are new in 8.1 [aj-changelog]), **Solid Queue**
1.7.2 (2026-11-03) [sq-releases], **Mission Control Jobs** 1.3.1 on `main`.

## 1. What it is

- Active Job is the interface: job classes, enqueueing, retries, continuations, test helpers. A backend stores and
  runs the jobs [guide]. Solid Queue is the default backend of a new Rails application and works on PostgreSQL,
  MySQL and SQLite [guide] [sq-readme]. All three projects are MIT licensed and nothing is paid [rails-license]
  [sq-license] [mc-license].
- Beside the web process runs `bin/jobs`: a supervisor that starts workers (run jobs), dispatchers (move due jobs)
  and a scheduler (recurring jobs), each as a forked process or as a thread in async mode. A Puma plugin can start
  the supervisor inside the web server for a small deployment [sq-readme].
- The tables live in a separate database, `queue`, by default; the README also describes how to keep them in the
  application's database [sq-readme].

## 2. Programming model

A job is a class with `perform`; a long job declares steps. Adapted from the guide [guide]:

```ruby
class ProcessImportJob < ApplicationJob
  include ActiveJob::Continuable
  queue_as :imports
  retry_on Net::OpenTimeout, wait: 30.seconds, attempts: 10

  def perform(import_id)
    @import = Import.find(import_id)                  # code outside steps runs on every execution

    step(:validate) { @import.validate! }
    step(:process) do |step|
      @import.records.find_each(start: step.cursor) do |record|
        record.process
        step.advance! from: record.id                 # checkpoint: stop here if the worker is stopping
      end
    end
    step(:finalize) { @import.finalize! }
  end
end

ProcessImportJob.set(wait: 1.hour).perform_later(import.id)
```

- Model objects may be passed as arguments. They are stored as a global id and loaded again; a deleted record
  raises `DeserializationError`, which a job can discard [guide].
- `perform_all_later` enqueues many jobs with one insert where the backend supports it [guide].

## 3. Storage and delivery

`solid_queue_jobs` holds the job; a second row in a small table per state says where it stands. Workers therefore
read a table that holds only ready jobs [sq-schema].

| Table | Columns that matter |
| --- | --- |
| `solid_queue_jobs` | `queue_name`, `class_name`, `arguments`, `priority`, `active_job_id`, `scheduled_at`, `finished_at`, `concurrency_key`, `batch_id` |
| `..._ready_executions` | `job_id` (unique), `queue_name`, `priority`; index on (`queue_name`, `priority`, `job_id`) |
| `..._scheduled_executions` | `job_id`, `scheduled_at`, `priority` |
| `..._claimed_executions` | `job_id` (unique), `process_id` |
| `..._blocked_executions`, `..._semaphores` | `concurrency_key` and `expires_at`; `key` (unique), `value`, `expires_at` |
| `..._failed_executions` | `job_id`, `error` |
| `..._processes` | `kind`, `last_heartbeat_at`, `supervisor_id`, `pid`, `hostname` |
| `..._recurring_executions` | unique on (`task_key`, `run_at`), so a recurring task is enqueued once per time |
| `..._batches`, `..._batch_executions`, `..._pauses`, `..._recurring_tasks` | batches, paused queues and recurring tasks |

- **Claim.** `SELECT job_id ... ORDER BY priority, job_id LIMIT n FOR UPDATE SKIP LOCKED` on the ready table; in
  the same short transaction the worker inserts the claimed rows and deletes the ready rows [sq-ready].
- **Wake-up.** Polling only: workers every 0.1 seconds, dispatchers every second, both configurable [sq-readme].
- **Liveness is per process, not per job.** Each process writes a heartbeat every 60 seconds; after 5 minutes
  without one it counts as dead. A single stuck job stays claimed as long as its process lives [sq-readme].
- **Crashed work is not retried.** The jobs of a dead process are marked failed with `ProcessPrunedError` or
  `ProcessExitError`, because the job itself may have killed the process. `retry_on` does not see these errors; an
  operator retries them, or the application subscribes to the event and decides [sq-readme].
- **Ordered shutdown** is different: after `shutdown_timeout` (5 seconds by default) the supervisor stops the
  workers and the jobs in flight go back to the queue [sq-readme].
- **Transaction.** With one shared database, an enqueue is part of the application's transaction. The README calls
  this powerful but sharp, since the code then depends on it silently. It recommends either the separate database
  or `enqueue_after_transaction_commit = true`, which waits for the commit [sq-readme]. With the second choice a
  crash after the commit loses the job (inferred).

## 4. Retries, delays, priorities, queues, limits

| Concern | What exists |
| --- | --- |
| Retries | None by default. `retry_on Error` gives 5 attempts with 3 seconds between them unless told otherwise; `discard_on Error` drops the job [guide] |
| Delay | `set(wait:)` and `set(wait_until:)` [guide] |
| Priority | An integer, smaller first, default 0. The order of queues wins over the priority; the README advises to use one or the other [sq-readme] |
| Queues | Lists and prefixes (`mailers*`) per worker, with threads (or fibers) and process counts; queues can be paused [sq-readme] |
| Limit per key | `limits_concurrency to: 1, key: ->(contact) { contact.account }, duration: 5.minutes, on_conflict: :block` [sq-readme] |
| Uniqueness | Only as `on_conflict: :discard` of the same limit: a job is dropped when the slot for its key is taken [sq-readme] |
| Debounce | Not found in the guide or the README |
| Recurring | `config/recurring.yml`, or tasks added at run time [sq-readme] |

The concurrency limit is a semaphore with an expiry, taken when the job is enqueued. `duration` (3 minutes by
default) is a safety net, so a job that runs longer can overlap with the next one. Blocked jobs are released by
priority, not in the order of arrival. The README warns that the control is expensive, that it defeats bulk
enqueueing, and that a small worker pool is the better throttle [sq-readme].

## 5. Long-running jobs

Continuations answer one question: how does a long job survive a deploy that gives it a few seconds to stop
[guide]?

- A checkpoint is taken before each step except the first, and where the code calls `checkpoint!`, `set!` or
  `advance!` [aj-continuable] [aj-continuation].
- At a checkpoint the job asks the adapter whether the worker is stopping. If so, it raises an interrupt, and
  Active Job enqueues the job again with the completed steps and the cursor of the current step in the job's data
  [aj-continuation].
- Progress is therefore stored when the job is interrupted or fails, not at each checkpoint. A killed process loses
  the progress made since its last stored state (inferred from the source).
- A job that advanced and then failed is resumed automatically; `max_resumptions` limits how often, and
  `resume_options` sets the wait, 5 seconds by default [aj-continuation].
- `isolated: true` gives a step an execution of its own [aj-continuation].
- Solid Queue cannot cancel a running job: discarding a claimed job raises an error [sq-claimed]. The documents
  show no progress value for one job.

## 6. Multi-step work

- **There is no workflow primitive.** No dependency graph, no wait for an external event, no durable sleep inside a
  job and no compensation were found in the guide, the continuation source or the README. Steps of a continuation
  run in order inside one job and store names and a cursor, not results [aj-continuation].
- **Batches** came with Solid Queue 1.7.0 in August 2026 [sq-releases]. `SolidQueue::Batch.enqueue(on_finish:,
  on_success:, on_failure:)` groups jobs and enqueues an ordinary job as callback; jobs can add jobs to their
  batch, the batch row has counters for progress, and a dispatcher sweeps batches that got stuck [sq-readme].
- No chain was found. A job that enqueues the next one, or a batch callback, takes its place (inferred).

## 7. Deploying a changed version while work is stored

- The class name is stored. A worker without that class marks the job failed, and it can be retried once the class
  is back [sq-readme] [sq-releases].
- Arguments are positional values in JSON. The guide states no rule for changing the signature of `perform` with
  jobs stored.
- A continuation stores the names of completed steps [aj-continuation]. A renamed step therefore runs again
  (inferred); the guide has no section on changing steps.
- `bin/jobs check` validates the configuration before a deploy [sq-readme].

## 8. Operating it

- **Mission Control Jobs** is an engine mounted in the application. It lists queues, workers and jobs by status,
  filters by queue and class, retries and discards failed jobs one by one or in bulk, and pauses queues. HTTP basic
  authentication is on and closed until credentials are set; an application can use its own controller class
  instead [mc-readme].
- The same queries exist in the console: `ActiveJob.jobs.failed.where(job_class_name: "SomeJob").retry_all`.
  `filter_arguments` hides chosen arguments in the pages [mc-readme].
- Finished jobs are kept for one day; a recurring task that deletes them is generated with the installation. Failed
  jobs stay until somebody retries or discards them [sq-readme].
- Solid Queue and Active Job emit events through the notification system of Rails, for polling, claiming, releasing
  and failing jobs as well as for step start, interrupt and resume [sq-readme] [aj-changelog].

## 9. Testing

- The test adapter stores enqueued jobs and runs none until `perform_enqueued_jobs`. Assertions:
  `assert_enqueued_with`, `assert_enqueued_jobs`, `assert_performed_jobs` [testing].
- `ActiveJob::Continuation::TestHelper` has `interrupt_job_during_step(Job, :process, cursor: 42)` and
  `interrupt_job_after_step(Job, :validate)`, so a test proves that the job resumes at the right place [aj-helper].

## 10. Teaching: which primitive to choose

- One guide covers all of it, from "create a job" to continuations. It introduces continuations by their purpose:
  long jobs that a deploy would interrupt [guide].
- The README argues against its own features where they are often misused: concurrency limits as throttling,
  numeric priorities together with queue order, and silent reliance on a shared transaction [sq-readme]. No page
  that compares the choices was found.

## 11. What Elarion should take, what it should not, and why

All of this section is (inferred).

**Take**
- The continuation as the answer for one long loop: a cursor, a checkpoint, a "please stop" signal from the host,
  and a resume without counting a failure. It is far smaller than a workflow, and most long jobs need only this.
- The test helpers that interrupt a job at a step and cursor.
- The warning style: say next to a feature when not to use it.
- A list of failed jobs with their arguments hidden on request, retry in bulk, and a query API behind it.
- The unique index on task and time for recurring work.

**Do not take**
- The separate database as default. Elarion wants the job in the caller's unit of work; that is the reason to keep
  the queue in PostgreSQL at all.
- Failing the jobs of a crashed process without a retry. A lease and an attempt count answer the same fear: a job
  that kills its worker uses up its attempts and stops.
- A table per state. It suits three database engines; on PostgreSQL a partial index over live rows gives the same
  small scan with one row per job.
- Polling every 0.1 seconds, when `NOTIFY` is available.
- Progress that is stored only on an orderly stop. A checkpoint written in the job's own transaction also survives
  a kill.

## Could not verify

- What happens to an interrupted continuation when its steps were renamed or reordered by the deploy; no document
  describes it.
- Whether a workflow or chain feature is planned; no statement was found in the files read.

## Sources

[guide]: https://github.com/rails/rails/blob/v8.1.4.1/guides/source/active_job_basics.md
[testing]: https://github.com/rails/rails/blob/v8.1.4.1/guides/source/testing.md
[aj-continuation]: https://github.com/rails/rails/blob/v8.1.4.1/activejob/lib/active_job/continuation.rb
[aj-continuable]: https://github.com/rails/rails/blob/v8.1.4.1/activejob/lib/active_job/continuable.rb
[aj-helper]: https://github.com/rails/rails/blob/v8.1.4.1/activejob/lib/active_job/continuation/test_helper.rb
[aj-changelog]: https://github.com/rails/rails/blob/v8.1.4.1/activejob/CHANGELOG.md
[sq-readme]: https://github.com/rails/solid_queue/blob/v1.7.2/README.md
[rails-license]: https://github.com/rails/rails/blob/v8.1.4.1/MIT-LICENSE
[mc-license]: https://github.com/rails/mission_control-jobs/blob/main/MIT-LICENSE
[sq-license]: https://github.com/rails/solid_queue/blob/v1.7.2/MIT-LICENSE
[sq-releases]: https://github.com/rails/solid_queue/releases
[sq-schema]: https://github.com/rails/solid_queue/blob/v1.7.2/lib/generators/solid_queue/install/templates/db/queue_schema.rb
[sq-ready]: https://github.com/rails/solid_queue/blob/v1.7.2/app/models/solid_queue/ready_execution.rb
[sq-claimed]: https://github.com/rails/solid_queue/blob/v1.7.2/app/models/solid_queue/claimed_execution.rb
[mc-readme]: https://github.com/rails/mission_control-jobs/blob/main/README.md
