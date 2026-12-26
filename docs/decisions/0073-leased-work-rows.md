---
type: Architecture Decision Record
title: "ADR-0073: Leased work rows are a recognized pattern, extracted on second demand"
description: "Leased work rows are a recognized pattern, extracted on second demand."
status: deprecated
superseded_by: 0275
---
# ADR-0073: Leased work rows are a recognized pattern, extracted on second demand

- Status: Superseded by [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), whose queue
  claims, retries and gives up; the package is removed (was Accepted; the extraction trigger fired 2026-10-10; the primitive ships as
  `Elarion.EntityFrameworkCore.LeasedWork` with the outbox as its first consumer — see the update at the end)
- Date: 2026-08-15
- Related: [ADR-0049](0049-role-leases.md) (the one-row identity lease and the coordination taxonomy),
  [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md) (role-affine claims over the outbox's
  leased rows), [ADR-0064](0064-acknowledgment-gated-outbound-delivery.md) (`Proposed` — the
  second-demand extraction convention this ADR follows).

## Context

Elarion coordinates on the one PostgreSQL the application already runs (ADR-0025), and two distinct
lease *grains* have grown out of that posture:

- **The identity lease — one row, one role.** `IRoleLease` (ADR-0049) answers "which instance *is* X
  right now" from a conditional upsert on a single `elarion_role_leases` row, with a heartbeat,
  release-on-shutdown, and an undershooting local `IsHeld`. It is a first-class, packaged primitive
  with its own contract in Abstractions and a provider in `Elarion.Coordination.PostgreSql`.
- **The work-row lease — many rows, one worker each.** The outbox stamps a claim onto individual
  queue rows so exactly one worker delivers an envelope at a time. It has no packaged existence at
  all: it lives bespoke inside `EfCoreOutboxStore<TDbContext>` plus the lease columns and claim index
  in `UseElarionOutbox`.

ADR-0049 already named this taxonomy ("scheduler claims per work item, outbox leases per message, role
leases per role") but only extracted the role grain, because only the role grain had two consumers.
The work-row grain still has exactly one — and its correctness rests on invariants that are easy to
get subtly wrong the second time someone writes them from memory. This ADR writes those invariants
down, and fixes the trigger that would justify lifting them into a helper.

## Decision

### Name the work-row lease invariants

The pattern, exactly as `EfCoreOutboxStore` implements it over `OutboxMessage`
(`lock_id`, `locked_until_utc`, `processed_on_utc`, `attempts`):

1. **Claim is select → conditional stamp → re-read.** `ClaimPendingAsync` first selects candidate ids
   (`AsNoTracking`, ordered by `occurred_on_utc` then `id`, `Take(batchSize)`) with the eligibility
   predicate: unprocessed, under `MaxDeliveryAttempts`, and lease null or expired. It then issues one
   `ExecuteUpdateAsync` **restating the whole predicate** — `lock_id` and `locked_until_utc` are
   stamped only where the row is still eligible — and finally re-reads the rows it actually won
   (`candidateIds.Contains(id) && LockId == lockId`). The candidate select is advisory; the
   conditional update is the arbiter. Concurrent workers overlapping on candidates is normal and
   harmless: each takes the subset it stamped, and neither blocks the other.
2. **Every finalize is lease-guarded.** `MarkProcessedAsync`, `MarkFailedAsync`,
   `MarkPermanentlyFailedAsync`, and `ReleaseClaimAsync` all filter on `Id == groupId &&
   LockId == lockId` and report `rows > 0`. A worker whose lease expired while it was delivering
   therefore cannot complete, fail, or release a row another worker has since re-stamped — its update
   matches zero rows and it learns it lost the claim. This guard is the invariant; the rest of the
   pattern is bookkeeping around it.
3. **Recovery is by expiry, not by cleanup.** A crashed or partitioned worker releases nothing. Its
   stamps simply lapse when `locked_until_utc` passes, and the next claim's `LockedUntilUtc == null ||
   LockedUntilUtc < now` predicate makes the rows eligible again. There is no reaper process, no
   liveness registry, and no distributed lock to leak — which is exactly why the pattern survives
   `kill -9` at the tier Elarion targets.
4. **The hot path rides a partial index.** `UseElarionOutbox` declares
   `ix_{table}_claim` on `(target_role, occurred_on_utc, id)` filtered `WHERE processed_on_utc IS
   NULL`, alongside `ix_{table}_purge` on `processed_on_utc` filtered `WHERE processed_on_utc IS NOT
   NULL`. The claim index covers only the live queue, so claims stay fast while the table accumulates
   processed history, and purge scans the complement. A leased-work table without the partial index
   degrades exactly as the archive grows — which is when nobody is looking.

Points 1–3 also compose with ADR-0062: workers claim an envelope only when `TargetRole` is null or the
process currently holds that role, and recheck the lease immediately before dispatch, releasing an
unattempted claim if the role moved. Role affinity narrows *eligibility*; it does not replace the
lease guard.

### Do not extract it yet

There is no `Elarion.*` leased-work helper, and this ADR deliberately does not create one. The
extraction convention *proposed* in ADR-0064 applies: one consumer's mechanism is that consumer's
implementation detail; **two** make a framework seam. A helper designed against the outbox alone would
bake in the outbox's shape — its role-group targeting, its attempt/backoff columns, its
`MessageId`-keyed inbox — and the second consumer would spend more effort escaping the abstraction
than it saved.

### The trigger, and the shape it lifts into

Extraction is warranted the moment a **second queue-shaped consumer** lands in the framework — a
webhook dispatch table, a notification queue, or a durable retry table are the plausible candidates.
The shape to lift is small and EF-oriented, not a job engine:

- `ClaimPendingAsync(lockId, leaseUntil, batchSize, filter)` — the three-step claim of invariant 1,
  with the consumer supplying the extra eligibility `filter` (the outbox's role/attempt predicate
  being one such filter) and the entity supplying the lease columns through a small interface.
- `FinalizeAsync(id, lockId, …)` — the lease-guarded update of invariant 2, returning whether the
  claim was still held, so no consumer can write a finalize that forgets the `LockId` comparison.
- A model-builder extension that adds the lease columns and the partial claim index of invariant 4 to
  an entity, so the index is not something each table remembers to declare.

`EfCoreOutboxStore` becomes the first consumer at that point, and the extraction is only accepted if
its behavior is byte-identical: same SQL shape, same ordering, same return values. An extraction that
changes outbox delivery semantics is a different ADR.

## Alternatives considered

- **Extract the helper now, before a second consumer.** Rejected — speculative generalization. The
  only available design input is the outbox, so the "generic" helper would be the outbox with its
  names filed off, and the first genuinely different consumer would force a redesign anyway. ADR-0064
  proposes the same posture for connection helpers, for the same reason.
- **Leave it entirely undocumented and let the next subsystem copy-paste `EfCoreOutboxStore`.**
  Rejected — copy-paste drops precisely the invariant that matters. The candidate select and the
  stamping update are visibly load-bearing and get copied; the `LockId == lockId` guard on every
  finalize looks like defensive redundancy and gets dropped, and the resulting bug (an expired worker
  completing a row another worker is actively delivering) is a rare, unreproducible duplicate
  delivery. Writing the invariants down is the cheap half of the extraction; the code is the
  expensive half that can wait.
- **Fold work-row leases into `IRoleLease`.** Rejected — different grain, as ADR-0049 already stated
  in its non-goals. A role lease is coarse, long-lived, and observable in one row; a work-row lease is
  per item, short, and exists in its thousands. One contract serving both would be a distributed-lock
  API, which is explicitly not what Elarion offers on the one Postgres.
- **Use `SELECT … FOR UPDATE SKIP LOCKED` instead of stamped leases.** Rejected as the framework
  default: it ties the claim to a held transaction and therefore to a held connection for the whole
  delivery, and it is provider-specific. The stamped lease survives connection loss, process death,
  and delivery work that outlives any sane transaction — and it keeps the store EF-portable.

## Consequences

- The work-row lease is now a *recognized* Elarion pattern with written invariants, so a reviewer can
  check a new queue-shaped table against four concrete properties instead of intuition.
- `EfCoreOutboxStore` remains the single implementation; nothing moves, and no package is added.
- When the second consumer arrives, the extraction is a mechanical, behavior-preserving refactor with
  a pre-agreed API sketch rather than a fresh design argument.
- If no second consumer ever arrives, this ADR has cost nothing but the page — which is the intended
  trade of the second-demand convention.

## Update (2026-10-10): the trigger fired; the primitive is extracted

**The second consumer.** It arrived as application demand rather than as a framework subsystem: a
durable outbound notification table (the "notification queue" the trigger above names) with its own
worker. That counts, because the reason to wait was design input, and such a delivery table differs from
the outbox in exactly the places this ADR expected a single-consumer helper to get wrong: a per-row
deadline, a remote `Retry-After`, a ladder instead of exponential backoff, terminal states instead of one
processed timestamp, a payload purged on completion, a producer that withdraws a queued row, and the
attempt counted when the row is claimed rather than when it fails. Leaving the pattern as prose has a
cost too: written from scratch, such a worker tends to claim with `SELECT … FOR UPDATE SKIP LOCKED` and
hold the row lock and its transaction across the external call — the alternative rejected above. The
extraction is therefore no longer speculative.

**What shipped.** `Elarion.EntityFrameworkCore.LeasedWork`, a pure EF Core Relational package that the
outbox now references:

- `ILeasedWorkRow` — only the lease: `Id`, `LockId`, `LockedUntilUtc`. Completion, attempts, error, and
  any deadline or target stay the consumer's columns.
- `DbSet<TRow>.ClaimPendingAsync(LeasedWorkClaim<TRow>)` — invariant 1. The claim record carries the
  lock token, the current time, the lease expiry, the batch size, the consumer's `Eligible` filter, the
  queue order (`OrderBy`; the primitive appends `ThenBy(Id)`), and optional `OnClaim` setters applied
  in the stamping update (claim-time attempt counting).
- `FinalizeClaimAsync(id, lockId, update, visibleAfterUtc)`, `ReleaseClaimAsync`, and
  `RenewClaimAsync` — invariant 2. Finalize always clears the token and sets `LockedUntilUtc` to the
  visibility deadline, so the outbox's reuse of the column as its retry backoff is now the primitive's
  contract. Release and renew were added: the outbox already needed release (ADR-0062), and renewal is
  the heartbeat a long external call needs.
- Invariant 3 needs no code: expiry is part of the claim predicate.
- `EntityTypeBuilder<TRow>.HasElarionLeasedWork(claimIndex, pendingFilter)` — invariant 4. It maps the lease
  columns and declares the claim index with a **required** filter (`ix_{table}_claim` by default).
- `LeasedWorkBackoff.Exponential` (the outbox's former private formula) and `LeasedWorkBackoff.Ladder`
  (with a remote retry-after hint).

The sketch above named `FinalizeAsync`; the shipped names say "claim" throughout (`FinalizeClaimAsync`,
`ReleaseClaimAsync`, `RenewClaimAsync`) to match the outbox's existing `ReleaseClaimAsync`. The API is a
set of `DbSet` extensions, not a store type, so a consumer composes it inside its own store or worker.

**Behavior-preservation check.** The outbox's SQL was captured before and after the move. It issues the
same statements in the same order with the same predicates, parameters, and return values. Three
differences remain, all textual: the lease conjunct now follows the consumer filter in the claim's
`WHERE`, one parameter is named `@id` instead of `@groupId`, and `MarkProcessed`'s `SET` list orders
`error` before the lease columns. The model is unchanged (same lease column names, claim index name,
columns, and filter), and tests now pin it.

**Still not extracted.** A packaged delivery *queue* on top of the primitive is out of scope: a typed
payload, a handler returning sent/retry/failed, payload protection, queue caps, a withdraw API, and a
hosted worker. That layer is application policy, and only one application would adopt it today. It
stays a documented recipe (the coordination capability page) under the same second-demand convention.
Lease renewal stays manual; nothing heartbeats a claim automatically.

> **Amendment (2026-10-25):** four consumers in one application each re-derived the same skeleton around the claim,
> so the primitive grew it, still without owning any consumer column: `LeasedWorkClaim.Exhausted`/`GiveUp`/`OnGivenUp`
> finalize rows that used up their attempts at claim time; `FinalizeClaimAsync` with a `LeasedWorkFinalize<TRow>`
> applies the setters only while `StillEligible` holds and reports `Finalized`/`Ineligible`/`ClaimLost`;
> `ReleaseClaimsAsync` gives a batch back with undo setters (a shutdown must not burn the attempt the claim counted);
> and `ClaimPendingAsync(claim, select)` projects the won rows in the claim's read. The test seam is PostgreSQL, not
> EF InMemory, which cannot execute the claim's `ExecuteUpdate`.

> **Amendment (2026-11-27):** the claim now returns `LeasedWorkClaimed<T>` — still an `IReadOnlyList<T>` of the won
> rows, plus `Candidates` (how many rows the select found) and `GivenUp` (how many it gave up). An empty claim was
> documented as "not drained", but nothing told the caller whether the select had found anything, so a consumer kept
> its pass going by counting in `OnGivenUp`. A list type that carries the counts keeps every `foreach`,
> `Count` and `IReadOnlyList<T>` assignment compiling; a separate result record with a `Rows` property was rejected for
> breaking all of them. `ILogger.LogFinalizeOutcome` states the "claim lost" warning (lease expired and taken over, or
> the row deleted meanwhile) and the `Ineligible` information line once. An EF InMemory test seam stays declined, as
> above.

> **Note (2026-12-17):** the outbox no longer references this package. Since
> [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) it is written on the SQL session and
> claims with one statement of its own (`FOR UPDATE SKIP LOCKED` inside an `UPDATE … RETURNING`), keeping the rules
> of this record: a lease token, an expiry, and every finalize guarded by the token. The status line and "What
> shipped" above describe the state of 2026-10-10. The primitive stays for an application's own queue tables.
