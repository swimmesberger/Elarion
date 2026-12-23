---
type: Research note
title: "Queues inside PostgreSQL: pgmq, PgQue and DataHub's pgQueue"
description: "How three queues that live in PostgreSQL store, claim, finish, order and fan out messages: pgmq, a task queue with a visibility timeout, and PgQue and DataHub's pgQueue, which are logs with a cursor or an offset per consumer; what each does about dead rows, fencing and commit order; input for ADR-0260."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T17:45:00Z }
status: draft
---

# Queues inside PostgreSQL: pgmq, PgQue and DataHub's pgQueue

Scope: input for [ADR-0260](../decisions/0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md),
which asks whether Elarion needs a queue below its job store. The target is a broker for tasks, as RabbitMQ is one:
consumers compete for messages, and each message is acknowledged, retried or delayed alone. The notes of 2026-12-16
cover the job libraries; this one covers three projects that call themselves queues.

Method: the public pages and, for pgmq, its SQL file, read by agents on 2026-12-23. Each claim carries the key of its
source, which resolves under Sources. About a third of DataHub's page was read as a summary only. Nothing was run. A
sentence marked "(inferred)" is a conclusion of this note.

## Findings

| | pgmq | PgQue | DataHub's pgQueue |
| --- | --- | --- | --- |
| Model | A task queue with a visibility timeout, as SQS [pgmq-readme] | A log with a cursor per consumer, "closer to Kafka than to ActiveMQ or RabbitMQ" [pgque-readme] | A log with partitions and an offset per consumer group [datahub] |
| Tables | One table and one archive table per queue [pgmq-sql] | Three tables per queue, used in turn [pgque-concepts] | One message table for all topics, partitioned by day, and tables for offsets and leases [datahub] |
| Claim | `FOR UPDATE SKIP LOCKED` by id; an `UPDATE` moves the visibility time and counts the read [pgmq-sql] | None: a consumer reads the next batch between two ticks [pgque-concepts] | An upsert into a lease table; message rows are never updated [datahub] |
| End of a message | Per message: `DELETE`, or a move to the archive [pgmq-sql] | Per batch; one message can be sent back with a delay [pgque-reference] | A lease per message, and the group's offset moves over a gapless run [datahub] |
| Fence | None: `delete` and `archive` name the id only, so a consumer whose time ran out can still end the message [pgmq-sql] | Not stated | The lease names its owner [datahub]; whether the end checks it was not read |
| Attempts and dead letters | A read counter, no limit and no dead letter [pgmq-sql] | Five by default, then a dead letter table with replay [pgque-reference] | Not read |
| Fan-out | `send_topic` writes one copy into each queue whose pattern matches [pgmq-sql] | One row; every consumer's cursor passes it [pgque-concepts] | One row; every group's offset passes it [datahub] |
| Order per key | Grouped reads: a message in flight, or one that is not visible yet, blocks the later ones of its group [pgmq-sql] | Order of the snapshot windows, which is not the producers' commit order [pgque-reference] | By sequence in a partition; the enqueue takes a transaction advisory lock per topic and partition [datahub] |
| Dead rows | Ordinary deletes; the SQL sets nothing for autovacuum [pgmq-sql] | None: no update and no delete on the path, tables are truncated in turn [pgque-concepts] | Partitions are dropped [datahub] |
| Delay to a consumer | Poll, or a throttled `NOTIFY` per insert [pgmq-sql] | Up to about 3 seconds on a light queue with the defaults [pgque-latency] | Poll [datahub] |

PgQue measured what a transaction that stays open does to a `SKIP LOCKED` queue: with one repeatable read transaction
held for the whole run, dead rows rose from about 6,400 to 91,600 and the rate fell from 797 to 517 jobs per second,
while its own log stayed at about 800 [pgque-concepts]. The hardware and the duration were not on the pages read.

## What follows for Elarion

- pgmq is the closest to a task broker, and Elarion's job store already does what it does. It also has what pgmq
  leaves to the application: a fence, a limit of attempts with a state for the failed, retry delays, and an end that
  commits with the consumer's data through that fence (inferred from its SQL).
- One copy per subscribed queue is also how pgmq fans out. This is the choice of ADR-0232, one job per consumer.
- A log cannot be the task broker. Workers that compete for single messages are an experimental addition in PgQue, and
  a light queue waits for a tick. DataHub's page names the same split between itself and pgmq.
- The cost of dead rows under an open transaction is real and concerns every design with a claim that updates rows. It
  has to be measured for the job store.
- None of the three states an order per key that follows the commits of concurrent producers. DataHub's lock at the
  enqueue, held to the commit, would give one (inferred).

## Sources

- [pgmq-readme] <https://github.com/pgmq/pgmq>
- [pgmq-sql] <https://raw.githubusercontent.com/pgmq/pgmq/main/pgmq-extension/sql/pgmq.sql>
- [pgque-readme] <https://github.com/NikolayS/pgque>
- [pgque-concepts] <https://pgque.dev/docs/concepts>
- [pgque-latency] <https://pgque.dev/docs/latency-and-tuning>
- [pgque-reference] <https://pgque.dev/docs/reference>
- [datahub] <https://docs.datahub.com/docs/pgqueue-design>
