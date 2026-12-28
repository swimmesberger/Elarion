---
type: Plan
title: "Plan 0068: durable jobs"
description: "How spec 0068 is built: contracts in Elarion.Abstractions.Jobs, a job catalog and the enqueue analyzer from the handler generator, a completion stage inside the transaction, the Elarion.Jobs store and worker on the SQL session with two tables, the test support, the removal of the in-memory one-offs, and four stacked pull requests."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T10:00:00Z }
status: stable
---
# Plan 0068: durable jobs

How [spec 0068](0068-durable-jobs.md) is built, on the decision of
[ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md).

## Contracts: `Elarion.Abstractions/Jobs` (FR-001, FR-008, FR-012, FR-013, FR-023, FR-030, FR-040 to FR-042)

- `JobAttribute(string name)`: `Aliases`, `Queue`, `Retry` (a policy name), `WhenWaiting`, `OnInterrupted`.
  `JobKeyAttribute(string scope, string? member = null)`. A composite key is a computed property of the command, as for
  `[Exclusive]`.
- `IJobs`: `EnqueueAsync<TCommand>(TCommand, CancellationToken)` and an overload with `JobOptions` (`DueAt`, `Delay`),
  both answering `EnqueuedJob` (`Id`, `Outcome`); `GetAsync`, `CancelAsync`, `RetryAsync`.
- `IMergeableJob<TSelf>` with `static abstract TSelf Merge(TSelf waiting, TSelf next)`.
- `IJobContext`: `IsJob`, `JobId`, `Attempt`. Core registers a scoped one that answers "no job" (FR-023), so a handler
  that injects it works without the package.
- `JobError.RetryAfter(TimeSpan, string?)`, which [spec 0092](0092-a-job-postponed-by-a-busy-service.md) extends, is an `ErrorKind.Internal` error whose `Data` carries the delay. A direct
  caller sees an internal error; no new `ErrorKind`, which every transport would have to map.
- `JobDescriptor`: name, aliases, command type, queue, policy, rules, and generated delegates for the key, the merge,
  the JSON round trip and the dispatch. No reflection on any path.

## Generators (FR-002 to FR-009)

- `HandlerRegistrationGenerator.Jobs.cs` reads the attributes in handler discovery, emits a `JobDescriptor` per job
  into the module's registration, and reports `ELJOB001` to `ELJOB003` and `ELJOB005` to `ELJOB007`. The key reuses
  the member and scope checks of `HandlerRegistrationGenerator.Exclusive.cs`.
- `JobEnqueueAnalyzer` reports `ELJOB004` at the call, where command and handler are in one compilation. A type
  parameter or a command of another assembly is left to the runtime check (FR-006).
- A job asks for a new `ElarionCapability.Jobs`; the start check names the job when the provider is missing (FR-047).
  It also compares names across the composed modules (FR-003).
- The module switch holds for jobs as for handlers: a module that is off registers no descriptor, so its jobs wait and
  are named by the overdue warning (FR-020).

## Completion stage (FR-021, FR-034)

- `JobCompletionDecorator` in core, attached to `[Job]` handlers directly inside `TransactionDecorator`, so a repeated
  run (ADR-0147) repeats it as well. After a success it calls the scope's internal `IJobCompletion`, whose update is
  guarded by id, worker and attempt; no row means the attempt was taken over, and the stage throws, which rolls back.
- It acts only when the request is the very instance the worker dispatched. A job that sends another `[Job]` command in
  process, its own type included, does not complete itself early.
- Without a running job it costs one check.
- A `[NoTransaction]` job has no such stage. The worker writes the end after the handler returned, and repeats that
  write while it still holds the lease. Every failed end is written by the worker in a transaction of its own.

## Package: `src/Elarion.Jobs`

Depends on `Elarion.Abstractions`, `Elarion`, `Elarion.Sql` and `Elarion.Migrations`, with no driver, like the outbox.
`JobsPackageDefaults` registers it for a host with a SQL database (FR-046). `JobsOptions` binds `Elarion:Jobs`:
`RunWorker`, `MaxConcurrentJobs` (10), `PollingInterval` (1 s), the retentions, `ShutdownGrace` (10 s) and
`Queues:<name>` with `PerNode` and `AcrossNodes`, read through an options monitor at each claim (FR-025).

**Tables**, in the stream `Elarion.Jobs`, created through `StoreDatabase.PostgreSqlOrSqlite`:

| Table | Columns |
|---|---|
| `elarion_jobs` | `id`, `name`, `job_key`, `queue`, `command`, `state`, `single_waiting`, `due_on_utc`, `attempt`, `failures`, `losses`, `worker_id`, `cancel_requested`, `enqueued_on_utc`, `started_on_utc`, `ended_on_utc`, `error`, `trace_parent`, `enqueued_by`, `tenant_id` |
| `elarion_job_workers` | `id`, `node`, `started_on_utc`, `lease_until`, `suspected_on` |

- `attempt` counts starts and is the fence. `failures` is compared with the policy and `losses` with three, so a lost
  worker does not use up an attempt (FR-037).
- Partial indexes: waiting rows by queue, due time and id; a **unique** one on `job_key` of running rows; a **unique**
  one on name and key of waiting rows with `single_waiting`; running rows by worker; ended rows by end.
- Due times come from `TimeProvider`, so tests move them. Leases use the database's clock on PostgreSQL, so clock
  differences between nodes do not matter, and the machine's on SQLite.

**Enqueue** (FR-010 to FR-016). `Add` inserts. `Keep` and `Replace` are one `INSERT … ON CONFLICT` on the waiting
index. `Merge` reads the waiting row `FOR UPDATE`, merges in code and updates, or inserts and starts over on a
conflict. Two enqueues for one key therefore wait for each other's commit. The wake-up of the node's own worker is
after-commit work; an enqueue outside a handler is found by the next poll.

**Former names** (FR-014, FR-032, FR-042). The waiting index covers one stored name, so every search for the one waiting
job compares the current name and the former ones. A job without former names costs no statement more; with them `Keep`
and `Replace` first update a job that waits under a former name, in one statement more.

- A job that waits and is kept, replaced or merged into **keeps its stored name**. Nodes of the former version, which
  leave unknown names alone (FR-020), can still run it, and the row lock decides between enqueues.
- A job that **starts to wait again** (a retry, a lost run, `RetryAsync`) takes the current name. The index then decides
  between that write and an enqueue under the new name; under the former name both would wait. Nodes of the former
  version leave it alone from then on, as they leave every job enqueued under the new name.
- Two nodes that know the new name never leave two waiting jobs. A node of the former and one of the new version at the
  same moment can, one per stored name; the index of running keys still keeps the two from running at once, and nothing
  merges them afterwards.

**Claim** (FR-018 to FR-020, FR-024, FR-025). One transaction under one advisory transaction lock, on SQLite under its
write lock; on PostgreSQL the lock has two modes (below, ADR-0260). Sweep, then per queue with room take due rows of known names whose key is not running, one per key, with
`FOR UPDATE SKIP LOCKED`, and set worker, attempt and start. The unique index on running keys is the second line.

- **The claim does what the poll's read found.** That read says which reasons hold: a due job, a worker or a lost job to
  sweep, a running job of this worker that no run owns, a cancel request. The claim leaves out the statements of the
  others. The read is outside the lock, so a reason can become true right after it; the next poll reads again, under
  constant load too, and a poll follows every run that ends. A claim made without the read does everything: one because
  the renewal is due, one for a schedule, and the claims of `DrainAsync` and `StartDueSchedulesAsync`.
- **On PostgreSQL that read looks for a due job per queue**, in the order of the index over the waiting jobs, so its
  estimate does not grow with them ([measured](#the-polls-read-with-many-waiting-jobs-2026-12-23)). SQLite keeps one read
  over all queues.
- **On PostgreSQL a claim shares the lock when nothing in it needs to be alone** (`JobStoreWorker.MayShare`, ADR-0260).
  The read also returns a row per queue with a due job, which says whether the one due first has a key. A claim is shared
  when it has only due jobs to start (and cancel requests to read), no such first job has a key and none of these queues
  has a limit across nodes. It starts rows without a key only; one it passes over is the first of its queue at the next
  poll, whose claim is then exclusive. So nothing depends on what the running build declares. Every other claim is
  exclusive: a sweep, a lost job, a schedule, a due renewal, `DrainAsync`.
- **A shared claim for one queue is one round trip** (`ClaimQueueAsync`): a batch of `BEGIN`, lock with renewal, one
  `UPDATE` that looks for the jobs and starts them, `COMMIT`. The batch is not cancelled once it is sent, since its commit
  could then take jobs no run owns. With due jobs in several queues the claim keeps the form of the exclusive one, because
  the turns of the weights (spec 0093) decide between the queues row by row.
- **A look starts where the last shared claim of the queue found work**, in the read and in the claim, so it does not walk
  over the index entries that an open transaction anywhere in the database keeps. It starts from the beginning once a
  second, after a claim that found less than it had room for, at once when nothing is due from there on, and always in a
  queue with keys.
- **One statement takes the lock and renews the worker** on PostgreSQL. An exclusive claim for due jobs of one queue then
  waits four times for the database: lock and renewal, due rows, start, commit.
- **An exclusive claim counts its room once the lock is held.** Runs that end while it waits for its turn leave places it
  can fill, so a busy worker takes ten jobs per claim, without a delay that holds a job back. A shared claim for one queue
  counts before it sends its batch.

**Lease** (FR-033 to FR-037). Renewed every 10 seconds for 30. The sweep marks an expired worker as suspected and,
when 10 seconds later the mark still stands, moves its jobs by their rules. A renewal clears the mark. The renewal and
the poll also bring back `cancel_requested` for the worker's own jobs.

- A worker whose renewal fails cancels its jobs at 27 seconds, nine tenths of the lease (FR-035). A busy SQLite database does not count as a
  failure: nobody else can write either.
- The sweep changes only jobs whose names it knows, because the rule and the merge are code.
- **A move never waits long for the application** (FR-033). Moving a lost job can meet a lock of a transaction that is
  still open: the newer waiting job's row after an enqueue, the place in the waiting index, or the job's own row after a
  cancel. The claim holds the lock every node's claim waits for, so on PostgreSQL each move runs under a savepoint with
  `lock_timeout`: 20 ms for one wait and 100 ms for all moves of a claim, after which each wait gets 1 ms. A job that is
  held so is rolled back to its savepoint and stays as it was for the next claim; that is no error and it is not counted
  as moved. The waits are short because every node pays them at every poll while the transaction is open, and a lost job
  loses nothing by waiting for the next one. `SKIP LOCKED` was rejected: a locked row would read as "no newer job waits",
  and it does not apply to the index or to an update. SQLite has no such case: the claim holds the one write lock.
- The end of a run outside the claim may wait for such a transaction: it holds no lock a claim needs, and costs its own
  place and connection for that time.

**Failure** (FR-028 to FR-032). One pure function from the outcome, the counts and the policy metadata to the next
state and due time. The conflict with a newer waiting row (FR-032) is the unique index's: the write that loses ends
the job as superseded.

**Stores per tenant**: the worker goes through `EveryStore` and keeps a worker row per store. The run enters the job's
tenant as an outbox delivery does.

**Tenants in one database** (FR-051): reading, cancelling and retrying by id add the ambient tenant to their condition
when there is one, in SQL, so a job of another tenant or of none is neither read nor written. The label is read as the
enqueue reads it; the system scope, a scope in no tenant and a host without tenancy have none and see every job of the
store (ADR-0224). No call gets a statement more. The store tests try all three calls as the owner, as another tenant, in
no tenant and in the system scope, for a job of a tenant and one of none; no sample shares one database between tenants.

**Telemetry** (FR-048): an `Elarion.Jobs` source and meter.

## Removal (FR-050)

`IJobScheduler` keeps `CancelRunAsync`. `InMemoryScheduler` loses its runtime jobs, their states and the deferred
retry, and so do the snapshot types and `SchedulerRegistrationGenerator` (`ELSG006`, and `ELSG005`, which only a job class could raise). Changelog entry under breaking
changes, with the two-step migration: payload becomes command, job class becomes handler.

## Tests

- **Every store test runs on PostgreSQL and SQLite** through one abstract class.
- `Jobs/JobLeaseTests`: the two experiments of the ADR, first of all: repeatable read and serializable handlers finish
  while the lease is renewed; a transaction longer than the lease does not cause a takeover; a dead worker does
  (FR-033 to FR-036).
- `Jobs/JobClaimReasonsTests`: each reason of the poll's read on its own; what a claim left out is found by the next
  read; under constant load a dead worker's job moves in two steps within the timings, a job without a run runs again
  and a cancel request stops its run; a claim made without the read does everything; eight claims at once start no job
  twice. The read finds a due job in any of several queues, past a pause, a hold and a running key; on PostgreSQL its
  estimate stays small with 20,000 waiting jobs, with and without keys, a paused and a held queue.
- `Jobs/JobCrashTests`: stop a worker before the claim, in the handler, before and after the commit; the random run of
  SC-003; on PostgreSQL a lost job whose move an open command holds, for each of the three locks, for many jobs at once
  and through the worker's loop.
- `Jobs/JobEnqueueTests`, `JobKeyTests`, `JobRetryTests`, `JobControlTests`: the scenarios, two workers in one process
  standing in for two nodes; concurrent enqueues under each rule; each rule, a retry and a lost run for a job that waits
  under a former name.
- `Jobs/JobCompletionStageTests`: nested commands, a repeated run, an EF Core context on the session.
- `Generators/JobGeneratorTests`: output and every `ELJOB` diagnostic; `Packaging`: the AOT and dependency checks.
- Benchmark: the claim with 100,000 waiting rows, and enqueue inside a command beside an outbox publish.

`Elarion.Testing.Sql` gets `fixture.Jobs`: `RunDueAsync()` runs on the calling test until nothing is due, with the
worker itself off, and `EnqueuedAsync<TCommand>()` lists (FR-049). Both see committed jobs; inside a test scope that
rolls back, the scope offers the same list on its own session.

## Order: four stacked pull requests

1. **Contracts, generator, analyzer, completion stage** with a fake completion. FR-001 to FR-009, FR-021, FR-023.
2. **Store and worker**, starting with `JobLeaseTests`. FR-010 to FR-047 except those of 1.
3. **Test support and telemetry.** FR-048, FR-049.
4. **Removal, Billing, documentation.** FR-050, SC-001, SC-002: `SendInvoiceEmailJob` becomes a handler,
   `CreateInvoice` loses its after-commit callback; the tutorial; a page `capabilities/jobs.mdx` in place of
   `scheduling/runtime-jobs.mdx`, which links the guide on when to use what of [plan
   0069](0069-schedules-and-node-timers.plan.md); the comparison in `scheduling/semantics.mdx`; the packages page, the
   diagnostics page, the `elarion` skill and the changelog.

Nothing is released between 2 and 4: until then two ways to enqueue exist. The release waits for
[spec 0069](0069-schedules-and-node-timers.md) as well, so applications rewrite their jobs once and not twice.

## Load, measured

`dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load --repeat 3`
(`tests/Elarion.Benchmarks/Jobs/JobsLoadRunner.cs`) enqueues 50,000 jobs through `IJobs.EnqueueAsync` while no worker
runs, then starts the hosted `JobWorker` of 1, 3 and 10 service providers on one database, each with the default
`JobsOptions`, and lets them run the backlog to the end. The rate is the backlog over the time from the first claim to
the last completion. After the drain, 1,000 jobs are enqueued at 100 per second through the nodes in turn, and the time
from the enqueue's return to the handler's first line is the start delay. The outbox drains the same number of
integration events with one consumer through `OutboxDeliveryService`, default `OutboxOptions`.

### The poll's read with many waiting jobs, 2026-12-23

The read a poll makes before it claims was one search over all queues with room. There the pauses and the holds are
anti-joins on the queue; the planner expects one row to be left after them, so it charged the `LIMIT 1` for a scan of
every waiting job. Above some 12,000 waiting jobs the estimate passed `jit_above_cost` (100,000), and PostgreSQL compiled
the statement at every poll. The benchmarks above used 10,000 jobs per drain and could not show it. Now the read has a
search per queue, as the claim has: the queue is a value, its pause and its hold are looked up once, and the index over
the waiting jobs is read from the job due first.

`EXPLAIN (ANALYZE)` of the due part alone, on PostgreSQL 17 with three queues and 100 running jobs, one run each:

| Waiting jobs | Case | Former cost | Former ms | New cost | New ms |
| ---: | --- | ---: | ---: | ---: | ---: |
| 40,000 | keys | 168,563 | 27.2 | 37 | 0.14 |
| 1,000,000 | no keys | 4,186,842 | 130.3 | 32 | 0.27 |
| 1,000,000 | keys | 4,185,757 | 155.7 | 37 | 0.15 |
| 1,000,000 | keys, first queue held | 4,185,757 | 114.3 | 37 | 0.26 |
| 1,000,000 | keys, every queue paused | 4,185,757 | 512.9 | 37 | 0.13 |
| 1,000,000 | keys, none due | 823 | 0.06 | 44 | 0.11 |

With 48 queues of which only the last has jobs the new search took 1.9 to 5.2 ms at a cost of 45.

`jobs-load --arms Transactional --nodes 10 --work 0 --paced 20 --timeout 60` with `--count` as in the table (one queue, no
keys): the computer of the tables below, Podman 6.0.2, a round trip of 0.18 ms. The arms ran in turns, three
runs each, with the processor at least 77 % idle right before and after every run and the disk below 400 transfers per
second, but for two of the former read with 10,000 jobs (**†**):

| Waiting jobs | Read | Per second | Start p50 ms |
| ---: | --- | ---: | ---: |
| 10,000 | former † | 3,016 to 3,224 | 6.4 to 7.6 |
| 10,000 | new | 3,713 to 3,857 | 2.2 to 2.6 |
| 40,000 | former | 2,391 to 2,418 | 8.2 to 9.5 |
| 40,000 | former, `jit = off` | 3,685 to 3,849 | 4.6 to 4.7 |
| 40,000 | new | 3,950 to 3,982 | 2.3 to 2.6 |

- **The rate no longer falls with the backlog.** An earlier series of the same day, on a busier machine, had the former
  read at 2,895 per second with 10,000 waiting jobs and at 1,001 to 1,266 with 40,000.
- **The other statements of the worker do not have the problem.** With 1,000,000 waiting jobs the claim's read of a
  queue costs 370, and the sweep, the starts, the counts of running jobs and the purge less than 50 each. Two read every
  waiting job because they must, below the threshold at that size (27,586 and 25,479): the look for unknown names, every
  five minutes, and the count for `elarion.jobs.waiting`, every 15 seconds while someone records it.
- **Running the statement with `jit` off was rejected.** It costs a statement or a transaction per poll, or a setting on
  the application's connections, and it leaves the scan of a paused queue's backlog.

### With claims that share the lock, 2026-12-23

The claim was changed as **Claim** above describes (ADR-0260, steps 2 and 3). `jobs-load --arms Transactional --paced 20
--timeout 60`, 10,000 jobs at one node and with 5 ms of work and 20,000 in the other rows: the computer of the tables
below, PostgreSQL 17 in the Podman machine. The former code (with the poll's read above) and the new one ran in turns,
three runs each. Every run in the table had the processor at least 62 % idle right before and after; one that did not was
repeated. "Open" is `--open-transaction`: another connection holds a transaction with a snapshot while the jobs drain.

| Work | Nodes | Claim | Per second | Per claim |
| --- | ---: | --- | ---: | ---: |
| none | 1 | former | 2,435 to 2,662 | 9.6 to 9.7 |
| | | new | 2,705 to 2,901 | 6.8 to 7.3 |
| none | 10 | former | 3,643 to 3,741 | 10.0 |
| | | new | 5,444 to 5,609 | 5.1 to 5.2 |
| 5 ms | 10 | former | 2,857 to 3,538 | 9.9 to 10.0 |
| | | new | 4,375 to 4,546 | 4.4 |
| none, open | 10 | former | 2,777 to 2,893 | 10.0 |
| | | new | 4,373 to 4,523 | 7.6 to 7.7 |
| | | new, every look from the beginning | 3,859 to 3,882 | 8.0 to 8.1 |

- **The bar of twice the former rate at ten nodes is missed: it is 1.5 times.** One node gains about a tenth.
- **The lock no longer limits the rate.** In a sample of `pg_stat_activity` over three seconds of a drain at ten nodes,
  7 sessions on average waited for the claim's lock with the former code; with the new one fewer than 0.3 did. There about
  11 waited for the log at the commit of a job's own transaction, against 2 to 3 before. The statement that takes the lock
  took 34 ms on average before and 0.04 ms now.
- **The poll's read costs about as much as the claim**, 0.85 ms with its parsing and planning. The new worker reads more
  often, since a claim takes five jobs where the former one took ten while it waited.
- **Beside an open transaction the rate falls by a fifth with either claim.** Starting a look where the last claim found
  work keeps 15 % of the rate; without it the new claim loses three tenths.
- **The limits held under load.** In a run of 20,000 jobs at ten nodes with 5 ms of work no node ran more than its ten
  jobs at once, no claim took more than ten, and every job had one attempt.

### With the cheaper claim, 2026-12-22

The claim was changed as **Claim** above describes, to meet the bar of
[ADR-0232](../docs/decisions/0232-an-integration-event-is-delivered-as-one-job-per-consumer.md), open question 2: with
ten nodes and handlers that do nothing, no fewer deliveries than the outbox delivers at one node.

Same computer and database settings as in the table of 2026-12-18 below, but other conditions: Podman 6.2, a round trip
of 0.16 to 0.2 ms, 10,000 jobs per drain (2,000 in the rows with 1 ms and in those of the outbox with 5 ms), and a
machine that other programs used too. So the former and the new claim ran in turns, one run after the other, and each
run was checked for a quiet machine (disk below 400 transfers per second, processor more than 62 % idle) right before
and right after it. The table has the runs that were quiet at both checks, lowest to highest, whatever their result; a row with
**†** has none, and shows the runs that were quiet before. The former claim is slower here than on 2026-12-18 at ten
nodes, so compare within this table and not across the two.

| Arm | Work | Nodes | Claim | Runs | Per second | Per claim |
| --- | --- | ---: | --- | ---: | ---: | ---: |
| Job, transactional | none | 1 | former | 6 | 1,152 to 1,440 | 5.0 |
| | | | new | 5 | 2,256 to 2,372 | 9.8 to 10.0 |
| Job, transactional | none | 3 | former | 1 | 1,759 | 5.0 |
| | | | new | 2 | 2,460 to 3,914 | 9.9 |
| Job, transactional | none | 10 | former | 4 | 1,165 to 1,397 | 5.0 |
| | | | new | 4 | 2,721 to 3,102 | 9.9 to 10.0 |
| Job, `[NoTransaction]` | none | 1 | former | 6 | 1,287 to 1,577 | 5.0 |
| | | | new | 5 | 2,445 to 2,613 | 9.9 to 10.0 |
| Job, `[NoTransaction]` | none | 3 | former | 1 | 1,881 | 5.0 |
| | | | new | 2 | 3,602 to 4,451 | 9.9 to 10.0 |
| Job, `[NoTransaction]` | none | 10 | former | 4 | 1,180 to 1,415 | 5.0 |
| | | | new | 4 | 2,805 to 3,249 | 9.9 to 10.0 |
| Outbox, one consumer | none | 1 | | 4 | 2,553 to 2,865 | 98.0 to 99.0 |
| Outbox, inbox, transaction | none | 1 | | 4 | 663 to 744 | 98.0 to 100.0 |
| Job, transactional | 1 ms | 1 | new | 1 | 1,804 | 5.2 |
| Outbox, one consumer | 1 ms | 1 | | 1 | 361 | 100.0 |
| Outbox, inbox, transaction | 1 ms | 1 | | 1 | 241 | 90.9 |
| Job, transactional | 5 ms | 1 | former | 3 † | 340 to 712 | 3.2 to 3.6 |
| | | | new | 3 | 905 to 1,016 | 6.2 to 6.8 |
| Job, transactional | 5 ms | 3 | former | 1 | 1,739 | 5.0 |
| | | | new | 2 | 2,475 to 2,747 | 5.4 to 5.7 |
| Job, transactional | 5 ms | 10 | former | 2 | 1,240 to 1,245 | 5.0 |
| | | | new | 2 | 2,023 to 2,907 | 9.9 |
| Job, `[NoTransaction]` | 5 ms | 1 | former | 3 † | 397 to 842 | 3.2 to 3.6 |
| | | | new | 3 | 919 to 933 | 9.3 to 9.7 |
| Job, `[NoTransaction]` | 5 ms | 3 | former | 1 | 1,857 | 4.9 |
| | | | new | 2 | 2,273 to 2,685 | 7.3 to 8.3 |
| Job, `[NoTransaction]` | 5 ms | 10 | former | 2 | 1,575 to 1,634 | 5.0 |
| | | | new | 2 | 2,881 to 2,937 | 9.9 |
| Outbox, one consumer | 5 ms | 1 | | 1 | 125 | 90.9 |
| Outbox, inbox, transaction | 5 ms | 1 | | 1 | 88 | 90.9 |

The arm "Outbox, inbox, transaction" is new: a consumer in the handler form behind the inbox stage, which owns the
consumer's transaction, on the PostgreSQL inbox. It has the guarantees of a transactional job.

The delay from an enqueue to the start of the run, in milliseconds, on an idle queue at 100 jobs per second. The first
four rows are from runs of their own with 1,000 jobs each, two or three that were quiet at both checks, the last one from
the runs above with 300:

| Arm | Work | Nodes | Former claim, p50 | p99 | New claim, p50 | p99 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Job, transactional | none | 1 | 3.5 to 3.7 | 5.9 to 48.1 | 2.6 to 3.1 | 8.7 to 17.0 |
| Job, transactional | none | 10 | 3.8 to 3.9 | 14.0 to 27.0 | 2.8 to 3.1 | 6.0 to 11.3 |
| Job, `[NoTransaction]` | none | 1 | 3.1 to 3.2 | 7.1 to 9.1 | 2.3 to 2.8 | 7.0 to 13.0 |
| Job, `[NoTransaction]` | none | 10 | 3.4 to 3.6 | 16.7 to 16.8 | 2.3 to 3.0 | 6.5 to 6.8 |
| Both | 5 ms | 10 | 5.8 to 6.6 | 9.0 to 12.0 | 6.4 to 7.2 | 17.4 to 40.0 |

What the figures say:

- **The bar is met, by a small margin.** With ten nodes and handlers that do nothing the job store delivers 2,721 to
  3,102 per second (transactional; median 2,750) and 2,805 to 3,249 (`[NoTransaction]`; median 2,960), the outbox at one
  node 2,553 to 2,865 (median 2,660). The medians are 3 % and 11 % above the outbox's, but the ranges overlap: the
  slowest quiet run of a job arm is below the fastest one of the outbox. Of the runs that were quiet before but not
  after, one `[NoTransaction]` run (2,457) was below every run of the outbox. Every quiet run is above the 2,514 to 2,593
  the outbox delivered on 2026-12-18.
- **At ten nodes the new claim delivers about 2.2 times as much as the former, at one node about 1.7 times.** Two
  steps did it, told apart in an earlier series at ten nodes: leaving out what the read did not find and joining lock and
  renewal made each claim shorter, still at five jobs (1,197 to 1,377 before, 1,530 to 2,097 after, transactional);
  counting the room under the lock then made it ten jobs per claim.
- **Like for like, a transactional job delivers about three times as much as the outbox at one node** (2,256 to 2,372
  against 663 to 744) with a consumer that does nothing, 7 times with 1 ms of work and 11 times with 5 ms. There is no
  duration at which the two are equal. The bare outbox, without inbox and transaction, is ahead of a transactional job
  only when the consumer does nothing; with 1 ms of work it is at a fifth.
- **More nodes still do not raise the ceiling.** From three nodes to ten the rate of the former claim fell in this series,
  and with the new one it falls for a `[NoTransaction]` job that does nothing (3,602 to 4,451 against 2,805 to 3,249);
  in the other rows the ranges overlap or it stays about level. Three nodes have one or two quiet runs, so this is a
  hint and no result.
- **A job on an idle queue starts up to a millisecond sooner** when handlers do nothing. In the runs with 5 ms of work
  at ten nodes it started later than with the former claim, above all in the slowest cases. Those are two runs per claim
  with 300 jobs each, right after a drain; why is not found.
- **About half of the time a claim holds the lock is still round trips.** Sampled at ten nodes, about 55 % of it was
  waiting for the client's next statement and 15 % for the commit's flush. Joining the read of the due rows with their
  start would save one more round trip. It is not done: it would be a second form of that statement, for a claim that
  serves one queue, and the bar is met without it. Committing the claim with `synchronous_commit` off is not done either:
  after a crash of the database a job with `OnInterrupted.Fail` could start twice.

### The former claim, 2026-12-18

What this table says of the job store holds for the claim as it was then. Its outbox rows still hold.

Measured on 2026-12-18: Apple M4 Pro (14 cores, 48 GB), macOS 26.5.2, .NET 11 with server GC; PostgreSQL 17.12
(`postgres:17-alpine`) in a Podman 6.0.2 machine with 7 CPUs and 8 GiB, `fsync`, `full_page_writes` and
`synchronous_commit` on; one statement and its answer take 0.26 ms. No other load on the machine. Three runs of each
row, lowest to highest:

| Arm | Work | Nodes | Per second | Claims | Per claim | Start p50 ms | Start p99 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Job, transactional | none | 1 | 1,179 to 1,499 | 10,000 to 10,001 | 5.0 | 3.4 to 5.2 | 5.1 to 9.1 |
| Job, transactional | none | 3 | 1,831 to 1,860 | 10,000 to 10,001 | 5.0 | 5.3 to 5.5 | 7.0 to 7.8 |
| Job, transactional | none | 10 | 1,816 to 1,829 | 9,993 to 9,998 | 5.0 | 3.5 to 5.4 | 5.6 to 8.1 |
| Job, `[NoTransaction]` | none | 1 | 1,431 to 1,665 | 9,999 to 10,001 | 5.0 | 3.4 | 5.2 to 5.5 |
| Job, `[NoTransaction]` | none | 3 | 1,950 to 1,958 | 9,999 | 5.0 | 3.7 to 5.2 | 6.3 to 7.4 |
| Job, `[NoTransaction]` | none | 10 | 1,895 to 1,898 | 9,992 to 9,995 | 5.0 | 5.2 to 6.0 | 6.9 to 28.3 |
| Outbox, one consumer | none | 1 | 2,514 to 2,593 | 500 to 502 | 99.6 to 100.0 | 513 to 522 | 995 to 1,003 |
| Outbox, one consumer | none | 3 | 5,452 to 5,666 | 506 | 98.8 | 521 to 551 | 1,005 to 1,014 |
| Outbox, one consumer | none | 10 | 10,868 to 11,065 | 518 to 520 | 96.2 to 96.5 | 523 to 529 | 996 to 999 |
| Job, transactional | 5 ms | 1 | 836 to 875 | 15,921 to 16,409 | 3.0 to 3.1 | 3.9 to 4.0 | 5.5 to 6.1 |
| Job, transactional | 5 ms | 3 | 1,800 to 1,802 | 10,018 to 10,024 | 5.0 | 3.4 to 5.9 | 6.7 to 8.1 |
| Job, transactional | 5 ms | 10 | 1,772 to 1,778 | 9,997 to 10,000 | 5.0 | 5.7 to 5.8 | 7.7 to 8.2 |
| Job, `[NoTransaction]` | 5 ms | 1 | 931 to 944 | 16,655 to 16,903 | 3.0 | 3.6 | 5.7 to 5.9 |
| Job, `[NoTransaction]` | 5 ms | 3 | 1,873 to 1,914 | 10,208 to 10,237 | 4.9 | 3.1 to 5.5 | 5.3 to 7.6 |
| Job, `[NoTransaction]` | 5 ms | 10 | 1,887 to 1,921 | 9,994 to 10,000 | 5.0 | 3.0 to 3.1 | 4.2 to 5.4 |
| Outbox, one consumer | 5 ms | 1 | 128 | 500 | 100.0 | 681 to 724 | 995 to 1,011 |
| Outbox, one consumer | 5 ms | 3 | 379 to 381 | 503 to 505 | 99.0 to 99.4 | 700 to 887 | 1,004 to 1,013 |
| Outbox, one consumer | 5 ms | 10 | 1,379 to 1,386 | 518 to 520 | 96.2 to 96.5 | 710 to 815 | 1,003 to 1,008 |

What the figures said:

- **A claim takes five jobs on average when runs are short, not one and not ten.** Each run that ends wakes the worker,
  so the next claim starts while the jobs of the last one still count as running, and the room is ten less those: two
  claims in a row add up to ten. Depending on the row, none to 59 % of the claims take one job; the largest takes ten.
  One node with a handler that waits 5 ms takes three per claim.
- **A claim costs about 2.7 ms here, not 0.3 ms.** With three and ten nodes the claims follow one another without a gap
  under the advisory lock, 10,000 of them in 27 seconds. The claim transaction is about ten round trips of 0.26 ms
  each. So one database starts 1,800 to 1,950 jobs per second, however many nodes there are.
- **At one node the job store delivers less than the outbox when the consumer does nothing** (1,179 to 1,665 against
  2,514 to 2,593 per second) **and about seven times as much when it waits 5 ms** (836 to 944 against 128): the outbox
  delivers one event after another per node, the worker runs ten jobs at once.
- **The rate of the job store does not fall when nodes are added, and does not rise beyond three.** It rises from one
  node to three and stays there at ten (the same to 3 % lower). The outbox rises with every node, because its claim is
  one statement for 100 events: at ten nodes it delivers 11,000 per second with a consumer that does nothing, six times
  the job store, and 1,380 with one that waits 5 ms, three quarters of the job store.
- **A job starts 3 to 6 ms after its enqueue** (99th percentile below 10 ms, one run 28 ms), because the enqueue wakes
  the worker of its node. An event waits for the outbox's next poll: half a second in the median, one second at most.

The conditions limit what follows from this. The nodes share one process and its cores, and the database runs in a
virtual machine on the same computer: the figures compare the arms and are no capacity of a deployment. The outbox
consumer is the bare descriptor, without inbox and without transaction, which favours the outbox; the measurement of
2026-12-22 has the arm with both.

## Open for the build

- **Load with many tenant stores is not measured.** The load of one store is, above. If the claim proves too slow with
  many tenant stores, the poll of idle stores is what to slow down first.
- **Progress** (a later spec) must not be written to the job row: a transactional job under repeatable read would then
  fail to finish, as with a lease on that row. The cancel request has the same effect and is accepted: the handler
  runs again (ADR-0147) or stops.
