---
type: Research note
title: "DBOS Transact: durable workflows and queues as a library on PostgreSQL"
description: "How DBOS stores, claims, replays and recovers workflows in PostgreSQL tables: step identity by ordinal with a name check, ownership instead of leases, recovery by executor id, queues, patching, transactional steps, and what its authors learned about PostgreSQL at scale."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---

# DBOS Transact: durable workflows and queues as a library on PostgreSQL

Scope: input for designing durable multi-step workflows and a durable job queue in Elarion, which runs on one to
ten nodes and the one PostgreSQL the application already has. DBOS is, with Absurd, the project closest to that
deployment shape, so this note goes down to tables, columns and the recovery path. The companion notes cover
[Absurd](2026-12-16-absurd-durable-work.md), [Restate](2026-12-16-restate-durable-work.md) and
[Inngest](2026-12-16-inngest-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the documentation, the source of the Python library (the
reference for every code statement below), the authors' blog, and the pricing and license pages. Each claim carries
the key of its source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is a conclusion
of this note, not a statement of a source. Nothing was run.

Versions read: `dbos-transact-py` at commit 50e0320 (2026-12-15, release 3.8.0) and `dbos-docs` at 21a26a8.

## 1. What it is

- A library, not a server: workflows run inside the application's processes and their state is in PostgreSQL
  [dbos-arch]. SQLite also works, mainly for development and tests [dbos-testing].
- License MIT [dbos-py]. Releases on 2026-12-16: Python 3.8.0, TypeScript 5.8, Go 1.11.0, Java 1.4.0, Rust 0.6.0
  [dbos-py-rel] [dbos-ts-rel] [dbos-go-rel] [dbos-java-rel] [dbos-rs-rel]; the documentation calls the Rust library
  not yet ready for production [dbos-rust].
- **No .NET library**: neither the documentation nor the organisation's repositories contain one [dbos-docs-home]
  [dbos-org].
- Beside the application only PostgreSQL is needed. The "system database" may be the application's own database or
  a separate one [dbos-config].
- Two commercial parts matter for a comparison. *Conductor* is the control plane (dashboard, recovery, retention);
  *Enterprise Extensions* is a proprietary package that contains, among others, **workflow suspension**, automatic
  version upgrade and sharding [dbos-ent]. Plans start at $99 a month, and self-hosting Conductor needs the
  Enterprise plan [dbos-pricing].

## 2. Programming model

Functions with decorators. A workflow is ordinary code that calls steps:

```python
@DBOS.step(retries_allowed=True, max_attempts=5)
def charge(order_id): ...

@DBOS.workflow()
def fulfil(order_id):
    payment = charge(order_id)                            # ordinal 1
    DBOS.sleep(3600)                                      # ordinal 2
    decision = DBOS.recv("approval", timeout_seconds=86400)  # ordinal 3, and 4 for its timeout
    if decision is None:
        return "expired"
    ship(order_id, payment)                               # ordinal 5

# elsewhere: DBOS.send(workflow_id, "approved", topic="approval")
```

The workflow body must be deterministic; everything that reads the clock, random numbers or the outside world
belongs in a step [dbos-wf]. A workflow is started directly or put on a queue; a caller-chosen workflow id is the
idempotency key [dbos-wf].

## 3. Storage and execution

**Tables** (schema `dbos`) [dbos-tables] [dbos-mig]:

| Table | Key and the columns that matter |
| --- | --- |
| `workflow_status` | `workflow_uuid` PK; `status`, `name`, `class_name`, `config_name`; `executor_id`, `owner_xid`, `application_version`, `recovery_attempts`; `queue_name`, `queue_partition_key`, `priority`, `deduplication_id`, `delay_until_epoch_ms`; `workflow_timeout_ms`, `workflow_deadline_epoch_ms`; `parent_workflow_id`, `forked_from`; timestamps as epoch milliseconds |
| `workflow_input`, `workflow_output` | arguments; result or error. Split from the status row so that it stays narrow |
| `operation_outputs` | PK (`workflow_uuid`, `function_id`); `function_name`, `output`, `error`, `child_workflow_id`, start and end time |
| `notifications` | `message_uuid` PK; `destination_uuid`, `topic`, `message`, `consumed`, `consumed_by_function_id` |
| `workflow_events`, `streams` | values a workflow publishes to the outside, by key |
| `queues`, `workflow_schedules`, `application_versions` | queue configuration, cron schedules, known versions |

- States: `ENQUEUED`, `DELAYED`, `PENDING` (running), `SUSPENDED`, `SUCCESS`, `ERROR`, `CANCELLED`,
  `MAX_RECOVERY_ATTEMPTS_EXCEEDED` (the dead letter) [dbos-tables].
- Cost: one write per step and two per workflow [dbos-arch].
- **Claim.** Each worker polls each queue, by default every second with jitter; contention doubles the interval, up
  to 120 seconds [dbos-queue-py]. Rows are taken in order of priority, then creation time, with
  `FOR UPDATE SKIP LOCKED` when the queue has no shared limit. When it has a global concurrency or rate limit, the
  worker first takes a transaction-level advisory lock on the queue (or partition), so that counting and claiming
  are one step [dbos-sysdb]. The claim sets `PENDING`, `executor_id`, `owner_xid`, the version and the deadline,
  and adds one to `recovery_attempts` [dbos-sysdb].
- **No lease and no heartbeat.** A running row only says which executor has it; nothing in the row expires
  [dbos-sysdb].
- **LISTEN/NOTIFY** wakes `recv` and readers of events and streams, with a fallback poll every 60 seconds. It is
  not used to wake queue workers [dbos-sysdb-pg] [dbos-queue-py].

**Recovery after a crash** means putting the `PENDING` rows of a dead executor back to `ENQUEUED`
[dbos-recovery-py]. Somebody has to say who is dead [dbos-recovery]:

1. The same executor, when it starts again, recovers rows with its own `executor_id` and version.
2. The operator or the application calls `DBOS.recover_workflows([executor_ids])` [dbos-py-main].
3. Conductor (commercial) sees a closed WebSocket, waits (60 seconds by default), and recovers on another executor
   [dbos-cond-rec].

`executor_id` is `local` unless it is configured or Conductor is used [dbos-config] [dbos-py-main]. Two nodes with
the default id would therefore each recover the other's running workflows when they start (inferred). The ownership
check below limits the damage to repeated work.

**Ownership.** Each execution writes a token, `owner_xid`, and every checkpoint checks it in the same transaction.
An execution that lost ownership gets a conflict error, stops, and returns the result the winner records
[dbos-concurrent] [dbos-sysdb]. The step body itself may already have run twice [dbos-concurrent].

## 4. Step identity and determinism

- **Both, with different jobs: the ordinal is the key, the name is the check.** `function_id` counts the operations
  of a workflow in call order; on replay the recorded row is looked up by ordinal, and if its `function_name`
  differs the workflow fails with `DBOSUnexpectedStepError` [dbos-sysdb].
- Arguments are not compared [dbos-sysdb]. A second, different completion for one ordinal raises a nondeterminism
  error [dbos-sysdb].
- Errors are recorded like results and raised again on replay [dbos-step].
- Parallel steps must be *started* in a deterministic order; `DBOS.reserve_step` reserves an ordinal in advance for
  code that cannot guarantee that [dbos-wf].
- A check by name does not see two calls to the same step swapped, or one more iteration of a loop (inferred).

## 5. Retries, timeouts, cancellation, compensation

- Step retries are **off by default**; with `retries_allowed` the defaults are 3 attempts, 1 second, factor 2, at
  most 3600 seconds. They run in memory, so a crash starts the count again; `durable_retries=True` records each
  attempt [dbos-step].
- An uncaught exception ends the workflow in `ERROR`; DBOS does not retry it [dbos-wf].
- Crash recovery is counted apart from that: after `max_recovery_attempts` (100) the workflow goes to the dead
  letter state [dbos-wf].
- A workflow timeout is a deadline stored in the row, so it survives a restart, and it cancels child workflows as
  well [dbos-wf]. Cancellation takes effect at the next step [dbos-mgmt].
- No compensation or saga feature was found in the documentation.

## 6. Waiting

- **Sleep** records the wake-up time as a step; a restarted workflow sleeps only for the rest [dbos-wf].
- In the open-source library a waiting workflow **stays in memory**, holds its thread or coroutine and counts
  against queue concurrency. `suspend=True`, which parks it in the database, needs Enterprise Extensions [dbos-wf]
  [dbos-ent].
- **Messages** go to one workflow id and an optional topic. `send` inserts a row into `notifications`; `recv` takes
  the oldest unconsumed row of the topic and records its own result in the same transaction [dbos-comm]
  [dbos-sysdb].
- **An early message is safe**: it waits in the table until `recv` asks [dbos-comm]. It cannot be sent before the
  workflow row exists; sending to an unknown id is an error [dbos-sysdb].
- Human approval is a `recv` with a long timeout [dbos-comm]. A timeout returns `None` and is recorded as the
  result of the step, so a replay takes the same branch even if the message has arrived since [dbos-sysdb].

## 7. Versioning running workflows on deploy

- Every row carries `application_version`, by default a hash of the source of all workflows, or a configured value.
  Workers claim and recover only rows of their own version [dbos-upgrade]. Old versions are drained by leaving old
  processes running, for example blue-green [dbos-upgrade].
- **Patching** is the alternative: `if DBOS.patch("new-check"):` records a marker step for new runs and returns
  false for runs that were already past that point; `deprecate_patch` removes it later in a second deploy. It needs
  a pinned version, since otherwise each change produces a new one [dbos-upgrade].
- On a system with rolling deploys and no old processes left, a source hash strands running workflows until
  somebody resumes or forks them (inferred).

## 8. Queues

| Feature | DBOS |
| --- | --- |
| Concurrency | per worker and global; global counts `PENDING` rows, old versions included |
| Rate limit | `limiter` with `limit` and `period`, a rolling window over started workflows |
| Per key | a partition key with its own concurrency, worker concurrency and limiter |
| Priority | integer, lower first; unset is 0, the highest |
| De-duplication | `deduplication_id`, unique per queue while the workflow is active; raise, or return the existing one |
| Debounce | `Debouncer`: restart the delay per key, last input wins, optional maximum wait |
| Delay, cron | `delay_until`; schedules in a table, with optional backfill |

All from [dbos-queue], cron from [dbos-sched]. Queue settings are rows and can change at run time [dbos-queue]. A
partial unique index on (`queue_name`, `deduplication_id`) enforces de-duplication [dbos-mig].

## 9. Transactions

- **Step and data together: yes.** A *datasource* transaction inserts the step result into `datasource_outputs` (PK
  `workflow_id`, `step_id`) in the application's database, in the same transaction as the step's writes, so the
  step takes effect once. The row is deleted when the workflow completes [dbos-tx] [dbos-ds]. It is a second
  checkpoint table because the system database may be elsewhere (inferred).
- An ordinary step is at least once: it can repeat if the process dies between the effect and the checkpoint
  [dbos-step].
- **Start in the application's transaction: yes**, when both are in one database:
  `client.enqueue_in_transaction(conn, …)` and `send_in_transaction` [dbos-client], or from SQL the functions
  `dbos.enqueue_workflow(…)` and `dbos.send_message(…)` [dbos-tables].

## 10. Operating and testing

- Library and CLI can list, cancel, resume, **fork** (new id, copies the results before step N) and **rewind**
  (same id, finished workflows only) [dbos-mgmt]. The dashboard is Conductor [dbos-ent].
- Retention policies are a Conductor feature; the library offers deletion as an API call [dbos-retention]
  [dbos-mgmt].
- Optional OpenTelemetry spans per workflow and step; a workflow taken from a queue begins a new trace by default
  [dbos-otel].
- Tests use a SQLite system database, or reset the PostgreSQL one between tests [dbos-testing].

## 11. What production use taught its authors

- **Dequeue** [dbos-blog-queues]: `SKIP LOCKED` first; then they found that running the claim at `REPEATABLE READ`
  caused serialization failures, so only queues with global limits kept it (the code has since moved those to an
  advisory lock [dbos-sysdb]); then partial indexes cut the CPU cost. They report over 30,000 workflows per second.
- **NOTIFY** [dbos-blog-notify]: a transaction that notifies takes one global lock at commit, across its flush to
  disk. A trigger per stream write was limited to 2,900 writes per second. Collecting notifications and sending
  them in a separate batch, with polling as the source of truth, gave about 60,000.
- A competitor's benchmark of December 2026 measured 1,419 ten-step workflows per second for DBOS on PostgreSQL 18,
  and about 21 minutes to recover from the permanent loss of a zone, which its authors attribute in part to a
  network setting [restate-bench]. The vendor of the winner published it.

## 12. What Elarion should take, and what not

All inferred.

Take:

- The table split: a narrow status row, payloads apart, partial indexes over only the rows in flight.
- Storing both ordinal and name, and stopping on a mismatch. Which one is the key is open: DBOS's ordinal makes
  every inserted step a breaking change without a patch, so the name as key with the ordinal as check looks better
  for Elarion. A source generator can add checks at build time, such as a clock read in a workflow body.
- The recorded timeout of a wait, and messages that wait in a mailbox.
- The step checkpoint inside the application's transaction. Elarion's SQL session is already the unit of work, and
  there is one database, so one checkpoint table is enough.
- Starting a workflow in the caller's transaction, as the ordinary case and not as a special client method.
- An advisory lock for queues with a shared limit, plain `SKIP LOCKED` for the others; polling as the truth and
  NOTIFY only as a hint, at most one per transaction.

Do not take:

- Recovery by executor id. It needs a stable id per node and someone who declares a node dead. A lease with a
  heartbeat and a fencing token lets every surviving node recover, with nothing beside the application.
- Waiting in memory. On a small application an approval that lasts a week must not hold a slot.
- The source hash as the default version. Where a deploy replaces all nodes, running workflows must continue on new
  code.

## Could not verify

- Whether a .NET library is planned; the sources only show that none is published.
- The default-id hazard in section 3 and the limits of the name check in section 4 were read from code, not tried.
- The throughput figures, which are the vendors' own.
- The other languages were checked for version and license only.

## Sources

All accessed 2026-12-16.

[dbos-arch]: https://docs.dbos.dev/architecture
[dbos-docs-home]: https://docs.dbos.dev/
[dbos-tables]: https://docs.dbos.dev/explanations/system-tables
[dbos-concurrent]: https://docs.dbos.dev/explanations/concurrent-executions
[dbos-recovery]: https://docs.dbos.dev/production/workflow-recovery
[dbos-cond-rec]: https://docs.dbos.dev/conductor/distributed-recovery
[dbos-retention]: https://docs.dbos.dev/conductor/retention
[dbos-ent]: https://docs.dbos.dev/enterprise-extensions
[dbos-rust]: https://docs.dbos.dev/rust/programming-guide
[dbos-wf]: https://docs.dbos.dev/python/tutorials/workflow-tutorial
[dbos-step]: https://docs.dbos.dev/python/tutorials/step-tutorial
[dbos-queue]: https://docs.dbos.dev/python/tutorials/queue-tutorial
[dbos-sched]: https://docs.dbos.dev/python/tutorials/scheduled-workflows
[dbos-tx]: https://docs.dbos.dev/python/tutorials/transaction-tutorial
[dbos-comm]: https://docs.dbos.dev/python/tutorials/workflow-communication
[dbos-mgmt]: https://docs.dbos.dev/python/tutorials/workflow-management
[dbos-upgrade]: https://docs.dbos.dev/python/tutorials/upgrading-workflows
[dbos-testing]: https://docs.dbos.dev/python/tutorials/testing
[dbos-otel]: https://docs.dbos.dev/python/tutorials/logging-and-tracing
[dbos-client]: https://docs.dbos.dev/python/reference/client
[dbos-config]: https://docs.dbos.dev/python/reference/configuration
[dbos-org]: https://github.com/dbos-inc
[dbos-py]: https://github.com/dbos-inc/dbos-transact-py
[dbos-py-rel]: https://github.com/dbos-inc/dbos-transact-py/releases
[dbos-ts-rel]: https://github.com/dbos-inc/dbos-transact-ts/releases
[dbos-go-rel]: https://github.com/dbos-inc/dbos-transact-golang/releases
[dbos-java-rel]: https://github.com/dbos-inc/dbos-transact-java/releases
[dbos-rs-rel]: https://github.com/dbos-inc/dbos-transact-rust/tags
[dbos-py-main]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_dbos.py
[dbos-sysdb]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_sys_db.py
[dbos-sysdb-pg]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_sys_db_postgres.py
[dbos-queue-py]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_queue.py
[dbos-recovery-py]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_recovery.py
[dbos-mig]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_migration.py
[dbos-ds]: https://github.com/dbos-inc/dbos-transact-py/blob/main/dbos/_datasource.py
[dbos-blog-queues]: https://www.dbos.dev/blog/making-postgres-queues-scale
[dbos-blog-notify]: https://www.dbos.dev/blog/postgres-listen-notify-scalability
[dbos-pricing]: https://www.dbos.dev/dbos-pricing
[restate-bench]: https://restate.dev/blog/durable-execution-benchmark
