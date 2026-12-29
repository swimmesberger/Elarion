---
type: Architecture Decision Record
title: "ADR-0325: A workflow advance is fenced by its message"
description: "An advance of a workflow run writes nothing before its first step. Each transaction it writes in locks the run's row and asks, in the same statement, whether the message is still its own, and keeps the message until it commits. The queue gives a layer that condition as MessageHold, for a statement the layer sends anyway. The transaction that raised a number at the start of each advance goes. A cancel and a repair lock the messages of the run, so that no advance begins meanwhile."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T20:00:00Z }
status: stable
---
# ADR-0325: A workflow advance is fenced by its message

- Status: Accepted (2026-12-29)
- Date: 2026-12-29
- Amends: [ADR-0241](0241-a-workflow-run-is-a-job-that-replays-its-recorded-steps.md) (decision 4: what fences a step)
- Related: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (a layer uses the public API of
  the layer below), [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md) (no package opens its internals),
  [spec 0083](../../specs/0083-workflows.md)

## Context

An advance is the dispatch of a message. A worker that loses its lease may still run while another worker has taken the message over, so
what the first one writes has to be refused. Until now an advance began with a transaction of its own that raised a number, `advances`, on
the run's row, and every later transaction compared it. That transaction was the only thing the advance wrote before it had done anything:
three round trips and a commit, which PostgreSQL flushes to disk, for each advance, also for one that only finds that it has to wait.

The number also said less than the message does. A message that was taken over raised it only when the next advance began, so until then
the first worker went on writing. And while a step's transaction was open, another worker could take the message over and wait at the
run's row.

The queue has the better fence. The transaction that ends a message locks its row and checks the worker and the attempt
(`QueueStoreWorker.HoldAsync`), and the statement that takes messages over passes over a locked one. `IMessageContext.EnsureHeldAsync` gives a
handler the same, as a statement of its own.

## Decision

1. **The queue gives a layer the hold as a condition.** `MessageHold`, scoped like the message's context, answers a `SqlStatement` that a
   layer puts into the `WHERE` of a statement it sends anyway. `UntilCommit` is true while the message is this run's and locks its row
   `FOR KEY SHARE`, so nobody takes it over before the transaction ends. `Now` is the same question without a lock, for a statement that
   must not wait. It names the message, the worker and the attempt. The type is public and hidden from the editor, for the framework's
   packages; an application calls `IMessageContext`.
2. **An advance begins with a read.** One round trip reads the run and its records, and commits nothing.
3. **Every transaction of an advance asks for the message** in the statement that locks the run's row. A run whose message is gone, or that
   has ended, answers no row, and the transaction rolls back. The first of them alone would not do: a worker that wrote one step, lost its
   lease and came back would write the next.
4. **`advances` counts and protects nothing.** The first transaction that writes raises it. An advance that wrote nothing before its node
   died is not counted.
5. **Whoever changes a run that nobody advances keeps its messages.** The transaction at the start of an advance also made it wait for a
   cancel or a repair that was under way. A read does not wait. So a cancel and a repair lock the run's messages after its row, with the
   new `IQueueStore.LockAsync`, and look only then whether an advance runs. A claim passes over a locked message, so no advance begins
   before they commit. A signal, the end of a step's job and the upkeep need no such lock: they leave a message, whose advance reads what
   they wrote. The upkeep writes the row of a stalled run it wakes as well. Its message is a new row, which a cancel or a repair in a
   `REPEATABLE READ` transaction that began before cannot see; the new version of the run's row makes PostgreSQL refuse it.
6. **A cancel of a message does not wait for who holds it.** `IQueueStore.CancelAsync` locks the message `FOR NO KEY UPDATE`, which goes
   together with the `FOR KEY SHARE` of a hold, and which a claim and a takeover pass over as they do `FOR UPDATE`.
7. **A send renames the waiting message of its own key only.** After a rename of a workflow or a job, a send gave every waiting message of
   the tenant the new name. Two cancels that each hold the message of their run would wait for each other there.

## Evidence

One advance with one step in the command transaction, on PostgreSQL, from the claim of the message to its end:

| | Before | After |
|---|---|---|
| Commits | 4 (claim, start, step, end) | 3 (claim, step, end) |
| Round trips that name the run or its steps | 6 | 5 |

An advance that finds nothing new to do, as one whose wait has not come, has two commits instead of three.
`WorkflowFenceTests` counts the first and takes a message away before the first write, after it and after the second.

Points 5 to 7 come from an independent review of the first version, which had none of them. Of 120 cancels with undo that came about when a step
outside a transaction ended, 10 failed with a deadlock and 20 left a step that had acted without its record, and so without its undo. A
repair could be lost to an advance that had read the records before it. With points 5 and 6 the same 120 have no deadlock and lose no step.

## Closest existing blocks

- **`IMessageContext.EnsureHeldAsync`** asks the same and is a statement of its own. In each step's transaction it would be one round trip
  more, which costs what the change saves.
- **`IQueueStore.FindAsync`** answers a message with its state and attempt, and locks nothing. `LockAsync` is the same question with a lock.
- **The lock on the run's row** keeps two transactions apart and does not say whose turn it is.

## Consequences

- A worker cannot take the message of an advance over while one of its transactions is open. It passes over it and takes it at its next
  look, as with a job that runs in the command transaction.
- An advance locks its message and then the run; a cancel and a repair lock the run and then its messages. The two do not wait for each
  other, because their locks on a message go together (point 6). A lock on the message that runs which conflicts with `FOR KEY SHARE`, taken
  by somebody who has the run, would bring the deadlock back.
- A cancel of a job that saved its state in the command transaction, or of a message whose handler holds it there, no longer waits for that
  transaction. The handler is asked to stop at once. A cancel of a run still waits for a step in the command transaction, which has the
  run's row.
- A transaction that cancels such a job and then writes a row the job has written waits for the job, whose end waits for it. PostgreSQL ends
  one of the two. A job that saved nothing could meet that before.
- A worker that ends a message for good ends the run after it, in the order of an advance and with the stronger lock. Should a cancel or a
  repair come in the same moment, PostgreSQL ends one of the two, and neither has done half of its work. A cancel could meet that before.
- Jobs use `Now` for the progress of a job, whose write must not wait for the job's own transaction.
- On SQLite the condition has no lock clause: the open transaction is the only writer.

## Rejected alternatives

- **An advance that reads the run with a row lock**, so that it waits for a cancel or a repair as before. A row lock is a write: the read
  would commit and flush again, which is what this decision saves.
- **Locking the run before the message in each transaction of an advance.** It takes two statements where one does, since PostgreSQL does not
  promise an order within one, and a worker that takes a message over would wait crosswise with the advance that lost it.
- **Checking the message only in the first transaction** and the number in the others. The number is raised by the next advance's first
  write, which may come long after it began, so the old worker could write in between.
- **A statement on the queue's table in `Elarion.Workflows`.** The workflow would know the columns of another package.
- **Keeping the start's transaction without waiting for the disk** (`synchronous_commit = off`). It saves the flush and keeps the round trips, and the
  number would be a fence that a crash of the server takes back.
