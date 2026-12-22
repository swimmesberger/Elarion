---
type: Architecture Decision Record
title: "ADR-0253: Queues of one priority share a node's starts by their weights"
description: "A queue's weight, read from the configuration at every claim, gives the queues of one priority shares of the jobs a node starts: each free place goes to the queue of the lowest pass (stride scheduling), passes live in memory per node and store, a queue that cannot start a job banks nothing, shares count starts and not running time, and the claim sends no statement for it; this differs from fair shares between tenants because it orders the claim's few questions per queue instead of the rows inside one."
status: stable
---
# ADR-0253: Queues of one priority share a node's starts by their weights

- Status: Accepted
- Date: 2026-12-21
- Related: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (queues and their limits),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the tier of one to ten nodes),
  [spec 0084](../../specs/0084-queue-choice-and-order.md) and its plan, choice 5,
  [spec 0093](../../specs/0093-queue-weights.md)

## Context

Spec 0084 gave queues a priority. A node offers its free places to the queue of the highest priority first. A
`PerNode` limit on that queue keeps places for the queues below, and queues of one priority take turns. Its plan
rejected weights: they "need a state per node and are hard to predict with few places". It said to revisit them if
strict order with a limit proved too coarse.

It is too coarse for the case it was built for: tiers of the same work, such as OCR for basic, normal and premium
customers. The application wants the tiers to start jobs at about 1:3:8 while all have work. A tier that is alone
should get the whole node. No tier may starve, and the order must be testable. Strict priority cannot give that.
Without a limit, a steady stream of premium work starves the others. With one, places stand empty while only premium
has work. A limit of 8 of 12 places is a reservation, not a share.

The turns between queues of one priority are not a share either. They rotate with every poll, idle polls included, not
with every start. So the queue after an empty one also gets the empty one's turns. With three queues and one of them
empty, the other two get 2:1. In a poll with several free places, the queue whose turn it is takes them all.

A proposal from outside suggested a sort key per job: the enqueue time plus the tier's priority times a random number
from 0 to 9. It orders the newest first. Its bonus is a few seconds against a backlog of hours, and its randomness makes
the order impossible to test.

The claim holds the store's claim lock, one claim at a time across all nodes (ADR-0221). How long a claim takes is the
store's ceiling, so the claim must not gain a statement. Elarion targets one to ten nodes on one PostgreSQL
(ADR-0025), with a handful of queues per application.

## Decision

1. **A queue has a weight**, `Elarion:Jobs:Queues:{name}:Weight`, a whole number from 1 to 1000, 1 by default. It is
   configuration, read at every claim like the priority and the limits, so an operator changes it without a deployment.
   It belongs to the queue, never to a job.
2. **The queues of one priority share the starts by their weights, one free place at a time, by stride scheduling.**
   Each queue has a pass, and a start moves its pass on by `1 / weight`. Each free place of a claim goes to the queue of
   the lowest pass among those of the current priority that may start a job. A tie goes to the queue that had work when
   it was last asked, then to the larger weight, then to the name. With 1, 3 and 8, any 12 starts in a row hold 1, 3 and 8 while all three have work. The places of one claim
   are split the same way as places that come free one by one. In plain words, the next place goes to the queue that has
   started the fewest jobs for its weight.
3. **A queue that cannot start a job when its turn comes banks nothing.** It has no due job, it is paused, or its limit
   is reached. It is passed over, and its pass moves to one stride past the present, but not before the next turn of a
   queue of its priority that had work: that one starts a job first, and then the passed-over queue is asked again. A
   heavy queue without work is therefore not read before every start of a light one. When its work comes back it gets
   its share from then on, with no run of starts to catch up. A queue alone with work therefore gets every place. A
   queue with work falls at most a few starts behind its share, and the bound does not grow with time.
4. **Shares count starts, not running time.** A tier whose jobs take ten times as long keeps its share of the starts but
   holds most of the places: at 1:3:8 with premium ten times as long, premium holds about 95 % of them. The operator
   corrects that with the weight (divided by the expected duration) or with a `PerNode` limit. Counting starts is what
   the claim knows when it decides. A share of time would be known only when a run ends.
5. **Priority first, limits as ceilings, weights for the rest.** A weight never puts a queue ahead of a higher priority.
   A queue at its `PerNode` or `AcrossNodes` limit takes no place for its weight. Its share goes to the others of its
   priority by their weights, then below.
6. **The passes live in memory, per node and per store.** A node shares only its own places and sends nothing to other
   nodes. Several nodes that all have work of every tier start jobs in the ratio together, since each one does. A
   restart forgets the passes, which costs at most one round of the weights. Under a store per tenant the shares hold
   inside each store, as a priority does.
7. **The claim sends no statement for it.** A queue is read at its first turn in a claim, at most once, for as many
   candidates as the places that remain. It leaves out the keys that the claim has taken from other queues, which the
   database cannot see yet. All starts are written in one update. A claim with one free place sends no more than it
   sends today. A claim that splits several places among several queues reads each of them, which the rotation would
   have read on later claims.
8. **Equal weights replace the rotation.** Queues without a weight get one start each in turn, by start and not by poll.
9. **A weight of 0 is refused.** "Only when the others have no work" is a lower priority, and "none" is a pause or a
   `PerNode` of 0. The refusal says so.

### Why weights between queues differ from fair shares between tenants

Spec 0084 kept a share per tenant or per customer out of scope, and this keeps it out. The two look alike but sit at
different places in the claim.

- **A queue is a name the build declares and the configuration names.** There are a handful, every node knows them,
  and a node keeps one number for each. Tenants and customers are many, come and go at run time, and are data. A share
  among them needs either a count per tenant on every node or an order of the rows inside one queue.
- **A weight orders the questions the claim already asks**, one read per queue. A share between tenants would reorder
  the answer to one question, the jobs inside a queue. That changes the claim's sort and index, the cost spec 0084
  refused for a priority per job, and it would need a statement per tenant or a window function over the waiting jobs.
- **Few tiers map onto queues.** An application whose customers fall into a few tiers chooses the tier's queue at the
  enqueue (spec 0084), and the weights share among the tiers. Fairness among many tenants inside a tier remains the
  job key's and, beyond that, a dedicated job engine's.

## Consequences

- Plan 0084's two objections to weights are met. The state per node is a few numbers in memory that a restart may lose.
  With few places the shares stay predictable because they count starts: a node of 4 places starts 10, 30 and 80 of
  120 jobs. Only a share of the running places would depend on the number of places (see the rejected alternatives).
- Tiers of one kind of work get proportional shares with one job type, one handler and three lines of configuration.
  None starves, none reserves places that stand empty, and the order can be tested exactly.
- The rotation's bias goes: equal queues get equal shares by start, also when one of them is empty.
- A node holds a few numbers per store in memory. Nodes do not agree on anything, so the cluster's ratio is the sum of
  the nodes' ratios. It holds exactly only while every node has work of every tier.
- A claim that splits several places among several queues reads more queues than the rotation did in that claim. A
  claim with one free place, the usual case on a busy node, sends no more statements on average. While only one of the
  tiers 1:3:8 has work, it reads 2.0, 1.8 and 1.4 queues per claim, against 2.0 with the rotation. While all have work it
  reads one.
- A weight is a share, not a precedence. A premium job may wait a start or two of the others. A job that must start at
  the next free place needs a higher priority.
- Shares of starts follow the duration of the jobs. The page shows the 95 % example, and an operator who wants shares
  of places sets the weights by duration.
- The test support's drain does not apply weights. It runs every due job, by priority and then by due time.

## Rejected alternatives

- **Strict priority with limits only**, as spec 0084 left it. A limit is a reservation: places stand empty while only
  the upper tier has work, and without one the lower tiers starve.
- **A sort key per job that mixes the due time with a random bonus by tier.** It changes the claim's sort and needs an
  index. A bonus of seconds does nothing against a long backlog, a large one is strict priority again, and a random
  order cannot be tested.
- **Deficit round robin.** A queue gets its weight as a quantum per round and takes it in one go: eight premium starts
  in a row, then three normal, then one basic. Its strength, costs of different sizes, does not apply when every start
  counts one, and its rounds are lumpier than stride's interleaving.
- **Smooth weighted round robin** (add every weight, take the largest, subtract the sum). It gives the same interleave
  for fixed weights. But its state is a running sum with no meaning one can show, and a queue that comes and goes needs
  the same rule as decision 3 on top.
- **Lottery scheduling**, a random draw by weight. It is right on average and untestable in a single run.
- **A share of the running places**: the next place goes to the queue with the fewest running jobs for its weight. It
  needs no state and counts duration. But with few places it cannot express the ratio. Any tier with work and no
  running job wins a place, so on a node of 4 places 1:3:8 comes out as 1:1:2.
- **Charging the pass by running time** when a run ends. The claim decides before the time is known. A run that hangs
  charges nothing while it hangs, and a crash loses the charge. Revisit with measurements if shares of starts prove
  wrong for real workloads.
- **The lowest pass takes every place it may in one claim.** That keeps the rotation's statements in every claim, but a
  burst of free places goes whole to one queue. A basic tier then takes twelve places at once and premium waits a whole
  run of basic jobs, the problem this change exists to solve.
- **One read for all the queues of a priority** (`CROSS JOIN LATERAL` over the queues on PostgreSQL). It is one round
  trip, but it reads and locks candidates of queues that get no place, it has no SQLite form, and it changes the claim's
  statement for every host. Revisit if the claim's reads show in the store's ceiling.
- **Shares across nodes**, through counts of recent starts in the database or a table of passes. It costs a statement
  or a write per claim under the claim lock, to correct a sum that is already right while the nodes have work.
- **Keeping the rotation where no weight is set.** It keeps the 2:1 bias and two ways to walk the queues.
- **A weight on `[Job]`** needs a deployment to react to a backlog, as a priority on the attribute would (plan 0084,
  choice 4).
- **A weight of 0 meaning "only the places the others leave".** That is a lower priority, which exists.
