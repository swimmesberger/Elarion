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
- `JobError.RetryAfter(TimeSpan, string?)` is an `ErrorKind.Internal` error whose `Data` carries the delay. A direct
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
write lock: sweep, then per queue with room take due rows of known names whose key is not running, one per key, with
`FOR UPDATE SKIP LOCKED`, and set worker, attempt and start. The unique index on running keys is the second line.

**Lease** (FR-033 to FR-037). Renewed every 10 seconds for 30. The sweep marks an expired worker as suspected and,
when 10 seconds later the mark still stands, moves its jobs by their rules. A renewal clears the mark. The renewal and
the poll also bring back `cancel_requested` for the worker's own jobs.

- A worker whose renewal fails cancels its jobs at 30 seconds (FR-035). A busy SQLite database does not count as a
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

## Open for the build

- **Load is not measured.** If the benchmark shows the claim too slow with many tenant stores, the poll of idle stores
  is what to slow down first.
- **Progress** (a later spec) must not be written to the job row: a transactional job under repeatable read would then
  fail to finish, as with a lease on that row. The cancel request has the same effect and is accepted: the handler
  runs again (ADR-0147) or stops.
