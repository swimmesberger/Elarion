---
type: Research note
title: "Durable work in River: transactional jobs on PostgreSQL, resumable steps and a paid workflow graph"
description: "How River runs jobs on the application's PostgreSQL from Go and four other languages: table, claim, notification and rescue, uniqueness by index, resumable steps with transactional checkpoints, and what River Pro adds with workflows, signals, timers, sequences and concurrency limits, and what Elarion should take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in River: transactional jobs on PostgreSQL, resumable steps and a paid workflow graph

Scope: River, a job queue for Go and other languages that stores jobs in the application's PostgreSQL, its
commercial extension River Pro, and River UI. It is input for the design of a durable job queue and durable
workflows in Elarion and decides nothing. Notes with the same sections cover [Laravel for
Rust](2026-12-16-laravel-rust-durable-work.md), [Rails](2026-12-16-rails-durable-work.md) and
[Oban](2026-12-16-oban-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the official documentation, the source code and changelog of
the open-source repositories, and the published documentation of River Pro, whose source is not public. Nothing was
run. Each claim carries the key of its source; the keys resolve to the URLs under Sources. A sentence marked
"(inferred)" is a conclusion of this note, not a statement of a source. "Could not verify" lists what was looked
for and not confirmed.

Versions read: **River for Go** 0.51.2 (2026-11-09) [changelog]; **River Pro for Go** 0.34.0 (2026-11-22)
[pro-changelog]; **River UI** 0.23.0 (2026-11-22) [ui-changelog]. The major version is still 0, and minor versions
contain breaking changes [changelog]. Where the languages differ, this note describes Go.

## 1. What it is

- River is licensed under the Mozilla Public License 2.0 [license]. It runs on PostgreSQL and, with fewer features,
  on SQLite, and has clients for Go, Java, JavaScript/TypeScript, Ruby and Rust that share the tables, so one
  language can enqueue what another one works [readme].
- River Pro is commercial: 125 USD a month for up to 20 developers, and an enterprise plan on request [pricing].
- **What is paid:** workflows, concurrency limits, sequences, batching, a dead letter table, durable periodic jobs,
  encrypted and ephemeral jobs, retention per queue [pricing].
- Nothing runs beside the application. A client inside the process enqueues, works or both; one client per database
  leads and does the maintenance [leader]. River UI is an optional process or a Go handler inside the application
  [ui].

## 2. Programming model

A job is a struct for the arguments with a stable `Kind`, and a worker for that struct [jobs]. Adapted from the
documentation [jobs] [resumable] [workflows]:

```go
type ImportArgs struct { ImportID int64 `json:"import_id"` }
func (ImportArgs) Kind() string { return "import" }

type ImportWorker struct { river.WorkerDefaults[ImportArgs] }

func (w *ImportWorker) Work(ctx context.Context, job *river.Job[ImportArgs]) error {
    river.ResumableStep(ctx, "download", nil, func(ctx context.Context) error { return w.download(ctx, job.Args) })
    river.ResumableStep(ctx, "load", nil, func(ctx context.Context) error { return w.load(ctx, job.Args) })
    return nil
}

_, err = client.InsertTx(ctx, tx, ImportArgs{ImportID: 7}, nil)   // the job commits with tx

// River Pro: a graph of jobs
wf := client.NewWorkflow(&riverpro.WorkflowOpts{Name: "order"})
charge := wf.Add("charge", ChargeArgs{OrderID: 7}, nil, nil)
wf.Add("ship", ShipArgs{OrderID: 7}, nil, &riverpro.WorkflowTaskOpts{Deps: []string{charge.Name}})
prepared, err := wf.PrepareTx(ctx, tx)
_, err = client.InsertManyTx(ctx, tx, prepared.Jobs)
```

A worker returns an error to be retried, `river.JobSnooze(duration)` to run later without using up an attempt, or
`river.JobCancel(err)` to stop for good [snooze] [cancel].

## 3. Storage and delivery

| Table | Columns that matter |
| --- | --- |
| `river_job` | `kind`, `args` (jsonb), `state`, `queue`, `priority` (1 to 4), `attempt`, `max_attempts`, `scheduled_at`, `attempted_at`, `attempted_by`, `finalized_at`, `errors`, `metadata` (jsonb), `tags`, `unique_key`, `unique_states` |
| `river_queue` | `name`, `paused_at`, `metadata` |
| `river_leader` | the current leader and when its term ends; an unlogged table |
| `river_migration` | applied version per migration line, `main` or `pro` |

The states are available, pending, scheduled, running, retryable, completed, cancelled and discarded
[migrations-sql]. A partial unique index on `unique_key` covers the rows whose state is in the bit mask
`unique_states` [migrations-sql].

- **Claim.** A common table expression selects the available, due rows of a queue by priority, time and id, `LIMIT`
  the free slots, `FOR UPDATE SKIP LOCKED`; the `UPDATE` sets `running`, raises `attempt` and appends the client to
  `attempted_by` [river-job-sql].
- **Wake-up.** An insert sends a notification in its transaction, no more than once per queue and cooldown (100
  ms); clients also poll every second [client]. Clients that cannot listen, as behind PgBouncer in transaction
  mode, can run on polling alone [client] [pgbouncer]. A lost notification for a pause or a cancel was a bug until
  0.51; clients now also check once a minute [changelog].
- **Enqueue in the transaction** is the reason the project gives for its existence: `InsertTx` makes the job
  visible on commit and removes it on rollback [transactional].
- **Complete in the transaction.** `JobCompleteTx` marks the job completed together with the worker's own writes.
  After that commit the job never runs again [completion].
- **Crash rescue, open source.** There is no lease and no heartbeat. A leader looks every 30 seconds for jobs that
  have been running for longer than `RescueStuckJobsAfter`, about an hour by default, and retries or discards them
  [rescuer] [client]. The setting must exceed the longest job, or a healthy job runs twice [client].
- **Crash rescue, Pro.** "Active job rescue" retries a job soon after the client that ran it is known to be gone
  [pro-changelog].

## 4. Retries, delays, priorities, queues, limits

| Concern | Open source | Pro |
| --- | --- | --- |
| Retries | 25 attempts, delay `attempt^4` seconds with 10% jitter, so about three weeks; policy per client or worker [retries] | the same |
| Timeout | 1 minute by default, per client or worker [reliable] | the same |
| Priority | 1 to 4, 1 first [migrations-sql] | the same |
| Concurrency | workers per queue and client [jobs] | global and local limits per queue, also per partition by argument fields or kind [limits] |
| Order per key | not available | sequence: one at a time in order of insertion per key; a cancelled or discarded job halts it unless told otherwise [sequences] |
| Uniqueness | by arguments (all or tagged fields), period, queue and state, enforced by the index; the insert returns the existing job and `UniqueSkippedAsDuplicate` [unique] | the same |
| Debounce | not found in the documentation | not found |
| Recurring | in the memory of the leader, so a restart resets the schedule [periodic] | next run times in a table [durable-periodic] |

Uniqueness covers completed jobs by default, so without a period a second job is accepted only after the first row
has been cleaned, 24 hours later [unique].

## 5. Long-running jobs

- **Resumable steps**, open source. `ResumableStep` skips a named step that an earlier attempt completed.
  `ResumableStepCursor` passes the last recorded position to a loop. Names must be unique and stable, and steps
  cannot be nested. Code outside steps runs on every attempt [resumable].
- **When progress is stored.** By default when the attempt ends, so a killed process loses it. `ResumableSetStepTx`
  and `ResumableSetStepCursorTx` write the checkpoint in the transaction of the step's own writes, so both commit
  or neither does [resumable].
- A saved step or cursor that the code no longer contains fails the attempt and keeps the progress [resumable].
- **Cancel.** `JobCancel` by id cancels the context of a running worker; the worker must respect it. Returning no
  error still completes the job [cancel].
- **Shutdown.** The client stops fetching, waits `SoftStopTimeout`, then cancels the contexts; interrupted jobs
  become available again soon [shutdown].
- A job can record one JSON output for other code [output]; no progress value was found.

## 6. Multi-step work

Resumable steps cover sequential work in one job; they store no step results and cannot wait for an event (inferred
from the API). The rest is River Pro [workflows]:

- **Graph.** A workflow is a set of jobs with names and dependencies, validated and inserted together, also in the
  application's transaction. Tasks run in parallel when their dependencies are completed, each with its own
  retries, and load the recorded outputs of earlier tasks by name.
- **Growth.** A running workflow can be extended; the advice is to insert the new tasks and complete the current
  one in one transaction.
- **Failure.** A task whose dependency was cancelled, discarded or deleted is cancelled, unless an ignore option is
  set for the task or the workflow.
- **Waits.** A task can carry a wait condition: named terms for signals and timers, combined in the Common
  Expression Language, for example `approved || review_timeout`. It stays pending and holds no worker.
- **Signals.** `Signals().Emit` stores a fact with key, payload, source and an idempotency key; the same key with
  another payload is an error. Several tasks can match one signal. Because it is stored, it can come before the
  wait is active (inferred).
- **Timers** count from a fixed time, the creation of the workflow, the start of the wait or the end of a
  dependency; a poller looks every second.
- **Operation.** A wait shows its phase, its terms and the evidence that resolved it. A whole workflow can be
  cancelled, or retried: all tasks, the failed ones, or those and what follows them.

No compensation feature was found. Pro batching is something else: it hands many jobs of one kind to one call
[batching].

## 7. Deploying a changed version while work is stored

- **Renaming a job.** The `Kind` string is the identity, not the type. A rename takes three deploys: accept the new
  name as an alias, switch the name and keep the old one as alias, remove the alias when no old job is left
  [renaming].
- **Changing arguments.** Either accept both shapes for a while, or add a second kind with the suffix `_v2` and let
  the old worker drain. The page gives the query that counts remaining old jobs, and names the horizon: with
  default retries an old job can live for three weeks [changing].
- **Unknown kinds.** By default a client fetches a job of a kind it does not know and records a failed attempt;
  `FetchOnlyKnownKinds` leaves such jobs alone, so old and new versions can share a queue [client]. The rescue
  discards a stuck job of an unknown kind [rescuer].
- **Workflows in flight.** The graph is data, so a deploy changes the code of tasks and not the order (inferred).
  The pages read have no section on changing a workflow's shape.
- **Tables.** Numbered migrations per line. The release of the new workflow engine asked for two phases: migration
  6, deploy all nodes, then migration 7 [pro-changelog].

## 8. Operating it

- **River UI** views and manages jobs, and shows workflows as a graph in the Pro edition. It is open to everybody
  until basic authentication is configured [ui] [workflows]. Code can list, retry, cancel and delete jobs and pause
  queues [client]; the command line has migrations, validation and a benchmark, but no commands for jobs [cli].
- **Retention.** Completed and cancelled jobs 24 hours, discarded ones 7 days [maintenance]. Pro can keep a
  workflow with its signals, timers and history together, set retention per queue, and move discarded jobs to a
  dead letter table [maintenance].
- **Telemetry.** Subscriptions to job events, hooks for metrics such as the duration of the claim query, and an
  OpenTelemetry plugin with traces and metrics [metrics] [otel].

## 9. Testing

- `rivertest.RequireInsertedTx` checks inside the test's transaction that a job was inserted, with queue, priority
  and time; the transaction is rolled back afterwards. `RequireNotInserted` is the opposite [testing] [rivertest].
- `rivertest.NewWorker(...).Work(ctx, t, tx, args, opts)` inserts a job and runs it once through the real execution
  path [rivertest].
- `ResumableStepAfter` and `ResumableStepAtCursor` start a worker in the middle. The page says why: a skipped step
  may have set a variable that later steps use [resumable].
- No helper that drives a Pro workflow through time and signals was found in the public pages.

## 10. Teaching: which primitive to choose

Each feature has a page that says what problem it solves, often by contrast: a sequence against a unique job, a
snooze against a new job or an error [sequences] [snooze]. "Writing reliable workers" teaches the contract: at
least once, idempotent, with a transaction as the easy way [reliable]. No page found compares resumable steps with
workflows or gives a table of choices.

## 11. What Elarion should take, what it should not, and why

All of this section is (inferred).

**Take**
- Insert in the transaction and complete in the transaction. Elarion's SQL session makes both natural: the
  handler's unit of work can commit its writes and the end of the job together, which is exactly once for database
  work.
- The checkpoint in the transaction of the step's writes. It is better than a checkpoint at the end of the attempt,
  and Elarion can make it the only form.
- The partial unique index over a set of states, and an insert that returns the existing job.
- The notification on insert plus a slow poll, also for pause and cancel, because notifications get lost.
- The two pages on renames and changed arguments, with alias names on the job attribute and the query that counts
  old jobs.
- Stored signals with an idempotency key, and a visible reason why a workflow waits.

**Do not take**
- Rescue after an hour without a heartbeat. The paid edition corrects it, which shows the weakness.
- Wait conditions in an expression language. In code that is replayed, the same condition is an ordinary `if` with
  a timeout.
- A graph and resumable steps as two unrelated ways to write steps. One model with named steps can serve both the
  long job and the long process.

## Could not verify

- Tables, indexes and evaluator of the Pro workflow engine; only the changelog describes them, the source is
  private.
- The interval after which Pro's active job rescue acts; the pages read state no number.

## Sources

[readme]: https://github.com/riverqueue/river/blob/v0.51.2/docs/README.md
[license]: https://github.com/riverqueue/river/blob/v0.51.2/LICENSE
[changelog]: https://github.com/riverqueue/river/blob/v0.51.2/CHANGELOG.md
[client]: https://github.com/riverqueue/river/blob/v0.51.2/client.go
[rescuer]: https://github.com/riverqueue/river/blob/v0.51.2/internal/maintenance/job_rescuer.go
[river-job-sql]: https://github.com/riverqueue/river/blob/v0.51.2/riverdriver/riverpgxv5/internal/dbsqlc/river_job.sql
[migrations-sql]: https://github.com/riverqueue/river/tree/v0.51.2/riverdriver/riverpgxv5/migration/main
[rivertest]: https://github.com/riverqueue/river/tree/v0.51.2/rivertest
[cli]: https://github.com/riverqueue/river/blob/v0.51.2/cmd/river/rivercli/river_cli.go
[jobs]: https://riverqueue.com/docs/inserting-and-working-jobs
[transactional]: https://riverqueue.com/docs/transactional-enqueueing
[completion]: https://riverqueue.com/docs/transactional-job-completion
[pgbouncer]: https://riverqueue.com/docs/pgbouncer
[leader]: https://riverqueue.com/docs/leader-election
[maintenance]: https://riverqueue.com/docs/maintenance-services
[retries]: https://riverqueue.com/docs/job-retries
[reliable]: https://riverqueue.com/docs/reliable-workers
[snooze]: https://riverqueue.com/docs/snoozing-jobs
[cancel]: https://riverqueue.com/docs/cancelling-jobs
[shutdown]: https://riverqueue.com/docs/graceful-shutdown
[unique]: https://riverqueue.com/docs/unique-jobs
[periodic]: https://riverqueue.com/docs/periodic-jobs
[resumable]: https://riverqueue.com/docs/resumable-jobs
[output]: https://riverqueue.com/docs/recorded-output
[changing]: https://riverqueue.com/docs/changing-job-args
[renaming]: https://riverqueue.com/docs/renaming-jobs
[testing]: https://riverqueue.com/docs/testing
[metrics]: https://riverqueue.com/docs/metrics
[otel]: https://riverqueue.com/docs/open-telemetry
[ui]: https://riverqueue.com/docs/river-ui
[ui-changelog]: https://github.com/riverqueue/riverui/blob/master/CHANGELOG.md
[pricing]: https://riverqueue.com/pricing
[workflows]: https://riverqueue.com/docs/pro/workflows
[limits]: https://riverqueue.com/docs/pro/concurrency-limits
[sequences]: https://riverqueue.com/docs/pro/sequences
[batching]: https://riverqueue.com/docs/pro/batching
[durable-periodic]: https://riverqueue.com/docs/pro/durable-periodic-jobs
[pro-changelog]: https://riverqueue.com/docs/pro/changelog
