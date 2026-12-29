---
type: Specification
title: "Spec 0161: Stored work a build cannot read"
description: "A message, a job, an event, a journal entry or a workflow run whose stored payload a build cannot read is not lost: it waits up to an hour for a build that reads it, uses up no attempt, and nothing of its content reaches a log."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T12:00:00Z }
status: stable
---
# Spec 0161: Stored work a build cannot read

## Intent

The baseline is what [queues](../docs/capabilities/queues.mdx), [jobs](../docs/capabilities/jobs.mdx),
[journals](../docs/capabilities/journals.mdx) and [workflows](../docs/capabilities/workflows.mdx) do with a stored payload they
cannot read: a job and a run fail at once, a message fails after its attempts. After this change such work waits for a build
that can read it. A deployment that changed a type by mistake can be taken back or repaired within an hour, and nothing that
was stored is lost.

The numbers of the requirements have gaps: this spec was cut from a larger one, whose other parts
[ADR-0315](../docs/decisions/0315-stored-work-a-build-cannot-read-waits.md) sets aside.

## User scenarios

### Stored work survives a deployment (P1)

- Given a job whose command a node of the old build cannot read, when that node takes it, then the job waits, no attempt
  is used up, and a node of the new build runs it.
- Given the same for a message, an integration event, a journal entry and the alarm of a durable object whose state the
  node cannot read, then they wait and are handled in the same way.
- Given a batch of messages of which one cannot be read, when a node takes it, then the others are handled at once, and of
  those that keep an order only the later ones of the same key wait.
- Given a workflow run whose input a node of the old build cannot read, when that node takes it, then the run stalls and does
  not fail, and it goes on when a node of a build that can read it starts.
- Given a payload no node can read, when an hour has passed, then it is dead, with a code of its own, and an operator
  can send it again after a fix.
- Given a payload that cannot be read, when a developer looks at the log or an operator at the stored error, then they see the
  type and the member, and nothing of the content.

## Requirements

### Payloads that cannot be read

- **FR-016**: A node that cannot read the payload of a message, a job, an integration event or a journal entry, or the
  state of the durable object whose alarm it runs, MUST put it back without using up an attempt, and MUST log a warning
  that names the contract and not the content.
- **FR-017**: A payload no node could read for one hour MUST be dead, with the code `queue.unreadable` (`job.unreadable`
  on the record of a job), visible to an operator like any dead message.
- **FR-018**: While such a payload waits, the other messages of its queue MUST go on, except those that have to keep
  their order with it.

### Runs of workflows

- **FR-032**: A workflow run whose input a node cannot read MUST stall, as one does whose recorded answer cannot be read,
  and MUST NOT end.

## Success criteria

- **SC-003**: During a deployment in which a new build writes payloads the old one cannot read, no payload is lost and none
  ends as failed.

## Out of scope

- Turning an old payload into a new shape with code (upcasting).
- Telling a developer before the deployment that a change breaks what is stored.
- The state of a durable object a caller waits for, and a setting value: that call fails.
- A build that keeps members it does not know. The state of a durable object has this today for its top-level members,
  and nothing else gets it.

## Decisions

- [ADR-0315](../docs/decisions/0315-stored-work-a-build-cannot-read-waits.md): why such work waits, why for an hour, and what
  was set aside.
