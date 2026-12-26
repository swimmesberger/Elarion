---
type: Specification
title: "Spec 0084: the queue chosen at enqueue, and an order among queues"
description: "An enqueue names one of the queues its job declares, and a node serves a queue with a higher priority first, so that work of one kind can go ahead of the same work for someone else, such as a paying tier ahead of a free one, without a second job type."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-19T15:00:00Z }
status: stable
---
# Spec 0084: the queue chosen at enqueue, and an order among queues

## Intent

[Spec 0068](0068-durable-jobs.md) is the baseline: a job waits in the queue its `[Job]` names, a queue has limits per
node and across nodes, and inside a queue the jobs start in the order of their due times. Two things follow that an
application with tiers of customers cannot live with. The queue is fixed by the job's type, so the same work for a
paying customer and for a free one needs two job types. And a node gives every queue its turn, so the only way to put
one queue ahead of another is to reserve places for it, which then stand empty while it has no work. After this change
an enqueue names the queue, out of those the job declares, and a queue has a priority: a node serves a queue with a
higher priority first, and the queues below get the places that remain.

```csharp
[Job("documents.ocr", Queue = "ocr", OtherQueues = ["ocr-premium"])]
public sealed class OcrDocument(…) : IHandler<OcrDocument.Command, Result<Unit>> { … }

// The caller knows the customer's tier.
var queue = customer.IsPremium ? "ocr-premium" : "ocr";
await jobs.EnqueueAsync(new OcrDocument.Command { DocumentId = id }, new JobOptions { Queue = queue }, ct);
```

```json
{
  "Elarion": {
    "Queues": {
      "MaxConcurrency": 4,
      "ByName": {
        "ocr-premium": { "Priority": 10, "PerNode": 3 },
        "ocr": {}
      }
    }
  }
}
```

With this configuration a premium document starts at the next free place, whatever waits in `ocr`. While no premium
document waits, free documents use all four places. The limit of three keeps one place for the free tier when the
premium tier is busy.

## User scenarios

### The work of one tier goes ahead of another's (P1)

- Given the queue `ocr-premium` with a higher priority than `ocr`, a node whose places are all taken and a hundred jobs
  waiting in `ocr`, when a job is enqueued into `ocr-premium`, then it starts at the next free place, before any of the
  hundred.
- Given the same queues and no job waiting in `ocr-premium`, then jobs of `ocr` use every place of the node.
- Given `ocr-premium` limited to three jobs per node on a node with four places, and due jobs in both queues, then three
  places run premium jobs and one runs a job of `ocr`.
- Given two queues of the same priority, then neither waits behind the other, as before this change.
- Given two nodes, when a job is enqueued into `ocr-premium` on a node that cannot start it, then another node with a
  place for the queue starts it without waiting for its poll, as for any queue.

### One job type, and the caller chooses the queue (P1)

- Given a job that declares the queues `ocr` and `ocr-premium`, when it is enqueued with the queue `ocr-premium`, then
  the job waits in `ocr-premium`, and the same handler runs it.
- Given the same job, when it is enqueued without a queue, then it waits in `ocr`.
- Given the same job, when it is enqueued with a queue it does not declare, then the enqueue is refused with a message
  that names the job and the queues it declares, and no job is stored.
- Given a job that failed in `ocr-premium`, when it is retried by the store or by an operator, then it waits in
  `ocr-premium` again.

### A waiting job of the same key (P2)

- Given a job under `Replace` that waits in `ocr`, when the same key is enqueued into `ocr-premium`, then one job waits,
  in `ocr-premium`.
- Given a job under `Keep` that waits in `ocr`, when the same key is enqueued into `ocr-premium`, then the waiting job
  stays in `ocr`.
- Given an enqueue with a once-key that already added a job, when it comes again with another queue, then no job is
  added and the first one stays where it is.

### An operator sees and steers the tiers (P2)

- Given the queues above, when an operator calls `jobs.queues.list`, then each queue is answered with its priority,
  beside its waiting and running jobs, its oldest overdue job, its limits and its pause.
- Given a paused `ocr`, then jobs of `ocr-premium` go on, and the other way round.
- Given a steady load in `ocr-premium` that takes every place it may, then the oldest overdue job of `ocr` in the list
  shows how long the free tier has waited.

## Requirements

### The queue of an enqueue

- **FR-001**: `[Job]` MUST take further queues beside `Queue` (`OtherQueues`), the queues a job of that handler may wait
  in.
- **FR-002**: `JobOptions.Queue` MUST name the queue an enqueued job waits in; without it the job MUST wait in the
  `Queue` of its `[Job]`.
- **FR-003**: An enqueue that names a queue its job does not declare MUST be refused before anything is stored, with a
  message that names the job and the queues it declares.
- **FR-004**: The build MUST report an enqueue whose options name, as a constant where they are created, a queue
  that the job does not declare.
- **FR-005**: Every call that enqueues with `JobOptions` MUST accept the queue; a schedule's job and a job enqueued
  without options MUST wait in the `Queue` of its `[Job]`.
- **FR-006**: A job MUST keep its queue through a retry, a takeover after a crash and a retry by an operator.
- **FR-007**: Under `Replace` and `Merge` the waiting job MUST take the queue of the new enqueue; under `Keep` it MUST
  stay in its queue; an enqueue that a once-key answers MUST change nothing.
- **FR-008**: A queue that only `OtherQueues` declares MUST be a queue like any other: for the limits, for a pause, for
  `jobs.queues.list`, for the filter of `jobs.list`, and for the wake-up of other nodes.

### The order among queues

- **FR-009**: `Elarion:Queues:ByName:{name}:Priority` MUST give a queue a priority, a whole number that defaults to 0;
  the worker MUST read it at every claim, as it reads the limits.
- **FR-010**: A node MUST offer its free places to the queues in the order of their priorities, highest first; a queue
  MUST get no place while a queue of a higher priority has a due job that the node may start.
- **FR-011**: A queue of a higher priority MUST NOT take more places than its limits allow; the places it may not take
  MUST go to the queues below.
- **FR-012**: Queues of the same priority MUST take turns, so that none waits behind another, as before this change.
  *Replaced by [spec 0093](0093-queue-weights.md), FR-006 and FR-012: they share the starts by their weights, and take
  turns by start instead of by poll when none is set.*
- **FR-013**: A job that runs MUST NOT be stopped or delayed for a job of a higher priority.
- **FR-014**: Inside a queue the jobs MUST start in the order of their due times, as before this change.
- **FR-015**: A host that sets no priority MUST behave as before this change, and a priority MUST NOT add a statement
  to what a claim sends per queue. *Since [spec 0093](0093-queue-weights.md), queues of one priority take turns by start
  instead of by poll, also on a host that sets no priority, and the free places of one claim are split among them.*
- **FR-016**: `jobs.queues.list` MUST answer each queue's priority as the answering node is configured.

### Documentation

- **FR-017**: The published page MUST show the tiers example, say that a queue below another can wait for as long as
  the queue above has work, and show how a limit on the upper queue keeps places for the lower one.
- **FR-018**: The guide [Work that runs later](../docs/concepts/background-work.mdx) MUST say when to use a queue of its
  own, a priority, a limit and a job key, with a sign of the wrong choice for each.

## Success criteria

- **SC-001**: Work enqueued for the preferred tier starts as soon as a place is free, however much work of another tier
  waits.
- **SC-002**: While the preferred tier has no work, the other tiers use the whole capacity.
- **SC-003**: An application serves two tiers with one job type and one handler.
- **SC-004**: An application that uses neither starts as many jobs per second as before.

## Out of scope

- A priority per job, and an order inside a queue other than the due time.
- A share of the capacity per tenant or per customer, and any other fairness between them; a job key limits one of them
  to one running job, and that stays the only means.
- Raising a waiting job's priority with its age, and stopping a running job for a waiting one.
- Moving a waiting job to another queue, for example when a customer changes the tier.
- A rule on the server that chooses the queue, for example by the caller's tenant; the caller names it.
- Under a store per tenant, an order among the tenants' stores: a priority holds inside each store, and the order in
  which a node visits the stores is unchanged.
- Queues that no job of the build declares.

## Decisions

- [ADR-0221](../docs/decisions/0221-a-durable-job-is-a-command-that-runs-later.md): a durable job is a command that
  runs later; queues and their limits.
- The choices of this change and their alternatives are in the [plan](0084-queue-choice-and-order.plan.md).
