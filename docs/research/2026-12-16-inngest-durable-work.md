---
type: Research note
title: "Inngest: event-driven durable functions and flow control"
description: "How Inngest runs step functions from a separate server: steps keyed by a hashed name, replay that warns instead of failing, waits that miss early events, the richest set of queue controls of the four projects, and what its queue incidents taught its authors."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---

# Inngest: event-driven durable functions and flow control

Scope: input for designing durable multi-step workflows and a durable job queue in Elarion, which runs on one to
ten nodes and the one PostgreSQL the application already has. Inngest needs a server of its own with
Redis-compatible storage, so its deployment shape does not fit; its vocabulary for flow control and its tolerant
way of handling changed code are the parts worth reading. The companion notes cover
[DBOS](2026-12-16-dbos-durable-work.md), [Absurd](2026-12-16-absurd-durable-work.md) and
[Restate](2026-12-16-restate-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the documentation, the SDK specification, parts of the
server's Go source (queue, state store, executor), and the company's engineering posts and incident reports. Each
claim carries the key of its source; the keys resolve to the URLs under Sources. A sentence marked "(inferred)" is
a conclusion of this note. Nothing was run.

Versions read: server 1.57.0 (2026-12-15) [inngest-rel] at commit 9f1eba5; TypeScript SDK 4.28.0 (2026-12-14)
[inngest-js]; documentation at commit 4a73737.

## 1. What it is

- A server that receives events, starts function runs, keeps their state and calls the application's code over
  HTTP, or through a connection that the worker opens (*Connect*) [inngest-selfhost] [inngest-connect]. Offered as
  a cloud service and for self-hosting.
- License: the server is under the Server Side Public License, with an irrevocable grant of Apache-2.0 for each
  version after three years [inngest-lic]. The SDKs are Apache-2.0 [inngest-js] [inngest-go].
- Official SDKs: TypeScript, Python, Go; TypeScript gets features first [inngest-sdks]. **No official .NET SDK.** A
  community SDK exists (Apache-2.0, .NET 8 and 10, Native AOT, first published in October 2026) [inngest-net].
- Beside the application: the server. By default it uses SQLite and a Redis server inside its own process, with
  periodic snapshots; beyond one node it needs external PostgreSQL and Redis [inngest-selfhost].

## 2. Programming model

A function is triggered by an event or a schedule and consists of steps:

```ts
inngest.createFunction(
  { id: "fulfil-order", triggers: { event: "shop/order.placed" } },
  async ({ event, step }) => {
    const payment = await step.run("charge", () => charge(event.data.orderId));
    await step.sleep("cooling-off", "1h");
    const approval = await step.waitForEvent("wait-for-approval", {
      event: "shop/order.approved", match: "data.orderId", timeout: "1d",
    });
    if (approval === null) return "expired";
    await step.run("ship", () => ship(event.data.orderId, payment));
  },
);
```

Code outside steps can run again on each replay, so reads of the clock, the database or an API belong in a step
[inngest-wf].

## 3. Storage and execution

- **Run state and queue are in a Redis-compatible store**, changed by Lua scripts; PostgreSQL or SQLite holds apps,
  functions, events and history [inngest-selfhost] [inngest-lua] [inngest-schema]. So a self-hosted installation
  with PostgreSQL does not keep its running workflows there [inngest-selfhost].
- Step results are kept in a map per run, under the hash of the step id [inngest-keys] [inngest-spec]. When a run
  ends its state is deleted, and only history remains [inngest-finalize].
- **Classic execution**: one request per step. The server sends all results so far, the SDK replays to the first
  unknown step, runs it and answers; the server stores the result and calls again [inngest-spec].
- **Checkpointing**, the default since TypeScript SDK 4: the steps run one after the other in one call and their
  results are sent in the background, for lower latency. Retries and parallel steps fall back to the classic way.
  With buffering, results not yet sent are lost if the process dies [inngest-ckpt].
- **Queue lease**: 30 seconds, renewed every 15 seconds in the background while the job runs [inngest-consts]
  [inngest-process]. The lease belongs to the server's executor, not to the application's worker (inferred).
- **Recovery**: one server holds the role of *scavenger*, looks for expired leases and puts the jobs back
  [inngest-scavenger] [inngest-scavenge]. A lost lease does not use up an attempt of the job [inngest-process].
- The executor polls, every 150 ms by default in self-hosted mode [inngest-selfhost].

## 4. Step identity and determinism

- **By name, hashed**: the key is the SHA-1 of the step id. A repeated id gets `:1`, `:2` and so on before hashing
  [inngest-spec].
- **The order is recorded, but only to warn.** The server also sends the order in which steps completed. If the
  code no longer follows it, the SDK must warn and then continue by matching names [inngest-spec]
  [inngest-version].
- A step that cannot be found is reported as `StepNotFound` [inngest-spec].
- A failed step is stored as an error and raised again on replay [inngest-spec].

## 5. Retries, timeouts, cancellation, compensation

- **Each step has its own retry counter**: four retries after the first attempt by default, at most 20, with
  backoff and jitter. Special errors mean "do not retry" or "retry at this time" [inngest-retries].
- An exhausted step raises an error in the function. Uncaught, it fails the run, and a failure handler can react
  [inngest-retries] [inngest-rollback].
- Two timeouts cancel a run: `start`, the time in the queue, and `finish`, the time since it started
  [inngest-timeouts]. One step may take two hours [inngest-limits].
- **Cancellation** comes from a matching event (`cancelOn`), a timeout, the API or the dashboard. It takes effect
  between steps, and the server then emits an event that a clean-up function can subscribe to [inngest-cancel]
  [inngest-cancel-ev].
- **Compensation** is a `try`/`catch` around a step, with the undo action as its own step [inngest-rollback].
  Because a cancelled run does not continue, that `catch` does not run on cancellation; undoing is then the job of
  the separate function (inferred).

## 6. Waiting

- **Sleep**: the server schedules the next call; nothing runs meanwhile, and no concurrency slot is used. At most
  one year [inngest-sleep] [inngest-concurrency].
- **Wait for event**: by event name plus a shared field or an expression over both events. One event can wake many
  runs. A timeout returns `null`, which is stored as the result of the step [inngest-wait] [inngest-spec].
- **An early event is missed.** A wait sees only events sent after it began to listen. The documentation advises to
  make sure the wait is registered first, or to check the state elsewhere before waiting [inngest-wait].
- **Signals** (experimental) wake one run by a unique name, through a direct call instead of the event stream
  [inngest-signal]. An early signal finds no waiter, is reported as unmatched and is not stored [inngest-executor].
- Approval is a wait for an event or a signal [inngest-wait] [inngest-signal].

## 7. Versioning running workflows on deploy

- There is no version marker. Running functions continue on the newest code and match their results by step id
  [inngest-version].
- A new step runs when a run meets it, even if later steps are already done. A changed body under the same id keeps
  the old result. A changed id runs again. A removed step's result is ignored. A changed order logs a warning
  [inngest-version].
- For a rewrite: a second function, with a time or version filter on the trigger, so old runs end on the old code
  [inngest-version].

## 8. Queues

| Control | Meaning | Excess work |
| --- | --- | --- |
| Concurrency | steps *executing* at once; per function, environment or account; with a key; two rules at most | waits |
| Throttle | run starts per period, with burst and key | waits |
| Rate limit | run starts per period, with key | **dropped** |
| Debounce | quiet period per key, last event wins, optional maximum wait | replaced |
| Singleton | one run per key | new run skipped, or old one cancelled |
| Priority | an offset of -600 to 600 seconds on the queue time, by expression | waits |
| Batching | many events in one run, by count, time or size | collected |

From [inngest-concurrency], [inngest-throttle], [inngest-rate], [inngest-debounce], [inngest-singleton],
[inngest-priority] and [inngest-batch].

- Sleeping and waiting runs hold no concurrency slot. A limit of 1 per key therefore does *not* run whole workflows
  one after another; that is what singleton is for [inngest-concurrency] [inngest-singleton].
- Priority as a time offset cannot starve old work: a run moves ahead only of what was queued shortly before
  [inngest-priority] (the conclusion about starvation is inferred).
- **De-duplication**: by event id, or by a key expression per function, for 24 hours in both cases. Event ids are
  ignored by debounce and batching [inngest-idem].
- Some controls cannot be combined, for example batching with priority, rate limit or singleton [inngest-batch]
  [inngest-singleton].

## 9. Transactions

- **Step and application data together: no.** The state is in another system; a step can repeat after its effect,
  and the documentation asks for idempotency keys [inngest-idem] [inngest-retries].
- **Start in the application's transaction: no**, sending an event is a request to the server [inngest-idem]. As a
  way around the outbox the documentation offers an integration that turns row changes in a Neon PostgreSQL
  database into events, through logical replication [inngest-neon].

## 10. Operating and testing

- The dashboard is part of the server: runs, traces per step, event history [inngest-selfhost] [inngest-traces].
- **Rerun** a run from the start or from a chosen step, as a new run; **replay** many runs by function, period and
  status, spread over time [inngest-rerun] [inngest-replay].
- Functions can be paused; events are stored but skipped meanwhile and can be replayed later [inngest-pause]
  [inngest-replay].
- A self-hosted server never deletes old rows from PostgreSQL. The repository has a guide for doing it by hand,
  which warns not to delete by age alone, since a waiting run can be old [inngest-retention].
- OpenTelemetry spans of the application can be added to a run's trace in TypeScript [inngest-traces].
- Tests: an engine that runs a function or a single step with mocked waits, for TypeScript and Python, and a local
  development server; Go has no test engine [inngest-testing].

## 11. What production use taught its authors

- **Fairness needs a queue per function**, because one tenant's burst blocks everybody in a single queue
  [inngest-blog-fair]. But a queue per *key* with very many keys cut the throughput in October 2024 and was rolled
  back: each queue costs operations even when it holds one job [inngest-blog-retro].
- **Matching events by expression is expensive**: naively, every event is compared with every wait. One expression
  that could not be optimised delayed all waits and cancellations [inngest-blog-retro]. An invalid one caused a
  backlog in 2023 [inngest-blog-2023].
- **Memory is the wrong place for a queue**: a full store stops all tenants, and a hard failure can lose jobs. In
  2026 they began to move the queue to FoundationDB, after two years of sharding [inngest-blog-fdb].
- **Cron by polling the schedule table** missed runs as it grew. Now each schedule has exactly one pending job,
  which enqueues its successor when it fires, and a periodic check restores a chain that broke [inngest-blog-cron].

## 12. What Elarion should take, and what not

All inferred.

Take:

- The vocabulary, and above all the distinction between waiting (throttle), dropping (rate limit), replacing
  (debounce) and excluding (singleton). One word, "limit", would hide four behaviours.
- Counting only executing work against a limit, and saying so.
- Retries per step, with the step as the unit that fails, and errors that say "do not retry" or "retry at".
- Recording the completion order next to names, so a changed workflow is noticed. Whether to warn or to stop is a
  decision for Elarion; a warning in a log is easily missed.
- A background heartbeat, and a lost lease that does not use up an attempt, with a separate count against endless
  loops.
- One pending job per cron schedule, which fits a table with a unique key.

Do not take:

- Waits that miss early events. With one database, storing the event is cheap and removes a race that the
  application would otherwise have to solve.
- Matching by expression. A correlation key with an index is enough and stays fast.
- The whole list of controls at once. For ten nodes: concurrency, a limit per key, de-duplication and delay first;
  debounce and throttle when an application needs them.
- The server and its second store.

## Could not verify

- How far the move to FoundationDB has come; the posts describe a rollout in stages, and the open-source code read
  here uses Redis scripts.
- How many scavenger passes a job may have before it is given up; the code counts them, but no limit was found in
  the files read.
- Whether the cloud service behaves exactly like the open-source server.
- The state of the community .NET SDK beyond its README, license and dates; it was not tried.

## Sources

All accessed 2026-12-16.

[inngest-rel]: https://github.com/inngest/inngest/releases
[inngest-lic]: https://github.com/inngest/inngest/blob/main/LICENSE.md
[inngest-js]: https://github.com/inngest/inngest-js/blob/main/packages/inngest/package.json
[inngest-go]: https://github.com/inngest/inngestgo
[inngest-net]: https://github.com/damikun/inngest-dotnet
[inngest-spec]: https://github.com/inngest/inngest/blob/main/docs/SDK_SPEC.md
[inngest-retention]: https://github.com/inngest/inngest/blob/main/docs/POSTGRES_RETENTION.md
[inngest-schema]: https://github.com/inngest/inngest/blob/main/pkg/db/postgres/schema.sql
[inngest-lua]: https://github.com/inngest/inngest/tree/main/pkg/execution/state/redis_state/lua
[inngest-keys]: https://github.com/inngest/inngest/blob/main/pkg/execution/state/redis_state/key_generator.go
[inngest-scavenge]: https://github.com/inngest/inngest/blob/main/pkg/execution/state/redis_state/queue_scavenge.go
[inngest-scavenger]: https://github.com/inngest/inngest/blob/main/pkg/execution/queue/scavenger.go
[inngest-consts]: https://github.com/inngest/inngest/blob/main/pkg/execution/queue/consts.go
[inngest-process]: https://github.com/inngest/inngest/blob/main/pkg/execution/queue/process.go
[inngest-executor]: https://github.com/inngest/inngest/blob/main/pkg/execution/executor/executor.go
[inngest-finalize]: https://github.com/inngest/inngest/blob/main/pkg/execution/executor/finalize.go
[inngest-selfhost]: https://www.inngest.com/docs/self-hosting
[inngest-sdks]: https://www.inngest.com/docs/sdks
[inngest-wf]: https://www.inngest.com/docs/durable-execution/durable-workflows
[inngest-limits]: https://www.inngest.com/docs/durable-execution/limits
[inngest-connect]: https://www.inngest.com/docs/durable-execution/deploying-functions/connect
[inngest-sleep]: https://www.inngest.com/docs/durable-execution/primitives/step-sleep
[inngest-wait]: https://www.inngest.com/docs/durable-execution/primitives/step-waitforevent
[inngest-signal]: https://www.inngest.com/docs/durable-execution/primitives/step-waitforsignal
[inngest-concurrency]: https://www.inngest.com/docs/durable-execution/flow-control/concurrency
[inngest-throttle]: https://www.inngest.com/docs/durable-execution/flow-control/throttling
[inngest-rate]: https://www.inngest.com/docs/durable-execution/flow-control/rate-limiting
[inngest-debounce]: https://www.inngest.com/docs/durable-execution/flow-control/debounce
[inngest-singleton]: https://www.inngest.com/docs/durable-execution/flow-control/singleton
[inngest-priority]: https://www.inngest.com/docs/durable-execution/flow-control/priority
[inngest-batch]: https://www.inngest.com/docs/durable-execution/flow-control/batching
[inngest-ckpt]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/checkpointing
[inngest-version]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/versioning
[inngest-idem]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/idempotency
[inngest-testing]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/testing
[inngest-retries]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/error-handling/retries
[inngest-rollback]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/error-handling/rollbacks
[inngest-cancel]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/cancellation
[inngest-cancel-ev]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/cancellation/events
[inngest-timeouts]: https://www.inngest.com/docs/durable-execution/guides-and-advanced/cancellation/timeouts
[inngest-traces]: https://www.inngest.com/docs/platform-and-operations/traces
[inngest-rerun]: https://www.inngest.com/docs/platform-and-operations/rerun-a-run
[inngest-replay]: https://www.inngest.com/docs/platform-and-operations/replay-runs-in-bulk
[inngest-pause]: https://www.inngest.com/docs/platform-and-operations/pause-and-resume-functions
[inngest-neon]: https://www.inngest.com/docs/platform-and-operations/integrations/neon
[inngest-blog-fair]: https://www.inngest.com/blog/building-the-inngest-queue-pt-i-fairness-multi-tenancy
[inngest-blog-retro]: https://www.inngest.com/blog/2024-10-queue-retros
[inngest-blog-2023]: https://www.inngest.com/blog/postmortem-2023-08-31
[inngest-blog-fdb]: https://www.inngest.com/blog/migration-to-foundationdb-part-1
[inngest-blog-cron]: https://www.inngest.com/blog/how-we-used-inngest-queues-to-build-inngest-native-cron-scheduler
