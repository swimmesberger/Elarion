---
type: Plan
title: "Plan for spec 0113: journals"
description: "The package Elarion.Journals: an inbox table and a step that numbers, partitions by a part, slices with a position, and the queue for what fails."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T03:30:00Z }
status: draft
---
# Plan for spec 0113: journals

## Packages

- `Elarion.Abstractions/Journals`: `[Journal]`, `[JournalEntry]`, `[ConsumeJournal]`, `IJournal<T>`, `IJournalControl`, and for
  layers `JournalDescriptor`, `JournalConsumerDescriptor`, `IJournalStore`.
- `Elarion.Journals`: the tables, the append, the step, the worker, the upkeep. It uses `Elarion.Queues` by its public API.
- `Elarion.Generators`: the consumer is one more kind of handler beside the queue's, the journal type has a generator of its
  own; entry types are roots of the module's JSON metadata.
- `Elarion.Testing.Sql`: `host.Journals`.

## What the queue gets for it

Three gaps in `IQueueStore`: a message that failed before it was sent (`StoredMessage.Failure`), which of some keys have a
message (`FindKeysAsync`), and taking out all messages of a name (`RemoveAllAsync`).

## Tables

`elarion_journals` (last number, current part), `elarion_journal_inbox`, `elarion_journal_entries` (partitioned by part),
`elarion_journal_parts`, `elarion_journal_consumers`, `elarion_journal_slices` (position, worker) and
`elarion_journal_workers` (lease, the consumers the node knows). In the application's own store, where stores are kept
apart, the same under `elarion_catalog_journal_…`.

- **Append.** One statement: the lock of the key, shared with the lock of the journal, in a `WITH` that is evaluated first,
  then the insert with the next value of the sequence. Above 64 keys one call takes the journal's lock alone.
- **Step.** A transaction with the journal's row locked: move up to 1,000 rows of the inbox into the current part, numbered.
  A reader looks first whether the inbox has anything.
- **Parts instead of ranges of numbers.** A range partition needs its upper end when it is created, and a quiet journal would
  never fill one. A list partition per part has none: the step begins a new part when the current one is older than a tenth
  of `KeepDays`. A part goes as a whole.
- **Buckets.** An entry stores a bucket from 0 to 63, made from the hash of its key in .NET, so it does not depend on the
  server. A consumer has 16 slices of 4 buckets.

## Worker

- A node registers with a lease and the names of its consumers. The owner of a slice is computed by every node from the live
  workers that did not miss renewals and are not newer than the oldest one's first fifth of a lease; a slice whose worker is gone or that another node owns now is released or taken.
- One statement a poll reads, for all consumers at once, the last number of each journal and whether its inbox has something.
  Nothing else is asked while nothing is new, so idle consumers cost nothing (FR-031).
- New entries are read once per node and shared by all consumers (`WatchedJournal`); a consumer that is behind reads pages of its
  own.
- The position is moved by comparing the old one, the worker and a version. That is the rule "lock the position, then ask for
  the keys" of ADR-0275 without a transaction around the handler: whoever moved it in between makes the move fail.
- A slice remembers whether its private queue may have something, so a consumer without failures never asks.
- Losses: a slice that is taken over from a dead worker runs its next entries alone, and marks each one before it runs. The
  third death with the same mark makes it dead. The mark says that the entry runs, and a takeover ends it: one that only
  waited for its turn, while the entry of another slice killed the worker, has lost none, and neither has one whose worker
  stopped in order.

## Tests

`tests/Elarion.Tests/Journals`: append and order, consumer, failure, takeover, retention, reset, tenants, SQLite, generator;
`journal-run crash` in the benchmarks for SC-001.
