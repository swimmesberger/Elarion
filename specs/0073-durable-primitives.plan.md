---
type: Plan
title: "Plan 0073: durable primitives"
description: "How spec 0073 is built: a table of once-keys that points to the jobs, two statements over the existing index of waiting jobs, and a NOTIFY after the commit through a small signal in the SQL packages."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T20:00:00Z }
status: stable
---
# Plan 0073: durable primitives

How [spec 0073](0073-durable-primitives.md) is built, on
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

**Decided while building it.**

- An enqueue without a once-key sends the statements it sent before; a test counts them. A new key costs one
  statement more. A repeated key is one statement on PostgreSQL, which inserts and reads the existing key in one
  `WITH`, and two on SQLite.
- The names of a job are written in one order on every node, so an old and a new node wait for each other at the same
  row and never in a circle.
- Outside a unit of work an enqueue with a key opens a transaction of its own, because the reference is checked at the
  commit.
- When the purge deletes a key's job between the two statements of an enqueue, the enqueue throws and says to enqueue
  again. It does not retry by itself.
- SQLite has the same deferred reference, and a trigger that deletes the keys of a deleted job, because a connection
  string can switch foreign keys off there. With them off, nothing checks the reference at the commit.

## The waiting job (FR-006 to FR-009)

Overloads take the key as `string`, `Guid` or `long`, and none for a job without `[JobKey]`. `ELJOB012` is an analyzer
beside `ELJOB004`.

- Both compare the tenant, the key, and the name **or an alias**, as `JobStatements.SingleWaitingAsync` does; see
  "Former names" in [plan 0068](0068-durable-jobs.plan.md).
- Finding takes **no row lock**. `SingleWaitingAsync` does, so it cannot be used: a page would wait for a command, and the
  claim would skip the job the page reads.
- When cancelling changes no row, a second read tells *running* from *none*.

**Decided while building it.**

- There is no overload without a key. A job without a `[JobKey]` on a member, or with a constant one, is rejected by
  `ELJOB012` and at run time: its waiting job is cancelled by the id the enqueue answered. A keyless overload can
  follow when a case needs it.
- Both calls compare the label an enqueue in the same scope would write. In no tenant and in the system scope that is
  the job of no tenant, unlike `GetAsync`, which sees every job there. A cancel that saw all tenants would cancel one
  job per tenant.
- The descriptor carries `KeyScope` and `KeyValueType`, which the generator emits, so the check at run time and the
  key's text need no reflection. A number or an enum takes the `long` overload.
- `FindWaitingAsync` answers the job that is due first. While an old and a new node have each left a waiting job
  under their name, `CancelWaitingAsync` cancels both.
- `ELJOB012` also covers a command whose handler has no `[Job]`.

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
