---
type: Specification
title: "Spec 0093: a weight among the queues of one priority"
description: "A queue gets a weight, and the queues of one priority share the jobs a node starts in proportion to their weights while they all have due work, so that tiers of the same work, such as basic, normal and premium at 1, 3 and 8, each get their share; a tier alone takes every place, none starves, nothing is random, and the claim sends no statement for it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T21:30:00Z }
status: stable
---
# Spec 0093: a weight among the queues of one priority

## Intent

[Spec 0084](0084-queue-choice-and-order.md) and the published page
[A priority among queues](../docs/capabilities/jobs.mdx#a-priority-among-queues) are the baseline. A node offers its
free places to the queue of the highest priority first, and queues of the same priority take turns. Neither tool gives
tiers of the same work a share. Strict priority starves the lower tiers under a steady stream of the higher one,
unless a `PerNode` limit keeps places for them, and those places then stand empty when only the higher tier has work.
The turns cannot give one queue more than another, and they are not even equal. They turn with every poll, not with
every start, so the queue after an empty one gets the empty one's turns as well. In a poll with several free places,
the queue whose turn it is takes all of them. After this change a queue has a weight. While several queues of one
priority have due work, the node starts their jobs in proportion to their weights. A queue that is alone with due work
takes every place its limits allow. A queue with due work never falls more than a few starts behind its share, and
nothing in the order is random.

```csharp
[Job("documents.ocr", Queue = "ocr", OtherQueues = ["ocr-normal", "ocr-premium"])]
public sealed class ReadDocument(…) : IHandler<ReadDocument.Command> { … }
```

```json
{
  "Elarion": {
    "Jobs": {
      "MaxConcurrentJobs": 12,
      "Queues": {
        "ocr-premium": { "Weight": 8 },
        "ocr-normal": { "Weight": 3 },
        "ocr": {}
      }
    }
  }
}
```

| What waits | What the node starts |
| --- | --- |
| Documents of all three tiers, more than fit | Of every 12 jobs it starts, 8 premium, 3 normal and 1 basic |
| Premium documents only | Premium documents in every place |
| Normal and basic documents | 3 normal for every basic one |

The basic tier has no entry and takes the weight 1. The three queues have the same priority, `0`.

## User scenarios

### Tiers of the same work share the node by their weights (P1)

- Given the queues `ocr`, `ocr-normal` and `ocr-premium` with the weights 1, 3 and 8, a node that has just started, and
  more due jobs in each than the node can start, when places come free one at a time and the node starts 120 jobs,
  then 10 come from `ocr`, 30 from `ocr-normal` and 80 from `ocr-premium`, and every 12 starts in a row hold 1, 3 and 8.
- Given the same queues and a node with 12 free places at once, when it claims, then it starts 1, 3 and 8 jobs of them.
- Given the same queues and a node with 4 places, when it has started 120 jobs, then 10, 30 and 80 of them come from the
  three queues, although no moment has 1, 3 and 8 jobs running.
- Given the same queues and due jobs in `ocr-premium` only, then jobs of `ocr-premium` take every place of the node.
- Given due jobs in `ocr` and `ocr-normal` only, then the node starts 3 jobs of `ocr-normal` for every job of `ocr`.
- Given the same queues, the same due jobs and the same free places on two runs, then both runs start the same jobs in
  the same order.

### No tier starves, and none catches up (P1)

- Given a stream of due jobs in `ocr-premium` and `ocr-normal` that never ends, and a backlog in `ocr`, then one in
  every 12 starts of the node is a job of `ocr`, for as long as the stream goes on.
- Given `ocr` without due jobs while the node started 600 jobs of the others, when jobs of `ocr` become due, then `ocr`
  gets one start in 12 from then on, and no run of starts to make up for the time it had none.
- Given a paused `ocr-premium`, then the node shares its places between `ocr-normal` and `ocr` at 3 to 1, and after the
  resume `ocr-premium` gets its share from then on.

### Weights, priorities and limits together (P1)

- Given `ocr-premium` with the weight 8 and the limit `PerNode` 3 on a node with 12 places, and due jobs in all three
  queues, then at most 3 premium jobs run at once, and the other places go to `ocr-normal` and `ocr` at 3 to 1.
- Given a queue `ocr-urgent` with the priority 10 beside the three, then a due job of `ocr-urgent` starts at the next
  free place, before any job of the three, whatever their weights, as spec 0084 says.
- Given `ocr-premium` with the limit `AcrossNodes` 4, reached by the jobs of other nodes, then this node gives its
  places to `ocr-normal` and `ocr` at 3 to 1 until a place of `ocr-premium` comes free.
- Given two queues of the same priority without a weight, then they get one start each in turn, also when a third queue
  of that priority has no due jobs.

### Several nodes (P2)

- Given two nodes with the same weights and more due jobs in all three queues than both can start, when each has
  started 120 jobs, then together they started 20 jobs of `ocr`, 60 of `ocr-normal` and 160 of `ocr-premium`.
- Given two nodes and fewer due jobs in `ocr-premium` than one of them could start, then the node that finds none gives
  its places to the other two queues, and no place of either node stays free while a queue has a due job.
- Given a node that restarts, then it shares by the weights from its first claim on, without the counts of before.

### An operator sees and changes the shares (P2)

- Given the queues above, when an operator calls `jobs.queues.list`, then each queue is answered with its weight, beside
  its priority, its limits and its pause.
- Given a changed weight in the configuration, then the next claim shares by the new weight, without a restart.
- Given a weight of `0`, one above 1000 or one that is not a whole number, when the host starts, then it does not
  start, and the message names the setting and says that a lower priority serves a queue only when the others have no
  work, and that a pause or a `PerNode` of `0` runs none of its jobs.

## Requirements

### The weight

- **FR-001**: `Elarion:Jobs:Queues:{name}:Weight` MUST give a queue a weight, a whole number from 1 to 1000 that
  defaults to 1; the worker MUST read it at every claim, as it reads the priority and the limits.
- **FR-002**: `JobQueueOptions.Weight` MUST set the weight in code, and a weight in the section `Elarion:Jobs` MUST
  be read on top of it, as the priority is; a section that sets no weight MUST keep the weight the code gave.
- **FR-003**: A weight that is not a whole number from 1 to 1000 MUST be refused as an invalid limit is refused, with a
  message that names the setting, a lower priority for a queue that is served only when the others have no work, and a
  pause or a `PerNode` of `0` for a queue that the node must not run.
- **FR-004**: The worker MUST warn at start about a weight for a queue that no job declares, as it warns about such a
  priority.
- **FR-005**: `jobs.queues.list` MUST answer each queue's weight as the answering node is configured, and the queues
  page of the jobs module MUST show it.

### The shares

- **FR-006**: While several queues of one priority have a due job that the node may start, the node MUST start their
  jobs in proportion to their weights: of every run of starts as long as the sum of their weights, each queue MUST get
  as many as its weight, within the bound of FR-008.
- **FR-007**: The shares MUST hold for the places of one claim as for places that come free one at a time: a claim with
  several free places MUST split them among the queues by their weights.
- **FR-008**: A queue that has a due job the node may start MUST NOT fall more starts behind its share than its priority
  has queues, counted over the starts since the set of queues of its priority with due jobs last changed.
- **FR-009**: A queue that is the only one of its priority with a due job the node may start MUST get every place that
  the queues above leave and its limits allow, whatever its weight.
- **FR-010**: A queue MUST gain nothing for the time in which it could not start a job, because it had no due job, was
  paused or had reached a limit: once it can, it MUST get its share from then on, and no starts to make up for the time
  before.
- **FR-011**: The order MUST be deterministic: the same weights, due jobs, limits and free places MUST give the same
  starts, and nothing in the order is random.
- **FR-012**: Queues of one priority without a weight MUST get equal shares, one start each in turn; this replaces the
  turns of spec 0084, FR-012, which change with every poll instead of every start.

### Weights beside priorities and limits

- **FR-013**: A weight MUST share places only among the queues of one priority; a queue MUST still get no place while a
  queue of a higher priority has a due job that the node may start (spec 0084, FR-010).
- **FR-014**: A queue at its `PerNode` or `AcrossNodes` limit MUST NOT get a place for its weight; the places its share
  would have had MUST go to the other queues of its priority by their weights, then to the queues below.
- **FR-015**: A weight MUST NOT stop or delay a running job, and MUST NOT change the order of the jobs inside a queue,
  which start in the order of their due times.

### Nodes, stores and cost

- **FR-016**: A node MUST share only the places it has, by the jobs it starts itself, and MUST NOT read or write
  anything to share with other nodes; a node that restarts MUST share by the weights from its first claim on.
- **FR-017**: Under a store per tenant the shares MUST hold inside each store, counted per store; the order in which a
  node visits the stores MUST stay as it is.
- **FR-018**: A weight MUST NOT add a table, a column or a statement to the claim: a claim MUST read each queue at most
  once, count the running jobs of a queue with a limit across nodes at most once, and write all its starts in one
  statement; a claim with one free place MUST send no more statements than before this change.
- **FR-019**: The drain of the test support (`RunDueAsync`) MUST run the due jobs in the order of their queues'
  priorities, then of their due times, as before this change; weights MUST NOT change it.

### Documentation

- **FR-020**: The published page MUST show the tiers example with its table, say that a weight shares starts and not
  running time and what a tier with much longer jobs does to the places, say how a weight combines with a priority and
  with the limits, what several nodes give together, and that a weight is a share, not a precedence.
- **FR-021**: The configuration reference MUST list the weight; the page on operating jobs MUST list it among the
  answers of `jobs.queues.list`.
- **FR-022**: The guide [Work that runs later](../docs/concepts/background-work.mdx) MUST say when to use a weight
  instead of a priority with a limit, with a sign of the wrong choice.

## Success criteria

- **SC-001**: While three tiers weighted 1, 3 and 8 all have work, of the jobs a node starts in an hour 1 in 12, 3 in 12
  and 8 in 12 come from each tier, as the count of started jobs per queue shows.
- **SC-002**: A tier that is alone with work uses every place of the node.
- **SC-003**: However long the stream of the heaviest tier, the lightest tier gets its share of the starts.
- **SC-004**: An operator changes the shares without a deployment or a restart.
- **SC-005**: An application that sets no weight starts as many jobs per second as before.

## Out of scope

- Shares of running time or of places. A weight shares the starts; a tier whose jobs take longer holds more places, and
  its weight or a limit is how an operator corrects that.
- A weight per job, and a weight between queues of different priorities: a priority stays strict.
- Shares across nodes: each node shares its own places, and nodes neither ask each other nor keep a count in the
  database.
- A share per tenant or per customer, and any other fairness between them, as in spec 0084. A weight acts on a few
  queues that the build declares and the configuration names; an application with tiers maps its customers to tier
  queues at the enqueue.
- Under a store per tenant, a share among the tenants' stores.
- Raising a waiting queue's weight with its age, and an operation that changes a weight: it is configuration, like the
  priority and the limits.
- A weight in the drain of the test support.

## Decisions

- [ADR-0253](../docs/decisions/0253-queues-of-one-priority-share-a-node-s-starts-by-their-weights.md): the
  queues of one priority share the starts of a node by their weights, picked per place by stride scheduling, counted
  in memory per node and store; why this differs from fair shares between tenants, and the rejected alternatives.
- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a durable job is a command that
  runs later; queues and their limits.
- How it is built: the [plan](0093-queue-weights.plan.md).
