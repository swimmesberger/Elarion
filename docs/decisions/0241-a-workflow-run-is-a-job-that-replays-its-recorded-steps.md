---
type: Architecture Decision Record
title: "ADR-0241: A workflow run is a job that replays its recorded steps"
description: "A workflow run is a row of the job store whose advance runs the workflow method from its start and answers recorded steps from two tables of its own; an advance goes on through the steps it can run, a step is fenced by a hold on the job row and has an id derived from the run and its name, one open run per key rests on a partial unique index, and a suspended advance abandons the method; rejected are a stored position, an engine of its own, one step per advance and a suspension by exception."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-19T23:00:00Z }
status: stable
---
# ADR-0241: A workflow run is a job that replays its recorded steps

- Status: Accepted (2026-12-19)
- Date: 2026-12-19
- Related: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (durable jobs), [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md)
  (the job row as the one durable wake-up), [spec 0083](../../specs/0083-workflows.md) (what it must do),
  [Durable work](../durable-work.md), section 5 (the design, and why replay)
- Amended by: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (point 2: a run is
  a row of its own that goes on by a message of a queue, and no job; replay, the records and the derived step ids stay) and
  [ADR-0325](0325-a-workflow-advance-is-fenced-by-its-message.md) (decision 4: the message fences a step)

## Context

A process of several commands is written by hand today: a job per step that enqueues the next, a status column, a
deadline job for a wait, a second chain for taking things back. Spec 0083 makes it one method whose steps are
recorded once and that goes on after a crash or a deployment from what it has done. The design page chose replay over
a stored position and the job store as the run's carrier; building the first pull request had to settle how a run maps
onto the job store, how far an advance goes, how a step is protected against a node that lost its lease, how a start
stays unique across nodes, and how an advance stops in the middle of an `async` method.

## Decision

1. **Replay.** Every advance creates the workflow and runs its method from the start. `StepAsync(name, request)`
   answers the recorded answer when a record of that name exists, and runs the step's handler through its whole
   pipeline when none does. A name asked for twice in one pass fails the run naming the step; a step without a record
   while an earlier record was not asked for yet means the code no longer fits the record (a stalled run, FR-030).
2. **A run is a job row.** The run's id is its job's id, its name the workflow's, its command the workflow's input.
   Claim, lease, retries, tenant, retention, cancel and `jobs.changed` are the job's; a run's state is read from its
   job. `Elarion.Workflows` adds two tables in a migration stream of its own, the run (tenant, workflow, key, latest)
   and its step records (position, name, step id, state, answer, error), so a host without the package has neither.
3. **An advance goes on through the steps it can run.** After a step it continues with the next, and ends only when
   the method returns, a retry is needed, or the run fails for good. A chain of N steps costs one claim, two reads of
   the record and one transaction per step, and its lease is renewed as a long job's is.
4. **A step is fenced by its job row.** A step whose handler runs in the command transaction holds the job row
   (`FOR SHARE` on PostgreSQL), runs the handler and inserts its record in one transaction, so writes and record commit
   or roll back together and a node that lost its lease commits neither. A `[NoTransaction]` command and a query run at
   least once and write their record afterwards behind the same hold.
5. **A step's id is derived:** a version-7 UUID with the time of the run's id and a hash of the run's id and the step's
   name (a version-8 UUID, all hash, until spec 0165: a step's job then came before every other job in a list, which is in
   the order of the ids; a step that was tried before that change and is tried again after it has two). It is the same in every attempt and on every node, and `IJobContext.JobId` answers it inside the step, without a write before the step runs.
6. **One open run per workflow and key rests on a partial unique index** over the runs flagged as the latest of their
   key. A start reads the latest run of the key under every name and alias of the workflow, answers it when it is open,
   clears the flag of one that ended, and inserts with `ON CONFLICT DO NOTHING`; a start that loses a race reads again
   and answers the winner's run. The flag also answers "the latest run of a key".
7. **An advance that must stop abandons the method.** `StepAsync` hands the method a task that never completes and
   signals the driver, which ends the advance. Nothing continues the method later; the next advance replays it. A test
   shows the abandoned method collected, with and without runtime async.
8. **An answer is stored as JSON through the host's composed metadata.** The answer type is a root of its handler's
   module already, so no generator step is added and nothing is read by reflection; the request is never stored. A
   workflow's input becomes a root of its module.
9. **An exception retries the advance; an error result ends the run.** An exception from the method or a handler is a
   bug and is retried as a job's attempt is. A failed result that the method returns fails the run for good, whatever
   its kind.

## Consequences

- Workflows inherit the job store's operations, limits and ceiling: every advance is a claim, and the claim is the
  store's measured ceiling. Continuing through the steps in one advance keeps a short chain at one claim.
- A long chain holds one lease for its whole length; the lease renewal that covers a long job covers it.
- A transactional step pays a hold on the job row in its transaction. Without it a node that lost its lease would run
  the step's writes and only then meet the unique index of the record.
- The workflow method must be deterministic in the order of its steps. The build checks the usual causes (FR-035 to
  FR-037), and the test host replays every advance a second time and fails the test on a difference.
- A step's answer type must come from a module the host composes; an answer whose type has no metadata fails the step
  and names the type.
- An abandoned method's `finally` blocks do not run. FR-037 refuses a step inside `using`, `try … finally` and `lock`.
- `StartAsync` takes the workflow and its input type as two type arguments: C# cannot infer the input type from the
  workflow alone.
- Under a store per tenant a run lives in its tenant's store with its job, as every job does that is not across
  tenants. A start, read or find in no tenant there is refused by name before any statement; runs across tenants
  would follow the job store's pattern, with tables of their own in the catalog, if an application needs them.

## Rejected alternatives

- **A stored position instead of replay.** The method would be cut into states that the generator rewrites, and a
  change of the code between two steps would land in the middle of a rewritten method. It stays the fallback if the
  analyzers prove not dependable, over the same tables.
- **An engine of its own,** with its own table of timers, claim and lease. It would repeat the job store and its
  operations, and give an operator a second place to look.
- **One step per advance.** A chain of N steps would cost N claims and N wake-ups on the store's ceiling, for no gain in
  safety: every record is fenced on its own.
- **Suspending by throwing through the method.** A `catch` in the method could swallow it and run on as if the step
  had answered.
- **The job store's once-key for the uniqueness of a run.** It frees the key when the job ends and ties the run to the
  job key's rules; a flag on the run also answers which run of a key is the latest.
- **A random step id written before the step runs.** It costs a write per step for what a hash gives for free.
