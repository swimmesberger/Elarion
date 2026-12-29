---
type: Architecture Decision Record
title: "ADR-0225: The job row is the one durable wake-up"
description: "Whatever has to happen later is a row of the job store, for jobs, schedules, alarms and workflows alike; an enqueue can happen once per key, recorded in a table beside the jobs; the waiting job of a key can be found and cancelled without its id; and on PostgreSQL a commit wakes the workers of other nodes with a NOTIFY after it."
status: stable
---
# ADR-0225: The job row is the one durable wake-up

- Status: Accepted
- Date: 2026-12-17
- Related: [ADR-0224](0224-tenancy-builds-on-jobs.md) (tenancy builds on jobs),
  [ADR-0231](0231-a-durable-object-is-a-class-whose-calls-are-transactions.md) (durable objects)
- Amends: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md), point 12 (workers only poll)
- Amended by: [ADR-0300](0300-the-nodes-of-a-host-share-one-channel.md) (what a hint is, and that it leaves the process only on a host that is set up for several nodes; point 4 on when a wake-up is sent stays),
  [ADR-0322](0322-what-only-several-nodes-need-rests-on-one.md) (how often the only node polls)

## Context

Cloudflare builds Workflows on Durable Objects, and the question was whether Elarion's jobs should stand on such an
object as well ([research note](../research/2026-12-17-cloudflare-durable-objects-and-workflows.md)). At the same time
three things around a job are still written by hand: a webhook that arrives twice has to remember whether it enqueued, a
deadline can only be cancelled by a job id that somebody stored, and a job committed by a node that runs none waits for
another node's next poll.

## Decision

1. **The job row is the one durable wake-up.** A delay, a retry, a schedule, the alarm of a durable object and later the
   sleep and the timeout of a workflow are all a due time in the job store, found by one worker. No other feature gets a
   table that is polled or a timer that must survive a restart.

2. **Enqueue once**: `JobOptions.OnceKey`. The same key for the same job adds no second one for as long as the first is
   kept. The keys are rows of a small table of their own that point to the job and are deleted with it. Every enqueue with
   a key writes its row first, so the primary key decides a race.

3. **The waiting job of a key** can be found and cancelled by the job's command type and the key:
   `jobs.CancelWaitingAsync<CancelUnpaidOrder.Command>(orderId, ct)`. The answer tells *cancelled* from *running* and
   *none*, because a job that runs may fail and wait again.

4. **On PostgreSQL a commit wakes other nodes.** When the node that enqueued a due job cannot run it, because it runs no
   jobs or has no room, it sends a `NOTIFY` as a statement of its own after the commit, and the workers of other nodes
   look at once. It is a hint: a lost one costs a polling interval and no job. SQLite keeps polling.

## Evidence

`NOTIFY` makes commits that send one wait for each other. Measured on 2026-12-17 with pgbench on PostgreSQL 18.7 in a
container on one machine, one listener, one inserted row per transaction, three runs of five seconds each:

| Transactions per second | 1 client | 32 clients |
|---|---|---|
| no notification | 2,800 to 3,400 | 27,300 to 34,200 |
| `NOTIFY` inside the transaction | 2,350 to 2,400 | 5,100 to 5,600 |
| `NOTIFY` after the commit, as a statement of its own | 2,800 to 3,000 | 16,400 to 17,100 |

The last row sends one per commit. Point 4 sends far fewer.

The takeover of a dead worker's jobs stays in two steps on PostgreSQL as well. ADR-0221 found the need for it on SQLite,
but after an outage of the database every lease has expired, and one step would let the first worker that is back take
the jobs of all that still live.

## Consequences

- The job store gets one more table, and an enqueue with a once-key one more statement.
- A once-key protects for as long as its job is kept, seven days after success by default. A provider that repeats a
  webhook later than that needs a longer retention or a check in the data.
- PostgreSQL needs one more listening connection per node, also under a store per tenant, where the hint goes through the
  catalog and names the store.
- Whatever is built on jobs inherits their retries, history, metrics and the operator's view.

## Rejected alternatives

- **Jobs on top of durable objects.** An object's storage is its own, so the enqueue would be a second commit, and a
  queue as an object would run in one place, while any free node should take a job.
- **Deriving the job's id from the once-key**, without a table. It was the first plan and fails: when the command is merged
  into a waiting job, the key needs a marker that is deleted before that job has run; the answer could not name the real
  job; and the upsert of `Keep` and `Replace` covers only one unique index, so a repeated key would end in an error.
- **A once-key across all jobs of a tenant.** One event that enqueues two different jobs under its id would silently lose
  the second.
- **Cancelling with a whole command** (`CancelWaitingAsync(new CancelUnpaidOrder.Command(id))`). The compiler checks the
  key's type, but every other required member needs an invented value.
- **`NOTIFY` inside the transaction.** It could not be lost, and it costs most of the throughput of commits.

## Links

- [Spec 0073](../../specs/0073-durable-primitives.md) and its [plan](../../specs/0073-durable-primitives.plan.md).
