---
type: Specification
title: "Spec 0122: dead messages for operators"
description: "The Jobs module lists the dead messages of every queue, the application's own and those of event consumers and journal consumers, shows what one holds, and sends them again or removes them, one at a time or by a filter."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: stable
---
# Spec 0122: dead messages for operators

## Intent

The operations of the Jobs module ([spec 0082](0082-operating-jobs.md)) are the baseline: an operator lists the failed jobs and
retries them. Since [queues](0126-queues.md), [journals](0113-journals.md) and
[integration events](0127-integration-events-on-the-journal.md) keep their failures as dead messages, a failed delivery of an
event or a failed message of the application is found by code only (`IQueueStore`, `IQueueControl`). After this change the
Jobs module has operations on dead messages, with the permissions, the tenant rules and the audit of its other operations,
and its page has a section for them. A job stays a job: its message is not in the list, and `jobs.list` shows it.

```text
jobs.deadMessages.list       {"filter": {"queue": "events"}}     what failed for good, newest first, a page at a time
jobs.deadMessages.get        {"id": "…"}                         one with its stored body
jobs.deadMessages.retry      {"id": "…"}                         it waits again, due now, with all its attempts
jobs.deadMessages.remove     {"id": "…"}                         it is gone, and the next one of its key goes on
jobs.deadMessages.retryMany  {"filter": {"name": "event:orders.mail"}}   every one of a filter
```

## User scenarios

### An operator sends the failed deliveries of an outage again (P1)

- **Given** two event consumers and a queue of the application with dead messages, and a failed job, **when** an operator
  calls `jobs.deadMessages.list`, **then** the answer holds the dead messages, newest first, each with its id, name, queue,
  key, attempts, the times it was sent and last tried, and its error, and it does not hold the job.
- **Given** more dead messages than a page holds, **when** the operator asks for the page after it, **then** it goes on after
  the last one, and no message is on two pages.
- **Given** forty dead deliveries of one consumer, **when** the operator calls `jobs.deadMessages.retryMany` with its name,
  **then** the forty wait again, the others stay, and the answer counts them.
- **Given** a dead message of which a newer one of its key waits, and only one may wait, **when** it is sent again, **then** it
  stays dead and the answer says why.

### An operator decides about one message (P1)

- **Given** a dead message, **when** an operator calls `jobs.deadMessages.get`, **then** the answer holds its stored body too.
- **Given** a dead message that holds up the later ones of its key, **when** an operator removes it, **then** the next one
  goes on.
- **Given** a message that somebody has sent again meanwhile, **when** an operator removes it, **then** it stays and the
  answer says that it is not dead any more.
- **Given** the id of a job, **when** an operator calls any of these operations with it, **then** the answer is as for an id
  that does not exist, and the job is unchanged.

### An operator works in the page (P2)

- **Given** a caller who may list dead messages, **when** they open the module's page, **then** it has the section "Dead
  messages" with the list and its filter, and only the actions the caller may call.

## Requirements

- **FR-001**: `jobs.deadMessages.list` MUST answer the dead messages of every queue the caller sees, newest first, a page at a
  time by a cursor, at most 100 a page, and MUST leave out the messages of jobs.
- **FR-002**: An item MUST hold the id, name, queue, key, attempts, the time it was sent, the start of its last attempt and
  the error, and MUST NOT hold the body.
- **FR-003**: The filter MUST take a name and a queue, each optional; the parts narrow each other.
- **FR-004**: `jobs.deadMessages.get` MUST answer one dead message with its stored body.
- **FR-005**: `jobs.deadMessages.retry` MUST let a dead message wait again, due now, with all its attempts, and MUST answer
  `Waiting`, `AnotherWaits` when a newer one of its key waits in its place, or `NotDead`.
- **FR-006**: `jobs.deadMessages.remove` MUST take a dead message out and let the next one of its key go on. It MUST NOT
  change a message that is not dead, and answers `Removed` or `NotDead`.
- **FR-007**: `jobs.deadMessages.retryMany` MUST take the filter, refuse an empty one, change at most 1,000 messages in one
  call, count the outcomes, say whether more match and with which cursor to go on, and count without a change on request.
- **FR-008**: None of the operations may read or change a message of a job; its id is answered as one that does not exist.
- **FR-009**: The operations MUST see what the module's other operations see: in a tenant that tenant's messages; in no
  tenant or the system scope every message of the store, which under a store per tenant is the application's own.
- **FR-010**: Each operation MUST require the permission of its own name. The set `jobs:read` holds the two reads, and
  `jobs:operate` all five. The operations that change something MUST be audited as the module's others are.
- **FR-011**: The module's page MUST have a section for dead messages with the list, the filter by name and queue, the body
  on request, retry and remove for one message and retry for the filter, each offered only to a caller who may call it.

## Success criteria

- **SC-001**: An operator who knows nothing of the consumers finds a failed delivery and sends it again without code.

## Out of scope

- Messages that wait or run: the queue lists count those of jobs, and `IQueueControl` those of every queue.
- Removing by a filter. What is removed is lost, so it is decided message by message; an application that removes a consumer
  has `IQueueStore.RemoveAllAsync`.
- Pausing the queues of the application's messages in the page: `jobs.queues.pause` takes any queue's name.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 12:
  a job is a message and a record; its record is what an operator sees.
