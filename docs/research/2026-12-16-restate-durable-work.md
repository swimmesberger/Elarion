---
type: Research note
title: "Restate: durable execution by a server with its own log"
description: "How Restate journals handler execution through a separate server: strict journal replay, pinned deployments, signals that may arrive early, keyed single-writer objects, scoped concurrency limits, sagas by exception, and why its storage model does not transfer to one PostgreSQL."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---

# Restate: durable execution by a server with its own log

Scope: input for designing durable multi-step workflows and a durable job queue in Elarion, which runs on one to
ten nodes and the one PostgreSQL the application already has. Restate needs a server of its own, so its deployment
shape is out of reach; its semantics for replay, waiting, deploys and compensation are the part worth reading. The
companion notes cover [DBOS](2026-12-16-dbos-durable-work.md), [Absurd](2026-12-16-absurd-durable-work.md) and
[Inngest](2026-12-16-inngest-durable-work.md).

Method: primary sources only, all read on 2026-12-16: the documentation, the license and releases of the server,
the service protocol, and the company's blog. Each claim carries the key of its source; the keys resolve to the
URLs under Sources. A sentence marked "(inferred)" is a conclusion of this note. The server's Rust source was not
read, and nothing was run.

Versions read: documentation as served on 2026-12-16; server 1.8.1 (2026-10-21) is the latest stable release, with
1.8.2 in release candidates [restate-rel].

## 1. What it is

- A server, a single Rust binary, that sits in front of the application's services like a proxy or broker and calls
  their handlers [restate-concepts].
- License: the server is under the Business Source License 1.1. Production use is allowed except for offering
  Restate as a managed platform to third parties; each version becomes Apache-2.0 four years after its release
  [restate-lic].
- SDKs: TypeScript, Java, Kotlin, Python, Go, Rust, Ruby [restate-concepts]. **No official .NET SDK.** A community
  SDK under MIT exists, for .NET 10 with a source generator and Native AOT; its README calls it pre-release and not
  an official Restate SDK [restate-net].
- Beside the application: the server with a persistent volume, required on a single node [restate-server]; for a
  cluster several nodes and an object store for snapshots [restate-arch]. PostgreSQL is not used.

## 2. Programming model

Three kinds of service: a plain *Service*; a *Virtual Object*, with a key, its own state and one writer at a time;
and a *Workflow*, whose `run` handler executes once per key [restate-services].

```ts
const fulfil = restate.workflow({
  name: "fulfil",
  handlers: {
    run: async (ctx: restate.WorkflowContext, order: Order) => {
      const payment = await ctx.run("charge", () => charge(order));
      await ctx.sleep({ hours: 1 });
      const approved = await ctx.promise<boolean>("approval");
      if (approved) await ctx.run("ship", () => ship(order, payment));
    },
    approve: async (ctx: restate.WorkflowSharedContext, yes: boolean) =>
      ctx.promise<boolean>("approval").resolve(yes),
  },
});
```

The context also offers calls to other services, one-way and delayed sends, state, and deterministic random numbers
and time [restate-steps]. The context must not be used inside `ctx.run` [restate-steps].

## 3. Storage and execution

- **The log is the primary store.** Work is divided into partitions by workflow id, object key or idempotency key.
  Each partition has one leader, which appends every event to a replicated log; a step has happened when a quorum
  has the entry [restate-arch].
- The leader keeps a derived copy (journals, timers, state, idempotency data) in embedded RocksDB, and snapshots to
  object storage bound the recovery time [restate-arch].
- **Push, not claim.** The leader opens a stream to a service endpoint, sends the journal so far, and receives new
  entries as the handler produces them [restate-arch]. No queue table is polled, so there is no row lease
  (inferred).
- **Recovery is the server's work.** When the stream breaks, the leader starts a new attempt with the complete
  journal, on any instance of the service [restate-arch] [restate-concepts].
- **Fencing by epoch.** Attempts carry increasing numbers and the leader rejects entries from older ones. A new
  partition leader gets a higher epoch in the same way [restate-arch].
- The old attempt's code may still be running; the server discards its results, and an abort signal lets the step
  stop itself [restate-steps].
- A handler that produces no entry for one minute is asked to suspend, and is aborted after a further ten by
  default [restate-config].

## 4. Step identity and determinism

- **By position in the journal.** Each context operation is an entry with an index, and results are matched by that
  index; the name of an entry is only there for observability [restate-protocol].
- **Checked strictly on replay.** If the code produces another sequence of entries than recorded, the attempt fails
  with error `RT0016`, a journal mismatch [restate-errors]. Reordering, adding or removing operations, and also
  changed *inputs* such as a state key or a call payload, are listed as unsafe [restate-version].
- A mismatch is not final: the attempt is retried and then paused under the normal policy, so the workflow can
  continue once correct code is back (inferred from [restate-version] and [restate-config]).
- A test option replays the handler at every suspension, to find non-deterministic code before production
  [restate-testing].

## 5. Retries, timeouts, cancellation, compensation

- **Every error is retried unless it is a `TerminalError`** [restate-err]. The default policy starts at 50 ms,
  doubles to at most 60 seconds, and after 70 attempts **pauses** the invocation; killing it is the alternative
  [restate-config]. A paused invocation waits for a person, who can resume it, also on another version
  [restate-manage].
- `ctx.run` can have its own limits; when they are used up the step throws a `TerminalError`, which the handler can
  catch [restate-err].
- **Cancel** is delivered as a terminal error at the next await, after it has gone down to the called handlers
  first, so each level can undo its work. **Kill** stops at once and skips that [restate-manage].
- **Compensation is ordinary code**: push an undo action before each step, and on a `TerminalError` run the list in
  reverse, each as a durable step [restate-sagas].
- Waits take a timeout that raises an error in the handler [restate-timers].

## 6. Waiting

| Primitive | Address | Resolved | Early arrival |
| --- | --- | --- | --- |
| Signal | invocation id and name | many times, one per wait | stored until received |
| Awakeable | generated id, sent to the outside | once, also by HTTP | the id exists before the wait |
| Workflow promise | workflow key and name | once, readable by all handlers | kept for the retention time |

From [restate-events]; for the workflow promise, early arrival follows from its being kept with the workflow
(inferred).

- `ctx.sleep` is a durable timer. A waiting handler can be suspended, which frees the process [restate-timers]
  [restate-concepts].
- The documentation advises **against sleeping for long**: the old version of the code must stay deployed for as
  long as the handler lives. A delayed call to a new invocation is preferred [restate-timers] [restate-version].
- Approval: a promise that a second handler of the workflow resolves, or an awakeable id in a link
  [restate-events].

## 7. Versioning running workflows on deploy

- **An invocation is pinned to the deployment on which it started.** Each version gets its own immutable address,
  new requests go to the newest, retries return to the original, and an old deployment is removed once it is
  drained [restate-version].
- No patch markers and no checks for old versions are needed in the code [restate-version].
- To repair a running invocation: deploy the fix, pause the invocation, resume it on the new deployment. The new
  code must agree with the journal so far [restate-version].
- The cost is a separate address per version, which functions platforms and the Kubernetes operator provide and
  other hosts do by hand [restate-version].

## 8. Queues

- **Per key**: calls to one Virtual Object run one at a time, in order [restate-services].
- **Concurrency limits** are rules on a *scope* (for example a tenant) with up to two nested levels below it, such
  as team and user. An invocation needs a free slot at each level, and rules can change at run time [restate-flow].
- A limit always applies per scope; there is no limit across all scopes [restate-flow].
- **Not available yet**: rate limits, throttling, priorities and limits on queue length are planned [restate-flow].
- **De-duplication**: an idempotency key returns the result of the first call, kept for 24 hours by default
  [restate-config] [restate-arch].
- Cron is not built in; the guide builds it from a Virtual Object and delayed calls [restate-cron]. No debounce was
  found.

## 9. Transactions

- **A step cannot commit together with application data**, because the journal is in another system. The database
  guide offers three ways around it: an update conditional on a version that was read in an earlier step; an
  idempotency table written in the same transaction as the data; or PostgreSQL's `PREPARE TRANSACTION`, which needs
  `max_prepared_transactions` and careful cleanup [restate-db].
- **A workflow cannot start inside the application's transaction** for the same reason; that takes an outbox
  (inferred).
- State in Virtual Objects does commit atomically with the journal [restate-concepts].

## 10. Operating and testing

- The server has a UI, a CLI and an admin API: cancel, kill, pause, resume, purge, **restart as new**, and
  **restart from a prefix** of the journal, which creates a new invocation [restate-manage].
- Invocations, journals and state can be queried with SQL (`sys_invocation`, `sys_journal`) [restate-sql].
- Retention of finished invocations is set per service or handler, 24 hours by default [restate-config].
- Tests start a real server in a container [restate-testing].

## 11. What the authors say they learned

- *On the storage* [restate-engine], February 2025: the design follows their earlier work on Stateful Functions.
  They considered the advice to use PostgreSQL and built their own log instead, because the access pattern differs,
  good log systems are mostly proprietary, and one binary is simpler to run.
- *On libraries that checkpoint* [restate-ckpt], June 2026: such a library cannot notice its own death; a process
  thought dead can go on writing; retry counters in memory are lost; a checkpoint without a version can resume on
  code it was not written for. The authors sell the alternative, but each point can be tested against a design.
- *On speed* [restate-bench], December 2026, their own benchmark: 11,751 ten-step workflows per second, against
  1,419 for DBOS on PostgreSQL 18, on three 16-core servers.

## 12. What Elarion should take, and what not

All inferred.

Take:

- The difference between an error to retry and a terminal one, and *paused* as the end of retries: a state a person
  can repair and resume, not a lost job.
- Cancellation as an error at the next wait, so compensation and cancellation use one path, and compensation as
  plain code with a list of undo actions. No saga framework is needed.
- The attempt number as a fence, and the list of four gaps in section 11 as review questions for Elarion's design:
  who notices a death, what stops a zombie, where the retry counter lives, which version wrote a checkpoint.
- A test mode that replays at every wait.
- Limits by tenant and key as data that can change at run time. One level is enough to start.

Do not take:

- A server, its log and its own state store; they contradict the rule that nothing runs beside the application.
- Pinning to a deployment. Rolling deploys on a few nodes leave no old version to return to.
- Identity by position alone. It makes each inserted step a breaking change, which is tolerable only with pinning.
- Retrying 70 times by default. With the step in the application's database, fewer attempts show a defect sooner.

## Could not verify

- Which fields of an entry are compared on replay. The documentation names kind, order and inputs; the source of
  the SDKs and the server was not read for it.
- The benchmark figures, which are the vendor's own.
- The state of the community .NET SDK beyond its README, license and releases; it was not tried.
- Dates for rate limits and priorities; the documentation only calls them planned.

## Sources

All accessed 2026-12-16.

[restate-rel]: https://github.com/restatedev/restate/releases
[restate-lic]: https://github.com/restatedev/restate/blob/main/LICENSE
[restate-net]: https://github.com/BeshoyHindy/restate-sdk-dotnet
[restate-protocol]: https://github.com/restatedev/service-protocol/blob/main/service-invocation-protocol.md
[restate-concepts]: https://docs.restate.dev/foundations/key-concepts
[restate-services]: https://docs.restate.dev/foundations/services
[restate-arch]: https://docs.restate.dev/references/architecture
[restate-errors]: https://docs.restate.dev/references/errors
[restate-server]: https://docs.restate.dev/server/overview
[restate-steps]: https://docs.restate.dev/develop/ts/durable-steps
[restate-events]: https://docs.restate.dev/develop/ts/external-events
[restate-timers]: https://docs.restate.dev/develop/ts/durable-timers
[restate-err]: https://docs.restate.dev/develop/ts/error-handling
[restate-testing]: https://docs.restate.dev/develop/ts/testing
[restate-config]: https://docs.restate.dev/services/configuration
[restate-version]: https://docs.restate.dev/services/versioning
[restate-flow]: https://docs.restate.dev/services/flow-control
[restate-manage]: https://docs.restate.dev/services/invocation/managing-invocations
[restate-sql]: https://docs.restate.dev/services/introspection
[restate-sagas]: https://docs.restate.dev/guides/sagas
[restate-db]: https://docs.restate.dev/guides/databases
[restate-cron]: https://docs.restate.dev/guides/cron
[restate-engine]: https://restate.dev/blog/building-a-modern-durable-execution-engine-from-first-principles
[restate-ckpt]: https://restate.dev/blog/why-checkpointing-is-not-production-grade-durable-execution
[restate-bench]: https://restate.dev/blog/durable-execution-benchmark
