---
type: Plan
title: "Plan 0084: the queue chosen at enqueue, and an order among queues"
description: "How spec 0084 is built: the queues of a job are declared on its attribute so every node of the build knows them, an enqueue names one of them, and the worker asks the claim for the queues in the order of a priority from the configuration; no new table, column or statement."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-19T15:00:00Z }
status: stable
---
# Plan 0084: the queue chosen at enqueue, and an order among queues

The plan names the choices [spec 0084](0084-queue-choice-and-order.md) rests on. It is one pull request on the branch of
the durable work, after `jobs status` of [plan 0082](0082-operating-jobs.plan.md).

## Decided, and open to change

1. **The priority is the queue's, not the job's.** A node already asks the claim once per queue with room, so an order
   among queues is the order of those questions: no statement more, no change to the claim's sort and no new index.
   *Rejected:* a priority number per job, which changes the sort of the claim, the store's measured ceiling, needs an
   index by priority, and starves work in a way nobody sees in a list of queues.
2. **A job declares the queues it may wait in** (`OtherQueues` beside `Queue`). A node learns its queues from the jobs
   of its build, and it asks the claim only for those; a job in a queue no job of the build declares would never start.
   Declared queues are known to every node of the build, to `jobs.queues.list` and to `jobs status`. *Rejected:* any
   name at enqueue, with the worker reading the queues from the table, which costs the claim a statement and lets a
   typing error park jobs in a queue nobody serves. *Rejected:* queues declared in the configuration, which differs
   from node to node by design (the limits), so the enqueuing node could know a queue the others do not.
3. **An undeclared queue is refused at enqueue,** before anything is stored (FR-003), and by the build where the name
   is a constant (FR-004, a new diagnostic in the `ELJOB` series).
4. **The priority is configuration, read at every claim,** like the limits: `Elarion:Jobs:Queues:{name}:Priority`. An
   operator changes it without a deployment. Nodes may disagree for a moment during a rollout, as for a limit.
   *Rejected:* a priority on the attribute, which would need a deployment to react to a backlog.
5. **Strict order, and the limit is the floor.** A queue below gets nothing while a queue above has due work it may
   start (FR-010). An upper queue with a limit per node below the node's places leaves the rest to the others
   (FR-011), which is how an application keeps a share for the lower tier. *Rejected:* weights (three premium jobs for
   every free one), which need a state per node and are hard to predict with few places; revisit if strict order with a
   limit proves too coarse. *It did:* [spec 0093](0093-queue-weights.md) adds weights among the queues of one priority.
6. **Equal priorities take turns as today** (FR-012): the rotation that exists stays, inside each group of equal
   priority. *Replaced by [plan 0093](0093-queue-weights.plan.md), choice 8.*
7. **`Replace` and `Merge` take the new enqueue's queue, `Keep` keeps the old one** (FR-007), as each does for the
   command: the newer request wins under the first two, the waiting job under the third.
8. **No operation changes a priority.** It stays configuration, as the limits do (plan 0082, choice 6).

## Decided while building

- **An undeclared queue throws `ArgumentException`,** as the other refusals of options do, before the store opens and
  before a once-key row is written. *Rejected:* an exception type of its own.
- **The build reports a constant undeclared queue** (`ELJOB013`, FR-004) in the analyzer that already looks at every
  enqueue. It judges only an inline `new JobOptions { Queue = <constant> }`; options held in a variable and a queue
  computed at run time are left to the enqueue's own refusal.
- **A priority is any whole number,** negative ones included, so a queue can be put below those that set none.
- **How "the queue above had no work" is known:** the claim walks the queues in the node's order and offers each the
  places the ones before did not claim. No statement asks first.
- **A hint wakes a poll of the whole store,** as before, which walks the queues in their order. A hint for a low queue
  therefore cannot start its job ahead of a higher queue's due work.
- **The worker warns at start about a priority for a queue no job declares.** A limit for such a queue stays silent,
  as before.
- **`jobs status` shows no priority.** The command may run with another configuration than the nodes, and it shows no
  limits either. `jobs.queues.list` answers the priority of the node that answers.
- **A hand-out to every tenant names its queue in `TenantJobsOptions.Queue`,** checked before any tenant gets a job.
  The queue is not part of the hand-out's once-key.
- **A schedule's job waits in the job's own queue.**

Known edges, both older than this change:

- The claim reads a bounded number of candidates per queue and starts one job per key. A higher queue whose due jobs
  all share one key claims fewer jobs than it has room for, and a lower queue gets places in that poll.
- FR-015 holds as a bound: one read per queue with room, one update when jobs were found, one count for a queue with
  a limit across nodes. In a single poll the order can make the count of statements differ by one either way.

## What changes

| Part | Where |
|---|---|
| `JobAttribute.OtherQueues`, `JobOptions.Queue`, the queues in `JobDescriptor` | `Elarion.Abstractions/Jobs` |
| the generator carries the declared queues; the diagnostic for a constant undeclared queue | `Elarion.Generators` |
| `JobQueueOptions.Priority`; the store kind's queues are all declared queues; the worker orders its rooms | `Elarion.Jobs` |
| the enqueue checks and writes the queue; `Replace` and `Merge` update it | `Elarion.Jobs` (`SqlJobs`) |
| `QueueInfo.Priority` | `Elarion.Jobs/Operations` |

No table, column, index or migration: `elarion_jobs.queue` exists.

## Tests

- The worker's order with a scripted set of queues: higher first, equal ones in turn, a limit leaves places, no
  priority behaves as before (the existing queue tests stay green unchanged).
- The enqueue: declared queue, default queue, undeclared queue refused with nothing stored, with a once-key, under
  `Keep`, `Replace` and `Merge`, through a retry, a takeover and an operator's retry.
- Two nodes: a premium job enqueued on a node without a place starts on the other without a poll.
- The generator: the descriptor's queues, and the diagnostic.
- The claim counts its statements before and after (FR-015); the load mode runs once with priorities set.

## Not decided yet

- **A store per tenant.** A priority holds inside each store. The order in which a node visits the tenants' stores is
  the store loop's and knows no tier, so a premium tenant with a store of its own gains nothing from this change. If an
  application needs that, the store loop needs an order, which is a change to tenancy and a spec of its own.
- **A job whose queue was renamed in the attribute.** Its stored jobs keep the old queue, which no job of the build
  declares then, so they never start. This is older than this change; `OtherQueues` gives the way out (keep the old
  name there until the queue is empty), and `jobs status` should name such jobs.
