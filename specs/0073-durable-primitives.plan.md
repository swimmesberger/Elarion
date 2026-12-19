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

**Decided while building it.**

- The seam is `ISqlHints` with `ISqlHintListener`: "hint" is the word of ADR-0225 for a wake-up that may be lost, and
  "signal" is taken by workflows. The channel is the fixed name `elarion_jobs`; two applications in one database cost
  each other an idle poll at most.
- A hint carries the store and the queue (`{store}/{queue}`; the store is empty on one database and the tenant's id
  under a store per tenant). A node without room for the queue stays asleep. Equal hints that wait for the send are
  one, and one statement carries up to 50.
- A node tells the others when its worker is off, does not run the queue, has no free place, or has reached the
  queue's limit per node. A retry and a schedule's run-now tell like an enqueue; a cancel request does not.
- The hint follows the commit as a participant of the session, not as after-commit work, which sees only a handler's
  unit of work. The wake-up of the node's own worker moved with it: it now follows the commit of every transaction the
  session sees. A transaction the session cannot follow wakes nobody, and its job is found at the next poll.
- The worker listens, not a hosted service: a node that runs no jobs opens no listening connection. Listening and
  sending use the host's pooled data source, the catalog's under a store per tenant, so they count against its pool:
  one connection held to listen, and one borrowed for the length of a statement to send.
- A hint wakes every listening node with room for the queue. Each reads first and claims only when it sees work, so
  the nodes that come second pay a read and, at worst, an empty claim.
- A listening connection that breaks is opened again after one second, doubling to thirty across attempts that fail,
  and from one second again after a connection that listened. A quiet connection is asked something every thirty
  seconds, because one that is half open neither delivers nor fails.
- A stop waits at most ten seconds for the two loops, so a host never waits for ever on a database that does not
  answer.
- The settings and the client-events listeners keep their own connections. They could share this one if they became
  listeners of `ISqlHints`, which would save up to two connections per node; that is a change of its own.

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

- **SC-002 is not shown.** The benchmark `jobs-wake-up` (`tests/Elarion.Benchmarks/Jobs/JobWakeUpLatencyRunner.cs`) ran
  once, on a machine loaded by other work: 24 ms in the median with the wake-up, 771 ms with polling only, 200 jobs,
  ten nodes. Its polling arm overstates plain polling, because all workers start together and poll at the same
  moments. It has to run again on an idle PostgreSQL.
- **Hints under load are not measured:** web nodes that only enqueue send a hint for every due job, and every node
  with room wakes. What that costs the claim at a few hundred enqueues a second is unknown.
- A scope with two transactions in a row has no test of its own for the hints; the session's contract covers it.
- The stop of the listener has no test of its own, and no NativeAOT publish was run.
