---
type: Research note
title: "Durable work in Laravel for Rust: queued jobs and replayed workflows"
description: "What Laravel for Rust 0.3.0 gives a developer for queued jobs and durable multi-step workflows: the programming model, tables and claim statement, retries, waits, inboxes, resume and webhook URLs, the rules for changing a workflow with runs in flight, operation and testing, and what Elarion should take from it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in Laravel for Rust: queued jobs and replayed workflows

Scope: the queue and the workflow feature of Laravel for Rust, as a developer sees them and as the source code
implements them. It is input for the design of a durable job queue and durable workflows in Elarion and decides
nothing. It is the deepest of four notes with the same sections; the others cover
[Rails](2026-12-16-rails-durable-work.md), [Oban](2026-12-16-oban-durable-work.md) and
[River](2026-12-16-river-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the Queues, Workflows and Tasks pages of the official
documentation, the source code and changelog of the framework, and the agent skill in the application skeleton.
Nothing was run. Each claim carries the key of its source; the keys resolve to the URLs under Sources. A sentence
marked "(inferred)" is a conclusion of this note, not a statement of a source. "Could not verify" lists what was
looked for and not confirmed.

Version read: **`laravel-rust`** 0.3.0, released 2026-12-08 [crate], with the source at the tag `v0.3.0`; the
documentation matches it. What exists only on the branch `0.x` (commit of 2026-12-15) is marked "unreleased". The
framework lives in `laravel/rust-framework`; the repository `laravel/rust` is only the application skeleton.

## 1. What it is

- A full-stack web framework for Rust, MIT licensed, first published on 2026-11-29 [crate]. It is weeks old, so its
  behaviour in production is unproven (inferred). Nothing in the crate is paid; the commercial offer is hosting
  with managed queues and a dashboard, Laravel Cloud [queues].
- Beside the web process runs a worker, `laravel queue:work`, under a supervisor such as systemd [queues].
  Workflows need no service of their own, because every advance of a run is a queued job on the same workers; they
  do need a connection that supports delayed jobs (`database`, `redis` or `sqs`) [workflows]. The scheduler must
  run `workflow:recover` and `workflow:prune` [workflows].
- Queue drivers: `database`, `redis`, `sqs`, `cloud`, `sync` (runs at once) and `discard`. Debouncing and
  `max_errors` keep their state in the default cache store, which must then be shared between processes [queues].

## 2. Programming model

A job is a serializable struct with an attribute on its `impl`; a workflow is the same shape with a `Run`. Both are
discovered at compile time, and both take dependencies as parameters of `handle` [queues] [workflows]. Shortened
and adapted from the documentation:

```rust
#[derive(Queueable)]
pub struct ProcessPodcast { podcast: Podcast }

#[job(queue = "audio", tries = 3, backoff = [10.seconds(), 1.minutes()])]
impl ProcessPodcast {
    async fn handle(self, audio: Inject<AudioProcessor>) -> Result<()> { audio.process(&self.podcast).await }
}   // ProcessPodcast { podcast }.dispatch().delay(10.minutes()).await?;

#[derive(Queueable)]
pub struct OnboardUser { user: User }

#[workflow(name = "users.onboard")]
impl OnboardUser {
    async fn handle(self, run: &Run) -> Result<()> {
        run.step("send welcome email", self.send_welcome_email()).await?;
        run.sleep(3.days()).await?;
        let projects = run.step("count projects", self.count_projects()).await?;
        if projects == 0 { run.step("send tips", self.send_tips()).await?; }
        Ok(())
    }
}   // let run_id = OnboardUser { user }.start().await?;
```

- A model field is stored as its primary key and loaded again when the job runs. If the row is gone, the job is
  deleted silently, unless the job asks to fail. Request context, such as a tenant, and the trace are captured at
  dispatch and restored in the worker. Job middleware wraps `handle` with a `next.run()` call [queues].
- Options of `start`: connection, queue, delay, `unique(key)`, `attribute(name, value)`, `claim(token)` and
  `purge_when_finished()` [workflows]. Attributes are small searchable values, which a run can also update while it
  works, for instance to show its phase [workflows].

## 3. Storage and delivery

| Table | Columns that matter |
| --- | --- |
| `jobs` | `id`, `queue`, `payload` (JSON), `attempts`, `reserved_at`, `available_at`, `created_at` |
| `failed_jobs` | `job_id` (unique), `connection`, `queue`, `payload`, `error`, `failed_at` |
| `job_batches`, `job_batch_jobs` | counters and options of a batch; the status of each of its jobs |
| `workflow_runs` | `workflow`, `input`, `context`, `status`, `output`, `error`, `wake_at`, `leased_until`, `lease_token`, `unique_key` (unique, nullable), `purge_data` |
| `workflow_steps` | `run_id`, `kind`, `name`, `status`, `tries`, `output`, `error`, `wake_at`; unique on (`run_id`, `kind`, `name`) |
| `workflow_waits`, `workflow_resumes` | `token` (primary key) and the run that owns it; the ordered values sent to it |
| `workflow_attributes` | `run_id`, `name`, `value`; index on (`name`, `value`) |

- The tables come from a macro in an application migration (`workflow::tables!()`). The documentation prints the
  migration it stands for, so it can be copied and edited [workflows].
- **Claim.** On PostgreSQL one `UPDATE` increments `attempts` and stamps `reserved_at` on the row a subquery picks:
  the queue, due and unreserved or with a lapsed reservation, ordered by `id`, `FOR UPDATE SKIP LOCKED`, one row,
  `RETURNING` the payload. Completing, releasing and renewing match on `id` and `attempts`, so the attempt number
  is the fencing token [q-database].
- **Wake-up.** An idle worker polls the database every 3 seconds by default [queues]; the driver contains no
  `LISTEN`/`NOTIFY` [q-database].
- **Lease.** 60 seconds, renewed by a heartbeat every 15 seconds [q-driver]. The work of a killed worker is
  reclaimed after roughly a minute, and the interrupted run counts as an attempt [queues].
- **Enqueue inside a transaction is not transactional.** `dispatch` and `start` inside `db::transaction` wait in
  memory and push after the commit. If the push fails, the transaction stays committed and the caller gets the
  error [queues]. After-commit callbacks are held in memory and are lost when the process stops before they run
  [database], and a dispatch inside a transaction is such a callback [q-dispatch]. This holds for the `database`
  driver too, although the job table can be in the same database (inferred).
- **A run.** An advance claims the run with a lease of 60 seconds and a fresh token, loads all recorded entries,
  calls `handle` from the top, records the new entries and releases the run with the next wake-up time. The wake-up
  itself is a second, delayed job [wf-advance]. The two writes are not atomic, so a crash between them strands the
  run; `workflow:recover`, scheduled every five minutes, requeues such runs [workflows].

## 4. Retries, delays, priorities, queues, limits

| Concern | What exists |
| --- | --- |
| Retries of a job | Off by default: `tries = 1`, no backoff, 60 seconds timeout. `backoff` takes one value or a list; `retry_for` sets a time window; `max_errors` counts only errors [queues] |
| Retries of a step | On by default: 3 tries with 10 seconds and 1 minute between them; `workflow::fatal` stops at once, `workflow::retry_after` uses the time the remote side gave [workflows] |
| Where options live | On the type, not in the stored job, so a deploy changes jobs that are already queued [queues] |
| Control inside a job | `attempt.release(delay)`, `delete()`, `fail(error)`; a release counts as a try; a rate-limit error releases by itself [queues] |
| Priority | No per-job value; a worker drains its queues in the order of `--queue=high,default` [queues] |
| Concurrency | `--concurrency` per worker process, default 1. No limit per key or per fleet: the documentation suggests a middleware around a cache lock. SQS FIFO groups give order per key [queues] |
| Debounce | `debounce_for` with `debounce_id()`: every dispatch is stored with a delay and the superseded ones are dropped when their turn comes; `max_wait` caps the delay; state in the cache [queues] |
| Unique jobs | Unreleased. `#[job(unique)]` holds a cache lock, the first dispatch wins and later ones are ignored silently [changelog] |
| Unique runs | `.unique(key)` returns `Started::New(id)` or `Started::Existing(id)`; the key is free again when the run completes, fails or is cancelled [workflows]. A unique index on the run table enforces it [wf-store] |

## 5. Long-running jobs

- A timeout cancels the job at its next `.await`; blocking work must go to a blocking thread [queues].
- On `SIGTERM` a worker stops claiming and waits for the jobs in flight, and the supervisor's stop timeout should
  be more than twice the longest job timeout, so that a final attempt can still run its `failed` hook [queues].
- The documentation shows no cursor inside one job, no progress value of a single job and no way to cancel one that
  runs. It offers a batch, which has a percentage, or a workflow with steps and attributes [queues] [workflows].
- `workflow::cancel(id)` with a reason stops a run: the current step finishes, no further step starts [workflows].

## 6. Multi-step work

**Chains and batches.** `queue::chain((A, B, C))` runs jobs in order; the rest of the chain is dispatched after
each success. `queue::batch([..])` runs jobs in parallel with `then`, `catch` and `finally` callbacks, can grow
while it runs, and is cancelled by the first failure unless `allow_failures` is set. The two nest [queues].

**Steps.** `run.step(name, future)` stores the JSON output under a name unique in the run, and a replay returns the
stored value. During a backoff the run is suspended and holds no worker [workflows].
- A step runs at least once, because a crash can fall between its effect and its record.
  `workflow::current_step().key()` combines run id and step name into a stable idempotency key for the remote side
  [workflows].
- Steps can run in parallel on one worker with `task::try_join!`. Fan-out across workers is a batch whose `finally`
  callback resumes a token that the run claimed at its start [workflows].
- Compensation is plain code: when a later step returns an error, `handle` runs the step that undoes an earlier one
  [workflows].
- Rules for `handle`: all I/O inside steps, branches only on input and recorded results, no `select!` around steps.
  Awaiting anything else fails the run with an error that names the last step passed [workflows].

**Waits.** `run.wait_for::<T>(token)` suspends the run until `workflow::resume(token, value)`. Sleeps (`run.sleep`,
`sleep_until`) are numbered, or named with `.named()` [workflows].
- A token belongs to exactly one active run, from the first wait until the run ends. `resume` answers `Delivered`
  or `NotFound`, and stores nothing in the second case, so a late double click does no harm [workflows].
- An event can arrive before the run waits for it. `.claim(token)` at the start gives the run the token at once and
  buffers such values. Without it, the webhook handler should answer with an error status so that the sender tries
  again [workflows].
- `Token<T>` ties the payload type to the token in one helper function, so both sides agree at compile time;
  `.timeout(span)` changes the result to `Option<T>` [workflows].
- A token is an identifier and not a secret, the page says; the route that resumes needs authorization [workflows].

**URLs.** `workflow::resume_url(token, value)` is a signed link with a fixed payload for an "Approve" button, with
an optional expiry. `workflow::webhook_url(token)` is a signed address to which another service posts JSON.
`.respond(handler)` replaces the default answer. The page warns that mail scanners open links [workflows].

**Inboxes.** `run.inbox_for::<T>(token)` receives many messages in order; each `next()` suspends until the next
one, with an optional timeout. Messages replay on every advance, so an inbox is limited to 1,000 reads, and
removing duplicates is the application's task [workflows].

## 7. Deploying a changed version while work is stored

Workers keep running the binary they started with; `queue:restart` after each deploy lets them finish and exit
[queues]. Jobs and runs are stored by name, by default the path of the type in the module tree, so an explicit
`name` protects against a rename, and payload fields follow the usual serde rules (`default`, `alias`) [queues]
[workflows]. The Workflows page has one table for runs in flight [workflows]:

| Change | Effect on a run in flight |
| --- | --- |
| Add a step | It runs when the replay reaches it |
| Remove a step | Its recorded result is ignored |
| Rename a step | It runs again under the new name |
| Change a step's output type | The run fails and names the step, unless the stored JSON still deserializes |
| Rewrite the flow | Add a new workflow type and keep the old one until its runs have ended |

Neither the page nor the source offers a version marker inside a workflow; the advice is the second type.

## 8. Operating it

- Queue commands: `work`, `restart`, `pause`, `continue`, `failed`, `retry <id>|all`, `forget`, `flush`, `clear`,
  `retry-batch`, `prune-batches` [queues]. Workflow commands: `list` (by status, name and attribute, with JSON
  output), `show`, `retry`, `cancel` (by id or filter), `recover`, `prune` [workflows].
- **Retry** continues a failed run at the step that failed; the recorded results of earlier steps stay [workflows].
- **Retention.** A finished job's row is deleted, a failed one moves to `failed_jobs` [queues]. Finished runs stay
  until `workflow:prune` removes them, by default those older than 24 hours [workflows].
- **Purge.** `purge_when_finished` wipes input, step outputs, output and errors when the run ends and keeps id,
  status, attributes, step names and times. A purged run that failed cannot be retried [workflows].
- **Telemetry.** Events for processed and failed jobs and for completed, failed and cancelled runs; spans for each
  advance and each step attempt that continue the caller's trace [queues] [workflows].
- The framework has no dashboard. `workflow::find` returns a serializable `RunInfo` for the application's own page
  [workflows]; a query over runs and a retry from code are unreleased [changelog].

## 9. Testing

- `queue::fake()` records dispatches for `assert_pushed`, `assert_chained`, `assert_batched` and their negations;
  it still serializes the job and respects transactions. `app.job(x).attempt(2)` runs one attempt with real
  dependencies and asserts succeeded, released, deleted or failed [queues].
- `workflow::fake()` asserts that a run was started. `app.workflow(x).with_step("name", value)` runs it for real
  with some steps stubbed; then `app.travel(3.days())`, `run.advance()` and `run.resume(token, value)` drive it,
  and `assert_sleeping`, `assert_waiting_for`, `assert_step_ran`, `assert_step_tries`, `assert_completed_with` and
  `assert_failed` check it [workflows].

## 10. Teaching: which primitive to choose

- The Workflows page opens with the problem: a multi-step process built from delayed jobs, status columns and
  sweeps. It then shows the onboarding example before any setup [workflows].
- The Tasks page warns that background tasks in the process are no replacement for the queue, since a crash loses
  them [tasks]. The only list of choices found is in the agent skill: a job for work off the request with retries,
  a workflow for steps over hours or days or with external callbacks, events and listeners to decouple side
  effects, tasks for concurrency that need not survive a crash [skill].

## 11. What Elarion should take, what it should not, and why

All of this section is (inferred).

**Take**
- Replayed code with named steps for multi-step work. It reads top to bottom, branches with `if`, and needs three
  concepts: step, sleep, wait.
- `unique(key)` with a result that says new or existing; `claim(token)` at the start against the early webhook;
  typed tokens; the ordered inbox; the step key as idempotency key.
- The change table of section 7 as a published page, and an explicit stable name for each job, workflow and step.
- Purge at the end, attributes for search, retry from the failed step, and tests with stubbed steps, a travelling
  clock and a resume from the test.

**Do better, because Elarion owns the database**
- Write the job or run in the caller's unit of work, as the outbox does. The gap after commit disappears.
- Store the wake-up time on the run's row and let workers claim due runs directly. Then no second row can be lost
  and no `recover` command is needed. [Leased work rows](../decisions/0073-leased-work-rows.md) already define such
  a claim.
- Keep uniqueness and debounce in the database, not in a cache. Wake workers with `NOTIFY`, and poll slowly as the
  safety net.
- Report broken rules at build time: an analyzer can see an await outside a step or a duplicate literal step name;
  the Rust runtime sees them only when the code runs.

**Do not take**
- One try as the default of a durable job: a job that fails once and stops surprises the reader.
- Interchangeable queue drivers. Elarion has one PostgreSQL, and the push after commit and the separate wake-up job
  look like the price of drivers that are not the application's database.
- Signed URLs in the first version. They need key handling and an authorization story; a resume by token from an
  ordinary handler covers the need.

## Could not verify

- How the workflow engine behaves under load or after real crashes; no test was run, and no first-party benchmark
  was found.
- Whether `LISTEN`/`NOTIFY` is planned for the database driver; neither documentation nor changelog mentions it.
- When unique jobs and the query over workflow runs will be released; both are only on the `0.x` branch.

## Sources

[workflows]: https://laravel.com/rust/docs/workflows/full.md
[queues]: https://laravel.com/rust/docs/queues/full.md
[tasks]: https://laravel.com/rust/docs/tasks
[database]: https://github.com/laravel/rust-framework/blob/v0.3.0/docs/database.md
[crate]: https://crates.io/crates/laravel-rust
[changelog]: https://github.com/laravel/rust-framework/blob/0.x/CHANGELOG.md
[q-database]: https://github.com/laravel/rust-framework/blob/v0.3.0/crates/queue/src/queue/database.rs
[q-driver]: https://github.com/laravel/rust-framework/blob/v0.3.0/crates/queue/src/queue/driver.rs
[q-dispatch]: https://github.com/laravel/rust-framework/blob/v0.3.0/crates/queue/src/queue/dispatch.rs
[wf-advance]: https://github.com/laravel/rust-framework/blob/v0.3.0/crates/workflow/src/workflow/advance.rs
[wf-store]: https://github.com/laravel/rust-framework/blob/v0.3.0/crates/workflow/src/workflow/store/database.rs
[skill]: https://github.com/laravel/rust/blob/0.x/.agents/skills/queues-and-workflows/SKILL.md
