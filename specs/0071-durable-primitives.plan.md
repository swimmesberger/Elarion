---
type: Plan
title: "Plan 0071: durable primitives"
description: "How spec 0071 is built: a table of once-keys that points to the jobs, two statements over the existing index of waiting jobs, and a NOTIFY after the commit through a small signal in the SQL packages."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T20:00:00Z }
status: stable
---
# Plan 0071: durable primitives

How [spec 0071](0071-durable-primitives.md) is built, on
[ADR-0225](../docs/decisions/0225-the-job-row-is-the-one-durable-wake-up.md). It needs only the store of
[plan 0068](0068-durable-jobs.plan.md), and comes before [plan 0070](0070-jobs-across-tenants.plan.md), which uses the
once-key. Once and the waiting job are one pull request, the wake-up is a second.

## Once (FR-001 to FR-005)

```
elarion_job_once
  tenant_id text not null default ''   name text   once_key text     -- primary key
  job_id uuid not null                                              -- references elarion_jobs, on delete cascade
```

An enqueue with a key inserts its rows here first, `ON CONFLICT DO NOTHING`, one for the job's name and one for each
alias. When one of them exists, it reads the job and answers. So an old node, which writes the old name, and a new one,
which writes both, meet on the old name. A concurrent enqueue waits for the first one's commit at the primary key.

The job is written after its key, and a merge or a kept job has another id than the new row would have, so the reference is
checked at the end of the transaction (`DEFERRABLE INITIALLY DEFERRED`) and `job_id` is set by a second statement in that
case. The purge of ended jobs takes the keys with it.

## The waiting job (FR-006 to FR-009)

Overloads take the key as `string`, `Guid` or `long`, and none for a job without `[JobKey]`. `ELJOB012` is an analyzer
beside `ELJOB004`.

- Both compare the tenant, the key, and the name **or an alias**. The statement in `JobStatements.SingleWaitingAsync`
  compares the current name only; see the open points of [plan 0068](0068-durable-jobs.plan.md).
- Finding takes **no row lock**. `SingleWaitingAsync` does, so it cannot be used: a page would wait for a command, and the
  claim would skip the job the page reads.
- When cancelling changes no row, a second read tells *running* from *none*.

## Waking up (FR-010 to FR-013)

The seam is a small signal in `Elarion.Sql`: send a name, and be told when one arrives. `Elarion.Sql.PostgreSql`
implements it, so a host that names PostgreSQL has it and no further package is needed. It is the third listener beside
those for settings and client events; whether the three can share one connection is checked when it is built.

- **Sending** is a statement of its own after the commit, on a connection of its own, and at most one at a time per node:
  what is enqueued while one is on its way goes with the next.
- **Only when needed**: the node's own worker is off, or it has no free place. Otherwise ten nodes would wake for each
  job and queue for the claim's lock.
- **Under a store per tenant** the hint goes through the catalog and names the store. A worker that is woken looks into
  that store only. Idle stores may then be polled less often only if the worker also knows each store's next due time;
  otherwise retries and alarms would be late.
- After the listener has connected again the worker looks into every store once, because hints sent meanwhile are gone.
- SQLite has no implementation and keeps polling. All processes on one file are on one machine.

## Tests

- `Jobs/OnceKeyTests` on both databases: the scenarios, 20 enqueues at once, each waiting rule, a job that is merged and
  runs after the retention of the others, an old and a new name at once, the same key in two tenants.
- `Jobs/WaitingJobTests`: cancel and find in a transaction that rolls back, beside a command that holds the row, while the
  job runs, in another tenant, under a former name.
- `Jobs/JobWakeUpTests` on PostgreSQL: a node without a worker and one with a polling interval of a minute; a rollback; a
  listener that is cut off; a tenant's store. A benchmark for SC-002, with ten nodes.
- `Generators/JobGeneratorTests` for `ELJOB012`.

## Not checked yet

The cost of `NOTIFY` was measured with pgbench. The table of once-keys and everything inside Elarion's unit of work was
not tried.
