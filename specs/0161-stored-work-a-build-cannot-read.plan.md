---
type: Plan
title: "Plan 0161: Stored work a build cannot read"
description: "One wait in the queue, which every layer above it uses, a stall for a workflow run, and one exception that says why without the content."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T12:00:00Z }
status: draft
---
# Plan 0161: Stored work a build cannot read

Builds [spec 0161](0161-stored-work-a-build-cannot-read.md) on
[ADR-0315](../docs/decisions/0315-stored-work-a-build-cannot-read-waits.md).

## Modules

- `src/Elarion.Queues`: `OpenAsync` of a consumer only reads, so an exception there says that the message cannot be read. The runner
  opens the messages of a batch one by one then, sets those aside that fail and calls the handler with the others.
  `MessageEndings.SetAsideAsync` writes the wait and gives the attempt back. The column `unreadable_since_utc` comes with
  version 3 of the stream `Elarion.Queues`; version 4 was taken by the held keys, which landed first. A build without the
  column works beside it.
- `src/Elarion.Jobs`, `src/Elarion.DurableObjects`: a layer over the queue, which only gives its own code to the end.
- `src/Elarion.Journals`: an entry that cannot be read goes to the private queue of its consumer, with the later ones of its
  key. The position moves on.
- `src/Elarion.Messaging.Journals`: an event is read when its delivery runs, which is a message of a queue, so the same rule holds.
- `src/Elarion.Workflows`: a third cause of a mismatch, `InputUnreadable`, with the existing stall. When a stalled run is tried
  again does not change.
- `src/Elarion.Abstractions`: `UnreadablePayloadException` in `Serialization`, public because the packages above share it.

## Where the tests sit

- `Infrastructure/TwoBuilds.cs`: two nodes of two builds on one database, on PostgreSQL and SQLite.
- `Queues/UnreadableMessageTests`, `Journals/UnreadableEntryTests`, `Messaging/UnreadableEventTests`,
  `DurableObjects/DurableAlarmTests`, `Workflows/WorkflowStallTests`: a test for each scenario.
- `Serialization/UnreadablePayloadExceptionTests`: what is said of a payload, for each place it can fail.
