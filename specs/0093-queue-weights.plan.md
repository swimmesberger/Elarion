---
type: Plan
title: "Plan 0093: a weight among the queues of one priority"
description: "How spec 0093 is built: the worker keeps a pass per queue in memory for each store and gives every free place of a claim to the queue of the lowest pass (stride scheduling), reads a queue at its first turn in a claim and writes all starts in one update; a weight comes from the configuration at every claim; no table, column or migration."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T21:30:00Z }
status: stable
---
# Plan 0093: a weight among the queues of one priority

The plan names the choices [spec 0093](0093-queue-weights.md) rests on. The decision and its rejected alternatives are
[ADR-0253](../docs/decisions/0253-queues-of-one-priority-share-a-node-s-starts-by-their-weights.md). The change builds
on [spec 0084](0084-queue-choice-and-order.md) and is one pull request on the branch of the durable work, after it.

## Decided, and open to change

1. **Stride scheduling, one free place at a time.** Each queue has a *pass*, the point at which its next start comes,
   and its *stride*, `1 / weight`. The node keeps a *virtual time* per priority, the pass at which the last start there
   was given; one for all priorities would run backwards when a queue below starts after one above. A claim
   gives each of its free places, in turn, to the queue of the current priority with the lowest pass that may start a
   job. The start moves the virtual time to that pass and the queue's pass on by its stride. A tie goes to the queue
   that had work when it was last asked (one never asked counts as such), then to the larger weight, then to the name
   that sorts first (ordinal). A queue seen for the first time starts at the virtual time plus
   its stride. With the weights 1, 3 and 8 the starts repeat `p p n p p p n p p p n b` (p premium, n normal, b basic).
   Any 12 starts in a row hold 1, 3 and 8, because a queue's starts lie one stride apart and a stretch of virtual time 1
   holds exactly `weight` of them. With all three busy from a fresh start, a simulation of 1,200 starts found no queue
   more than 1.4 starts from its share (FR-006, FR-008).
2. **A queue that cannot start a job when its turn comes is passed over and banks nothing** (FR-010). It has no due job,
   it is paused, its limits are reached, or a postponed job holds it (spec 0092, a draft beside this one, if it lands).
   Its pass is moved to the virtual time plus its stride, or to the next pass of a queue of its priority that had work,
   whichever is later, and the next queue gets the place. The second part was added while building: with the first alone
   a heavy queue without work is read before every start of a light one, three reads per claim where the rotation made
   two on average. With it a claim of one place reads at most `(n + 1) / 2` of `n` queues on average while one of them
   has work, as the rotation did. The wait is cut at every claim to what it would be then. When work arrives it gets its
   share from then on, and it never gets a run of starts to catch up. *Rejected:* moving it to `max(pass, virtual time)
   + stride`, "as if it had started one". In a simulation of random busy and idle stretches, it left a returning queue
   up to 4 starts behind its share, against under 1.4 for the rule chosen. *Rejected:* leaving the pass where it is. The
   queue then banks credit for as long as it is idle, and takes every place when its work comes back.
3. **A queue is read at its first turn in a claim, at most once** (FR-018). The read is the claim's read of today: the
   due jobs of known names whose key does not run, in the order of their due times. It reads as many candidates as
   `min(its room, the places that remain)` times 4, at most 400. The places that remain only shrink, so that read holds
   enough for every later turn the queue gets in the claim. The keys taken are shared across the queues of the
   claim, and a read leaves out the jobs of those taken before it: the starts are not written yet, so the statement cannot
   see them, and a place would stay empty behind them.
   A queue whose candidates run out is passed over for the rest of the claim, by choice 2 with the virtual time at the
   end of the claim, whether it started some or none: it must not bank the places the others take after it. A queue
   with a limit across nodes counts its running jobs at its first turn, as today. A queue whose turn never comes in the
   claim is not read.
4. **One update for all the starts of a claim** (FR-018): `UPDATE … WHERE id IN (…)` over the ids of every queue, which
   today is one update per queue that found jobs. The jobs start in the order of their turns. A claim with one free
   place sends what it sends today: the read of the queues whose turns come until one has a due job, and one update.
   A claim that splits several places among several queues reads each of them. Today's rotation would have read only
   the first and given it every place.
5. **The passes live in memory, per store.** `JobStoreWorker` keeps a `QueueShares` with a pass per queue (FR-016,
   FR-017), each as its distance from the virtual time of its priority, so the numbers stay between 0 and one stride and
   no virtual time is stored. A claim works on a copy that is kept once it committed, so one that rolls back counts
   nothing. A raised weight shortens a longer distance to the new stride at once. The passes are kept
   as `double` and compared with a tolerance of `1e-9`, far below the smallest stride, so a tie is decided by weight
   and name and never by rounding. Nothing is stored. A restart starts every queue at its stride.
6. **A weight is a whole number from 1 to 1000, 1 by default** (FR-001, FR-003). 1000 keeps the smallest stride far
   above the tolerance. A share below one in a thousand is a lower priority in all but name. *Rejected:* fractional
   weights. Whole numbers state every ratio, and are read and checked like the other settings.
7. **The configuration is read as the priority is** (FR-001 to FR-003). Code sets `JobQueueOptions.Weight` (an `int`,
   1 by default; its setter refuses a value outside 1 to 1000 with an `ArgumentOutOfRangeException`) through
   `AddElarionJobs(configuration, options => …)`. `JobsOptions.ReadFrom` then reads the section `Elarion:Jobs` on top,
   field by field: `limits.Weight = ReadWeight(queue) ?? limits.Weight`, so a section without a weight keeps the code's.
   `ReadWeight` is a reader of its own, like `ReadPriority`, and throws an `InvalidOperationException` with the message
   of FR-003. It does not reuse `ReadOptionalInt`, whose message is generic. The
   worker reads `Queues` from the options monitor at every poll. An invalid value then has the effect an invalid limit
   has today. The host does not start. A reload makes every claim fail with the error logged, until the value is
   corrected. That is older than this change; keeping the last valid options on a reload would be a change to every
   setting, not to this one.
8. **`Ordered` goes,** with the rotation and its poll counter (`_queueOffset`), since equal weights now take turns by
   start (FR-012). The worker hands the claim every queue with its room, priority and weight, and the turns compare the
   priority first, then the pass. `HasWorkAsync`, the idle read before a claim, is
   unchanged.
9. **The start warning covers weights.** The warning about a priority for a queue that no job declares names a weight
   for such a queue too (FR-004).
10. **`QueueInfo.Weight`** answers the weight in `jobs.queues.list` (FR-005). The queues page of the jobs module shows
    it in a column beside the priority. `rpc-schema.json` of the module and of the Billing sample are regenerated.
11. **The drain stays as it is** (FR-019). `RunDueAsync` takes the next due job by priority, then due time, one at a
    time, until none is due. Running one job at a time, it has no places to share, and a test of the shares runs the
    worker's claim instead.

## Known edges

- **Jobs of one key.** A queue whose due jobs share one key starts one of them. Its further turns in the claim find no
  candidate, and choice 2 passes them on. Spec 0084 has the same edge.
- **More than 400 places.** A queue is read for at most 400 candidates per claim, as before this change, so a node with
  more free places than that starts the rest at its next claim.
- **A start is a start.** A retry is counted again at its next start. A job that a sweep takes over from a dead worker
  is counted by the node that starts it again.
- **Long jobs hold places.** The shares are of starts. When premium jobs take ten times as long as the others, the
  starts stay 1:3:8 but premium holds about 95 % of the places (80 of every 84 place-seconds), measured in the
  simulation. The page says so and names the remedies: a weight divided by the expected duration, or a `PerNode` limit.

## What changes

| Part | Where |
|---|---|
| `JobQueueOptions.Weight`, `ReadFrom`, the message of FR-003 | `Elarion.Jobs` (`JobsOptions.cs`) |
| the passes per store and the choice of the next queue | `Elarion.Jobs` (`QueueShares.cs`) |
| the walk of a claim by turns; one update | `Elarion.Jobs` (`JobStoreWorker.cs`) |
| `Ordered` removed; the rooms, priorities and weights handed to the claim; the warning | `Elarion.Jobs` (`JobWorker.cs`) |
| `QueueInfo.Weight` | `Elarion.Jobs/Operations` |
| the weight column on the queues page | `src/Elarion.Jobs/web` |
| a note at FR-012 and at choice 5 of the plan that spec 0093 replaces them | `specs/0084-queue-choice-and-order.md`, `.plan.md` |
| the published pages and the changelog | `docs/capabilities/jobs.mdx`, `docs/capabilities/operating-jobs.mdx`, `docs/reference/configuration.mdx`, `docs/concepts/background-work.mdx`, `CHANGELOG.md` |

No table, column, index or migration. No change to `Elarion.Abstractions`: the weight is the worker's configuration,
not part of a job's declaration.

## Tests

- **The shares, without a database.** The picker is tested with scripted due jobs and rooms per queue. The sequence of
  choice 1, and any 12 starts in a row holding 1, 3 and 8. A claim of 12 places split 1, 3, 8. A node of 4 places over
  120 starts. A queue alone takes every place. A return after 600 starts gets no catch-up. Pause and resume. `PerNode`
  and `AcrossNodes` caps. Equal weights with an empty third queue. The same input twice gives the same starts. A
  changed weight applies at the next claim. A property test over random busy and idle stretches checks the bound of
  FR-008.
- **The worker, on PostgreSQL and SQLite.** Three tiers on a node with places, counting the starts per queue. Two
  nodes on one store, each starting its share (FR-016). A restart. Under a store per tenant, two stores with their own
  passes (FR-017). A priority above the weighted queues still goes first (FR-013).
- **The cost.** The statements of a claim with one free place are counted with and without weights, and must be equal.
  A claim of several places split among three queues sends at most three reads and one update. An idle poll sends the
  same statements as before (FR-018).
- **The configuration.** `0`, `-1`, `1.5`, `1001` and `x` are refused with the message, from the section and from code.
  No weight means 1. A weight from code stays when the section sets none, and the section's wins when it sets one
  (FR-002). A reload changes the shares. The start warning names a weight for an undeclared queue.
- **The drain** runs in the order of spec 0084 with weights set (FR-019).
- The tests of the rotation (`Spec0084_FR012_*`, and the rotation case of `Spec0084_FR015_*`) are rewritten for turns
  by start; the other tests of spec 0084 stay green unchanged. The load mode of the benchmarks runs once with weights
  (SC-005): `jobs-load --arms Jobs --weights 1,3,8`.

## Measured

On 2026-12-21, `jobs-load` with 6,000 jobs per drain, on one and on three nodes. With the weights 1, 3 and 8, the first
1,500 starts were 125, 375 and 1,000 on one node, and 123, 375 and 1,002 on three (SC-001). Without weights, three
alternating runs before and after the change made the same number of claims (1,197 to 1,200) and showed no slower drain.
The machine was busy with other work and single runs of the same build differed by a factor of five, so the runs rule out
a large loss and prove no small one (SC-005).
