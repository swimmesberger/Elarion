---
type: Research note
title: "Postponing a job in other job engines: snooze, rate limits and next-retry delays"
description: "How Oban, River, BullMQ, Sidekiq Enterprise and Temporal let a job say that it should run again later without failing: whether the answer uses up an attempt, what bounds it, whether it holds back the other jobs of a queue, and how it is recorded; input for ADR-0252."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-21T20:00:00Z }
status: draft
---

# Postponing a job in other job engines

Scope: input for [ADR-0252](../decisions/0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md), which
decides how an Elarion job waits for a service that answered "busy, come back in N seconds". Four questions for each
engine: does the answer use up one of the job's attempts; what bounds how long or how often a job is put off; does it
hold back other jobs of the same queue; how is it recorded.

Method: the public documentation of each engine, read on 2026-12-21. Each claim carries the key of its source, which
resolves under Sources. A sentence marked "(inferred)" is a conclusion of this note, not of the source. Oban Pro's
pages could not be read (both addresses answered 404), so nothing here is said about Oban Pro.

## Findings

| Engine | The answer | Uses up an attempt | Bounded by | Holds the queue | Recorded |
| --- | --- | --- | --- | --- | --- |
| Oban 2.24 | `{:snooze, period}` from `perform` | No: the attempt is rolled back, `max_attempts` kept [oban-worker] | Nothing built in; the page's example cancels a job in its own code after five snoozes [oban-worker] | No (inferred: the page names only the job) | A `snoozed` count in the job's `meta` [oban-worker] |
| River | `river.JobSnooze(duration)` from `Work` | No: the attempt is decremented, so a job may snooze indefinitely [river-snooze] | Nothing built in [river-snooze] | No (inferred) | A `snoozes` counter in the job's metadata [river-snooze] |
| BullMQ | `worker.rateLimit(ms)` and then `throw Worker.RateLimitError()` | No: the job goes back to waiting, not failed and without consuming an attempt [bullmq-rate] | Nothing built in; only the duration passed [bullmq-rate] | Yes: the call sets the queue's rate limit for the duration, and every worker waits [bullmq-rate] | The job stays waiting; a TTL of the limit can be read and removed [bullmq-rate] |
| Sidekiq Enterprise | A limiter raises `OverLimit` inside the job | No while it is rescheduled; a count of its own [sidekiq-ent] | 20 reschedules by default, about a day, with a linear backoff of about five more minutes each time; after them the error is treated as an ordinary failure and retried as usual [sidekiq-ent] | No: other jobs go on; the limiter is shared by every process on the same Redis [sidekiq-ent] | A log line; limits in the web UI [sidekiq-ent] |
| Temporal | An application failure with a next retry delay | Yes: retries still end at the policy's maximum attempts [temporal-retry] | Maximum attempts, unlimited by default, and the Schedule-To-Close timeout, which the page recommends for bounding the total time of retries [temporal-retry] | Not said [temporal-retry] | An attempt count on the pending activity [temporal-retry] |

## What follows for Elarion

- Three of five engines (Oban, River, BullMQ) do not count a "come back later" answer as an attempt; none of the
  three bounds it. Sidekiq bounds it by a count of its own, chosen to last about a day. Temporal counts it and bounds
  the total by time.
- An answer that does not count and is not bounded lets a job wait forever, which is what Oban's own example works
  around in user code (inferred).
- A count is a proxy for time whose meaning depends on the delays: Sidekiq's twenty reschedules last a day only
  because its backoff is fixed (inferred). A delay that the other service chooses makes a count mean anything from
  minutes to weeks.
- Only BullMQ holds back the rest of the queue for the duration. The other four let every waiting job start, each to
  be told the same thing (inferred for Oban and River, said for Sidekiq).

## Sources

- [oban-worker] Oban, `Oban.Worker`, v2.24.3: <https://hexdocs.pm/oban/Oban.Worker.html>
- [river-snooze] River, Snoozing jobs: <https://riverqueue.com/docs/snoozing-jobs>; the Go reference of
  `JobSnooze`, v0.51.3: <https://pkg.go.dev/github.com/riverqueue/river#JobSnooze>
- [bullmq-rate] BullMQ, Rate limiting: <https://docs.bullmq.io/guide/rate-limiting>
- [sidekiq-ent] Sidekiq Enterprise, Rate limiting (wiki, edited 2025-12-09):
  <https://github.com/sidekiq/sidekiq/wiki/Ent-Rate-Limiting>
- [temporal-retry] Temporal, Retry policies (updated 2026-09-15):
  <https://docs.temporal.io/encyclopedia/retry-policies>
